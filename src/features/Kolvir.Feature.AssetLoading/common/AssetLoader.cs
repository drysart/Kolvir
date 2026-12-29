namespace Kolvir.Feature.AssetLoading;

/// <summary>
/// The handle the provider composes for one request: a fetch, a decoder, and this consumer's
/// priority.
/// </summary>
/// <typeparam name="TResult">What the request produces.</typeparam>
/// <remarks>
/// <para>
/// It is internal on purpose. An application names <see cref="IAssetLoader"/> and
/// <see cref="IAssetLoader{TResult}"/>, never this type: the provider makes one per request and the
/// manager schedules it (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D6).
/// </para>
/// <para>
/// <b>Which member belongs to which layer is the whole design.</b>
/// <see cref="Priority"/> and its handler pair are this object's own, because a priority is per
/// consumer and a transport has no business preferring one consumer over another.
/// <see cref="CanLoadNow"/> and its handler pair are forwarded to the fetch, because capacity belongs
/// to the transport - and the forward re-raises with <em>this</em> object as the sender, so the
/// documented contract that a handler receives the loader survives the extra layer. The manager
/// ignores the sender, so either shape would work; preserving the contract is cheaper than amending
/// it.
/// </para>
/// <para>
/// <b>The fetch and this handle have the same lifetime</b>: one is created with the other and neither
/// is reachable without the other, so the handle's subscription to the fetch is a cycle with no root
/// rather than a leak.
/// </para>
/// </remarks>
internal sealed class AssetLoader<TResult> : IAssetLoader<TResult>
{
    private readonly IAssetFetch _fetch;
    private readonly IAssetDecoder<TResult> _decoder;
    private readonly object _handlerSync = new();
    private readonly List<Action<object>> _priorityHandlers = [];
    private readonly List<Action<object>> _canLoadNowHandlers = [];

    private IDisposable? _fetchSubscription;
    private int _priority = AssetLoadPriority.Background;

    /// <summary>Composes one handle over one fetch and one decoder.</summary>
    /// <param name="fetch">The transport's per-request state.</param>
    /// <param name="decoder">The decoder for this result type.</param>
    public AssetLoader(IAssetFetch fetch, IAssetDecoder<TResult> decoder)
    {
        _fetch = fetch;
        _decoder = decoder;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Setting it raises the priority-changed notification, because the manager's queue order is
    /// stale the moment the value changes. Re-prioritising never preempts a running request
    /// (dev-docs/ASSET-LOADING.md section 3.5).
    /// </remarks>
    public int Priority
    {
        get => _priority;
        set
        {
            if (_priority == value)
            {
                return;
            }

            _priority = value;
            Raise(_priorityHandlers);
        }
    }

    /// <inheritdoc/>
    /// <remarks>The transport's answer, which this handle does not cache: capacity is now, always.
    /// </remarks>
    public bool CanLoadNow => _fetch.CanLoadNow;

    /// <inheritdoc/>
    public IDisposable AddPriorityChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (_handlerSync)
        {
            _priorityHandlers.Add(handler);
        }

        return new AssetLoaderHandlerToken(RemovePriorityChangedHandler, handler);
    }

    /// <inheritdoc/>
    public void RemovePriorityChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (_handlerSync)
        {
            _priorityHandlers.Remove(handler);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The first subscriber is what puts the fetch's own subscription in place, and the last one to
    /// leave takes it out again: the composed handle forwards, so it holds the only subscription the
    /// fetch ever sees.
    /// </remarks>
    public IDisposable AddCanLoadNowChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (_handlerSync)
        {
            _canLoadNowHandlers.Add(handler);
            _fetchSubscription ??= _fetch.AddCanLoadNowChangedHandler(OnFetchCanLoadNowChanged);
        }

        return new AssetLoaderHandlerToken(RemoveCanLoadNowChangedHandler, handler);
    }

    /// <inheritdoc/>
    public void RemoveCanLoadNowChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        IDisposable? released = null;

        lock (_handlerSync)
        {
            _canLoadNowHandlers.Remove(handler);

            if (_canLoadNowHandlers.Count == 0)
            {
                released = _fetchSubscription;
                _fetchSubscription = null;
            }
        }

