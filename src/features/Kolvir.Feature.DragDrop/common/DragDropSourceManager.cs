namespace Kolvir.Feature.DragDrop;

/// <summary>
/// Platform adapter seam for outbound drags.
/// </summary>
internal interface IDragDropSourcePlatform
{
    /// <summary>
    /// Records <paramref name="session"/> as pending at the current native dispatch boundary.
    /// Returns false when there is no active pointer gesture or the platform cannot start a drag.
    /// </summary>
    bool TrySchedule(DragDropSourceSession session);
}

/// <summary>
/// Owns the current outbound drag request on the UI thread and validates the shared API contract.
/// </summary>
internal static class DragDropSourceManager
{
    [ThreadStatic]
    private static DragDropSourceSession? _current;

    /// <summary>Test seam: replace the platform adapter without needing a real native window.</summary>
    internal static IDragDropSourcePlatform? PlatformOverride { get; set; }

    internal static DragDropSourceSession? Current => _current;

    internal static Task<DragDropEffects> DoDragDrop(
        Control control,
        DataObject data,
        DragDropEffects allowedEffects,
        DragDropSourceOptions? options)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(data);

        if (data.IsEmpty)
        {
            throw new ArgumentException("The drag data object is empty.", nameof(data));
        }

        if ((allowedEffects & ~(DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link)) != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(allowedEffects),
                allowedEffects,
                "Only Copy, Move, and Link effects can be allowed.");
        }

        if (allowedEffects == DragDropEffects.None)
        {
            throw new ArgumentOutOfRangeException(
                nameof(allowedEffects),
                allowedEffects,
                "At least one drag effect must be allowed.");
        }

        var window = control.Window;
        if (window is null || window.IsClosed || control.Host is null)
        {
            return Task.FromException<DragDropEffects>(
                new InvalidOperationException("The control is not attached to an open window."));
        }

        if (_current is not null)
        {
            return Task.FromException<DragDropEffects>(
                new InvalidOperationException("A drag is already pending or active on this UI thread."));
        }

        var session = new DragDropSourceSession(
            control,
            window,
            data,
            allowedEffects,
            DragDropSourceOptionsSnapshot.Capture(options));
        _current = session;

        var platform = PlatformOverride ?? PlatformDragDropSource.Instance;
        bool scheduled;
        try
        {
            scheduled = platform.TrySchedule(session);
        }
        catch (Exception ex)
        {
            session.FailStart(ex);
            return session.Task;
        }

        if (!scheduled)
        {
            session.FailStart(new InvalidOperationException(
                "A drag can only start during an active pointer gesture on the UI thread."));
        }

        return session.Task;
    }

    internal static void NotifyCompleted(DragDropSourceSession session)
    {
        if (ReferenceEquals(_current, session))
        {
            _current = null;
        }
    }

    /// <summary>Cancels a pending request belonging to <paramref name="window"/>; active drags finish.</summary>
    internal static void CancelPendingForWindow(Window window)
    {
        var session = _current;
        if (session is not null && ReferenceEquals(session.Window, window) && !session.IsStarted)
        {
            session.CancelPending();
        }
    }

    /// <summary>Clears a stale pending session; used by tests to isolate cases.</summary>
    internal static void ResetForTests()
    {
        var session = _current;
        if (session is not null)
        {
            session.CancelPending();
            _current = null;
        }

        PlatformOverride = null;
    }
}
