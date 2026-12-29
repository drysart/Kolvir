namespace Kolvir.Feature.AssetLoading;

/// <summary>
/// The queue behind <see cref="IAssetLoadManager"/>.
/// </summary>
/// <remarks>
/// <para>
/// Three structures, each doing one job: a dictionary keyed by handle identity, which is how a second
/// submission of a live handle is rejected and how a notification that arrives with only a sender is
/// resolved back to its request; an ordered list of the queued requests, which is the queue itself;
/// and an ordered set of the queued requests whose gate last said they could start, which is what the
/// walk reads instead of scanning. Running requests live in the dictionary only - they are no longer
/// in the queue - and the snapshot finds them there too. The index is derived state, so every path
/// that adds to or removes from the queue maintains it too (dev-docs/ASSET-MANAGER-PLAN.md, M4).
/// </para>
/// <para>
/// The walk is the whole of the behaviour, and it is written as an order of operations because the
/// interaction between it and the callbacks is where a queue like this goes wrong
/// (dev-docs/ASSET-LOADING.md section 5). It is re-entrancy safe by a flag pair rather than by
/// recursion: a loader can complete synchronously, so a walk's own "start this one" can re-enter it,
/// and a handler raised inside a walk can enqueue. The inner call sets the second flag and returns;
/// the outer walk repeats when it finishes (section 3.8).
/// </para>
/// <para>
/// Nothing here polls: a walk happens on enqueue, on an availability change and on a completion that
/// frees a slot, and those are the only state changes that can change what may start
/// (section 3.7). A reorder is not one of them - it changes which request starts next, not whether
/// any can - and availability changes are coalesced into one walk per turn rather than walked one
/// each (<see cref="ScheduleWalk"/>), because a walk reads the gates as they are when it runs and a
/// burst of notifications needs reading once.
/// </para>
/// <para>
/// The queue belongs to the UI thread, and both directions respect that. A caller that is not on it
/// is refused (<see cref="EnsureUiThread"/>); a notification that arrives from somewhere else - a
/// priority change, an availability change, a cancellation, a completion - is moved onto it before it
/// touches anything (<see cref="OnUiThread"/>). A loader may therefore load anywhere and notify from
/// anywhere; only the manager's own caller-facing members require the UI thread.
/// </para>
/// <para>
/// A host with no <see cref="Application"/> has no UI thread to marshal to, and its loader callbacks
/// can still arrive on pool threads concurrently - a test host's async continuations, a pool-thread
/// send finishing. Every entry point therefore takes <see cref="_sync"/> around the manager's state,
/// so only one thread touches the queue, the index or the walk flags at a time in that host too. The
/// lock is re-entrant, so the callbacks a walk makes on its own thread still run inline.
/// </para>
/// </remarks>
internal sealed class AssetLoadManager : IAssetLoadManager
{
    /// <summary>Serializes the manager's state for hosts with no UI thread to own it.</summary>
    private readonly object _sync = new();

    /// <summary>
    /// Every request the manager is holding, keyed by handle identity rather than by equality: two
    /// handles for one URI are two requests, and a loader type that overrode <c>Equals</c> would
    /// otherwise collapse them into one.
    /// </summary>
    private readonly Dictionary<IAssetLoader, AssetLoadRequest> _live = new(ReferenceEqualityComparer.Instance);

    /// <summary>The queued requests, kept in the order the walk considers them.</summary>
    private readonly List<AssetLoadRequest> _queue = [];

    /// <summary>
    /// The queued requests whose loader last said they could start, in the same order as the queue.
    /// </summary>
    /// <remarks>
    /// What the walk takes from instead of scanning: the first entry is the highest-priority request
    /// that may start, so the walk's first choice costs one read rather than a pass over the queue.
    /// Fed by <see cref="OnCanLoadNowChanged"/> and re-read before every start, because the answer is
    /// advisory - a slot taken or a limit lowered since the notification makes an entry stale, and a
    /// stale entry is dropped rather than trusted (dev-docs/ASSET-LOADING.md section 4.2).
    /// </remarks>
    private readonly SortedSet<AssetLoadRequest> _startable = new(QueueOrder);

