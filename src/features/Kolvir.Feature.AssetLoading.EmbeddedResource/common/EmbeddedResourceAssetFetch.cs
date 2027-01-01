using System.Reflection;

namespace Kolvir.Feature.AssetLoading.EmbeddedResource;

/// <summary>One consumer's request for one embedded resource.</summary>
internal sealed class EmbeddedResourceAssetFetch : IAssetFetch
{
    private readonly string _uri;
    private readonly string _assemblyName;
    private readonly string _resourceName;
    private readonly object _sync = new();
    private List<Action<object>>? _handlers;

    /// <summary>Makes a fetch for a parsed <c>res://</c> URI.</summary>
    /// <param name="uri">The original URI, for the error a missing resource reports.</param>
    /// <param name="assemblyName">The simple name of the assembly that holds the resource.</param>
    /// <param name="resourceName">The manifest resource name inside that assembly.</param>
    public EmbeddedResourceAssetFetch(string uri, string assemblyName, string resourceName)
    {
        _uri = uri;
        _assemblyName = assemblyName;
        _resourceName = resourceName;
    }

    /// <inheritdoc/>
    /// <remarks>An embedded resource is already in memory, so there is no capacity to wait for.</remarks>
    public bool CanLoadNow => true;

    /// <inheritdoc/>
    public IDisposable AddCanLoadNowChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (_sync)
        {
            (_handlers ??= []).Add(handler);
        }

        return new AssetFetchHandlerToken(RemoveCanLoadNowChangedHandler, handler);
    }

    /// <inheritdoc/>
    public void RemoveCanLoadNowChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (_sync)
        {
            _handlers?.Remove(handler);
        }
    }

    /// <inheritdoc/>
    public Task<AssetContent> FetchAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<AssetContent>(cancellationToken);
        }

        try
        {
            Assembly? assembly = FindLoadedAssembly(_assemblyName);

            if (assembly is null)
            {
                return Task.FromException<AssetContent>(new FileNotFoundException(
                    $"The assembly '{_assemblyName}' for '{_uri}' is not loaded in this process.",
                    _uri));
            }

            string actualName = assembly.GetName().Name ?? _assemblyName;
            Stream? stream = assembly.GetManifestResourceStream(_resourceName);

            if (stream is null)
            {
                stream = assembly.GetManifestResourceStream(actualName + "." + _resourceName);
            }

            // A path-like resource name with slashes is accepted as the dotted manifest name too,
            // because that is what MSBuild assigns an EmbeddedResource in a folder.
            if (stream is null && _resourceName.IndexOf('/') >= 0)
            {
                string dotted = _resourceName.Replace('/', '.');

                stream = assembly.GetManifestResourceStream(dotted)
                    ?? assembly.GetManifestResourceStream(actualName + "." + dotted);
            }

            if (stream is null)
            {
                return Task.FromException<AssetContent>(new FileNotFoundException(
                    $"The embedded resource '{_resourceName}' was not found in assembly '{_assemblyName}'.",
                    _uri));
            }

            return Task.FromResult(new AssetContent(stream));
        }
        catch (Exception error)
        {
            return Task.FromException<AssetContent>(error);
        }
    }

    /// <summary>Finds an already-loaded assembly by simple name, without loading any assembly.</summary>
    /// <param name="assemblyName">The assembly's simple name.</param>
    /// <returns>The assembly, or null when none with that name is loaded.</returns>
    internal static Assembly? FindLoadedAssembly(string assemblyName)
    {
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (string.Equals(assembly.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase))
            {
                return assembly;
            }
        }

        return null;
    }
}
