namespace Kolvir.Feature.Animations.Tests;

/// <summary>
/// A frame request manager a test drives by hand: the registration state machine, and the counters
/// that prove it, without a display anywhere in the picture.
/// </summary>
/// <remarks>
/// It is the same double the core suite uses, in this assembly because a test project cannot borrow
/// another one's support code. <see cref="IsAttached"/> stands for the platform facility: attached
/// by the first registration and released synchronously by the last removal, which is what makes
/// "the facility is only up while something is animating" an assertion rather than a hope.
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
