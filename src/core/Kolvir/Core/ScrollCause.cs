namespace Kolvir;

/// <summary>
/// What prompted a scroll. Every scroll a container makes carries one, and a container that
/// implements <see cref="IScrollHost"/> declares which of them it treats as its user scrolling.
/// </summary>
/// <remarks>
/// <para>
/// Core attaches no policy to any of these values. It reports what happened and leaves the question
/// of what should be done with the answer to whoever subscribed through
/// <see cref="IScrollHost.AddScrollRequestedHandler(Func{ScrollRequest, bool})"/>; it never refuses a
/// request on account of its cause.
/// </para>
/// <para>
/// They are flags rather than a single value because a container's declaration is a set: a list
/// says its wheel and its keys are its user scrolling, and that is one <see cref="ScrollCause"/>
/// value rather than two facts a reader has to combine.
/// </para>
/// </remarks>
[Flags]
public enum ScrollCause
{
    /// <summary>Nothing scrolled, or a container that is not a scroll host.</summary>
    None = 0,

    /// <summary>An application call: the default of every two-argument <c>ScrollTo</c>.</summary>
    Programmatic = 1,

    /// <summary>Mouse-wheel scrolling.</summary>
    Wheel = 2,

    /// <summary>A key that scrolls the view as a view, such as an arrow moving a list's lead row.</summary>
    Key = 4,

    /// <summary>
    /// A scroll that exists to keep a caret or a selection on screen. A text box's keyboard
    /// scrolling is one of these, which is why its own declaration excludes <see cref="Key"/>: the
    /// key moved the caret, and the view followed it.
    /// </summary>
    Caret = 8,

    /// <summary>The user dragging a scrollbar's thumb.</summary>
    Thumb = 16,

    /// <summary>
    /// A caller that asked for the movement itself. Containers never produce it; it is the cause an
    /// application passes when the movement <em>is</em> the request rather than a consequence of
    /// some other input.
    /// </summary>
    Explicit = 32,
}
