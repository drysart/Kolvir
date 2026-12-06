namespace Kolvir.Feature.AssetLoading.Http;

/// <summary>
/// The token a handler pair hands out: disposing it removes the handler it was made for.
/// </summary>
/// <remarks>
/// <para>
/// This package used the core library's handler token, which was one of the three things it needed
/// core for. A handler pair's token is not widget-facing API and <see cref="IDisposable"/> is the
/// whole contract, so three lines here are cheaper than a package reference - and dropping the
/// reference is what makes the compiler the guard that this package cannot name an image
/// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D11 and D12).
/// </para>
/// <para>
/// Disposing twice removes the handler once, so a token released twice cannot remove a later
/// subscription of the same delegate.
/// </para>
/// </remarks>
internal sealed class AssetFetchHandlerToken : IDisposable
{
    private readonly Action<Action<object>> _remove;
    private readonly Action<object> _handler;
    private int _disposed;

    /// <summary>Makes a token for a handler that was already added.</summary>
    /// <param name="remove">The pair's removing member.</param>
    /// <param name="handler">The handler that was added.</param>
    public AssetFetchHandlerToken(Action<Action<object>> remove, Action<object> handler)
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
