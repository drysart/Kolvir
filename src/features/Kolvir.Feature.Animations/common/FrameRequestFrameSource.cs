namespace Kolvir.Feature.Animations;

/// <summary>
/// An <see cref="IAnimationFrameSource"/> over a window's <see cref="IFrameRequestManager"/>: the
/// upgrade the scheduler takes when the window has a display to ask, in place of the timer.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Start"/> is a registration and <see cref="Stop"/> disposes the token, so the
/// manager's own reference counting attaches the platform facility on the first set that starts
/// and releases it as soon as the last one finishes - the scheduler never has to know how a frame
/// is produced.
/// </para>
/// <para>
/// The interval <see cref="Start"/> is handed is ignored, deliberately: the platform has answered
/// the question better than we asked it, by saying when a frame is rather than how long to wait for
/// one. It is only an <see cref="IAnimationFrameSource"/> at all so that the scheduler has one shape
/// for both clocks.
/// </para>
/// <para>
/// The adapter does not marshal and does not catch: the manager calls its handler on the UI thread
/// outside a paint, and guards each handler itself.
/// </para>
/// </remarks>
internal sealed class FrameRequestFrameSource : IAnimationFrameSource
{
    private readonly IFrameRequestManager _manager;
    private Action? _tick;
    private FrameRequest _request;
    private bool _disposed;

    public FrameRequestFrameSource(IFrameRequestManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        _manager = manager;
    }

    /// <inheritdoc />
    /// <remarks>The interval is ignored; the window's display decides the rate.</remarks>
    public void Start(TimeSpan interval, Action tick)
    {
        ArgumentNullException.ThrowIfNull(tick);

        if (_disposed)
        {
            return;
        }

        _tick = tick;

        // A start on an already-registered source only takes a new tick, the way the timer source
        // takes a new interval: the scheduler restarting its wait must not register twice.
        if (!_request.IsPending)
        {
            _request = _manager.AddFrameRequestedHandler(OnFrame);
        }
    }

    /// <inheritdoc />
    public void Stop()
    {
        if (_request.IsPending)
        {
            _request.Dispose();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
        _tick = null;
    }

    private void OnFrame() => _tick?.Invoke();
}
