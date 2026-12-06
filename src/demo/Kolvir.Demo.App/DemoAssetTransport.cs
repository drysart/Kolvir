using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Kolvir.Feature.AssetLoading;

namespace Kolvir.Demo;

/// <summary>
/// The demo's transport, and the gate that makes its queue watchable.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why the demo has its own transport.</b> Nothing in the repository ships one for the demo's
/// scheme: the feature is the manager, the seam and the control integration, and every transport is an
/// application's opt-in (dev-docs/ASSET-LOADING.md section 2.2). The manager's own tests use a fake
/// loader whose gate is a field a test sets, which proves the queue obeys the priority it is handed and
/// nothing about a transport that really counts. This transport is that second half: it counts its own
/// requests, holds a small limit per host, and raises the availability notification from the thread
/// that handed a body over, exactly as section 4.2 describes.
/// </para>
/// <para>
/// <b>It hands back a stream and knows nothing about images.</b> The tile it draws is a PNG in memory;
/// what that becomes is the registered decoder's business
/// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D1). That is what this page now demonstrates end to end: a
/// transport of the application's own, the library's image decoder, and the manager between them.
/// </para>
/// <para>
/// <b>The gate is demo-local on purpose.</b> Section 4.2 says a reusable gate helper is open question
/// 9.1 rather than a decision, and section 9 says its shape should be written against a real transport
/// rather than guessed. So this is a gate written against this demo and kept in the demo.
/// </para>
/// <para>
/// <b>It reserves nothing.</b> <see cref="DemoAssetFetch.CanLoadNow"/> reports whether there is room
/// <em>now</em>, and asking does not consume a slot. The count moves when
/// <see cref="DemoAssetFetch.FetchAsync"/> is entered, which is synchronous with the manager's decision
/// to start that load, so a walk cannot overshoot by starting everything while the gate still says yes
/// (section 4.2).
/// </para>
/// <para>
/// <b>A slot comes back when the body leaves the transport.</b> In this demo that is the moment the
/// decoder has finished with the stream, a millisecond after the artificial delay - so the count a
/// person watches reads the same as it did before the split, when the slot was freed in a
/// <c>finally</c> at the end of the fetch (D8).
/// </para>
/// <para>
/// <b>No network.</b> A URI names a row, not a file somewhere. The bytes are the tiles
/// <see cref="DemoTiles"/> draws from the sample's own SkiaSharp surface, and the fetch's only
/// artificial part is a short wait so that a queue with a limit of three is something a person can see
/// rather than something that has already finished by the first frame.
/// </para>
/// </remarks>
internal sealed class DemoAssetTransport : IAssetTransport
{
    /// <summary>The scheme the demo claims. Every other scheme is refused.</summary>
    internal const string Scheme = "demo";

    /// <summary>How many requests one host may have in flight at once.</summary>
    internal const int MaxConcurrentFetchesPerHost = 3;

    /// <summary>
    /// How long a fetch takes. It is the demo's transport, not the feature: a local tile would arrive
    /// in one turn and the list would be finished before anything could be watched.
    /// </summary>
    private static readonly TimeSpan FetchDuration = TimeSpan.FromMilliseconds(220);

    private readonly object _lock = new();
    private readonly Dictionary<string, HostGate> _hosts = new(StringComparer.Ordinal);
    private readonly List<int> _startedRows = [];

    private int _fetches;

    /// <summary>How many requests are in flight across every host right now.</summary>
    internal int InFlight
    {
        get
        {
            lock (_lock)
            {
                int total = 0;

                foreach (HostGate gate in _hosts.Values)
                {
                    total += gate.Active;
                }

                return total;
            }
        }
    }

    /// <summary>How many requests this transport has started since the application began.</summary>
    internal int FetchCount
    {
        get
        {
            lock (_lock)
            {
                return _fetches;
            }
        }
    }

    /// <summary>
    /// The rows whose requests started, in the order the manager started them.
    /// </summary>
    /// <remarks>
    /// This is the page's evidence that the priority it sees really is the order the queue ran in. It
    /// records the row at the moment <see cref="DemoAssetFetch.FetchAsync"/> is entered, which is the
    /// manager's own decision point, not when a result arrives.
    /// </remarks>
    internal int[] StartedRows
    {
        get
        {
            lock (_lock)
            {
                return [.. _startedRows];
            }
        }
    }

    /// <inheritdoc/>
    public bool TryCreateFetch(string uri, [NotNullWhen(true)] out IAssetFetch? fetch)
    {
        if (!TryParse(uri, out string host, out int row))
        {
            fetch = null;

            return false;
        }

        var created = new DemoAssetFetch(this, host, row);

        lock (_lock)
        {
            GateFor(host).Handles.Add(new WeakReference<DemoAssetFetch>(created));
        }

        fetch = created;

        return true;
    }

    /// <summary>Whether <paramref name="host"/> has room for another request right now.</summary>
    /// <param name="host">The host whose gate to read.</param>
    /// <returns>True while the host's in-flight count is below the limit. Nothing is reserved.</returns>
    internal bool HasRoom(string host)
    {
        lock (_lock)
        {
            return GateFor(host).Active < MaxConcurrentFetchesPerHost;
        }
    }

