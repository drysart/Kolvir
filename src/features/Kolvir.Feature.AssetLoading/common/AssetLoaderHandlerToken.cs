namespace Kolvir.Feature.AssetLoading;

/// <summary>
/// The token a handler pair hands out: disposing it removes the handler it was made for.
/// </summary>
/// <remarks>
/// <para>
/// A handler pair rather than an <c>event</c> so a host that funnels <see cref="Action{Object}"/>
/// callbacks through one dispatch path can do the same for these, and so the virtual DOM generator
/// recognises them as event properties (dev-docs/ASSET-LOADING.md section 3.13). The token is the
/// other half of that shape, and <see cref="IDisposable"/> is its whole contract.
/// </para>
/// <para>
/// Disposing twice removes the handler once: a token that is released by the manager on every exit
/// path and by its owner's destructor-independent cleanup must not remove somebody else's later
/// subscription of the same delegate.
/// </para>
/// </remarks>
internal sealed class AssetLoaderHandlerToken : IDisposable
{
    private readonly Action<Action<object>> _remove;
    private readonly Action<object> _handler;
    private int _disposed;

    /// <summary>Makes a token for a handler that was already added.</summary>
    /// <param name="remove">The pair's removing member.</param>
    /// <param name="handler">The handler that was added.</param>
    public AssetLoaderHandlerToken(Action<Action<object>> remove, Action<object> handler)
    {
        _remove = remove;
        _handler = handler;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _remove(_handler);
        }
    }
}
