namespace Kolvir;

/// <summary>
/// A container whose painted scroll position can be moved separately from the one it was asked for.
/// </summary>
/// <remarks>
/// <para>
/// A scrolling container has two positions. The one it was asked for - the target - is what
/// <see cref="HorizontalOffset"/> and <see cref="VerticalOffset"/> report. The one its content is
/// painted and hit tested at is what <see cref="DisplayHorizontalOffset"/> and
/// <see cref="DisplayVerticalOffset"/> report. They hold the same value until a handler registered
/// through <see cref="AddScrollRequestedHandler"/> takes the display over, after which
/// <see cref="SetDisplayOffset"/> is what moves the paint. A container nobody has subscribed to
/// behaves exactly as it did before this seam existed, because every scroll sets both.
/// </para>
/// <para>
/// The public offsets deliberately keep reporting the target. Several callers compare the offset
/// before and after a scroll to decide whether they consumed the input - a wheel handler does, and
/// so does <see cref="ScrollAnchor"/> when it asks whether the panel is at its end - and they are
/// asking about the target, not about what the paint happens to show.
/// </para>
/// <para>
/// Every offset here is in the space the container's own <c>ScrollTo</c> and public offset
/// properties already use: the content space its children are laid out in, which a
/// <see cref="Panel"/> divides its own space by its <see cref="Panel.ScaleFactor"/> and
/// <see cref="VirtualList"/> and <see cref="TextBox"/> use unchanged.
/// </para>
/// <para>
/// It is an interface rather than a member on <see cref="Control"/> because most controls cannot
/// scroll at all: a field or a virtual on the base class is paid by every control in every
/// application, while this is retained only by the containers that implement it.
/// </para>
/// </remarks>
public interface IScrollHost
{
    /// <summary>
    /// The causes this container treats as its user scrolling. <see cref="ScrollCause.None"/> when
    /// it has none.
    /// </summary>
    /// <remarks>
    /// It is the whole of the policy core carries, and core attaches none to it: it does not know
    /// what "user scrolling" means for a subscriber, and it never refuses a request on account of
    /// its cause. A panel answers <see cref="ScrollCause.Wheel"/> because the wheel is the only
    /// scroll path it has; a list adds <see cref="ScrollCause.Key"/>; a text box answers
    /// <see cref="ScrollCause.Wheel"/> alone, because every other scroll it makes is the caret's and
    /// is reported as <see cref="ScrollCause.Caret"/>.
    /// </remarks>
    ScrollCause UserScrollCauses { get; }

    /// <summary>The horizontal offset the container was asked for, in content space.</summary>
    float HorizontalOffset { get; }

    /// <summary>The vertical offset the container was asked for, in content space.</summary>
    float VerticalOffset { get; }

    /// <summary>The horizontal offset the content is painted at, in content space.</summary>
    /// <remarks>
    /// It follows <see cref="HorizontalOffset"/> in every path that scrolls, and differs from it
    /// only after <see cref="SetDisplayOffset"/> moved the paint on its own.
    /// </remarks>
    float DisplayHorizontalOffset { get; }

    /// <summary>The vertical offset the content is painted at, in content space.</summary>
    /// <remarks>
    /// It follows <see cref="VerticalOffset"/> in every path that scrolls, and differs from it only
    /// after <see cref="SetDisplayOffset"/> moved the paint on its own.
    /// </remarks>
    float DisplayVerticalOffset { get; }

    /// <summary>
    /// Scrolls to the given offsets and says what prompted it, in content space.
    /// </summary>
    /// <param name="horizontalOffset">The horizontal offset to scroll to, clamped to the scrollable range.</param>
    /// <param name="verticalOffset">The vertical offset to scroll to, clamped to the scrollable range.</param>
    /// <param name="cause">What prompted the scroll.</param>
    /// <remarks>
    /// It is the same call the container's own two-argument <c>ScrollTo</c> makes with
    /// <see cref="ScrollCause.Programmatic"/>, so an application with its own wheel handling gets
    /// exactly the treatment the container's own wheel gets by passing
    /// <see cref="ScrollCause.Wheel"/>. A container may raise a request for any cause, including
    /// <see cref="ScrollCause.Programmatic"/>: that is how a <c>ScrollTo</c> arriving while the
    /// display is held is seen and declined.
    /// </remarks>
    void ScrollTo(float horizontalOffset, float verticalOffset, ScrollCause cause);

    /// <summary>
    /// Moves the position the content is painted and hit tested at, in content space, leaving the
    /// offsets the container was asked for where they are.
    /// </summary>
    /// <param name="horizontalOffset">The horizontal offset to paint at, clamped to the scrollable range.</param>
    /// <param name="verticalOffset">The vertical offset to paint at, clamped to the scrollable range.</param>
    /// <remarks>
    /// This moves the bars with the content and raises the same invalidation and layout
    /// notification a <c>ScrollTo</c> does, so a caller that writes it every frame is doing what one
    /// instant scroll does today. A layout pass clamps the displayed pair into the new range in the
    /// same place it clamps the assigned one.
    /// </remarks>
    void SetDisplayOffset(float horizontalOffset, float verticalOffset);

    /// <summary>
    /// Gives the displayed position back to the container, which snaps it onto the assigned one.
    /// </summary>
    /// <remarks>
    /// It is what a holder calls when it stops - at the end of a motion, when it is told to stop, or
    /// when the host is disposed. After it returns the content is painted at the offset the
    /// container was asked for, and the next scroll moves the paint as an instant scroll always did.
    /// A holder that has nothing to give back pays one flag write and one comparison.
    /// </remarks>
    void ReleaseDisplay();

    /// <summary>
    /// Registers the handler a container raises every scroll to, and which says whether it has taken
    /// the displayed position over.
    /// </summary>
    /// <param name="handler">
    /// The handler, which receives the cause and the assigned target. Returning <c>true</c> takes the
    /// display: the assigned offset has moved, the paint does not, and no layout notification is
    /// raised until <see cref="SetDisplayOffset"/> moves it or <see cref="ReleaseDisplay"/> ends the
    /// hold. Returning <c>false</c> leaves the container behaving as it always did - the paint snaps
    /// to the target - and a decline while the display is held is a cancel, which snaps it in the
    /// same call.
    /// </param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    /// <remarks>
    /// There is one handler, and the last one installed wins. A multi-subscriber delegate would have
    /// no single answer to "did anybody take it", and only one thing should ever be in this position.
    /// </remarks>
    IDisposable AddScrollRequestedHandler(Func<ScrollRequest, bool> handler);

    /// <summary>Removes a handler that <see cref="AddScrollRequestedHandler"/> added.</summary>
    /// <param name="handler">The handler to remove. Removing one that is not installed does nothing.</param>
    void RemoveScrollRequestedHandler(Func<ScrollRequest, bool> handler);
}
