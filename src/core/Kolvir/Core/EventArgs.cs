using SkiaSharp;

namespace Kolvir;

/// <summary>
/// One routed input event: a key press or release, or a pointer event. It carries the control it
/// was aimed at - the target - and the two independent flags a node on the route sets: whether the
/// event is claimed, and whether the target's own handling is skipped.
/// </summary>
/// <remarks>
/// <para>
/// An event aimed at a control travels a path: the control and its ancestors, root first. A key
/// press or release, and a pointer press, release, move or wheel turn, is offered to each node on
/// it twice: first by <see cref="Control.OnInputCapture"/>, the capture pass, which runs from the
/// root down to the target, then by <see cref="Control.OnInputBubble"/>, the bubble pass, which
/// runs from the target up to the root and dispatches the target's own handling. The target is a
/// node of both passes, and <see cref="IsCapturing"/> tells its two visits apart. Taken together
/// they are what lets a container see an event a descendant received without taking the focus for
/// itself.
/// </para>
/// <para>
/// The two flags are independent of each other. <see cref="Handled"/> says no further node is
/// asked, and at the target it also means "skip the control's own handling";
/// <see cref="DefaultPrevented"/> says only that the target's own handling is skipped and lets the
/// event travel on. A handler that wants to watch an event and let it through leaves both clear.
/// </para>
/// </remarks>
public class InputEventArgs
{
    /// <summary>
    /// The control the event was aimed at, or null for an event delivered straight to a control by
    /// a caller that already decided which control it was for.
    /// </summary>
    /// <remarks>
    /// This is what makes the target's own handling happen inside the bubble pass rather than in a
    /// phase of its own: the default body of <see cref="Control.OnInputBubble"/> dispatches the
    /// legacy virtual only on the node this names.
    /// </remarks>
    public Control? Target { get; internal set; }

    /// <summary>
    /// True during the capture pass, false during the bubble pass, so a control that is the target
    /// can tell its two visits apart.
    /// </summary>
    public bool IsCapturing { get; internal set; }

    /// <summary>
    /// Set to true when the event is dealt with: no further node on the path is asked.
    /// </summary>
    /// <remarks>
    /// At the target, setting this also skips the control's own handling, which is the meaning every
    /// key override in the tree already gives it: an application handler that sets it expects a text
    /// box not to insert the character the application filtered out.
    /// </remarks>
    public bool Handled { get; set; }

    /// <summary>
    /// Set to true when nothing should act on the event, without claiming it: the target's own
    /// handling is skipped and the rest of the path still sees the event.
    /// </summary>
    public bool DefaultPrevented { get; set; }

    /// <summary>No further node on the path is asked.</summary>
    public void StopPropagation() => Handled = true;

    /// <summary>The target's own handling is skipped; the walk carries on.</summary>
    public void PreventDefault() => DefaultPrevented = true;

    /// <summary>
    /// Which input event this is, so the default bubble body knows which legacy virtual to
    /// dispatch at the target.
    /// </summary>
    internal InputEventKind Kind { get; set; }

    /// <summary>
    /// The event as it should be offered to <paramref name="control"/>: this instance when the
    /// payload is not positional, or a copy of a pointer event whose location is expressed in that
    /// control's own coordinates.
    /// </summary>
    /// <remarks>
    /// The route asks every node for its own view of the event, because a pointer position is
    /// relative to the control it is delivered to. The route copies the flags back afterwards, so
    /// the two axes still travel with the event rather than with whoever was handed a copy.
    /// </remarks>
    internal virtual InputEventArgs ForControl(Control control) => this;

    /// <summary>
    /// Carries the flags a node set on its localized copy back to the event being routed, so the
    /// next node and the router see them. A no-op for an event that was not copied.
    /// </summary>
    internal void CopyFlagsFrom(InputEventArgs e)
    {
        if (ReferenceEquals(e, this))
        {
            return;
        }

        Handled = e.Handled;
        DefaultPrevented = e.DefaultPrevented;
    }
}

/// <summary>Which legacy input virtual an event reaches at the target.</summary>
internal enum InputEventKind
{
    /// <summary>A kind the bubble body does not dispatch; the default value.</summary>
    None = 0,

