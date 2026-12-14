namespace Kolvir.Feature.AssetLoading.Http;

/// <summary>
/// One consumer's request for one HTTP asset, as the transport sees it.
/// </summary>
/// <remarks>
/// <para>
/// It carries no priority and no bytes: a priority is per consumer and the transport has no business
/// preferring one consumer over another, and the bytes belong to whoever's decode is running
/// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D6). What it does carry is this request's gate, which is
/// how a slot being freed can name the waiters it unblocks.
/// </para>
/// <para>
/// A transport vends one of these per consumer. Two controls asking for one URI get two handles; when
/// the response is shareable they join one network request and read separate streams over its body,
/// and when it is not they keep today's one request per handle (D7).
/// </para>
/// <para>
/// <b>The handler lists are locked</b> because a transport raises the availability notification from
/// the thread that handed a body over while the manager subscribes and unsubscribes on the UI thread
/// (dev-docs/ASSET-LOADING.md section 3.12).
/// </para>
/// </remarks>
internal sealed class HttpAssetFetchHandle : IAssetFetch
{
    private readonly HttpAssetTransport _transport;
    private readonly string _uri;
    private readonly object _handlerSync = new();
    private readonly List<Action<object>> _canLoadNowHandlers = [];

    /// <summary>Makes a handle. The transport is the only thing that should call this.</summary>
    /// <param name="transport">The transport that owns the counts this handle is gated by.</param>
    /// <param name="uri">The canonical absolute URI to fetch.</param>
    /// <param name="host">The host the per-host limit is counted against.</param>
    public HttpAssetFetchHandle(HttpAssetTransport transport, string uri, string host)
    {
        _transport = transport;
        _uri = uri;
        Host = host;
    }

    /// <summary>The host this request is counted against, exposed for the transport's waiters.</summary>
    public string Host { get; }

    /// <inheritdoc/>
    /// <remarks>Asking changes nothing: the count moves when <see cref="FetchAsync"/> runs, which is
    /// what keeps the manager's walk from overshooting (dev-docs/ASSET-LOADING.md section 4.2).
    /// </remarks>
    public bool CanLoadNow => _transport.CanLoadNow(_uri, Host);

    /// <inheritdoc/>
    public IDisposable AddCanLoadNowChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (_handlerSync)
        {
            _canLoadNowHandlers.Add(handler);
        }

        return new AssetFetchHandlerToken(RemoveCanLoadNowChangedHandler, handler);
    }

    /// <inheritdoc/>
    public void RemoveCanLoadNowChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (_handlerSync)
        {
            _canLoadNowHandlers.Remove(handler);
        }
    }

    /// <inheritdoc/>
    public Task<AssetContent> FetchAsync(CancellationToken cancellationToken) =>
        _transport.FetchAsync(this, _uri, Host, cancellationToken);

    /// <summary>Tells this request's subscribers to ask <see cref="CanLoadNow"/> again.</summary>
    /// <remarks>
    /// Called by the transport when a slot freed for this request's host, or when a limit was raised -
    /// from the thread that freed the slot or made the change, which may be a pool thread. A
    /// notification that reaches nobody is the harmless case: a request whose load was cancelled while
    /// queued has no subscriber left.
    /// </remarks>
    internal void RaiseCanLoadNowChanged() => Raise();

    /// <summary>Raises the handler list over a copy, so a handler may subscribe or remove while it
    /// runs.</summary>
    private void Raise()
    {
        Action<object>[] snapshot;

        lock (_handlerSync)
        {
            if (_canLoadNowHandlers.Count == 0)
            {
                return;
            }

            snapshot = [.. _canLoadNowHandlers];
        }

        foreach (Action<object> handler in snapshot)
        {
            handler(this);
        }
    }
}
