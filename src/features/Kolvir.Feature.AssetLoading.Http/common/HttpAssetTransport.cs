using System.Diagnostics.CodeAnalysis;

namespace Kolvir.Feature.AssetLoading.Http;

/// <summary>
/// The transport for <c>http</c> and <c>https</c> URIs: it decides what it claims, enforces both
/// limits, and hands the response body over as a stream for somebody else's decoder.
/// </summary>
/// <remarks>
/// <para>
/// <b>It does not know what the bytes are.</b> There is no <c>ImageData</c> in this file, no
/// <c>IImageDataFactory</c> in its constructor and no image reference in this package's project file:
/// the decoder that turns the body into something is registered separately, per result type
/// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D1 and D11).
/// </para>
/// <para>
/// <b>One request per handle, and no map.</b> A transport hands out a stream, a stream has a position,
/// and two decoders over one would interleave - so there is no in-flight table to share a request
/// through, and two handles on one URI are two requests. That is a recorded cost rather than an
/// oversight: the seam for a cache that would undo it is a decorator over
/// <see cref="IAssetTransport"/>, and it is deliberately not built here (D7).
/// </para>
/// <para>
/// <b>Capacity counts requests, which are now handles, and a slot comes back at the handover.</b>
/// Nothing here can know when a body has been read - a decoder reads it, and a streamed clip reads it
/// for as long as it plays - so the slot is released when the content stops being the transport's: on
/// disposal, or when a decoder detaches the stream. A song therefore stops holding a per-host slot as
/// soon as its prefix has been read, rather than stalling every image behind it (D8).
/// </para>
/// <para>
/// <b>Notifications go to the handles that could have been waiting for the thing that changed.</b> A
/// request ending frees both a total slot and its host's; the waiters are told when the total was at
/// its cap (any host's request could now fit) and otherwise only that host's. A limit being raised is
/// a cap that applies to every host, so every waiter is told. Nothing here decides that a request may
/// start - the manager walks, and each handle answers <see cref="IAssetFetch.CanLoadNow"/> for
/// itself.
/// </para>
/// </remarks>
internal sealed class HttpAssetTransport : IAssetTransport
{
    private readonly HttpAssetTransportOptions _options;
    private readonly object _sync = new();
    private readonly Dictionary<string, int> _perHost = new(StringComparer.Ordinal);
    private readonly List<WeakReference<HttpAssetFetchHandle>> _waiting = [];

    private HttpClient? _client;
    private bool _ownsClient;
    private int _inFlight;

    /// <summary>Builds the transport the container resolves: the options and nothing else.</summary>
    /// <param name="options">The settings, which this transport reads live.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    public HttpAssetTransport(HttpAssetTransportOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options;

