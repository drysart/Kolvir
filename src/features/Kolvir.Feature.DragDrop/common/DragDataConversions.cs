using System.Text;
using SkiaSharp;

namespace Kolvir.Feature.DragDrop;

/// <summary>
/// Converts the representations platform drags offer into the feature's canonical forms.
/// </summary>
/// <remarks>
/// The canonical forms match the clipboard model: HTML is always a fragment, URI lists are absolute
/// URIs, and images are always PNG. Everything here is pure managed code so it can be unit tested
/// on every platform.
/// </remarks>
internal static class DragDataConversions
{
    /// <summary>The largest value a backend will materialize from a drag source.</summary>
    internal const int MaxMaterializedBytes = 64 * 1024 * 1024;

    /// <summary>Extracts the fragment from a CF_HTML payload or returns plain HTML unchanged.</summary>
    internal static string? HtmlFragment(byte[] payload) => HtmlClipboardFormat.ParseFragment(payload);

    /// <summary>Extracts the fragment from a string payload.</summary>
    internal static string? HtmlFragment(string? payload) => HtmlClipboardFormat.ParseFragment(payload);

    /// <summary>The <c>SourceURL</c> header value from a CF_HTML payload, when present.</summary>
    internal static string? HtmlSourceUrl(byte[] payload) => HtmlClipboardFormat.SourceUrl(payload);

    /// <summary>
    /// Parses an RFC 2483 <c>text/uri-list</c> or GNOME copied-files payload into absolute URIs,
    /// ignoring comments and the copy/cut/move header.
    /// </summary>
    internal static string[] ParseUriList(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var uris = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string value)
        {
            if (seen.Add(value))
            {
                uris.Add(value);
            }
        }

        foreach (var raw in text.Split(
            ['\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.Length == 0 || raw[0] == '#'
                || raw.Equals("copy", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("cut", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("move", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (Uri.TryCreate(raw, UriKind.Absolute, out _))
            {
                Add(raw);
            }
            else if (Path.IsPathRooted(raw))
            {
                try
                {
                    Add(new Uri(Path.GetFullPath(raw)).AbsoluteUri);
                }
                catch (Exception)
                {
                    // Not representable as a URI.
                }
            }
        }

        return [.. uris];
    }

    /// <summary>Parses a URI-list payload and returns only the local file paths it names.</summary>
    internal static string[] ParseFileList(string? text)
    {
        var uris = ParseUriList(text);
        return LocalFilesFromUris(uris);
    }

    /// <summary>Returns the local file paths from a set of absolute URIs.</summary>
    internal static string[] LocalFilesFromUris(IEnumerable<string> uris)
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in uris)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string? path = null;
            if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.IsFile)
            {
                path = uri.LocalPath;
            }
            else if (Path.IsPathRooted(raw))
            {
                path = raw;
            }

            if (!string.IsNullOrEmpty(path) && seen.Add(path))
            {
                paths.Add(path);
            }
        }

        return [.. paths];
    }

    /// <summary>Converts local paths to <c>file:</c> URIs.</summary>
    internal static string[] FileUrisFromPaths(IEnumerable<string> paths)
    {
        var uris = new List<string>();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            try
            {
                uris.Add(new Uri(Path.GetFullPath(path)).AbsoluteUri);
            }
            catch (Exception)
            {
                // Not representable as a URI.
            }
        }

        return [.. uris];
    }

    /// <summary>
    /// Converts image bytes in any layout Skia can decode to PNG. Bytes that are already PNG are
    /// returned unchanged.
    /// </summary>
    internal static byte[]? NormalizeImagePng(byte[]? data)
    {
        if (data is null || data.Length == 0)
        {
            return null;
        }

        if (IsPng(data))
        {
            return data;
        }

        try
        {
            using var bitmap = SKBitmap.Decode(data);
            if (bitmap is null)
            {
                return null;
            }

            using var image = SKImage.FromBitmap(bitmap);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            return encoded?.ToArray();
        }
        catch (Exception)
        {
            // Image bytes come from another application; invalid data reads as absent.
            return null;
        }
    }

    /// <summary>True when the bytes start with the PNG signature.</summary>
    internal static bool IsPng(byte[]? data) =>
        data is { Length: >= 8 }
        && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47
        && data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A;

    /// <summary>Reads a stream into memory, refusing to exceed the materialization cap.</summary>
    internal static byte[]? ReadBounded(Stream stream, int maxBytes = MaxMaterializedBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);

        try
        {
            using var memory = new MemoryStream();
            var buffer = new byte[64 * 1024];
            long total = 0;

            while (true)
            {
                var read = stream.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    break;
                }

                total += read;
                if (total > maxBytes)
                {
                    return null;
                }

                memory.Write(buffer, 0, read);
            }

            return memory.ToArray();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Decodes UTF-8 bytes, trimming a trailing zero terminator when present.</summary>
    internal static string? DecodeUtf8(byte[]? data)
    {
        if (data is null || data.Length == 0)
        {
            return null;
        }

        var text = Encoding.UTF8.GetString(data).TrimEnd('\0');
        return text.Length == 0 ? null : text;
    }
}
