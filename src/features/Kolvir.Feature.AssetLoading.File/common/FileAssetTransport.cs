using System.Diagnostics.CodeAnalysis;

namespace Kolvir.Feature.AssetLoading.File;

/// <summary>
/// The transport for <c>file:</c> URIs: it accepts a full or relative path after the scheme and opens
/// a fresh file stream for each fetch.
/// </summary>
/// <remarks>
/// <para>
/// The transport does not read the file at claim time. A URI that names a missing file is still
/// claimed by the scheme and fails when the fetch opens it, the same way an HTTP request for an
/// unreachable host is claimed and fails when it is sent.
/// </para>
/// <para>
/// Both paths are accepted after <c>file:</c> - a rooted path (including <c>file:///C:/...</c> on
/// Windows and <c>file:///tmp/...</c> on Unix) and a relative path - and percent escapes in the path
/// are decoded with <see cref="Uri.UnescapeDataString(string)"/>. There is no reflection here, so the
/// transport trims and publishes AOT-compatible with no special attributes.
/// </para>
/// </remarks>
internal sealed class FileAssetTransport : IAssetTransport
{
    private readonly FileAssetTransportOptions _options;

    /// <summary>Builds the transport the container resolves.</summary>
    /// <param name="options">The settings; when null the defaults are used.</param>
    public FileAssetTransport(FileAssetTransportOptions? options = null) =>
        _options = options ?? new FileAssetTransportOptions();

    /// <inheritdoc/>
    public bool TryCreateFetch(string uri, [NotNullWhen(true)] out IAssetFetch? fetch)
    {
        if (!TryParsePath(uri, out string? path))
        {
            fetch = null;

            return false;
        }

        fetch = new FileAssetFetch(path, _options);

        return true;
    }

    /// <summary>Parses a <c>file:</c> URI into the path after the scheme.</summary>
    /// <param name="uri">The candidate URI.</param>
    /// <param name="path">The path, still possibly relative, when the URI is claimed.</param>
    /// <returns>True when the URI starts with <c>file:</c> and names a non-empty path.</returns>
    internal static bool TryParsePath(string? uri, [NotNullWhen(true)] out string? path)
    {
        path = null;

        if (string.IsNullOrEmpty(uri) || !uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string rest = uri.Substring("file:".Length);
        if (rest.Length == 0)
        {
            return false;
        }

        string raw;

        if (rest.StartsWith("//", StringComparison.Ordinal))
        {
            string afterSlashes = rest.Substring(2);
            int slash = afterSlashes.IndexOfAny(['/', '\\']);
            string authority = slash < 0 ? afterSlashes : afterSlashes.Substring(0, slash);
            string tail = slash < 0 ? string.Empty : afterSlashes.Substring(slash);

            if (authority.Length == 0)
            {
                // file:///path - an empty authority followed by an absolute path.
                raw = tail;
            }
            else if (string.Equals(authority, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                raw = tail.Length == 0 ? "/" : tail;
            }
            else if (OperatingSystem.IsWindows())
            {
                // file://C:/path is a drive path written by some tools; anything else with an
                // authority is a UNC share.
                raw = authority.Length == 2 && char.IsLetter(authority[0]) && authority[1] == ':'
                    ? authority + tail
                    : "\\\\" + authority + tail.Replace('/', '\\');
            }
            else
            {
                // A remote authority is not a local file on Unix.
                return false;
            }
        }
        else
        {
            raw = rest;
        }

        try
        {
            raw = Uri.UnescapeDataString(raw);
        }
        catch (UriFormatException)
        {
            return false;
        }

        if (raw.Length == 0)
        {
            return false;
        }

        // file:/C:/path and file:///C:/path name the drive path, not a relative path from the root.
        if (OperatingSystem.IsWindows()
            && raw.Length >= 3
            && (raw[0] == '/' || raw[0] == '\\')
            && char.IsLetter(raw[1])
            && raw[2] == ':')
        {
            raw = raw.Substring(1);
        }

        path = raw;

        return true;
    }
}
