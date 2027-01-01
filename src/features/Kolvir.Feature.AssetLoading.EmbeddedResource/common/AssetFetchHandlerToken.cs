namespace Kolvir.Feature.AssetLoading.EmbeddedResource;

/// <summary>The token a handler pair hands out: disposing it removes the handler it was made for.</summary>
internal sealed class AssetFetchHandlerToken : IDisposable
{
    private readonly Action<Action<object>> _remove;
    private readonly Action<object> _handler;
    private int _disposed;

    public AssetFetchHandlerToken(Action<Action<object>> remove, Action<object> handler)
    {
        _remove = remove;
        _handler = handler;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _remove(_handler);
        }
    }
}