    /// <summary>Orders requests the way the queue is ordered: priority descending, then submission.
    /// </summary>
    /// <remarks>
    /// Ambiguity matters here in a way it does not for a list: a sorted set has to be able to tell two
    /// entries apart to hold both, so the comparer's answer of 0 would be "the same request". The
    /// sequence number is unique per request, so (priority, sequence) is unique too, and the
    /// tie-break the list needed for stability is the set's own ordering.
    /// </remarks>
    private static IComparer<AssetLoadRequest> QueueOrder { get; } =
        Comparer<AssetLoadRequest>.Create(static (left, right) => Compare(left, right));

    private long _nextSequence;
    private bool _walking;
    private bool _walkAgain;
    private bool _walkScheduled;
    private bool _gatesDirty;

    /// <inheritdoc/>
    public Task<TResult> LoadAsync<TResult>(
        IAssetLoader<TResult> loader,
        Action? onStarted,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(loader);
        EnsureUiThread();

        lock (_sync)
        {
            if (_live.ContainsKey(loader))
            {
                throw new InvalidOperationException(
                    "This loader already has a request outstanding, and a handle is for one request at a " +
                    "time. Make a second handle for a second request, or wait for this one to finish: an " +
                    "instance may be submitted again once its request has ended.");
            }

            var request = new AssetLoadRequest<TResult>(loader, onStarted, _nextSequence++, cancellationToken);

            // Subscribed before the request is inserted, and released on every exit path. Nothing can
            // fire between the two on one thread, so the ordering only matters if a loader chooses to
            // raise a notification from its own Add method - which would find no request to act on
            // rather than a half-built one.
            request.PrioritySubscription = loader.AddPriorityChangedHandler(OnPriorityChanged);
            request.CanLoadNowSubscription = loader.AddCanLoadNowChangedHandler(OnCanLoadNowChanged);

            _live.Add(loader, request);
            _queue.Insert(IndexFor(request), request);

            if (loader.CanLoadNow)
            {
                _startable.Add(request);
            }

            // A token that is already cancelled runs this callback inline, on the queued path: nothing
            // was started, so there is nothing to stop, and the caller is answered cancelled before
            // this method returns.
            request.CancellationRegistration = cancellationToken.Register(() => OnCallerCancelled(request));

            if (request.IsFinished)
            {
                // The registration above fired before it could be stored on the request, so the path
                // that answered the caller could not release it. This is the one place that has to.
                request.DetachCancellation();
            }

            Walk();

            return request.Completion;
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<AssetLoadSnapshot> Snapshot()
    {
        EnsureUiThread();

        lock (_sync)
        {
            var snapshots = new List<AssetLoadSnapshot>(_live.Count);

            foreach (AssetLoadRequest request in _live.Values)
            {
                snapshots.Add(new AssetLoadSnapshot(
                    request.Loader,
                    request.Loader.Priority,
                    request.Sequence,
                    request.Phase,
                    request.Loader.CanLoadNow));
            }

            snapshots.Sort(static (left, right) =>
            {
                int byPriority = right.Priority.CompareTo(left.Priority);

                return byPriority != 0 ? byPriority : left.Sequence.CompareTo(right.Sequence);
            });

            return snapshots;
        }
    }

    /// <summary>
    /// Walks the queue, or - when this is called from inside a walk - asks the walk in progress to
    /// walk once more before it finishes.
    /// </summary>
    /// <remarks>
    /// Recursing here is not merely unbounded: the inner walk would start loads the outer walk has
    /// already decided against, and would do it over the list the outer one is walking. A second flag
    /// keeps the chain flat, and the loop is what makes a nested request (a synchronous completion, an
    /// enqueue from a handler, a gate that opened mid-walk) start in the same turn.
    /// </remarks>
    private void Walk()
    {
        if (_walking)
        {
            _walkAgain = true;
            return;
        }

        _walking = true;

        try
        {
            do
            {
                _walkAgain = false;
                StartWhatCanStart();
            }
            while (_walkAgain);
        }
        finally
        {
            _walking = false;
        }
    }

    /// <summary>
    /// Walks for an availability notification: once per turn, however many notifications that turn
    /// brought.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A walk reads every queued request's gate as it is at the moment it runs, so a second walk over
    /// unchanged state starts nothing the first did not: coalescing is safe for the same reason the
    /// walk is not incremental. That redundancy is not hypothetical - a per-host limit of six means one
    /// freed slot admits one start, and the transport tells <em>every</em> handle waiting on that host
    /// that its gate may have opened, so one change arrives as a hundred notifications. Each used to be
    /// its own scan of a queue of two hundred: the harness measured ~19,450 walks per session switch
    /// for ~200 loads before this, 98% of them these notifications, and 640 after
    /// (dev-docs/ASSET-MANAGER-PLAN.md, M3).
    /// </para>
    /// <para>
    /// It is the turn, not the thread, that separates one walk from the next. Deferring even on the UI
    /// thread is what makes a hundred notifications cost one walk, so a caller there does not see the
    /// effect of its own notification when it returns - it sees it when the loop next turns, which is
    /// what a real application already lives with for every load that starts as a fetch finishes on a
    /// pool thread. With no application in the process there is no loop to defer to and the walk runs
    /// where it is, under the lock its caller already holds or takes: a test host and a headless
    /// render have no turn to lose, and the lock serializes the callbacks that arrive concurrently.
    /// </para>
    /// <para>
    /// The flag is cleared before the walk runs, so a notification that arrives while the drain is
    /// walking schedules the next turn's walk instead of being lost to the burst already being served.
    /// </para>
    /// </remarks>
    private void ScheduleWalk()
    {
        if (_walkScheduled)
        {
            return;
        }

        if (Application.Current is not { } application)
        {
            Walk();
            return;
        }

        _walkScheduled = true;

        application.BeginInvoke(() =>
        {
            lock (_sync)
            {
                _walkScheduled = false;
                Walk();
            }
        });
    }

    /// <summary>
    /// Starts the highest-priority queued request whose loader says it may start, and repeats until
    /// none can.
    /// </summary>
    /// <remarks>
    /// The choice restarts from the top after every start rather than continuing past it. That is not a
    /// micro-optimisation missed: a start can change the gates - the count moves at submission, so the
    /// gate read after a start is meant to reflect it (section 4.2) - and a completion that happened
    /// synchronously inside that start has already changed them again.
    /// </remarks>
    private void StartWhatCanStart()
    {
        if (_gatesDirty)
        {
            RebuildIndex();
        }

        while (true)
        {
            AssetLoadRequest? next = TakeNextStartable();

            if (next is null)
            {
                return;
            }

            _queue.Remove(next);
            _startable.Remove(next);
            Start(next);
        }
    }

    /// <summary>
    /// Takes the best request that may start now, or null when none may.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The index is asked first, and its answer is checked rather than trusted: the gate it was indexed
    /// on is advisory, so a request whose slot was taken since the notification is dropped here. That
    /// is what makes a stale entry cost one read instead of a stall.
    /// </para>
    /// <para>
    /// When the index has nothing, the head of the queue is still asked. That is the backstop for a gate
    /// that opened without a notification at all: the request is either somewhere in the index, in which
    /// case it was found above, or it is the head, in which case this finds it. What it cannot cover is
    /// a missed notification for a request that is neither - a request that opened its gate silently and
    /// is queued behind a closed one waits for the next walk for an unrelated reason. That is narrower
    /// than what the full scan covered, so it is stated here rather than discovered (section 3.7).
    /// </para>
    /// <para>
    /// The head is asked rather than the whole queue because the whole queue is what this replaces, and
    /// a walk that ends with "nothing can start" is the common case - it would make every walk a scan
    /// again, which is the thing being removed.
    /// </para>
    /// </remarks>
    /// <returns>The request to start, which is still in both structures, or null.</returns>
    private AssetLoadRequest? TakeNextStartable()
    {
        while (_startable.Count > 0)
        {
            AssetLoadRequest candidate = _startable.Min!;

            if (candidate.Loader.CanLoadNow)
            {
                return candidate;
            }

            _startable.Remove(candidate);
        }

        if (_queue.Count == 0)
        {
            return null;
        }

        AssetLoadRequest head = _queue[0];

        return head.Loader.CanLoadNow ? head : null;
    }

    /// <summary>
    /// Asks one request's loader to load, raises its started callback, and starts observing its task.
    /// </summary>
    /// <param name="request">The request, already out of the queue.</param>
    private void Start(AssetLoadRequest request)
    {
        request.Phase = AssetLoadPhase.Running;

        Task<object?> underlying;

        try
        {
            underlying = request.Loader.LoadAsync(request.CancellationToken);

            // Raised here: after the task exists, and before a continuation is attached to it, so a
            // loader that completes synchronously cannot deliver "loaded" before "started" (2.4).
            request.OnStarted?.Invoke();
        }
        catch (Exception error)
        {
            // A loader that throws on the way to a task, or a caller's started callback that throws,
            // fails the request like any other loader failure. There is no continuation to attach, so
            // the request is answered here and the walk continues with the rest of the queue.
            Fail(request, error);
            return;
        }

        Observe(request, underlying);
    }

    /// <summary>
    /// Waits for the loader's task and reports its outcome.
    /// </summary>
    /// <param name="request">The request the task belongs to.</param>
    /// <param name="underlying">The loader's task.</param>
    /// <remarks>
    /// <para>
    /// The await resumes on the ambient context when there is one, which is what
    /// <see cref="UiSynchronizationContext"/> supplies for the duration of <see cref="Application.Run()"/>,
    /// so in an application the continuation is already on the UI thread (section 3.12).
    /// </para>
    /// <para>
    /// There may be no context to resume on - a host that never installed one, a load started before
    /// <see cref="Application.Run()"/>, a test - and then this continuation runs on whichever thread
    /// completed the loader's task. The result is still applied through
    /// <see cref="OnUiThread(Action)"/>, because applying it touches the queue. That is the manager
    /// refusing to let a foreign thread walk its queue, not the manager marshalling its own work: the
    /// normal path is already on the UI thread and runs inline.
    /// </para>
    /// <para>
    /// The returned task is not awaited by anyone - every outcome is handled inside, so it never
    /// faults - and it is deliberately not stored: the request is the thing that outlives this call,
    /// and a cancellation keeps it here until the loader's task really ends (section 3.9).
    /// </para>
    /// </remarks>
    private void Observe(AssetLoadRequest request, Task<object?> underlying) =>
        _ = ObserveAsync(request, underlying);

    private async Task ObserveAsync(AssetLoadRequest request, Task<object?> underlying)
    {
        object? result = null;
        Exception? error = null;

        // Waited through WhenAny so the wait cannot throw. Awaiting the loader's task directly throws
        // its cancellation or failure on whichever thread resumed the await, which in an application is
        // the UI thread - one first-chance exception per abandoned load, which is what a debugger turns
        // into a stall (dev-docs/ASSET-MANAGER-PLAN.md, M5). The outcome is a fact about the task, and
        // it is read rather than caught.
        await Task.WhenAny(underlying);

        if (underlying.IsFaulted)
        {
            error = underlying.Exception!.InnerException ?? underlying.Exception!;
        }
        else if (underlying.IsCanceled)
        {
            error = new TaskCanceledException("The load was cancelled.", null, request.CancellationToken);
        }
        else
        {
            result = underlying.Result;
        }

        OnUnderlyingCompleted(request, result, error);
    }

    /// <summary>Moves a load's outcome onto the UI thread and applies it there.</summary>
    /// <param name="request">The request whose task ended.</param>
    /// <param name="result">What it produced, when it produced anything.</param>
    /// <param name="error">What it threw, when it threw.</param>
    private void OnUnderlyingCompleted(AssetLoadRequest request, object? result, Exception? error) =>
        OnUiThread(() => ApplyCompletion(request, result, error));

    /// <summary>
    /// Ends one request: releases what it held, answers whoever is still waiting, releases a result
    /// nobody is left to receive, and walks again because a slot the loader was counting has just
    /// come free.
    /// </summary>
    /// <param name="request">The request whose task ended.</param>
    /// <param name="result">What it produced, when it produced anything.</param>
    /// <param name="error">What it threw, when it threw.</param>
    /// <remarks>
    /// The outcome is only delivered to a caller that is still asking for it. A caller whose token has
    /// fired is answered cancelled here instead, because the cancellation is a fact about the request
    /// and this completion may well be what revealed it: <c>CancellationToken.Register</c> runs its
    /// callbacks last-registered-first, and the manager's registration is made when the request is
    /// created, so a loader that registers on the token and finishes its task inside that callback
    /// runs before <see cref="OnCallerCancelled"/>. Reading the request's own token is what makes the
    /// answer independent of that order (section 3.9) - and it costs one field read on a token the
    /// request already holds, so the hot path pays nothing for it.
    /// </remarks>
    private void ApplyCompletion(AssetLoadRequest request, object? result, Exception? error)
    {
        Finish(request);

        if (!request.CallerDone)
        {
            // Released before the caller is answered, so a continuation that looks at this manager
            // cannot see a request the walk no longer holds (3.10).
            request.CallerDone = true;

            if (request.CancellationToken.IsCancellationRequested)
            {
                // The caller asked to stop and the completion is what revealed it, so it gets the
                // cancellation it asked for rather than the loader's result or failure (3.9). The
                // result, if there is one, is released below like any other nobody is left to receive.
                request.Cancel();
            }
            else if (error is not null)
            {
                request.Fail(error);
            }
            else
            {
                try
                {
                    request.HandOver(result);
                }
                catch (Exception failure) when (!request.Delivered)
                {
                    // The cast produced no TResult, so nothing was committed: a factory bug, and one
                    // the caller has to hear about rather than wait on forever. That cast is the only
                    // throw the block owns - a continuation's is the runtime's to surface, not this
                    // manager's to answer - and the filter asks the request rather than relying on
                    // that, because committing the value and handing it over are one call.
                    request.Fail(failure);
                }
            }
        }

        try
        {
            // Either the caller was answered here (with the result, the failure, or the cancellation
            // the completion revealed), or it was answered when it asked to stop (3.9). Both leave the
            // same thing to do: the request is gone, so the loaders vetoed while it held a slot get
            // their turn. Before the release below, because that runs an arbitrary Dispose and a queue
            // stalled behind a throwing one is the worse outcome.
            Walk();
        }
        finally
        {
            // Asked of the request rather than inferred from how this method left, so a result the
            // caller already has is never released.
            if (!request.Delivered)
            {
                Discard(result);
            }
        }
    }

    /// <summary>Releases a result that no caller is left to receive.</summary>
    /// <param name="result">What the load produced, when it produced anything.</param>
    /// <remarks>
    /// <para>
    /// The manager is the only party holding it at this point: the caller's task is already answered,
    /// and a factory hands each result to one caller rather than sharing it between two
    /// (section 4.1). Leaving it to finalization is not a release policy - <c>ImageData</c> disposes
    /// the <c>IImageDataSource</c> it owns but has no finalizer of its own, so the native side would
    /// come back only when the source's finalization happened to run.
    /// </para>
    /// <para>
    /// A type test, not a tracked flag: <c>result is IDisposable</c> is a runtime lookup that allocates
    /// nothing, where an ownership field on the request would be paid for by every load to cover the
    /// few whose caller went away.
    /// </para>
    /// </remarks>
    private static void Discard(object? result)
    {
        if (result is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    /// <summary>Answers a request that never produced a task, and keeps walking.</summary>
    /// <param name="request">The request that failed.</param>
    /// <param name="error">What the loader or the started callback threw.</param>
    private void Fail(AssetLoadRequest request, Exception error)
    {
        Finish(request);
        request.CallerDone = true;
        request.Fail(error);
    }

    /// <summary>Releases everything a request held and takes it out of the manager.</summary>
    /// <param name="request">The request that is leaving.</param>
    private void Finish(AssetLoadRequest request)
    {
        // Set first, so a cancellation that arrives while this runs finds a request it can ignore.
        request.IsFinished = true;

        request.DetachCancellation();
        request.DetachHandlers();
        _queue.Remove(request);
        _startable.Remove(request);
        _gatesDirty = true;
        _live.Remove(request.Loader);
    }

    /// <summary>
    /// Moves a caller's cancellation onto the UI thread and applies it there.
    /// </summary>
    /// <param name="request">The request whose caller cancelled.</param>
    /// <remarks>
    /// This is a <c>CancellationToken.Register</c> callback, so it runs on whichever thread
    /// called <see cref="CancellationTokenSource.Cancel()"/> - not necessarily the UI thread, because
    /// a timeout or a factory's own countdown may cancel from a pool thread. A cancellation on the UI
    /// thread, which is what a control's removal produces, still runs inline and is answered inside
    /// the <c>Cancel()</c> call; one from another thread is answered on the loop's next turn.
    /// </remarks>
    private void OnCallerCancelled(AssetLoadRequest request) => OnUiThread(() => ApplyCancellation(request));

    /// <summary>
    /// Answers a caller that has cancelled, and takes the two paths apart because they are different.
    /// </summary>
    /// <param name="request">The request whose caller cancelled.</param>
    private void ApplyCancellation(AssetLoadRequest request)
    {
        if (request.IsFinished || request.CallerDone)
        {
            return;
        }

        request.CallerDone = true;

        if (request.Phase == AssetLoadPhase.Queued)
        {
            // Requirement 4's first half: it leaves the queue and is never started, which is also why
            // its started callback is never raised (2.4). No load exists to stop, so nothing has to
            // be watched afterwards - both subscriptions come off and the queue is walked for the
            // entries below it.
            Finish(request);
            request.Cancel();
            Walk();

            return;
        }

        // Running: the started callback was raised when it started, so the caller has already been
        // told. The caller is answered now - the load does not get to finish first - and the priority
        // handler comes off, because the queue order no longer concerns this request. The
        // availability handler stays until the underlying task actually ends, because the slot it
        // occupies is still the loader's until then (3.9).
        request.DetachPriorityHandler();
        request.DetachCancellation();
        request.Cancel();
    }

    /// <summary>Moves a priority change onto the UI thread, where it is applied.</summary>
    /// <param name="sender">The loader that raised the notification.</param>
    /// <remarks>
    /// A loader may raise this from any thread; the manager moves it before touching the queue,
    /// because the queue and the walk belong to the UI thread. See <see cref="OnUiThread(Action)"/>.
    /// </remarks>
    private void OnPriorityChanged(object sender) => OnUiThread(() => ApplyPriorityChange((IAssetLoader)sender));

    /// <summary>Moves an already-queued request to wherever its new priority puts it.</summary>
    /// <param name="loader">The loader whose priority changed.</param>
    /// <remarks>
    /// Nothing is started here, and that is not an omission. A walk ends only when no queued request
    /// could start, so the queue is settled after every walk; moving one of those requests within the
    /// order cannot make one startable, because a reorder touches no gate. The walk that matters is
    /// the next one - a freed slot or an opened gate - and it reads the order this leaves behind.
    /// </remarks>
    private void ApplyPriorityChange(IAssetLoader loader)
    {
        if (!_live.TryGetValue(loader, out AssetLoadRequest? request))
        {
            return;
        }

        if (request.Phase == AssetLoadPhase.Queued)
        {
            // Out of both structures before the key changes, because the key is what they are ordered
            // by. The sequence number is kept, so a re-prioritised request does not jump ahead of
            // entries submitted earlier at the priority it moved to (3.6).
            bool wasStartable = _startable.Remove(request);

            _queue.Remove(request);
            request.Reprioritise(loader.Priority);
            _queue.Insert(IndexFor(request), request);

            if (wasStartable)
            {
                // Put back without asking again: it was startable a moment ago and a reorder does not
                // touch a gate, so the only thing a fresh read could do here is spend one to reach the
                // answer already known. If the answer did change, its own notification said so, and a
                // stale entry is dropped the next time the walk looks at it.
                _startable.Add(request);
            }
        }
    }

    /// <summary>Notes that some gate answers may have changed, then asks for the walk they make worth
    /// running.</summary>
    /// <param name="sender">The loader that raised the notification, which is not the only one whose
    /// answer this changes.</param>
    /// <remarks>
    /// The notification is treated as "some answer changed" rather than "this request's answer
    /// changed", because that is what it is: a per-host limit is one number shared by every handle
    /// waiting on the host, and the transport raises from whichever of them it likes. The old scan
    /// asked every queued request's gate on every walk, which is what made a notification from one
    /// handle sufficient for the others. An index fed one sender at a time loses that: a queued request
    /// whose gate opened because another handle raised would be invisible until it happened to be at
    /// the head of the queue, and a visible request would lose its place to a background one. So the
    /// index is marked stale and rebuilt from the queue once per walk
    /// (dev-docs/ASSET-LOADING.md section 4.2).
    /// </remarks>
    private void OnCanLoadNowChanged(object sender) =>
        OnUiThread(() =>
        {
            _gatesDirty = true;
            ScheduleWalk();
        });

    /// <summary>Re-reads every queued request's gate into the index.</summary>
    /// <remarks>
    /// One read per queued request, once per walk that follows a notification - not once per
    /// notification, which is what the coalesced walk is for. Between notifications the index is
    /// current, and a walk that starts nothing costs one read per stale entry rather than a pass.
    /// </remarks>
    private void RebuildIndex()
    {
        _gatesDirty = false;
        _startable.Clear();

        foreach (AssetLoadRequest request in _queue)
        {
            if (request.Loader.CanLoadNow)
            {
                _startable.Add(request);
            }
        }
    }

    /// <summary>Finds where a request belongs in the ordered queue.</summary>
    /// <param name="request">The request to place.</param>
    /// <returns>The index it should be inserted at.</returns>
    private int IndexFor(AssetLoadRequest request)
    {
        for (int index = 0; index < _queue.Count; index++)
        {
            if (ComesBefore(request, _queue[index]))
            {
                return index;
            }
        }

        return _queue.Count;
    }

    /// <summary>Orders the queue: priority descending, then submission order.</summary>
    /// <param name="left">The request being placed or compared.</param>
    /// <param name="right">The request already in the queue.</param>
    /// <returns>True when <paramref name="left"/> belongs ahead of <paramref name="right"/>.</returns>
    private static bool ComesBefore(AssetLoadRequest left, AssetLoadRequest right) =>
        Compare(left, right) < 0;

    /// <summary>
    /// Orders two requests by the key both structures are ordered by: priority descending, then
    /// submission order.
    /// </summary>
    /// <param name="left">One request.</param>
    /// <param name="right">The other.</param>
    /// <returns>
    /// Negative when <paramref name="left"/> belongs first, positive when <paramref name="right"/> does,
    /// and never zero - the submission order is unique per request, which is what lets a sorted set
    /// hold two requests at the same priority.
    /// </returns>
    /// <remarks>
    /// The tie-break is not decoration: <c>List&lt;T&gt;.Sort</c> is an introsort and is not stable, and
    /// a sorted set needs to distinguish its members, so equal priorities would otherwise come back in
    /// an order that changed with the collection's size. The tie-break is the sequence number, the same
    /// mechanism <c>ObservableSortedReadOnlySetView</c> uses for the same problem (3.6), and it is kept
    /// across a re-prioritisation for that reason.
    /// </remarks>
    private static int Compare(AssetLoadRequest left, AssetLoadRequest right)
    {
        int byPriority = right.QueuePriority.CompareTo(left.QueuePriority);

        return byPriority != 0 ? byPriority : left.Sequence.CompareTo(right.Sequence);
    }

    /// <summary>
    /// Runs <paramref name="action"/> on the UI thread: inline when this is already that thread, and
    /// through <see cref="Application.BeginInvoke"/> otherwise.
    /// </summary>
    /// <param name="action">The work that touches the queue.</param>
    /// <remarks>
    /// <para>
    /// Every callback the manager subscribes can arrive anywhere. A priority change comes from
    /// whatever moved it, a cancellation from whatever called <c>Cancel</c>, a completion from
    /// whatever finished the load, and an availability change from the thread that just finished a
    /// fetch and decremented its factory's count - which is what section 4.2 asks a gate to do. The
    /// queue, the index and the walk's flags are unsynchronised UI-thread state, so a callback that
    /// walked from a pool thread would race the walk in progress and could drop a load entirely.
    /// This is where that is refused.
    /// </para>
    /// <para>
    /// It is not the manager marshalling its own work (section 3.12's point, which stands): the walk
    /// the manager starts from <c>LoadAsync</c> is already on the UI thread and runs inline, and in an
    /// application a completion resumes through <see cref="UiSynchronizationContext"/> and does the
    /// same. What this covers is the direction the callbacks come from - an outside thread notifying
    /// the manager - where the alternatives are a race or a queue mutation on a thread that does not
    /// own it.
    /// </para>
    /// <para>
    /// With no application in the process there is no UI thread to move to, and the action runs where
    /// it is, under <see cref="_sync"/>: a test host and a headless render have no loop yet still have
    /// pool threads completing loads and raising availability notifications, so the lock is what keeps
    /// those callbacks from touching the queue at the same time as the caller's own call.
    /// </para>
    /// </remarks>
    private void OnUiThread(Action action)
    {
        if (Application.Current is not { } application || application.CheckAccess())
        {
            lock (_sync)
            {
                action();
            }

            return;
        }

        application.BeginInvoke(() =>
        {
            lock (_sync)
            {
                action();
            }
        });
    }

    /// <summary>
    /// Rejects a call from a thread that is not the UI thread.
    /// </summary>
    /// <remarks>
    /// The queue is UI-thread state, so a call from a pool thread is a bug rather than something to
    /// marshal: a silent marshal would hide the race between the caller and the walk rather than
    /// remove it, and the caller would believe it had ordered something it had not - the same stance
    /// <see cref="UiSynchronizationContext.Send"/> takes, and for the same reason (section 3.12).
    /// The callbacks that run the other way - a loader notifying the manager - are moved onto this
    /// thread rather than refused, because the loader cannot know which thread it is on and has no
    /// caller to report a refusal to; see <see cref="OnUiThread(Action)"/>.
    /// With no application in the process there is no UI thread to be off, so the check passes: a
    /// test host and a headless render are both in that state, and the lock every entry point takes is
    /// what serializes their callers and callbacks instead.
    /// </remarks>
    private static void EnsureUiThread()
    {
        if (Application.Current is { } application && !application.CheckAccess())
        {
            throw new InvalidOperationException(
                "Asset loading is UI-thread state, like the control tree, so IAssetLoadManager must be " +
                "used from the UI thread. A call from another thread would race the walk rather than " +
                "order anything: hand the work to another thread from inside the loader, not from the " +
                "caller.");
        }
    }
}


