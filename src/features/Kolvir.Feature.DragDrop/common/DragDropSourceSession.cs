using SkiaSharp;

namespace Kolvir.Feature.DragDrop;

/// <summary>
/// One outbound drag request: its payload, options snapshot, private token, and completion state.
/// </summary>
/// <remarks>
/// The session is created when <c>DoDragDropAsync</c> is called and completes exactly once, either
/// when the platform reports the drag ended or when a pending request is canceled before it starts.
/// Platform adapters call <see cref="TryBeginNativeStart"/> at their dispatch boundary, then
/// <see cref="Complete"/> when the native drag finishes. All callbacks and task completion are
/// guarded so nothing unwinds into a native frame.
/// </remarks>
internal sealed class DragDropSourceSession
{
    private readonly TaskCompletionSource<DragDropEffects> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private int _started;
    private int _completed;

    internal DragDropSourceSession(
        Control control,
        Window window,
        DataObject data,
        DragDropEffects allowedEffects,
        DragDropSourceOptionsSnapshot options)
    {
        Control = control;
        Window = window;
        Data = data;
        AllowedEffects = allowedEffects;
        Options = options;
        Token = DragDropSourceRegistry.Register(data);
    }

    internal Control Control { get; }

    internal Window Window { get; }

    internal DataObject Data { get; }

    internal DragDropEffects AllowedEffects { get; }

    internal DragDropSourceOptionsSnapshot Options { get; }

    internal string Token { get; }

    internal Task<DragDropEffects> Task => _completion.Task;

    internal bool IsStarted => Volatile.Read(ref _started) != 0;

    internal bool IsCompleted => Volatile.Read(ref _completed) != 0;

    /// <summary>
    /// Claims the native start at the dispatch boundary. Returns false when the request was
    /// already canceled/completed before it could start.
    /// </summary>
    internal bool TryBeginNativeStart()
    {
        if (IsCompleted)
        {
            return false;
        }

        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
        {
            return false;
        }

        return !IsCompleted;
    }

    /// <summary>Queries <see cref="DragDropSourceOptions.QueryContinueDrag"/> without letting exceptions escape.</summary>
    internal DragDropAction QueryContinueDrag(
        bool escapePressed,
        Modifiers modifiers,
        DragDropEffects effect)
    {
        var callback = Options.QueryContinueDrag;
        if (callback is null)
        {
            return DragDropAction.Continue;
        }

        try
        {
            var action = callback(new DragDropQueryContinueEventArgs(modifiers, escapePressed, AllowedEffects));
            return Enum.IsDefined(action) ? action : DragDropAction.Continue;
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
            return DragDropAction.Continue;
        }
    }

    /// <summary>Reports effect/location feedback without letting callback exceptions escape.</summary>
    internal void GiveFeedback(DragDropEffects effect, SKPoint? location, Modifiers modifiers)
    {
        var callback = Options.GiveFeedback;
        if (callback is null)
        {
            return;
        }

        try
        {
            callback(new DragDropFeedbackEventArgs(effect & AllowedEffects, location, modifiers));
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
        }
    }

    /// <summary>
    /// Cancels a request that has not started yet (for example, its window closed at the dispatch
    /// boundary). A started native drag is allowed to finish and completes when the platform says so.
    /// </summary>
    internal void CancelPending()
    {
        if (!IsStarted)
        {
            Complete(DragDropEffects.None, canceled: true);
        }
    }

    /// <summary>Fails a request that could not be scheduled; the returned task faults with the error.</summary>
    internal void FailStart(Exception error) =>
        Complete(DragDropEffects.None, canceled: true, error);

    /// <summary>Marks the session complete and releases the token, invokes DragEnded, and resolves the task.</summary>
    internal void Complete(DragDropEffects effect, bool canceled, Exception? error = null)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
        {
            return;
        }

        DragDropSourceRegistry.Unregister(Token);
        DragDropSourceManager.NotifyCompleted(this);

        var finalEffect = canceled || error is not null
            ? DragDropEffects.None
            : effect & AllowedEffects;
        var isCanceled = canceled || finalEffect == DragDropEffects.None;

        var ended = Options.DragEnded;
        if (ended is not null)
        {
            try
            {
                ended(new DragDropEndedEventArgs(finalEffect, isCanceled, error));
            }
            catch (Exception ex)
            {
                Application.HandleNativeBoundary(ex);
            }
        }

        if (error is not null)
        {
            _completion.TrySetException(error);
        }
        else
        {
            _completion.TrySetResult(finalEffect);
        }
    }
}
