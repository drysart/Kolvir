namespace Kolvir.Feature.AssetLoading.File;

/// <summary>One consumer's request for one local file.</summary>
internal sealed class FileAssetFetch : IAssetFetch
{
    private readonly string _path;
    private readonly FileAssetTransportOptions _options;
    private readonly object _sync = new();
    private List<Action<object>>? _handlers;

    /// <summary>Makes a fetch for a parsed path.</summary>
    /// <param name="path">The path after <c>file:</c>, possibly relative.</param>
    /// <param name="options">The settings that decide how a relative path resolves.</param>
    public FileAssetFetch(string path, FileAssetTransportOptions options)
    {
        _path = path;
        _options = options;
    }

    /// <inheritdoc/>
    /// <remarks>Local file access has no concurrency limit, so a file request can always start.</remarks>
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
            string fullPath = ResolvePath(_path, _options);
            FileStream stream = System.IO.File.OpenRead(fullPath);

            return Task.FromResult(new AssetContent(stream));
        }
        catch (Exception error)
        {
            return Task.FromException<AssetContent>(error);
        }
    }

    /// <summary>Resolves a path from a <c>file:</c> URI to the file system path to open.</summary>
    /// <param name="path">The path after the scheme.</param>
    /// <param name="options">The options that may name a base directory.</param>
    /// <returns>The full path to open.</returns>
    internal static string ResolvePath(string path, FileAssetTransportOptions options)
    {
        if (Path.IsPathRooted(path))
        {
            return Path.GetFullPath(path);
        }

        if (!string.IsNullOrWhiteSpace(options.BaseDirectory))
        {
            return Path.GetFullPath(Path.Combine(options.BaseDirectory, path));
        }

        string fromCurrent = Path.GetFullPath(path);

        if (System.IO.File.Exists(fromCurrent))
        {
            return fromCurrent;
        }

        string fromBase = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, path));

        return System.IO.File.Exists(fromBase) ? fromBase : fromCurrent;
    }
}