        released?.Dispose();
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// <b>The <c>using</c> is the ownership rule.</b> The content is this handle's for the length of
    /// the decode: disposing it closes the stream unless the decoder detached it, so a decoder that
    /// read what it needed and returned leaves nothing open, and a streamed decoder that detached
    /// owns its stream from then on (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D3 and D4).
    /// </para>
    /// <para>
    /// The await deliberately does not say <c>ConfigureAwait(false)</c>: the manager calls this from
    /// the UI thread with the UI context installed, and the caller applies the result to a control
    /// when it comes back, so this handle resumes where it started. It is the decode that leaves the
    /// thread, not this await - a decoder turns the bytes into pixels on a pool thread, which is CPU
    /// work proportional to the file rather than something the control tree owns
    /// (dev-docs/ASSET-LOADING.md sections 3.4 and 3.12).
    /// </para>
    /// </remarks>
    public Task<TResult> LoadAsync(CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<TResult>();

        _ = CompleteAsync(completion, cancellationToken);

        return completion.Task;
    }

    /// <summary>
    /// Fetches, decodes, and reports the outcome on <paramref name="completion"/>.
    /// </summary>
    /// <param name="completion">The task the manager reads.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <remarks>
    /// The waits are <c>WhenAny</c> rather than <c>await</c> on purpose. Awaiting these tasks directly
    /// throws on the thread that resumed the wait - which for this stack is the UI thread - and every
    /// abandoned load would raise a first-chance exception there, which is what a debugger turns into a
    /// stall (dev-docs/ASSET-MANAGER-PLAN.md, M5). Cancellation and failure are outcomes to set on the
    /// task the manager reads, not exceptions to raise on the thread that awaited them.
    /// </remarks>
    private async Task CompleteAsync(TaskCompletionSource<TResult> completion, CancellationToken cancellationToken)
    {
        try
        {
            Task<AssetContent> fetch = _fetch.FetchAsync(cancellationToken);

            await Task.WhenAny(fetch);

            if (fetch.IsCanceled)
            {
                completion.SetCanceled(cancellationToken);

                return;
            }

            if (fetch.IsFaulted)
            {
                completion.SetException(fetch.Exception!.InnerException ?? fetch.Exception!);

                return;
            }

            TResult? result = default;
            Exception? error = null;
            bool canceled = false;

            // The content is disposed before the completion is set, so a caller that resumes inline on
            // its result sees the stream already closed rather than racing the `using` (section 3.4).
            using (AssetContent content = fetch.Result)
            {
                Task<TResult>? decode;

                try
                {
                    decode = _decoder.DecodeAsync(content, cancellationToken);
                }
                catch (Exception thrown)
                {
                    error = thrown;
                    decode = null;
                }

                if (decode is not null)
                {
                    await Task.WhenAny(decode);

                    if (decode.IsCanceled)
                    {
                        canceled = true;
                    }
                    else if (decode.IsFaulted)
                    {
                        error = decode.Exception!.InnerException ?? decode.Exception!;
                    }
                    else
                    {
                        result = decode.Result;
                    }
                }
            }

            if (canceled)
            {
                completion.SetCanceled(cancellationToken);
            }
            else if (error is not null)
            {
                completion.SetException(error);
            }
            else
            {
                completion.SetResult(result!);
            }
        }
        catch (Exception failure)
        {
            // This task is discarded when it starts, so an exception escaping it would never reach
            // the caller and the caller would wait forever. Everything unexpected - a fetch that
            // throws before its task exists, a body that fails to dispose - answers the caller here.
            completion.TrySetException(failure);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The same load with the result widened to <see cref="object"/>. Most results are classes, so
    /// the widening is a reference conversion with no boxed copy - the case
    /// dev-docs/ASSET-LOADING.md section 3.14 calls free.
    /// </remarks>
    async Task<object?> IAssetLoader.LoadAsync(CancellationToken cancellationToken) =>
        await LoadAsync(cancellationToken);

    /// <summary>Re-raises the transport's notification with this handle as the sender.</summary>
    /// <param name="sender">The fetch that raised it, which this handle does not pass on.</param>
    private void OnFetchCanLoadNowChanged(object sender) => Raise(_canLoadNowHandlers);

    /// <summary>Raises one handler list over a copy, so a handler may subscribe or remove while it
    /// runs.</summary>
    /// <param name="handlers">The list to raise.</param>
    private void Raise(List<Action<object>> handlers)
    {
        Action<object>[] snapshot;

        lock (_handlerSync)
        {
            if (handlers.Count == 0)
            {
                return;
            }

            snapshot = [.. handlers];
        }

        foreach (Action<object> handler in snapshot)
        {
            handler(this);
        }
    }
}
