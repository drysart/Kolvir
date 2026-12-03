namespace Kolvir;

/// <summary>
/// A container whose painted scroll position can be moved separately from the one it was asked for.
/// </summary>
/// <remarks>
/// <para>
/// A scrolling container has two positions. The one it was asked for - the target - is what
/// <see cref="HorizontalOffset"/> and <see cref="VerticalOffset"/> report. The one its content is
/// painted and hit tested at is what <see cref="DisplayHorizontalOffset"/> and
/// <see cref="DisplayVerticalOffset"/> report. They hold the same value until something writes the
/// displayed pair through <see cref="SetDisplayOffset"/>: a container that is never written to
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
}