    /// <summary>
    /// Starts one request: counts it, records its row, and hands back a stream over the tile after the
    /// demo's transport delay.
    /// </summary>
    /// <param name="fetch">The fetch that is starting.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The tile's bytes, which the caller owns until it disposes the content.</returns>
    /// <remarks>
    /// The count and the start log are written before the first await, so they are in place when
    /// <see cref="FetchAsync"/> returns its task - the manager's walk reads the next handle's gate
    /// immediately after starting one. The slot is given back when the content stops being this
    /// transport's - on disposal or a detach - and also on a failed request, which has no content to
    /// give it back later.
    /// </remarks>
    internal async Task<AssetContent> FetchAsync(DemoAssetFetch fetch, CancellationToken cancellationToken)
    {
        BeginFetch(fetch);

        try
        {
            await Task.Delay(FetchDuration, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            EndFetch(fetch);

            throw;
        }

        return new AssetContent(
            new MemoryStream(DemoTiles.Png(fetch.Row)),
            released: () => EndFetch(fetch),
            detached: null);
    }

    private void BeginFetch(DemoAssetFetch fetch)
    {
        lock (_lock)
        {
            GateFor(fetch.Host).Active++;

            // Read by EndFetch to decide who is still waiting. It is set under the same lock the
            // handle list is read under, because the two can be touched from different threads.
            fetch.Started = true;

            _fetches++;
            _startedRows.Add(fetch.Row);
        }
    }

    private void EndFetch(DemoAssetFetch fetch)
    {
        List<DemoAssetFetch> waiting = [];

        lock (_lock)
        {
            HostGate gate = GateFor(fetch.Host);
            gate.Active--;

            List<WeakReference<DemoAssetFetch>> handles = gate.Handles;

            for (int index = handles.Count - 1; index >= 0; index--)
            {
                if (!handles[index].TryGetTarget(out DemoAssetFetch? candidate))
                {
                    handles.RemoveAt(index);
                    continue;
                }

                if (!candidate.Started)
                {
                    waiting.Add(candidate);
                }
            }
        }

        // Outside the lock, because a handler posts to the manager and the manager may read
        // CanLoadNow - which takes this same lock - from another thread before this one returns.
        foreach (DemoAssetFetch candidate in waiting)
        {
            candidate.NotifyCanLoadNowChanged();
        }
    }

    private HostGate GateFor(string host)
    {
        if (!_hosts.TryGetValue(host, out HostGate? gate))
        {
            gate = new HostGate();
            _hosts.Add(host, gate);
        }

        return gate;
    }

    private static bool TryParse(string uri, out string host, out int row)
    {
        host = string.Empty;
        row = 0;

        if (!Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed) ||
            !string.Equals(parsed.Scheme, Scheme, StringComparison.Ordinal) ||
            parsed.Host.Length == 0)
        {
            return false;
        }

        if (!int.TryParse(
                parsed.AbsolutePath.Trim('/'),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out row))
        {
            return false;
        }

        host = parsed.Host;

        return true;
    }

    /// <summary>The counting state one host's fetches coordinate through.</summary>
    private sealed class HostGate
    {
        /// <summary>Requests in flight. Written only under the transport's lock.</summary>
        public int Active;

        /// <summary>
        /// Every fetch made for this host, weakly: a queued one is kept alive by the manager's queue,
        /// and one the manager has already released must not be kept alive by the transport.
        /// </summary>
        public List<WeakReference<DemoAssetFetch>> Handles { get; } = [];
    }
}

/// <summary>
/// One request, as <see cref="DemoAssetTransport"/> vends it: this request's availability answer, and
/// one fetch underneath.
/// </summary>
/// <remarks>
/// It carries no priority: that belongs to the composed handle the manager schedules, and the transport
/// has no business preferring one consumer over another
/// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D6). The handler list is locked because the transport may
/// raise the availability notification from a fetch thread while the manager subscribes or unsubscribes
/// on the UI thread (dev-docs/ASSET-LOADING.md section 3.12). An instance is one request, so the demo
/// never hands the same handle out twice.
/// </remarks>
internal sealed class DemoAssetFetch : IAssetFetch
{
    private readonly DemoAssetTransport _transport;
    private readonly object _handlers = new();
    private readonly List<Action<object>> _canLoadNowHandlers = [];

    /// <summary>Creates the handle the transport hands to the provider.</summary>
    /// <param name="transport">The transport that owns the gate.</param>
    /// <param name="host">The gate's key, taken from the URI.</param>
    /// <param name="row">The row the URI names, which is also the tile's number.</param>
    public DemoAssetFetch(DemoAssetTransport transport, string host, int row)
    {
        _transport = transport;
        Host = host;
        Row = row;
    }

    /// <summary>The row this request is for, which is also the number on its tile.</summary>
    internal int Row { get; }

    /// <summary>The gate this request is counted against.</summary>
    internal string Host { get; }

    /// <summary>True once <see cref="FetchAsync"/> has been entered; written under the gate's lock.
    /// </summary>
    internal bool Started { get; set; }

    /// <inheritdoc/>
    /// <remarks>
    /// The gate's answer, not this request's history: a queued one asks "is there room now", and a
    /// running one is not asked at all.
    /// </remarks>
    public bool CanLoadNow => _transport.HasRoom(Host);

    /// <inheritdoc/>
    public IDisposable AddCanLoadNowChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (_handlers)
        {
            _canLoadNowHandlers.Add(handler);
        }

        return new HandlerToken<Action<object>>(RemoveCanLoadNowChangedHandler, handler);
    }

    /// <inheritdoc/>
    public void RemoveCanLoadNowChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (_handlers)
        {
            _canLoadNowHandlers.Remove(handler);
        }
    }

    /// <inheritdoc/>
    public Task<AssetContent> FetchAsync(CancellationToken cancellationToken) =>
        _transport.FetchAsync(this, cancellationToken);

    /// <summary>Raises the availability notification; called by the transport from a fetch thread.
    /// </summary>
    internal void NotifyCanLoadNowChanged()
    {
        Action<object>[] copy;

        lock (_handlers)
        {
            if (_canLoadNowHandlers.Count == 0)
            {
                return;
            }

            copy = [.. _canLoadNowHandlers];
        }

        foreach (Action<object> handler in copy)
        {
            handler(this);
        }
    }
}