    /// <summary>A key going down, which reaches <see cref="Control.OnKeyDown"/> at the target.</summary>
    KeyPress,

    /// <summary>A key coming up, which reaches <see cref="Control.OnKeyUp"/> at the target.</summary>
    KeyRelease,

    /// <summary>
    /// A pointer button going down, which reaches <see cref="Control.OnMouseDown"/> at the target.
    /// </summary>
    PointerPress,

    /// <summary>
    /// A pointer button coming up, which reaches <see cref="Control.OnMouseUp"/> at the target.
    /// </summary>
    PointerRelease,

    /// <summary>
    /// A pointer moving, which reaches <see cref="Control.OnMouseMove"/> at the target.
    /// </summary>
    PointerMove,

    /// <summary>
    /// A wheel turn, which reaches <see cref="Control.OnMouseWheel"/> at the target.
    /// </summary>
    PointerWheel,
}

/// <summary>
/// Event data for a mouse or pointer event over a control: a move, a button press or release, a
/// click or double click, pointer enter or leave, or a wheel turn. <see cref="Location"/> is in the
/// receiving control's own coordinates, so a handler can test it against that control's bounds.
/// </summary>
/// <remarks>
/// Every pointer event travels the same two passes as a key, so <see cref="InputEventArgs.Handled"/>
/// stops the event at the node that set it: a wheel turn is offered to the control under the
/// pointer and then to the containers above it until one claims it, and a press or a move that a
/// container claims is not seen by the nodes above it either.
/// </remarks>
public class MouseEventArgs : InputEventArgs
{
    /// <summary>Creates the event data for one pointer event.</summary>
    /// <param name="location">Mouse position in the receiving control's coordinate space.</param>
    /// <param name="button">
    /// The button the event is about, or <see cref="MouseButtons.None"/> for a move or a wheel turn.
    /// </param>
    /// <param name="modifiers">Modifier keys held when the event happened.</param>
    /// <param name="clickCount">
    /// How many consecutive clicks the press or release represents: 1 for a single click, 2 for a
    /// double click, and so on.
    /// </param>
    /// <param name="delta">
    /// How far a wheel turn scrolls, in logical pixels; zero for an event that is not a wheel turn.
    /// </param>
    /// <param name="buttons">
    /// The set of buttons held down at the time of the event. When omitted, a button event reports
    /// its own <paramref name="button"/> as held and every other event reports none.
    /// </param>
    public MouseEventArgs(
        SKPoint location,
        MouseButtons button = MouseButtons.None,
        Modifiers modifiers = Modifiers.None,
        int clickCount = 1,
        float delta = 0f,
        MouseButtons? buttons = null)
    {
        Location = location;
        Button = button;
        Buttons = buttons ?? button;
        Modifiers = modifiers;
        ClickCount = clickCount;
        Delta = delta;
    }

    /// <summary>Mouse position in the receiving control's coordinate space.</summary>
    public SKPoint Location { get; }

    /// <summary>
    /// The button the event is about: the one pressed, released or clicked. It is
    /// <see cref="MouseButtons.None"/> for a move, a wheel turn, hover enter/leave, or a keyboard
    /// activation.
    /// </summary>
    public MouseButtons Button { get; }

    /// <summary>
    /// The set of mouse buttons held down when the event happened, as a bitmask. For a press this
    /// includes the pressed button; for a release it excludes the released button.
    /// </summary>
    public MouseButtons Buttons { get; }

    /// <summary>Modifier keys held when the event happened.</summary>
    public Modifiers Modifiers { get; }

    /// <summary>
    /// How many consecutive clicks the press or release represents, counting from 1: 2 is the
    /// second press of a double click. Zero on a release says its gesture was not a click at all -
    /// a drag, or a release on a control other than the one pressed - so a control that acts on a
    /// click tests for a count of at least one rather than for the release alone.
    /// </summary>
    public int ClickCount { get; }

    /// <summary>
    /// How far a wheel turn scrolls, in logical pixels, with a positive value scrolling toward the
    /// start of the content (up or left). Always zero for an event that is not a wheel turn.
    /// </summary>
    /// <remarks>
    /// A wheel reports whole detents and a touchpad reports fractions of one, so the value is
    /// fractional rather than a count of anything.
    /// </remarks>
    public float Delta { get; }

