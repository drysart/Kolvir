using System.Diagnostics.CodeAnalysis;

namespace Kolvir.Feature.AssetLoading.EmbeddedResource;

/// <summary>
/// The transport for <c>res://&lt;assemblyname&gt;/&lt;resourcename&gt;</c> URIs: it hands a manifest
/// resource stream from an assembly already loaded in the process to a decoder.
/// </summary>
/// <remarks>
/// <para>
/// <b>AOT compatible by construction.</b> The assembly is named by the URI, but this transport never
/// calls <c>Assembly.Load</c> or reflects over types. It walks
/// the assemblies already loaded in the current application domain, compares their simple names, and
/// asks the matching assembly for its manifest resource stream by name. That keeps the resource
/// available under NativeAOT and trimming without rooting arbitrary assemblies or producing trim
/// warnings.
/// </para>
/// <para>
/// A URI that is well formed is claimed even when its assembly or resource is absent; the missing
/// piece is reported when <see cref="IAssetFetch.FetchAsync"/> runs, the same way the HTTP transport
/// claims a request for an unreachable host and fails when it is sent.
/// </para>
/// </remarks>
internal sealed class EmbeddedResourceAssetTransport : IAssetTransport
{
    /// <inheritdoc/>
    public bool TryCreateFetch(string uri, [NotNullWhen(true)] out IAssetFetch? fetch)
    {
        if (!TryParse(uri, out string? assemblyName, out string? resourceName))
        {
            fetch = null;

            return false;
        }

        fetch = new EmbeddedResourceAssetFetch(uri, assemblyName, resourceName);

        return true;
    }

    /// <summary>Parses a <c>res://assembly/resource</c> URI.</summary>
    /// <param name="uri">The candidate URI.</param>
    /// <param name="assemblyName">The simple assembly name.</param>
    /// <param name="resourceName">The manifest resource name.</param>
    /// <returns>True when the URI has both a non-empty assembly name and resource name.</returns>
    internal static bool TryParse(
        string? uri,
        [NotNullWhen(true)] out string? assemblyName,
        [NotNullWhen(true)] out string? resourceName)
    {
        assemblyName = null;
        resourceName = null;

        if (string.IsNullOrEmpty(uri) || !uri.StartsWith("res://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string rest = uri.Substring("res://".Length);
        int slash = rest.IndexOf('/');

        if (slash <= 0 || slash == rest.Length - 1 || rest[slash + 1] == '/')
        {
            return false;
        }

        string assemblyPart = rest.Substring(0, slash);
        string resourcePart = rest.Substring(slash + 1);

        try
        {
            assemblyPart = Uri.UnescapeDataString(assemblyPart);
            resourcePart = Uri.UnescapeDataString(resourcePart);
        }
        catch (UriFormatException)
        {
            return false;
        }

        if (assemblyPart.Length == 0 || resourcePart.Length == 0)
        {
            return false;
        }

        assemblyName = assemblyPart;
        resourceName = resourcePart;

        return true;
    }
}