        // A limit going up is the one change that can admit work without a request ending. The options
        // object notifies after releasing its own lock, and this subscribes once, at construction, so
        // there is no window in which a raised cap fails to reach a waiting handle.
        _options.LimitsRaised += NotifyAllWaiters;
    }

    /// <summary>
    /// How many capacity slots are held, for the suite that proves a request stops counting when its
    /// content leaves the transport.
    /// </summary>
    /// <remarks>
    /// It is the count of requests whose body is still the transport's, which is both the limit's own
    /// number and the answer to "does anything here outlive the handover". It is not public: an
    /// application has no business depending on how a slot is kept.
    /// </remarks>
    internal int InFlightSlotCount
    {
        get
        {
            lock (_sync)
            {
                return _inFlight;
            }
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// It claims an absolute <c>http</c> or <c>https</c> URI and nothing else, and a URI it does not
    /// claim is refused rather than thrown at: a malformed <c>http:</c> candidate is the next
    /// transport's chance to answer, and the provider's contract is a predicate rather than a
    /// validation pass (dev-docs/ASSET-LOADING.md section 2.1).
    /// </remarks>
    public bool TryCreateFetch(string uri, [NotNullWhen(true)] out IAssetFetch? fetch)
    {
        if (!TryParse(uri, out Uri? parsed, out string host))
        {
            fetch = null;

            return false;
        }

        var handle = new HttpAssetFetchHandle(this, parsed.AbsoluteUri, host);

        // A weak reference, because a handle the application made and never submitted must not be kept
        // alive by the transport's list of things it might need to notify. A handle the manager holds
        // is alive by definition; one it has dropped is collectable.
        lock (_sync)
        {
            _waiting.Add(new WeakReference<HttpAssetFetchHandle>(handle));
        }

        fetch = handle;

        return true;
    }

    /// <summary>Whether a request to <paramref name="host"/> could start now, without reserving
    /// anything.</summary>
    /// <param name="host">The host the per-host limit is counted against.</param>
    /// <returns>True when both caps have room.</returns>
    internal bool CanLoadNow(string host)
    {
        lock (_sync)
        {
            return _inFlight < _options.MaxConcurrentRequests
                && HostCount(host) < _options.MaxConcurrentRequestsPerHost;
        }
    }

    /// <summary>
    /// Takes a slot for one request, then sends it and hands its body over.
    /// </summary>
    /// <param name="handle">The handle, so its waiting registration can be withdrawn.</param>
    /// <param name="uri">The canonical URI it asks for.</param>
    /// <param name="host">The host it is counted against.</param>
    /// <param name="cancellationToken">The caller's token, which aborts the request.</param>
    /// <returns>The body, owned by the caller until it disposes or detaches it.</returns>
    /// <exception cref="InvalidOperationException">
    /// The gate was not consulted and there is no room. A caller that is not the manager has to ask
    /// <see cref="IAssetFetch.CanLoadNow"/> before submitting, because a load that starts over the cap
    /// is a contract violation rather than something to queue.
    /// </exception>
    internal Task<AssetContent> FetchAsync(
        HttpAssetFetchHandle handle,
        string uri,
        string host,
        CancellationToken cancellationToken)
    {
        // The count moves here, synchronously, before the task exists: a walk that starts one request
        // and immediately reads every gate sees this slot taken, which is what stops it overshooting
        // (dev-docs/ASSET-LOADING.md section 4.2).
        lock (_sync)
        {
            RemoveWaiter(handle);

            if (_inFlight >= _options.MaxConcurrentRequests
                || HostCount(host) >= _options.MaxConcurrentRequestsPerHost)
            {
                throw new InvalidOperationException(
                    $"There is no capacity for '{uri}' right now. IAssetLoadManager asks CanLoadNow " +
                    "before it starts a request; a caller that submits a handle directly has to " +
                    "ask the same question first.");
            }

            _inFlight++;
            _perHost[host] = HostCount(host) + 1;
        }

        return DownloadAsync(uri, host, cancellationToken);
    }

    /// <summary>Sends the request, and hands the body over under a deadline that follows it.</summary>
    /// <param name="uri">The canonical URI to ask for.</param>
    /// <param name="host">The host whose slot this request owns until the handover.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The body, with the slot released only when the content stops being the transport's.
    /// </returns>
    /// <remarks>
    /// Every failure releases the slot before it is reported, because a request that produced no
    /// content has nothing left that could release it later.
    /// </remarks>
    private async Task<AssetContent> DownloadAsync(string uri, string host, CancellationToken cancellationToken)
    {
        int released = 0;

        void Release()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                ReleaseSlotAndWake(host);
            }
        }

        TimeSpan timeout = _options.Timeout;

        // Armed before the request is sent, so the deadline covers the headers as well as the body.
        // The stream takes ownership of it once there is a body to hang it on (D3).
        var deadline = new CancellationTokenSource();

        if (timeout != System.Threading.Timeout.InfiniteTimeSpan)
        {
            deadline.CancelAfter(timeout);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);

        HttpResponseMessage response;

        try
        {
            // Started, not run: everything this submits happens on a pool thread. See SendAsync for
            // why the send cannot be allowed to begin on the thread that asked for it.
            response = await Task.Run(() => SendAsync(uri, linked.Token), linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The caller's cancellation never gets here as a timeout: it cancels this token too, and
            // the filter tells the two apart.
            deadline.Dispose();
            Release();

            throw new TimeoutException($"The request for '{uri}' did not complete within {timeout}.");
        }
        catch
        {
            deadline.Dispose();
            Release();

            throw;
        }

        try
        {
            response.EnsureSuccessStatusCode();

            Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var stream = new TimeoutStream(body, response, deadline, uri, timeout);

            return new AssetContent(stream, released: Release, detached: stream.Disarm);
        }
        catch
        {
            response.Dispose();
            deadline.Dispose();
            Release();

            throw;
        }
    }

    /// <summary>Sends one request and returns the response, whose body the caller still has to read.
    /// </summary>
    /// <param name="uri">The canonical URI to ask for.</param>
    /// <param name="cancellationToken">The caller's token, already linked to the deadline.</param>
    /// <returns>The response, with its body unread.</returns>
    /// <remarks>
    /// <para>
    /// <b>It exists to be called from a pool thread.</b> <see cref="DownloadAsync"/> is entered on the
    /// UI thread, because the manager starts loads there - it is UI-thread state - and so everything
    /// up to the first incomplete await would otherwise run on the thread that paints. For a send that
    /// is not nothing: <c>HttpClient.SendAsync</c> builds the request, resolves the proxy and takes a
    /// connection before it hands back a task, and <see cref="EnsureClient"/> may be creating the
    /// client and its handler for the first time. A debugger found the UI thread parked in this file
    /// during a session switch, which is only possible if one of those steps blocked there; measured on
    /// a 202-avatar application the median was 0.05 ms per fetch, so the point is not the average - it
    /// is that this is work with no upper bound, sitting on the thread that paints.
    /// </para>
    /// <para>
    /// The request is disposed here, once the headers have arrived. Its content was never set and the
    /// response does not keep it alive, so nothing below this point reads it.
    /// </para>
    /// </remarks>
    private async Task<HttpResponseMessage> SendAsync(string uri, CancellationToken cancellationToken)
    {
        HttpClient client = EnsureClient(out bool isOurs);

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);

        if (isOurs)
        {
            // The application's own client keeps its own default headers; ours carries the product
            // token the server would otherwise not see.
            string? userAgent = _options.UserAgent;

            if (userAgent is not null)
            {
                request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            }
        }

        return await client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Chooses the transport once, on the first request, and never changes it afterwards.
    /// </summary>
    /// <param name="isOurs">True when this transport created the client, which is what decides whether
    /// it may add its own headers and set the client's timeout out of the way.</param>
    /// <returns>The client to send with.</returns>
    /// <exception cref="InvalidOperationException">
    /// Both <see cref="HttpAssetTransportOptions.HttpClient"/> and
    /// <see cref="HttpAssetTransportOptions.MessageHandler"/> are set, so there is no single transport
    /// to choose.
    /// </exception>
    /// <remarks>
    /// The choice is made once because a message handler carries in-flight requests; swapping one out
    /// under them would lose them, and there is no configuration where doing so is what an application
    /// meant. It is made lazily rather than at construction because the options object is mutable and
    /// an application may set the transport after registering.
    /// </remarks>
    private HttpClient EnsureClient(out bool isOurs)
    {
        lock (_sync)
        {
            if (_client is not null)
            {
                isOurs = _ownsClient;

                return _client;
            }

            HttpClient? supplied = _options.HttpClient;
            HttpMessageHandler? handler = _options.MessageHandler;

            if (supplied is not null && handler is not null)
            {
                throw new InvalidOperationException(
                    "HttpAssetTransportOptions has both HttpClient and MessageHandler set. Set one of " +
                    "them: a client is used as it is, and a handler is wrapped in a client this " +
                    "transport owns. With both there is no way to tell which transport was meant.");
            }

            if (supplied is not null)
            {
                _client = supplied;
                _ownsClient = false;
                isOurs = false;
            }
            else
            {
                _client = handler is null
                    ? new HttpClient()
                    : new HttpClient(handler, disposeHandler: false);

                // The per-request deadline is the transport's, and it is applied through the content's
                // own token. Leaving HttpClient's own 100-second timer armed would mean two deadlines
                // and the longer one deciding.
                _client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
                _ownsClient = true;
                isOurs = true;
            }

            return _client;
        }
    }

    /// <summary>Gives a slot back, and says who has to be asked to try again.</summary>
    /// <param name="host">The host whose slot was released.</param>
    /// <remarks>
    /// The release runs when the content stops being the transport's - on disposal or on a detach -
    /// which for an image is the end of a decode and for a streamed clip is the moment its decoder has
    /// read the prefix it needed (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D8).
    /// </remarks>
    private void ReleaseSlotAndWake(string host)
    {
        WaitersToWake waiters;

        lock (_sync)
        {
            // Read before the decrement: these are the caps that were binding while the request ran.
            bool totalWasFull = _inFlight >= _options.MaxConcurrentRequests;
            bool hostWasFull = HostCount(host) >= _options.MaxConcurrentRequestsPerHost;

            _inFlight--;

            int remaining = HostCount(host) - 1;

            if (remaining == 0)
            {
                _perHost.Remove(host);
            }
            else
            {
                _perHost[host] = remaining;
            }

            waiters = totalWasFull
                ? WaitersToWake.Everyone
                : hostWasFull
                    ? WaitersToWake.Host
                    : WaitersToWake.Nobody;
        }

        Wake(waiters, host);
    }

    /// <summary>Tells the handles that could have been blocked by a freed slot to ask again.</summary>
    /// <param name="waiters">The scope <see cref="ReleaseSlotAndWake"/> computed.</param>
    /// <param name="host">The host whose slot freed, used when the scope is that host.</param>
    private void Wake(WaitersToWake waiters, string host)
    {
        switch (waiters)
        {
            case WaitersToWake.Everyone:
                NotifyAllWaiters();
                break;

            case WaitersToWake.Host:
                NotifyHostWaiters(host);
                break;
        }
    }

    /// <summary>Tells every handle that is still waiting that its gate may have opened.</summary>
    private void NotifyAllWaiters()
    {
        HttpAssetFetchHandle[] waiters;

        lock (_sync)
        {
            waiters = SnapshotWaitersLocked(host: null);
        }

        foreach (HttpAssetFetchHandle waiter in waiters)
        {
            waiter.RaiseCanLoadNowChanged();
        }
    }

    /// <summary>Tells the still-waiting handles for one host that its gate may have opened.</summary>
    /// <param name="host">The host whose slot freed.</param>
    private void NotifyHostWaiters(string host)
    {
        HttpAssetFetchHandle[] waiters;

        lock (_sync)
        {
            waiters = SnapshotWaitersLocked(host);
        }

        foreach (HttpAssetFetchHandle waiter in waiters)
        {
            waiter.RaiseCanLoadNowChanged();
        }
    }

    /// <summary>Copies the live waiting handles, compacting dead weak references out while it walks.
    /// </summary>
    /// <param name="host">The host to filter to, or null for every host.</param>
    /// <returns>The handles to notify.</returns>
    private HttpAssetFetchHandle[] SnapshotWaitersLocked(string? host)
    {
        var alive = new List<HttpAssetFetchHandle>(_waiting.Count);
        int kept = 0;

        for (int read = 0; read < _waiting.Count; read++)
        {
            WeakReference<HttpAssetFetchHandle> reference = _waiting[read];

            if (!reference.TryGetTarget(out HttpAssetFetchHandle? handle))
            {
                continue;
            }

            _waiting[kept++] = reference;

            if (host is null || handle.Host == host)
            {
                alive.Add(handle);
            }
        }

        if (kept < _waiting.Count)
        {
            _waiting.RemoveRange(kept, _waiting.Count - kept);
        }

        return [.. alive];
    }

    /// <summary>Withdraws a handle from the waiting list, because it is no longer waiting.</summary>
    /// <param name="handle">The handle that is starting.</param>
    private void RemoveWaiter(HttpAssetFetchHandle handle)
    {
        for (int index = 0; index < _waiting.Count; index++)
        {
            if (_waiting[index].TryGetTarget(out HttpAssetFetchHandle? candidate)
                && ReferenceEquals(candidate, handle))
            {
                _waiting.RemoveAt(index);

                return;
            }
        }
    }

    /// <summary>The number of requests currently counted against one host.</summary>
    /// <param name="host">The normalized host.</param>
    /// <returns>The count, or zero when the host has nothing in flight.</returns>
    private int HostCount(string host) => _perHost.GetValueOrDefault(host);

    /// <summary>Parses a URI and answers whether this transport claims it.</summary>
    /// <param name="uri">What was asked for.</param>
    /// <param name="parsed">The canonical absolute URI, on success.</param>
    /// <param name="host">The host key the per-host limit uses, on success.</param>
    /// <returns>True when the URI is an absolute http or https URI.</returns>
    private static bool TryParse(string? uri, [NotNullWhen(true)] out Uri? parsed, out string host)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out parsed)
            || !(string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            || parsed.Host.Length == 0)
        {
            host = string.Empty;

            return false;
        }

        // The host, not the origin: the same server is one server whatever its scheme or port, and
        // IdnHost is the same spelling for an internationalized name whoever typed it.
        host = parsed.IdnHost.ToLowerInvariant();

        return true;
    }

    /// <summary>Which waiting handles a finished request could have unblocked.</summary>
    private enum WaitersToWake
    {
        /// <summary>Neither cap was binding, so nothing was waiting on this request.</summary>
        Nobody,

        /// <summary>The host's cap was binding, so that host's waiters are told.</summary>
        Host,

        /// <summary>The total cap was binding, so every waiter is told.</summary>
        Everyone,
    }
}
