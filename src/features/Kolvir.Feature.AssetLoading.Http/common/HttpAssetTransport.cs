using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;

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
/// <b>One request per cacheable URI in flight, with readers over a shared body.</b> A stream has a
/// position, so two decoders cannot read one stream; a response with a positive caching signal and
/// no <c>no-store</c>/<c>Vary: *</c> is therefore pumped once and every consumer joins with a reader
/// of its own starting at zero. When the application opted into the disk cache, the shared body is
/// the cache entry's growing file and successful completions promote it to a fresh entry; without
/// the cache it grows in memory. A stale entry with validators revalidates conditionally, and a
/// <c>304</c> refreshes its metadata and serves the stored bytes without a body read. A response
/// without cache headers (or excluded by those headers) keeps the old behaviour: its own request,
/// its own slot and its own stream.
/// </para>
/// <para>
/// <b>Capacity counts network requests, and a shared slot comes back when its body is read.</b> A
/// shared fetch owns the one slot its initiating request took, and gives it back when the pump
/// reaches the end of the body, fails or is aborted. An unshared response cannot know when its
/// body is read - a streamed clip reads it for as long as it plays - so its slot is released when
/// the content stops being the transport's: on disposal, or when a decoder detaches the stream
/// (D8).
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
    private readonly HttpAssetCacheStore? _cache;
    private readonly object _sync = new();
    private readonly Dictionary<string, int> _perHost = new(StringComparer.Ordinal);
    private readonly List<WeakReference<HttpAssetFetchHandle>> _waiting = [];
    private readonly Dictionary<string, SharedHttpFetch> _shared = new(StringComparer.Ordinal);

    private HttpClient? _client;
    private bool _ownsClient;
    private int _inFlight;

    /// <summary>Builds the transport the container resolves: the options and the opt-in disk cache.</summary>
    /// <param name="options">The settings, which this transport reads live.</param>
    /// <param name="cache">The disk cache store when the application called AddHttpAssetCache, or null
    /// for an application that never opted in.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    public HttpAssetTransport(HttpAssetTransportOptions options, HttpAssetCacheStore? cache = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options;
        _cache = cache;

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

    /// <summary>Whether a request for <paramref name="uri"/> could start now, without reserving
    /// anything.</summary>
    /// <param name="uri">The canonical URI the request would ask for.</param>
    /// <param name="host">The host the per-host limit is counted against.</param>
    /// <returns>True when the request is a fresh cache hit, can join an in-flight shared fetch, or
    /// both caps have room.</returns>
    internal bool CanLoadNow(string uri, string host)
    {
        HttpAssetRequestHeaders headers = SnapshotRequestHeaders();
        string sharedKey = BuildSharedKey(uri, headers);

        if (_cache is not null && _cache.HasFreshEntry(uri, headers))
        {
            return true;
        }

        lock (_sync)
        {
            if (_shared.TryGetValue(sharedKey, out SharedHttpFetch? shared) && shared.IsRunning)
            {
                return true;
            }

            return _inFlight < _options.MaxConcurrentRequests
                && HostCount(host) < _options.MaxConcurrentRequestsPerHost;
        }
    }

    /// <summary>
    /// Joins a shareable fetch already in flight for <paramref name="uri"/>, or takes a slot for a
    /// new request and sends it.
    /// </summary>
    /// <param name="handle">The handle, so its waiting registration can be withdrawn.</param>
    /// <param name="uri">The canonical URI it asks for.</param>
    /// <param name="host">The host it is counted against.</param>
    /// <param name="cancellationToken">The caller's token, which cancels this consumer and aborts the
    /// shared request only when it is the last consumer left.</param>
    /// <returns>The body, owned by the caller until it disposes or detaches it. A joiner reads from
    /// position zero over the shared body.</returns>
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
        HttpAssetRequestHeaders headers = SnapshotRequestHeaders();
        string sharedKey = BuildSharedKey(uri, headers);

        if (_cache is not null && _cache.TryOpenFresh(uri, headers, out Stream? cached))
        {
            lock (_sync)
            {
                RemoveWaiter(handle);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                cached!.Dispose();

                return Task.FromCanceled<AssetContent>(cancellationToken);
            }

            return Task.FromResult(new AssetContent(cached!));
        }

        // The count moves here, synchronously, before the task exists: a walk that starts one request
        // and immediately reads every gate sees this slot taken, which is what stops it overshooting
        // (dev-docs/ASSET-LOADING.md section 4.2).
        lock (_sync)
        {
            RemoveWaiter(handle);

            if (_shared.TryGetValue(sharedKey, out SharedHttpFetch? shared))
            {
                SharedHttpFetch.JoinOutcome outcome = shared.TryJoin(
                    cancellationToken,
                    out Stream? reader,
                    out SharedHttpFetch.Consumer? consumer);

                if (outcome == SharedHttpFetch.JoinOutcome.Joined)
                {
                    return Task.FromResult(new AssetContent(
                        reader!,
                        released: null,
                        detached: () => shared.DetachConsumer(consumer!)));
                }

                if (outcome == SharedHttpFetch.JoinOutcome.Canceled)
                {
                    return Task.FromCanceled<AssetContent>(cancellationToken);
                }

                // The shared fetch ended between the lookup and the join; drop the stale entry and
                // start this consumer's own request.
                _shared.Remove(sharedKey);
            }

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

        CacheValidation? validation = _cache?.TryGetRevalidation(uri, headers);

        return DownloadAsync(uri, host, sharedKey, headers, validation, cancellationToken);
    }

    /// <summary>Sends the request, and either starts a shared fetch or hands an unshared body over
    /// under a deadline that follows it.</summary>
    /// <param name="uri">The canonical URI to ask for.</param>
    /// <param name="host">The host whose slot this request owns until it is released.</param>
    /// <param name="sharedKey">The URI and request variant this fetch is registered under.</param>
    /// <param name="headers">The request headers that select a <c>Vary</c> variant.</param>
    /// <param name="validation">Validators to send when a stale entry is being revalidated, or null
    /// for an unconditional request.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The body. A shared body releases its single slot when the pump finishes reading it;
    /// an unshared body releases its slot when the content stops being the transport's.</returns>
    /// <remarks>
    /// Every failure releases the slot before it is reported, because a request that produced no
    /// content has nothing left that could release it later. The pump reads a shared body through its
    /// own <see cref="TimeoutStream"/>, so the deadline and detach semantics are unchanged.
    /// </remarks>
    private async Task<AssetContent> DownloadAsync(
        string uri,
        string host,
        string sharedKey,
        HttpAssetRequestHeaders headers,
        CacheValidation? validation,
        CancellationToken cancellationToken)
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

        SharedHttpFetch? shared = null;

        shared = new SharedHttpFetch(uri, () =>
        {
            RemoveShared(sharedKey, shared!);
            Release();
        });

        if (!shared.TryAddConsumer(cancellationToken, out SharedHttpFetch.Consumer? firstConsumer))
        {
            shared.Abandon();
            deadline.Dispose();
            Release();
            cancellationToken.ThrowIfCancellationRequested();

            throw new OperationCanceledException($"The request for '{uri}' was cancelled.");
        }

        CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, shared.AbortToken);

        HttpResponseMessage response;

        try
        {
            // Started, not run: everything this submits happens on a pool thread. See SendAsync for
            // why the send cannot be allowed to begin on the thread that asked for it.
            response = await Task.Run(() => SendAsync(uri, validation, linked.Token), linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !shared.IsAborted)
        {
            // The caller's cancellation never gets here as a timeout: it aborts the shared fetch too,
            // and the filter tells the two apart.
            linked.Dispose();
            shared.Abandon();
            deadline.Dispose();
            Release();

            throw new TimeoutException($"The request for '{uri}' did not complete within {timeout}.");
        }
        catch
        {
            linked.Dispose();
            shared.Abandon();
            deadline.Dispose();
            Release();

            throw;
        }

        TimeoutStream? timeoutStream = null;
        CacheWriteSession? cacheSession = null;
        bool handedToShared = false;

        try
        {
            if (validation is not null && response.StatusCode == HttpStatusCode.NotModified)
            {
                if (_cache is not null
                    && _cache.TryRefreshFromNotModified(uri, headers, response, out Stream? refreshed))
                {
                    response.Dispose();
                    linked.Dispose();
                    shared.Abandon();
                    deadline.Dispose();
                    Release();

                    if (cancellationToken.IsCancellationRequested)
                    {
                        refreshed!.Dispose();
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    return new AssetContent(refreshed!);
                }

                // The stored bytes could not be opened (a disk failure). A 304 cannot serve a body, so
                // fall back to an unconditional request rather than failing the load.
                response.Dispose();
                response = await Task.Run(
                    () => SendAsync(uri, validation: null, linked.Token),
                    linked.Token).ConfigureAwait(false);
            }

            response.EnsureSuccessStatusCode();

            Stream body = await response.Content.ReadAsStreamAsync(shared.AbortToken).ConfigureAwait(false);
            timeoutStream = new TimeoutStream(body, response, deadline, uri, timeout);

            if (!IsShareable(response))
            {
                linked.Dispose();
                shared.Abandon();

                return new AssetContent(timeoutStream, released: Release, detached: timeoutStream.Disarm);
            }

            if (_cache is not null && _cache.IsEnabledFor(uri))
            {
                cacheSession = _cache.BeginWrite(uri, headers, response);
            }

            bool registered = false;

            lock (_sync)
            {
                if (!_shared.TryGetValue(sharedKey, out SharedHttpFetch? existing) || !existing.IsRunning)
                {
                    _shared[sharedKey] = shared;
                    registered = true;
                }
            }

            if (!registered)
            {
                // Another request became the shared fetch for this URI while this one was still
                // sending. The bytes already on the wire still belong to this handle; deliver them
                // on today's unshared path rather than discarding them.
                linked.Dispose();
                shared.Abandon();

                if (cacheSession is not null)
                {
                    cacheSession.Abort();
                    cacheSession = null;
                }

                return new AssetContent(timeoutStream, released: Release, detached: timeoutStream.Disarm);
            }

            if (cacheSession is not null && !shared.UseFile(cacheSession))
            {
                cacheSession.Abort();
                cacheSession = null;
                shared.Abandon();
                RemoveShared(sharedKey, shared);
                linked.Dispose();

                return new AssetContent(timeoutStream, released: Release, detached: timeoutStream.Disarm);
            }

            Stream reader = shared.CreateReader(firstConsumer!);
            handedToShared = true;
            shared.Attach(timeoutStream, linked);

            return new AssetContent(
                reader,
                released: null,
                detached: () => shared.DetachConsumer(firstConsumer!));
        }
        catch
        {
            if (cacheSession is not null && !handedToShared)
            {
                cacheSession.Abort();
                cacheSession = null;
            }

            if (handedToShared)
            {
                shared.Abort();

                throw;
            }

            linked.Dispose();
            shared.Abandon();

            if (timeoutStream is not null)
            {
                timeoutStream.Dispose();
            }
            else
            {
                response.Dispose();
                deadline.Dispose();
            }

            Release();

            throw;
        }
    }

    /// <summary>Sends one request and returns the response, whose body the caller still has to read.
    /// </summary>
    /// <param name="uri">The canonical URI to ask for.</param>
    /// <param name="validation">Stored validators for a conditional request, or null.</param>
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
    private async Task<HttpResponseMessage> SendAsync(
        string uri,
        CacheValidation? validation,
        CancellationToken cancellationToken)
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

        if (validation?.ETag is { Length: > 0 } etag)
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        }

        if (validation?.LastModified is { Length: > 0 } lastModified
            && DateTimeOffset.TryParse(
                lastModified,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out DateTimeOffset modified))
        {
            request.Headers.TryAddWithoutValidation(
                "If-Modified-Since",
                modified.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture));
        }

        return await client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Snapshots the headers this transport will send on a request.</summary>
    /// <returns>The request-header snapshot used for cache keys and variant identity.</returns>
    private HttpAssetRequestHeaders SnapshotRequestHeaders()
    {
        HttpClient? supplied = _options.HttpClient;

        if (supplied is not null)
        {
            return HttpAssetRequestHeaders.FromRequestHeaders(supplied.DefaultRequestHeaders);
        }

        return HttpAssetRequestHeaders.FromSingle("User-Agent", _options.UserAgent);
    }

    /// <summary>Builds the in-flight key for one URI and request variant.</summary>
    /// <param name="uri">The canonical URI.</param>
    /// <param name="headers">The request headers.</param>
    /// <returns>The shared-fetch dictionary key.</returns>
    private static string BuildSharedKey(string uri, HttpAssetRequestHeaders headers) =>
        headers.Identity.Length == 0 ? uri : uri + "\n" + headers.Identity;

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

    /// <summary>Forgets a shared fetch once it has ended.</summary>
    /// <param name="sharedKey">The URI and request variant it was registered under.</param>
    /// <param name="shared">The shared fetch that ended.</param>
    private void RemoveShared(string sharedKey, SharedHttpFetch shared)
    {
        lock (_sync)
        {
            if (_shared.TryGetValue(sharedKey, out SharedHttpFetch? existing) && ReferenceEquals(existing, shared))
            {
                _shared.Remove(sharedKey);
            }
        }
    }

    /// <summary>Whether a response may be shared with other consumers of the same URI.</summary>
    /// <param name="response">The response whose headers have just arrived.</param>
    /// <returns>True when the response carries a positive caching signal and is not
    /// <c>no-store</c> or <c>Vary: *</c>.</returns>
    /// <remarks>
    /// A response with no cache headers stays on the unshared path, which is today's behaviour. This
    /// is the sharing gate (dev-docs/ASSET-CACHE-PLAN.md C3); the disk store applies the same
    /// <c>no-store</c> and <c>Vary: *</c> rules before writing.
    /// </remarks>
    private static bool IsShareable(HttpResponseMessage response)
    {
        CacheControlHeaderValue? cacheControl = response.Headers.CacheControl;

        if (cacheControl?.NoStore == true)
        {
            return false;
        }

        foreach (string value in response.Headers.Vary)
        {
            foreach (string token in value.Split(','))
            {
                if (token.Trim() == "*")
                {
                    return false;
                }
            }
        }

        bool hasCacheControlSignal = cacheControl is not null
            && (cacheControl.MaxAge.HasValue
                || cacheControl.Public
                || cacheControl.Private
                || cacheControl.NoCache);

        return hasCacheControlSignal
            || response.Content?.Headers.Expires is not null
            || response.Headers.ETag is not null
            || response.Content?.Headers.LastModified is not null;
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
