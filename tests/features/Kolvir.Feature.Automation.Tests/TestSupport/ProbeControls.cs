using SkiaSharp;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// A control with an event of its own, and a public count of the handlers attached to it.
/// </summary>
/// <remarks>
/// <para>
/// The handler count is the observable the tests need and the library does not offer: a control keeps
/// its handler list private, so "the subscription was removed" can only be asserted by asking the
/// control. Declaring a control here also exercises the half of the generator that reads the
/// application's own source rather than a referenced assembly, which is the half a test-only type is
/// good for.
/// </para>
/// <para>
/// It is declared in this assembly and public, so the generator covers it - which is exactly how an
/// application's own controls are covered.
/// </para>
/// </remarks>
public sealed class ProbeControl : Control
{
    private Action<object>? _probe;

    /// <summary>How many handlers are attached to <c>probe</c>.</summary>
    public int HandlerCount => _probe?.GetInvocationList().Length ?? 0;

    /// <summary>A property with no special behaviour, used where a write has to be observable.</summary>
    public string Marker { get; set; } = string.Empty;

    /// <summary>Subscribes to <c>probe</c>, which the generator reports as the event <c>probe</c>.</summary>
    public IDisposable AddProbeHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        _probe += handler;
        return new Token(() => RemoveProbeHandler(handler));
    }

    /// <summary>Unsubscribes from <c>probe</c>.</summary>
    public void RemoveProbeHandler(Action<object> handler)
    {
        if (handler is not null)
        {
            _probe -= handler;
        }
    }

    /// <summary>Raises <c>probe</c>, which is what a real control would do from its own dispatch.</summary>
    public void RaiseProbe() => _probe?.Invoke(this);

    private sealed class Token : IDisposable
    {
        private Action? _dispose;

        public Token(Action dispose) => _dispose = dispose;

        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}

/// <summary>
/// A control whose <c>mouseMove</c> handler list is its own, so a burst of moves can be raised without
/// a host.
/// </summary>
/// <remarks>
/// The pair is declared with <c>new</c> because <see cref="Control"/> has the same pair for its own
/// dispatch; the derived declaration is also what the generator's event walk finds first, which is the
/// "<c>new</c>-hiding resolves to the most-derived member" rule applied to events rather than
/// properties.
/// </remarks>
public sealed class MoveProbeControl : Control
{
    private Action<object, MouseEventArgs>? _move;

    /// <summary>How many handlers are attached to <c>mouseMove</c>.</summary>
    public int MoveHandlerCount => _move?.GetInvocationList().Length ?? 0;

    /// <summary>Subscribes to <c>mouseMove</c>.</summary>
    public new IDisposable AddMouseMoveHandler(Action<object, MouseEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        _move += handler;
        return new Token(() => RemoveMouseMoveHandler(handler));
    }

    /// <summary>Unsubscribes from <c>mouseMove</c>.</summary>
    public new void RemoveMouseMoveHandler(Action<object, MouseEventArgs> handler)
    {
        if (handler is not null)
        {
            _move -= handler;
        }
    }

    /// <summary>Raises <c>mouseMove</c> at a local position.</summary>
    public void RaiseMove(float x, float y) =>
        _move?.Invoke(this, new MouseEventArgs(new SKPoint(x, y), MouseButtons.None));

    private sealed class Token : IDisposable
    {
        private Action? _dispose;

        public Token(Action dispose) => _dispose = dispose;

        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}

/// <summary>A base control with a property a derived one hides.</summary>
public class ShadowBase : Control
{
    /// <summary>The shadowed property.</summary>
    public string Shadow { get; set; } = "base";
}

/// <summary>A control that redeclares <see cref="ShadowBase.Shadow"/> with <c>new</c>.</summary>
public sealed class ShadowDerived : ShadowBase
{
    /// <summary>The property that hides the base one.</summary>
    public new string Shadow { get; set; } = "derived";
}
