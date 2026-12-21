namespace Kolvir.Tests;

/// <summary>
/// A frame request manager a test drives by hand: the registration state machine, and the counters
/// that prove it, without a display anywhere in the picture.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="IsAttached"/> stands for the platform facility - a tick callback, a display link, the
/// application's frame thread. The fake attaches it when the first handler arrives and releases it
/// synchronously when the last one leaves, which is the rule every backend's manager has to honour;
/// the counters then make "a thousand add/removes leave nothing behind" an assertion rather than a
/// hope.
/// </para>
/// <para>
/// <see cref="Dispatch"/> is the frame. It refuses to deliver from inside a paint, which is the one
/// part of the frame contract a fake can hold on its own: handlers run before the paint the frame
/// belongs to, never inside it. The real backends get that ordering from their platform's own
/// pre-paint callback.
/// </para>
/// </remarks>
internal sealed class FakeFrameRequestManager : IFrameRequestManager, IDisposable
{
    private readonly FrameRequestHandlers _handlers;

    public FakeFrameRequestManager() => _handlers = new FrameRequestHandlers(this);

    /// <inheritdoc />
    public bool HasRegisteredHandlers => _handlers.Count > 0;

    /// <summary>How many registrations the manager holds.</summary>
    public int Registrations => _handlers.Count;

    /// <summary>True while the fake says the platform facility is attached.</summary>
    public bool IsAttached { get; private set; }

    /// <summary>How many times the facility was attached. One per empty-to-busy edge.</summary>
    public int Attaches { get; private set; }

    /// <summary>How many times the facility was released. One per busy-to-empty edge.</summary>
    public int Detaches { get; private set; }

    /// <summary>How many frames the test delivered.</summary>
    public int Frames { get; private set; }

    public FrameRequest AddFrameRequestedHandler(Action handler)
    {
        bool first = _handlers.Count == 0;
        var request = _handlers.Add(handler);

        if (first)
        {
            IsAttached = true;
            Attaches++;
        }

        return request;
    }

    public void RemoveFrameRequestedHandler(FrameRequest request)
    {
        if (!_handlers.Remove(request))
        {
            return;
        }

        if (_handlers.Count == 0 && IsAttached)
        {
            IsAttached = false;
            Detaches++;
        }
    }

    /// <summary>Delivers one frame, on the calling thread, outside any paint.</summary>
    public void Dispatch()
    {
        if (UiHost.IsPainting)
        {
            throw new InvalidOperationException("A frame request was delivered inside a paint.");
        }

        Frames++;
        _handlers.Dispatch();
    }

    /// <summary>
    /// Dispatches a forced tick, exactly as a backend's manager does: the same registration walk, the
    /// same UI-thread rule and the same refusal to nest, with the facility left attached and idle.
    /// </summary>
    public void ForceTick() => _handlers.ForceDispatch();

    /// <summary>
    /// Closes the manager the way a window's scope does: every token goes stale and the facility is
    /// released.
    /// </summary>
    public void Dispose()
    {
        bool attached = IsAttached;
        _handlers.Clear();
        IsAttached = false;

        if (attached)
        {
            Detaches++;
        }
    }
}