    /// <summary>
    /// The pointer position in the host's coordinates, which is the space the platform reports the
    /// pointer in. Only an event the host is routing carries one.
    /// </summary>
    public SKPoint HostLocation { get; internal init; }

    /// <inheritdoc/>
    internal override InputEventArgs ForControl(Control control)
    {
        if (ReferenceEquals(control, Target))
        {
            return this;
        }

        var local = control.HostToClient(HostLocation);

        // A node whose own space is the one the event already carries - the root of a tree whose
        // containers sit at the origin, which is the common case - needs no copy at all.
        if (local == Location)
        {
            return this;
        }

        return new MouseEventArgs(
            local,
            Button,
            Modifiers,
            ClickCount,
            Delta,
            Buttons)
        {
            Target = Target,
            Kind = Kind,
            IsCapturing = IsCapturing,
            Handled = Handled,
            DefaultPrevented = DefaultPrevented,
            HostLocation = HostLocation,
        };
    }
}

/// <summary>
/// Event data for a key press or release. <see cref="Key"/> is a platform-neutral identifier, so a
/// handler does not have to know Win32 virtual-key or macOS key codes.
/// </summary>
/// <remarks>
/// <see cref="InputEventArgs.Handled"/> is the flag a handler sets to have the control leave the key
/// alone: at the target a control runs its handlers first and skips its own handling when it is set,
/// and the host then reports the key to the platform as consumed rather than letting the platform
/// act on it too. A key release runs its handlers as well; the flag still ends the bubble pass there,
/// but a release is not reported to the platform.
/// <para>
/// A held key arrives as a stream of presses, and <see cref="IsRepeat"/> says which of them are the
/// platform repeating itself rather than the user pressing again. Repeats travel the chain exactly
/// like a fresh press, so a handler that ignores them and one that acts on them are both one
/// expression; deciding what a repeat means is the control's, not the router's.
/// </para>
/// </remarks>
public class KeyEventArgs : InputEventArgs
{
    /// <summary>Creates the event data for one key event.</summary>
    /// <param name="key">The key that was pressed or released.</param>
    /// <param name="modifiers">Modifier keys held when the event happened.</param>
    /// <param name="isRepeat">
    /// True when this is the platform repeating a key that is already held, rather than the user
    /// pressing it again. A release is never a repeat.
    /// </param>
    public KeyEventArgs(Key key, Modifiers modifiers = Modifiers.None, bool isRepeat = false)
    {
        Key = key;
        Modifiers = modifiers;
        IsRepeat = isRepeat;
    }

    /// <summary>The key that was pressed or released.</summary>
    public Key Key { get; }

    /// <summary>Modifier keys held when the event happened.</summary>
    public Modifiers Modifiers { get; }

    /// <summary>
    /// True when the platform repeated a key that was already down: the second and later presses of a
    /// held key. False for the first press and for every release.
    /// </summary>
    /// <remarks>
    /// The routing layer does not derive this - it is read from the platform, or synthesised where the
    /// platform keeps no such flag - and it does not filter on it: a repeat is an ordinary event on
    /// both passes. A control that acts on press, such as a <see cref="Button"/> that presses on
    /// key-down and clicks on key-up, is what decides whether a repeat is another press.
    /// </remarks>
    public bool IsRepeat { get; }
}

/// <summary>
/// Event data for text a platform produced from typing. The text can be more than one character,
/// because an input method commits a whole syllable or word at a time, so a handler inserts the
/// string rather than a single character.
/// </summary>
public class TextInputEventArgs
{
    /// <summary>Creates the event data for one piece of typed text.</summary>
    /// <param name="text">The text to insert.</param>
    public TextInputEventArgs(string text) => Text = text;

    /// <summary>The text to insert. It may span more than one character.</summary>
    public string Text { get; }

    /// <summary>
    /// Set to true in a handler to make the control leave the text alone: a control runs its
    /// handlers first and skips its own insertion when this is set, which is how a field filters
    /// input. A control that inspects the text itself, such as a numeric field, sets it for the
    /// same reason.
    /// </summary>
    public bool Handled { get; set; }
}
