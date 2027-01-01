using SkiaSharp;

namespace Kolvir;

/// <summary>
/// A container control that hosts child <see cref="Control"/> instances.
/// Children can be docked or positioned absolutely; docked children are arranged
/// first (in reverse z-order, matching WinForms), then remaining space is left for
/// absolutely positioned children. A child a subclass excludes through
/// <see cref="ExcludedFromLayout"/> stays parented here - events from it still bubble
/// through the panel - but takes no part in the panel's layout, painting or hit testing
/// of its body, because its owner arranges and paints it itself.
/// </summary>
/// <remarks>
/// <para>
/// The panel brings no look of its own: it paints no background, draws no border and reserves no
/// padding unless <see cref="Control.BackColor"/>, <see cref="Control.Border"/> and
/// <see cref="Control.Padding"/> say otherwise. A card is those assigned -
/// <see cref="ThemeColor.Surface"/>, <c>SimpleBorder.Thin.WithCornerRadius(8f)</c> and an 8 px
/// padding - which keeps the choice of how a container looks with the code that wants it. A class
/// that wants a padding of its own sets it in its own constructor, the way
/// <see cref="GroupBox"/> and <see cref="TabPage"/> do.
/// </para>
/// <para>
/// The frame and padding inset every child, not only the docked ones: a freely positioned child's
/// <see cref="Control.Left"/> and <see cref="Control.Top"/> are measured from the content origin, so
/// a child at zero sits one border and one padding inside the panel's client edge.
/// </para>
/// <para>
/// Each axis can scroll independently through <see cref="HorizontalScroll"/> and
/// <see cref="VerticalScroll"/>. A visible scrollbar takes a gutter out of the client area
/// (classic, non-overlay style) and the remaining <see cref="ViewportRect"/> clips the children.
/// </para>
/// <para>
/// Only children whose <see cref="Control.Dock"/> is <see cref="DockStyle.None"/> contribute
/// to <see cref="ScrollExtent"/>; docked children stay pinned to the viewport and never scroll.
/// Content is measured from the top-left of the viewport, so children positioned to the left of
/// or above it are clipped rather than scrolled to.
/// </para>
/// </remarks>
public class Panel : Control, IScrollHost, IHasScrollbarTheme
{
    private const float ScrollEpsilon = 0.5f;

    private readonly ScrollBars _scroll;
    private readonly List<DockedChild> _docked = [];
    private bool _layingOut;
    private float _scaleFactor = 1f;

    private Action<object>? _scrolled;
    private Action<object>? _scrollGeometryChanged;
    private float _reportedHorizontalOffset;
    private float _reportedVerticalOffset;
    private float _reportedDisplayHorizontalOffset;
    private float _reportedDisplayVerticalOffset;

    // The theme assigned here, and what the ancestors answered for it. A panel owns bars, so it holds
    // the state itself rather than the helper doing it: the helper's bars read it back through this
    // control, which is what keeps the walk going up and never back down into the helper.
    private ScrollbarThemeState _scrollbarTheme = ScrollbarThemeState.Inherited;

    /// <summary>A docked child, and where it sits in the declaration order.</summary>
    /// <remarks>
    /// The order is what a container needs to merge the docked children with an ordered run of
    /// other children without disturbing the order they paint in.
    /// </remarks>
    protected readonly struct DockedChild
    {
        /// <summary>Remembers that <paramref name="control"/> was docked at <paramref name="order"/>.</summary>
        /// <param name="control">The docked child.</param>
        /// <param name="order">Its index in the container's child list at the time it was arranged.</param>
        public DockedChild(Control control, int order)
        {
            Control = control;
            Order = order;
        }

        /// <summary>The docked child.</summary>
        public Control Control { get; }

        /// <summary>Where the child sits in the declaration order the container's children are kept in.</summary>
        public int Order { get; }
    }

    /// <summary>
    /// Creates a panel with no children, no scrolling and no padding.
    /// </summary>
    public Panel()
    {
        _scroll = new ScrollBars(this)
        {
            OffsetsChanged = NotifyScrollGeometryChangedAfterMovement,
        };
    }

    /// <summary>
    /// The multiplier applied to the effective scale factor of the subtree under this panel.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is a <b>multiplier on the effective scale of the subtree</b>, not an absolute device
    /// scale: it is not the logical-to-physical pixel ratio that <see cref="Window.ScaleFactor"/>
    /// and <see cref="IWindowBackend.ScaleFactor"/> report. Multipliers compose down the tree,
    /// so a panel at 2.0 inside a panel at 0.5 behaves exactly as an unzoomed one.
    /// </para>
    /// <para>
    /// The default, 1.0, leaves the panel exactly as it was. At 2.0 the logical space the children
    /// are measured and arranged in is halved, and they are painted at twice the size; a docked
    /// <see cref="DockStyle.Fill"/> child still fills the panel, while the fixed metrics inside it
    /// - fonts, paddings, a 20 px button - double on screen. At 0.5 the space doubles and the
    /// children are painted at half size.
    /// </para>
    /// <para>
    /// The panel's own chrome does not zoom: its border, padding, corner radius and scrollbars keep
    /// their size, and only the subtree is affected. The value must be finite and greater than zero.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The value is not finite, or is zero or negative.
    /// </exception>
    public float ScaleFactor
    {
        get => _scaleFactor;
        set
        {
            if (float.IsNaN(value) || float.IsInfinity(value) || value <= 0f)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    "The scale factor must be a finite, positive number.");
            }

            if (_scaleFactor == value)
            {
                return;
            }

            _scaleFactor = value;
            PerformLayout();
            Invalidate();
            NotifyScrolledIfChanged();
        }
    }

    /// <summary>How the horizontal axis scrolls. Defaults to <see cref="ScrollStyle.None"/>.</summary>
    public ScrollStyle HorizontalScroll
    {
        get => _scroll.Horizontal;
        set => _scroll.Horizontal = value;
    }

    /// <summary>How the vertical axis scrolls. Defaults to <see cref="ScrollStyle.None"/>.</summary>
    public ScrollStyle VerticalScroll
    {
        get => _scroll.Vertical;
        set => _scroll.Vertical = value;
    }

    /// <summary>The thickness reserved for a visible scrollbar, in device independent pixels.</summary>
    public float ScrollBarThickness
    {
        get => _scroll.Thickness;
        set => _scroll.Thickness = value;
    }

    /// <summary>
    /// The theme the panel's scrollbars paint with, or <see cref="PropertyValue.Inherited"/> to take
    /// the nearest ancestor's. Defaults to <see cref="PropertyValue.Inherited"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It applies to a bar that already exists and to one the panel creates when its content starts
    /// to overflow, because a bar reads what its container paints with when it paints rather than
    /// being handed a copy when it is made - so the appearance does not depend on whether the content
    /// happened to be scrollable when the property was assigned.
    /// </para>
    /// <para>
    /// An assignment here answers for every scrollbar below the panel as well, and
    /// <see cref="EffectiveScrollbarTheme"/> is what this panel itself resolved.
    /// </para>
    /// </remarks>
    public Union<ScrollbarTheme, InheritedValue> ScrollbarTheme
    {
        get => _scrollbarTheme.Assigned;
        set
        {
            if (_scrollbarTheme.Assigned.Equals(value))
            {
                return;
            }

            _scrollbarTheme.Assigned = value;
            InvalidateAppearanceTree();
        }
    }

    /// <summary>
    /// The theme this panel's scrollbars paint with: its own, else the nearest ancestor's, else the
    /// window's, else <see cref="Kolvir.ScrollbarTheme.Default"/>.
    /// </summary>
    /// <remarks>
    /// What the parent chain answered is cached until an ancestor's assignment or a new parent drops
    /// it, so a bar asking on every paint costs a field read.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// <see cref="Kolvir.ScrollbarTheme"/> was assigned <c>default</c>, so it holds no case.
    /// </exception>
    public ScrollbarTheme EffectiveScrollbarTheme => _scrollbarTheme.Resolve(this);

    /// <summary>
    /// A theme decides the bars' geometry too - <see cref="Kolvir.ScrollbarTheme.ShowArrows"/> moves the
    /// track - so the bars are told the chain may have changed as well as this control's own cache
    /// being dropped.
    /// </summary>
    protected override void OnAppearanceChanged()
    {
        _scrollbarTheme.Forget();
        _scroll.RefreshThemes();
    }

    /// <summary>The horizontal scrollbar, or null until the panel first needs one.</summary>
    public ScrollBar? HorizontalScrollBar => _scroll.HorizontalBar;

    /// <summary>The vertical scrollbar, or null until the panel first needs one.</summary>
    public ScrollBar? VerticalScrollBar => _scroll.VerticalBar;

    /// <summary>
    /// The current horizontal scroll offset, in the content space the children are laid out in
    /// (the panel's scrolled space divided by <see cref="ScaleFactor"/>). Zero when not scrolled.
    /// </summary>
    public float HorizontalOffset => ToContentSpace(_scroll.HorizontalOffset);

    /// <summary>
    /// The current vertical scroll offset, in the content space the children are laid out in
    /// (the panel's scrolled space divided by <see cref="ScaleFactor"/>). Zero when not scrolled.
    /// </summary>
    public float VerticalOffset => ToContentSpace(_scroll.VerticalOffset);

    /// <summary>
    /// The horizontal offset the children are painted at, in the same content space
    /// <see cref="HorizontalOffset"/> uses. It follows that offset unless something moved the paint
    /// on its own.
    /// </summary>
    public float DisplayHorizontalOffset => ToContentSpace(_scroll.DisplayHorizontalOffset);

    /// <summary>
    /// The vertical offset the children are painted at, in the same content space
    /// <see cref="VerticalOffset"/> uses. It follows that offset unless something moved the paint
    /// on its own.
    /// </summary>
    public float DisplayVerticalOffset => ToContentSpace(_scroll.DisplayVerticalOffset);

    /// <summary>
    /// The total size of the scrollable content, in the same content space the children are laid
    /// out in. Never smaller than the content area.
    /// </summary>
    public SKSize ScrollExtent
    {
        get
        {
            var extent = _scroll.Extent;
            return _scaleFactor == 1f
                ? extent
                : new SKSize(extent.Width / _scaleFactor, extent.Height / _scaleFactor);
        }
    }

    /// <summary>The client area left over once the visible scrollbars are accounted for.</summary>
    public SKRect ViewportRect => _scroll.Viewport;

    /// <summary>The maximum horizontal scroll offset, in the content space the children are laid out in.</summary>
    public float HorizontalScrollRange => MaxHorizontalOffset;

    /// <summary>The maximum vertical scroll offset, in the content space the children are laid out in.</summary>
    public float VerticalScrollRange => MaxVerticalOffset;

    /// <summary>
    /// The part of the scrolled content currently visible through the viewport, in the content
    /// coordinate space the children are laid out in.
    /// </summary>
    /// <remarks>
    /// The rectangle uses the displayed offsets, so it describes what is painted now, including
    /// <see cref="ScaleFactor"/>, the frame, padding and the scrollbar gutters. It is empty before
    /// the panel has been laid out.
    /// </remarks>
    public SKRect VisibleContentRect => GetVisibleContentRect(DisplayHorizontalOffset, DisplayVerticalOffset);

    /// <summary>
    /// The part of the scrolled content that would be visible through the viewport at the given
    /// offsets, in the content coordinate space the children are laid out in.
    /// </summary>
    /// <param name="horizontalOffset">The horizontal offset, in content space.</param>
    /// <param name="verticalOffset">The vertical offset, in content space.</param>
    /// <remarks>
    /// The result is in the same space as a child's arranged bounds and a <see cref="StackPanel"/>'s
    /// layout slots. Passing <see cref="HorizontalOffset"/> and <see cref="VerticalOffset"/> asks
    /// where the viewport would be at the assigned target without waiting for a displayed motion to
    /// arrive there.
    /// </remarks>
    public SKRect GetVisibleContentRect(float horizontalOffset, float verticalOffset)
    {
        var viewport = _scroll.Viewport;

        if (_scaleFactor == 1f)
        {
            return new SKRect(
                viewport.Left + horizontalOffset,
                viewport.Top + verticalOffset,
                viewport.Right + horizontalOffset,
                viewport.Bottom + verticalOffset);
        }

        return new SKRect(
            viewport.Left / _scaleFactor + horizontalOffset,
            viewport.Top / _scaleFactor + verticalOffset,
            viewport.Right / _scaleFactor + horizontalOffset,
            viewport.Bottom / _scaleFactor + verticalOffset);
    }

    /// <summary>
    /// The size of the area the scrolled content is shown through: the client area with the padding
    /// and any visible scrollbar taken out, in the same content space the children are laid out in.
    /// </summary>
    /// <remarks>
    /// This is what <see cref="ScrollExtent"/> is compared against. The scrollable range on an axis
    /// is the extent less this, never less than zero, which is how an anchor finds the end to pin
    /// to: <c>MathF.Max(0f, ScrollExtent.Height - ClientSize.Height)</c>.
    /// </remarks>
    public SKSize ClientSize
    {
        get
        {
            var area = _scroll.ContentArea;
            return _scaleFactor == 1f
                ? area.Size
                : new SKSize(area.Width / _scaleFactor, area.Height / _scaleFactor);
        }
    }

    /// <summary>
    /// What holds the scroll position still when the content is arranged again. Null, the default,
    /// keeps the offset the panel already had and clamps it into the new range.
    /// </summary>
    /// <remarks>
    /// The anchor is asked on every layout, not only when the panel's own size changed, which is
    /// what makes a panel that is pinned to its end stay there as content arrives. Assigning it
    /// takes effect at the next layout; nothing re-arranges on the assignment.
    /// </remarks>
    public ScrollAnchor? ScrollAnchor { get; set; }

    /// <summary>True when there is more content below the viewport.</summary>
    public bool CanScrollVertically => _scroll.CanScrollVertically;

    /// <summary>True when there is more content to the right of the viewport.</summary>
    public bool CanScrollHorizontally => _scroll.CanScrollHorizontally;

    private SKRect ContentArea => _scroll.ContentArea;

    private float MaxHorizontalOffset => ToContentSpace(_scroll.MaxHorizontalOffset);

    private float MaxVerticalOffset => ToContentSpace(_scroll.MaxVerticalOffset);

    /// <summary>The zoom this panel applies to its children. Not the device pixel ratio.</summary>
    protected internal override float ChildScaleMultiplier => _scaleFactor;

    /// <summary>
    /// An auto-sized panel is as large as the children it holds: the extent they occupy from its
    /// content origin, not the sum of their sizes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A panel without a flow arranges its children where they asked to be, so its size is the extent
    /// they occupy, not the sum of their sizes. Two children at the same <see cref="Control.Top"/> are
    /// drawn on top of each other, and adding their heights would report room the panel never fills -
    /// which is what made an auto-sized panel holding a gauge and a caption over its corner measure
    /// taller than the gauge it draws. The other direction is the same error: two children at different
    /// offsets are further apart than their sizes added up.
    /// </para>
    /// <para>
    /// A child's position is the request it made - <see cref="Control.Left"/> and
    /// <see cref="Control.Top"/> - never <see cref="Control.Bounds"/>, which is this panel's answer to
    /// the last pass and can only ever grow. Its size is the number of pixels it asked for, or, when it
    /// asked for <c>auto</c> - the request a measurement answers - or a share, the size it measures at.
    /// </para>
    /// <para>
    /// A percentage or <c>auto</c> offset cannot be resolved before the layout that resolves it. A
    /// share is resolved against the room the children are offered, because that is the closest thing
    /// to the basis the arrange pass resolves it against, and only while that room is finite - an
    /// unbounded basis answers nothing. <c>auto</c> contributes zero, which is exactly where the layout
    /// pass puts it.
    /// </para>
    /// <para>
    /// A docked child other than <see cref="DockStyle.Fill"/> takes an edge of the same content area
    /// and the docking pass stacks them, so docked sizes still add up the way they always have. A
    /// <see cref="DockStyle.Fill"/> child takes the box the panel has left, so it cannot say how big
    /// that box is and contributes nothing - unless the child is <see cref="Control.AutoSize"/>, which
    /// is that child asking to be its own content. A child sized to its content does have an answer,
    /// and the panel has to hold it or clip it: that is what an AutoSize row holding such a panel
    /// measured, which was nothing at all.
    /// </para>
    /// <para>
    /// The children are measured in their own, zoomed space: the room they are offered is this
    /// panel's content space divided by <see cref="ScaleFactor"/>, and what they ask for is turned
    /// back into panel space on the way out. A scrollbar that is always visible adds its unzoomed
    /// thickness on the axis it occupies.
    /// </para>
    /// </remarks>
    protected override SKSize MeasureContent(SKSize availableSize)
    {
        var scale = _scaleFactor;

        // The children are measured in their own, zoomed space, so the room they are offered is
        // the panel's content space divided by the multiplier, and what they ask for is turned
        // back into panel space on the way out. Without both halves an autosized zoomed panel
        // collapses to a fraction of its content.
        var childSpace = scale == 1f
            ? availableSize
            : new SKSize(availableSize.Width / scale, availableSize.Height / scale);

        // The free children's rectangles, unioned from the content origin, and the space the docked
        // ones take along the edges they claim.
        float freeWidth = 0f;
        float freeHeight = 0f;
        float dockWidth = 0f;
        float dockHeight = 0f;

        // A Fill child is whatever the panel leaves, so it asks for nothing - unless it is AutoSize,
        // which is the child asking to be its own content: then its measurement is what the panel has
        // to hold. WinForms' layout engine resolves the same circle the same way, contributing a
        // filled child's preferred size and only when that child is AutoSize.
        foreach (var child in Controls)
        {
            if (!child.Visible || (child.Dock == DockStyle.Fill && !child.AutoSize) || ExcludedFromLayout(child))
            {
                continue;
            }

            // Only a number of pixels is a size of the child's own: it is drawn at that size, so that
            // is what the panel has to hold. Each axis is answered on its own, so a child given a
            // width and nothing else is as wide as it asked and as tall as it measures, and a child
            // that asked for auto or a share is answered by the measurement.
            bool ownWidth = child.SizeOwnsAxis(vertical: false);
            bool ownHeight = child.SizeOwnsAxis(vertical: true);

            var measured = ownWidth && ownHeight ? SKSize.Empty : child.Measure(childSpace);
            var childSize = new SKSize(
                ownWidth ? child.Width.Value : measured.Width,
                ownHeight ? child.Height.Value : measured.Height);

            if (child.Dock != DockStyle.None)
            {
                // Docked children are pinned to an edge of this content area rather than placed by an
                // offset, and the docking pass stacks them, so their sizes add along the axis they
                // consume. That is the arrangement, not a flow of free children.
                dockWidth = MathF.Max(dockWidth, childSize.Width + child.Margin.Horizontal);
                dockHeight += childSize.Height + child.Margin.Vertical;
                continue;
            }

            // A pixel offset is the caller's request relative to the content origin, not the
            // arranged bounds - those carry the panel's padding too, and reading them back here
            // would count the padding twice. A percentage or auto is still a request the layout
            // answers, so it is resolved against the room offered as before.
            float left = child.Left.IsAbsolute
                ? child.RequestedLocation.X
                : OffsetOf(child.Left, childSpace.Width);
            float top = child.Top.IsAbsolute
                ? child.RequestedLocation.Y
                : OffsetOf(child.Top, childSpace.Height);

            freeWidth = MathF.Max(freeWidth, left + childSize.Width + child.Margin.Right);
            freeHeight = MathF.Max(freeHeight, top + childSize.Height + child.Margin.Bottom);
        }

        float width = MathF.Max(freeWidth, dockWidth);
        float height = freeHeight + dockHeight;

        if (scale != 1f)
        {
            width *= scale;
            height *= scale;
        }

        // The bars belong to the panel, not the subtree, so their thickness is never zoomed.
        if (VerticalScroll == ScrollStyle.Always)
        {
            width += ScrollBarThickness;
        }

        if (HorizontalScroll == ScrollStyle.Always)
        {
            height += ScrollBarThickness;
        }

        return new SKSize(width, height);
    }

    /// <summary>
    /// The distance an offset request puts a child from the content origin, for a measurement.
    /// </summary>
    /// <param name="request">The <see cref="Control.Left"/> or <see cref="Control.Top"/> request.</param>
    /// <param name="basis">The room the children are offered along that axis.</param>
    /// <remarks>
    /// <c>auto</c> is the start of the content area, which is where the layout pass puts it, so it
    /// contributes nothing. A share is resolved against the room the children are offered, the same
    /// way the arrange pass resolves it against the area it arranged them in - but only while that
    /// room is finite, because a share of an unbounded basis is not a number to add to anything.
    /// </remarks>
    private static float OffsetOf(ControlLength request, float basis) =>
        request.IsAbsolute
            ? request.Value
            : request.IsPercent && float.IsFinite(basis)
                ? basis * request.Value / 100f
                : 0f;

    /// <summary>Arranges the docked children and then the scrollable content.</summary>
    protected override void OnLayout()
    {
        if (_layingOut)
        {
            return;
        }

        _layingOut = true;
        try
        {
            LayoutCore();
        }
        finally
        {
            _layingOut = false;
        }

        NotifyScrolledIfChanged();
        OnScrollGeometryChanged();
    }

    /// <summary>
    /// Scrolls so that <paramref name="control"/> is inside the viewport. Offsets are clamped to
    /// the scrollable range. Docked children are pinned and are ignored.
    /// </summary>
    public void ScrollControlIntoView(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);

        if (control.Dock != DockStyle.None)
        {
            return;
        }

        // Child bounds and margins are in the content space; the scroll helper works in the panel
        // space the bars live in, so the rectangle is zoomed on the way in.
        _scroll.ScrollRectIntoView(ToPanelSpace(Geometry.Inflate(control.Bounds, control.Margin)));
    }

    /// <summary>Scrolls to the given offsets, given in the content space the children use.</summary>
    public void ScrollTo(float horizontalOffset, float verticalOffset) =>
        ScrollTo(horizontalOffset, verticalOffset, ScrollCause.Programmatic);

    /// <summary>Scrolls to the given offsets, given in the content space the children use, and says why.</summary>
    /// <param name="horizontalOffset">The horizontal offset to scroll to, in content space.</param>
    /// <param name="verticalOffset">The vertical offset to scroll to, in content space.</param>
    /// <param name="cause">What prompted the scroll.</param>
    /// <remarks>
    /// <see cref="ScrollCause.Wheel"/> is the one to pass from an application's own wheel handling:
    /// it gets the glide this panel's own wheel gets, without a second API to learn.
    /// </remarks>
    public void ScrollTo(float horizontalOffset, float verticalOffset, ScrollCause cause) =>
        _scroll.ScrollTo(ToPanelSpace(horizontalOffset), ToPanelSpace(verticalOffset), cause);

    /// <summary>Scrolls by a relative amount, given in the content space the children use.</summary>
    public void ScrollBy(float horizontalDelta, float verticalDelta) =>
        _scroll.ScrollBy(ToPanelSpace(horizontalDelta), ToPanelSpace(verticalDelta));

    /// <summary>Scrolls by a relative amount, given in the content space the children use, and says why.</summary>
    /// <param name="horizontalDelta">The horizontal distance to move by, in content space.</param>
    /// <param name="verticalDelta">The vertical distance to move by, in content space.</param>
    /// <param name="cause">What prompted the scroll.</param>
    private void ScrollBy(float horizontalDelta, float verticalDelta, ScrollCause cause) =>
        _scroll.ScrollBy(ToPanelSpace(horizontalDelta), ToPanelSpace(verticalDelta), cause);

    /// <summary>
    /// Moves the position the children are painted and hit tested at, in the content space they are
    /// laid out in, leaving <see cref="HorizontalOffset"/> and <see cref="VerticalOffset"/> where
    /// they are.
    /// </summary>
    /// <param name="horizontalOffset">The horizontal offset to paint at, clamped to the scrollable range.</param>
    /// <param name="verticalOffset">The vertical offset to paint at, clamped to the scrollable range.</param>
    /// <remarks>
    /// The scroll helper works in the panel's own space, so the pair is zoomed on the way in exactly
    /// as <see cref="ScrollTo(float, float)"/> zooms it: the conversion stays at this boundary rather
    /// than inside the helper, which also serves containers that never zoom.
    /// </remarks>
    public void SetDisplayOffset(float horizontalOffset, float verticalOffset) =>
        _scroll.SetDisplayOffset(ToPanelSpace(horizontalOffset), ToPanelSpace(verticalOffset));

    /// <summary>
    /// The wheel is the only scroll path a panel has, so it is the only cause it claims as its user
    /// scrolling. Its keyboard-less state is a decision about the control rather than an omission,
    /// and a panel that gains one later adds <see cref="ScrollCause.Key"/> here.
    /// </summary>
    public ScrollCause UserScrollCauses => ScrollCause.Wheel;

    /// <summary>
    /// Gives the displayed position back to the panel, which snaps the children onto the offset the
    /// panel was asked for.
    /// </summary>
    public void ReleaseDisplay() => _scroll.ReleaseDisplay();

    /// <summary>
    /// Registers the handler every scroll this panel makes is raised to, which returns true when it
    /// has taken the displayed position over.
    /// </summary>
    /// <param name="handler">The handler. There is one, and the last one installed wins.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddScrollRequestedHandler(Func<ScrollRequest, bool> handler) =>
        _scroll.AddScrollRequestedHandler(handler);

    /// <summary>Removes a handler that <see cref="AddScrollRequestedHandler"/> added.</summary>
    /// <param name="handler">The handler to remove.</param>
    public void RemoveScrollRequestedHandler(Func<ScrollRequest, bool> handler) =>
        _scroll.RemoveScrollRequestedHandler(handler);

    /// <summary>
    /// Adds a handler that runs whenever <see cref="HorizontalOffset"/>,
    /// <see cref="VerticalOffset"/>, <see cref="DisplayHorizontalOffset"/> or
    /// <see cref="DisplayVerticalOffset"/> changes.
    /// </summary>
    /// <param name="handler">The handler, which receives the panel.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    /// <remarks>
    /// <para>
    /// The event is raised once for a change that moves more than one of the properties together -
    /// a snap moves both the assigned and the displayed pair - and after the new values have been
    /// applied to the paint and the bars. A displayed motion raises it for each frame that moves the
    /// displayed pair, while a taken hand-over raises it as soon as the assigned pair changes.
    /// </para>
    /// <para>
    /// Clamping during a layout pass that moves an offset raises it once the pass completes, with
    /// the offsets the pass settled on. Handlers run in the order they were added.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    public IDisposable AddScrolledHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _scrolled += handler;
        return new HandlerToken<Action<object>>(RemoveScrolledHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddScrolledHandler"/> added.</summary>
    /// <param name="handler">The handler to remove.</param>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    public void RemoveScrolledHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _scrolled -= handler;
    }

    /// <summary>
    /// Adds a handler that runs after a layout pass settles or a scroll changes the panel's scroll
    /// geometry.
    /// </summary>
    /// <param name="handler">The handler, which receives the panel.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    /// <remarks>
    /// <para>
    /// This is the notification for callers that need to know the viewport or content geometry may
    /// have changed, not only an offset. It runs after the panel has arranged its content, restored
    /// or clamped its offsets and refreshed scrollbar visibility, and after a layout has repaired
    /// its arranged band. A non-layout scroll reports after the new displayed offset and bars are in
    /// place, including each frame of a displayed motion, and before any band-repair layout that
    /// movement starts.
    /// </para>
    /// <para>
    /// A completed layout reports even when offsets, viewport size and extent happen to be unchanged,
    /// because the content within them may have changed size or order. A non-layout update reports
    /// only when an assigned or displayed offset changed. A pass reports once; handlers run in the
    /// order they were added and after the new values are in place, so they may read the panel's
    /// geometry and request another layout without seeing a half-arranged tree.
    /// </para>
    /// <para>
    /// A non-layout scroll reports geometry before any synchronous layout its movement can start:
    /// before a container repairs its arranged band, and before the host raises the layout-completed
    /// notification. That lets an anchor refresh its stored position here before such a pass captures
    /// it. If the band repair runs a layout, that pass reports geometry again when it settles.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    public IDisposable AddScrollGeometryChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _scrollGeometryChanged += handler;
        return new HandlerToken<Action<object>>(RemoveScrollGeometryChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddScrollGeometryChangedHandler"/> added.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    public void RemoveScrollGeometryChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _scrollGeometryChanged -= handler;
    }

    /// <summary>Raises the scroll geometry changed event.</summary>
    protected virtual void OnScrollGeometryChanged() => _scrollGeometryChanged?.Invoke(this);

    /// <summary>
    /// Raises the scrolled event, allowing a handler to react to a change in any of the panel's
    /// scroll offsets.
    /// </summary>
    protected virtual void OnScrolled() => _scrolled?.Invoke(this);

    /// <summary>
    /// Raises the scrolled event when any offset differs from the one last reported, and remembers
    /// the current values. Suppressed during a layout pass, which reports once it completes.
    /// </summary>
    /// <returns>True when the offsets changed and <see cref="OnScrolled"/> ran.</returns>
    private bool NotifyScrolledIfChanged()
    {
        if (_layingOut)
        {
            return false;
        }

        var horizontal = HorizontalOffset;
        var vertical = VerticalOffset;
        var displayHorizontal = DisplayHorizontalOffset;
        var displayVertical = DisplayVerticalOffset;

        if (horizontal == _reportedHorizontalOffset &&
            vertical == _reportedVerticalOffset &&
            displayHorizontal == _reportedDisplayHorizontalOffset &&
            displayVertical == _reportedDisplayVerticalOffset)
        {
            return false;
        }

        _reportedHorizontalOffset = horizontal;
        _reportedVerticalOffset = vertical;
        _reportedDisplayHorizontalOffset = displayHorizontal;
        _reportedDisplayVerticalOffset = displayVertical;
        OnScrolled();
        return true;
    }

    /// <summary>Reports a non-layout scroll that changed an offset, including the richer geometry notification.</summary>
    private void NotifyScrollGeometryChangedAfterMovement()
    {
        if (NotifyScrolledIfChanged())
        {
            OnScrollGeometryChanged();
        }
    }

    /// <summary>
    /// The scroll translation applied to a child, in the child's own (content) space. The
    /// scrollbars sit above the content and are never part of the scrolled area, so they get none.
    /// </summary>
    protected internal override SKPoint GetChildOffset(Control child) =>
        _scroll.IsBar(child) ? SKPoint.Empty : ContentOffset;

    /// <summary>
    /// The zoom applied to a child's coordinates. The scrollbars are panel-space chrome, exactly
    /// like the border and the padding: they are positioned, painted and hit tested without the
    /// multiplier, so a click that lands on a bar must arrive as the panel-space point the bar laid
    /// itself out in. Every other child is in the zoomed content space.
    /// </summary>
    protected internal override float GetChildScaleFactor(Control child) =>
        _scroll.IsBar(child) ? 1f : _scaleFactor;

    /// <summary>The area scrolled content is clipped to, in this panel's client coordinates.</summary>
    protected SKRect ContentViewport => _scroll.EffectiveViewport(FramedContentBounds);

    /// <summary>
    /// The area the content is laid out in and clipped to: <see cref="ContentBounds"/> inside the
    /// frame, which is the control's own border rather than its padding.
    /// </summary>
    private SKRect FramedContentBounds => Geometry.Deflate(ContentBounds, Border.Insets(this));

    /// <summary>
    /// The same viewport, expressed in the content space the children are laid out in. A zoomed
    /// panel's viewport covers less content than it does panel space.
    /// </summary>
    protected SKRect ContentViewportInContentSpace
    {
        get
        {
            var viewport = ContentViewport;
            return _scaleFactor == 1f
                ? viewport
                : new SKRect(
                    viewport.Left / _scaleFactor,
                    viewport.Top / _scaleFactor,
                    viewport.Right / _scaleFactor,
                    viewport.Bottom / _scaleFactor);
        }
    }

    /// <summary>
    /// The part of the client area the content is laid out, clipped and hit-tested inside.
    /// </summary>
    /// <remarks>
        /// A container that reserves some of its client area overrides this rather than its padding, so
        /// the viewport, the scrollbars and the clipping all move with the content instead of only the
        /// layout. A caption band is no longer one of these: a frame that shows the control's text takes
        /// it out of the content through <see cref="Border.Insets"/>, which every container gets for free.
    /// </remarks>
    protected virtual SKRect ContentBounds => ClientRect;

    /// <summary>The translation scrolled content is painted at, in the children's own space.</summary>
    protected SKPoint ContentOffset
    {
        get
        {
            var offset = _scroll.ChildOffset;
            return _scaleFactor == 1f
                ? offset
                : new SKPoint(offset.X / _scaleFactor, offset.Y / _scaleFactor);
        }
    }

    /// <summary>The docked children the last layout pass placed, in declaration order.</summary>
    protected IReadOnlyList<DockedChild> DockedChildren => _docked;

    /// <summary>Clips a child's invalidation to the viewport the child is painted into.</summary>
    /// <remarks>
    /// <para>
    /// Scrolled content is clipped to the viewport while painting, so an area outside it cannot
    /// have changed anything on screen. The scrollbars are the exception: they live in the gutter
    /// the viewport excludes and are painted over the content, so their areas are left alone.
    /// </para>
    /// <para>
    /// The region arrives in the panel's own space but was built from the child's coordinates and
    /// the content offset, which are both content-space values, so a zoomed panel multiplies it by
    /// <see cref="ScaleFactor"/> and rounds each rectangle outwards. A fractional zoom would
    /// otherwise leave a stale edge one pixel wide.
    /// </para>
    /// </remarks>
    protected internal override void ChildInvalidate(Control child, SKRegion region)
    {
        if (_scaleFactor == 1f || _scroll.IsBar(child))
        {
            _scroll.ClipInvalidate(child, region, FramedContentBounds);
            base.ChildInvalidate(child, region);
            return;
        }

        using var scaled = ScaleRegion(region, _scaleFactor);
        _scroll.ClipInvalidate(child, scaled, FramedContentBounds);
        base.ChildInvalidate(child, scaled);
    }

    /// <summary>Maps a rectangle from the content space into the panel's own space.</summary>
    private SKRect ToPanelSpace(SKRect rect) =>
        _scaleFactor == 1f
            ? rect
            : new SKRect(
                rect.Left * _scaleFactor,
                rect.Top * _scaleFactor,
                rect.Right * _scaleFactor,
                rect.Bottom * _scaleFactor);

    private float ToContentSpace(float value) => _scaleFactor == 1f ? value : value / _scaleFactor;

    private float ToPanelSpace(float value) => _scaleFactor == 1f ? value : value * _scaleFactor;

    /// <summary>Scales a region, rounding every rectangle outwards so no edge is left behind.</summary>
    private static SKRegion ScaleRegion(SKRegion region, float scale)
    {
        var scaled = new SKRegion();
        using var rects = region.CreateRectIterator();

        while (rects.Next(out var rect))
        {
            scaled.Op(
                new SKRectI(
                    (int)MathF.Floor(rect.Left * scale),
                    (int)MathF.Floor(rect.Top * scale),
                    (int)MathF.Ceiling(rect.Right * scale),
                    (int)MathF.Ceiling(rect.Bottom * scale)),
                SKRegionOperation.Union);
        }

        return scaled;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The scrollbars are hit tested before the children, so a point in the gutter or in the square
    /// where the two bars meet never reaches the content; a point inside the client area but outside
    /// <see cref="ViewportRect"/> hits the panel itself. Those tests are in panel space, and the
    /// point crosses into the zoomed content space last, after the viewport test.
    /// </remarks>
    public override Control? HitTest(SKPoint pointInParent)
    {
        if (!Visible || EffectiveInert)
        {
            return null;
        }

        var local = new SKPoint(pointInParent.X - Left, pointInParent.Y - Top);
        if (!Geometry.Contains(ClientRect, local))
        {
            return null;
        }

        if (_scroll.VerticalBar?.HitTest(local) is { } verticalHit)
        {
            return verticalHit;
        }

        if (_scroll.HorizontalBar?.HitTest(local) is { } horizontalHit)
        {
            return horizontalHit;
        }

        // Children are clipped to the viewport, so a point in the bar gutter (or the dead square
        // where the two bars meet) must not reach them even though it is inside the client area.
        if (!Geometry.Contains(ContentViewport, local))
        {
            return this;
        }

        // Everything above is panel space, including both bars. The children live in the zoomed
        // content space, so the point crosses that boundary last, after the viewport test.
        var contentPoint = _scaleFactor == 1f
            ? local
            : new SKPoint(local.X / _scaleFactor, local.Y / _scaleFactor);

        return HitTestChildren(contentPoint) ?? this;
    }

    /// <summary>
    /// Scrolls the axis the wheel is asking for: vertical by default, horizontal when Shift is
    /// held, and whichever axis can still move when the preferred one cannot. The panel claims the
    /// turn only when it actually moved, so a panel already at its end hands the rest of the turn
    /// to the container around it.
    /// </summary>
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);

        if (e.Handled || _scroll.Viewport.Width <= 0f || _scroll.Viewport.Height <= 0f)
        {
            return;
        }

        var shift = (e.Modifiers & Modifiers.Shift) != 0;
        var canScrollVertically = MaxVerticalOffset > ScrollEpsilon;
        var canScrollHorizontally = MaxHorizontalOffset > ScrollEpsilon;

        if (canScrollVertically && !(shift && canScrollHorizontally))
        {
            var before = VerticalOffset;
            ScrollBy(0f, ToContentSpace(-e.Delta), ScrollCause.Wheel);
            e.Handled = MathF.Abs(VerticalOffset - before) > ScrollEpsilon;
            return;
        }

        if (canScrollHorizontally)
        {
            var before = HorizontalOffset;
            ScrollBy(ToContentSpace(-e.Delta), 0f, ScrollCause.Wheel);
            e.Handled = MathF.Abs(HorizontalOffset - before) > ScrollEpsilon;
        }
    }

    /// <summary>
    /// Clips the scrolled children to the viewport, zooms into the children's content space, then
    /// paints the scrollbars on top in panel space.
    /// </summary>
    /// <remarks>
    /// The clip comes first and in panel space, so the viewport and the bars are never zoomed. The
    /// scale is applied before the content translation, which is what makes the translation carry
    /// the children's own units: a child at content point p is drawn at
    /// <c>ScaleFactor * (p + offset)</c>.
    /// </remarks>
    protected override void RenderChildren(SKCanvas canvas)
    {
        canvas.Save();
        canvas.ClipRect(ContentViewport);

        if (_scaleFactor != 1f)
        {
            canvas.Scale(_scaleFactor);
        }

        var offset = ContentOffset;
        if (offset.X != 0f || offset.Y != 0f)
        {
            canvas.Translate(offset.X, offset.Y);
        }

        RenderScrolledChildren(canvas);
        canvas.Restore();

        _scroll.RenderBars(canvas);
    }

    /// <summary>
    /// Whether <paramref name="child"/> is left out of this panel's layout, painting and hit
    /// testing of its body. The child stays parented here - events from it still bubble through
    /// the panel - but its owner arranges, paints and hit tests it itself, the way a tab control
    /// places a page's title control in its tab strip.
    /// </summary>
    protected virtual bool ExcludedFromLayout(Control child) => false;

    /// <inheritdoc />
    /// <remarks>
    /// Children excluded through <see cref="ExcludedFromLayout"/> are skipped: they live outside
    /// the body this panel hit tests for.
    /// </remarks>
    protected override Control? HitTestChildren(SKPoint local)
    {
        if (!HasChildren)
        {
            return null;
        }

        for (int i = Controls.Count - 1; i >= 0; i--)
        {
            var child = Controls[i];
            if (ExcludedFromLayout(child))
            {
                continue;
            }

            var offset = GetChildOffset(child);
            var childPoint = offset.X == 0f && offset.Y == 0f
                ? local
                : new SKPoint(local.X - offset.X, local.Y - offset.Y);

            var hit = child.HitTest(childPoint);
            if (hit is not null)
            {
                return hit;
            }
        }

        return null;
    }

    /// <summary>Paints the children into the clipped, translated canvas.</summary>
    /// <remarks>
    /// The canvas arrives already clipped to the viewport and translated by the content offset, so
    /// children are painted in content coordinates. A container whose children are laid out in a
    /// known order can override this to paint only the ones that can be seen. Children excluded
    /// through <see cref="ExcludedFromLayout"/> are not painted here.
    /// </remarks>
    protected virtual void RenderScrolledChildren(SKCanvas canvas)
    {
        if (!HasChildren)
        {
            return;
        }

        foreach (var child in Controls)
        {
            if (!ExcludedFromLayout(child))
            {
                child.Render(canvas);
            }
        }
    }

    /// <summary>Disposes the scrollbars the panel owns.</summary>
    /// <param name="disposing">True when the control is being disposed rather than finalized.</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _scroll.Dispose();
        }

        base.Dispose(disposing);
    }

    private void LayoutCore()
    {
        // The anchor sees the offsets the user was looking at, then hears back once the content has
        // been arranged and the new extent is known, which is the only moment both halves of its
        // job are available.
        var anchor = ScrollAnchor;
        var state = anchor?.Capture(this);

        _scroll.Layout(
            FramedContentBounds,
            Padding,
            ArrangeInPanelSpace,
            anchor is null ? null : () => anchor.Restore(this, state));
    }

    /// <summary>
    /// Converts the panel-space area the scrollbars hand over into the content space the children
    /// are arranged in, and the extent back into panel space.
    /// </summary>
    /// <remarks>
    /// Keeping the scroll helper entirely in panel space and converting only here is deliberate:
    /// the same helper also serves an unscaled list, and its visibility pass compares the extent
    /// against a panel-space content area. Mixing the two spaces inside it is exactly where an
    /// off-by-scale bug would hide.
    /// </remarks>
    private SKSize ArrangeInPanelSpace(SKRect area)
    {
        if (_scaleFactor == 1f)
        {
            return ArrangeChildren(area);
        }

        var content = new SKRect(
            area.Left / _scaleFactor,
            area.Top / _scaleFactor,
            area.Right / _scaleFactor,
            area.Bottom / _scaleFactor);

        var extent = ArrangeChildren(content);
        return new SKSize(extent.Width * _scaleFactor, extent.Height * _scaleFactor);
    }

    /// <summary>
    /// Called when the content moved under a fixed viewport without a layout pass, which is what a
    /// scroll is. Nothing has been arranged differently, so a container that arranges everything can
    /// ignore it.
    /// </summary>
    /// <remarks>
    /// A container that arranges only the part of its content that can be seen - a stack of thousands
    /// of rows - has new children to place after this, and they are the ones the scroll just brought
    /// into view. Asking for a pass here is what gives them their bounds before the frame that shows
    /// them is painted; the pass arranges the band that arrived and leaves the rest alone.
    /// </remarks>
    protected internal virtual void OnContentMoved()
    {
    }

    /// <summary>
    /// Called at the end of a scroll pass when the offset the pass arranged at is not the one it
    /// finished with - the anchor restore, or a clamp against an extent that changed under it.
    /// </summary>
    /// <param name="area">The content area the pass arranged in, in the children's coordinates.</param>
    /// <remarks>
    /// The pass is still running, so this is not a place to ask for another one: the container that
    /// arranges the band it can see places the band the settled offset shows, inside the pass that
    /// settled it. Anything else waits a frame and paints content it never arranged.
    /// </remarks>
    protected internal virtual void OnContentSettled(SKRect area)
    {
    }

    /// <summary>
    /// Positions the children and returns the size of the content the panel scrolls. The scrollbars
    /// call this once per visibility pass, so it has to be idempotent.
    /// </summary>
    /// <param name="area">
    /// The content area, with the padding and any visible scrollbar removed, in the content space
    /// the children are laid out in. A zoomed panel divides the panel space by
    /// <see cref="ScaleFactor"/> before calling this, so the value is already the children's space.
    /// </param>
    protected virtual SKSize ArrangeChildren(SKRect area)
    {
        SetResolveArea(area);
        LayoutDockedChildren(area);
        PositionFreeChildren(area);
        return MeasureExtent(area);
    }

    /// <summary>Docks the docked children into <paramref name="area"/>, in declaration order.</summary>
    /// <returns>What is left of <paramref name="area"/> once the docked children have taken their edges.</returns>
    protected SKRect LayoutDockedChildren(SKRect area)
    {
        _docked.Clear();

        if (!HasChildren)
        {
            return area;
        }

        var remaining = area;

        // Docking is applied in declaration order: the first docked child gets the edge,
        // subsequent ones fill the space that is left over. Fill children are applied last
        // so their position in the list does not matter.
        List<int>? fillChildren = null;
        for (int i = 0; i < Controls.Count; i++)
        {
            var child = Controls[i];
            if (!child.Visible || child.Dock == DockStyle.None || ExcludedFromLayout(child))
            {
                continue;
            }

            _docked.Add(new DockedChild(child, i));

            if (child.Dock == DockStyle.Fill)
            {
                (fillChildren ??= []).Add(i);
                continue;
            }

            remaining = DockChild(child, remaining);
        }

        if (fillChildren is not null)
        {
            foreach (var index in fillChildren)
            {
                var child = Controls[index];
                child.SetArrangedBoundsPreservingRequest(Geometry.Deflate(remaining, child.Margin));
            }
        }

        return remaining;
    }

    /// <summary>
    /// Places the freely positioned children in <paramref name="area"/> and sizes the ones that ask
    /// to be sized to their content.
    /// </summary>
    /// <remarks>
    /// A free child's requested position is measured from the content origin, so the panel's border
    /// and padding move it in just as they move a docked child. The requests the panel has to answer
    /// itself - a percentage or <c>auto</c> - are left for <see cref="Control"/>'s request pass, which
    /// resolves them against the same area.
    /// </remarks>
    private void PositionFreeChildren(SKRect area)
    {
        if (!HasChildren)
        {
            return;
        }

        foreach (var child in Controls)
        {
            if (!child.Visible || child.Dock != DockStyle.None || ExcludedFromLayout(child))
            {
                continue;
            }

            var bounds = child.Bounds;
            var desired = child.AutoSize
                ? child.Measure(new SKSize(area.Width, area.Height))
                : SKSize.Empty;
            float width = child.AutoSize ? desired.Width : bounds.Width;
            float height = child.AutoSize ? desired.Height : bounds.Height;

            float left = child.Left.IsAbsolute
                ? area.Left + child.RequestedLocation.X
                : bounds.Left;
            float top = child.Top.IsAbsolute
                ? area.Top + child.RequestedLocation.Y
                : bounds.Top;

            child.SetArrangedBoundsPreservingRequest(new SKRect(left, top, left + width, top + height));
        }
    }

    /// <summary>
    /// Measures the scrollable content as the union of the freely positioned children, from the
    /// top-left of <paramref name="area"/>. Docked children stay pinned to the viewport, so they are
    /// not part of it.
    /// </summary>
    protected SKSize MeasureExtent(SKRect area)
    {
        var right = area.Right;
        var bottom = area.Bottom;

        if (HasChildren)
        {
            foreach (var child in Controls)
            {
                if (!child.Visible || child.Dock != DockStyle.None || ExcludedFromLayout(child))
                {
                    continue;
                }

                var bounds = Geometry.Inflate(child.Bounds, child.Margin);
                right = MathF.Max(right, bounds.Right);
                bottom = MathF.Max(bottom, bounds.Bottom);
            }
        }

        return new SKSize(MathF.Max(0f, right - area.Left), MathF.Max(0f, bottom - area.Top));
    }

    private static SKRect DockChild(Control child, SKRect remaining)
    {
        var margin = child.Margin;
        var available = new SKSize(
            MathF.Max(0f, remaining.Width - margin.Horizontal),
            MathF.Max(0f, remaining.Height - margin.Vertical));

        var measured = child.SizeOwnsAxis(vertical: false) && child.SizeOwnsAxis(vertical: true)
            ? child.Size
            : child.Measure(available);
        var desired = new SKSize(
            child.SizeOwnsAxis(vertical: false) ? child.Size.Width : measured.Width,
            child.SizeOwnsAxis(vertical: true) ? child.Size.Height : measured.Height);

        switch (child.Dock)
        {
            case DockStyle.Top:
            {
                float height = child.SizeOwnsAxis(vertical: true) ? desired.Height : MathF.Max(desired.Height, 0f);
                var bounds = new SKRect(
                    remaining.Left + margin.Left,
                    remaining.Top + margin.Top,
                    remaining.Right - margin.Right,
                    remaining.Top + margin.Top + height);
                child.SetArrangedBoundsPreservingRequest(bounds);
                return new SKRect(remaining.Left, bounds.Bottom + margin.Bottom, remaining.Right, remaining.Bottom);
            }

            case DockStyle.Bottom:
            {
                float height = child.SizeOwnsAxis(vertical: true) ? desired.Height : MathF.Max(desired.Height, 0f);
                var bounds = new SKRect(
                    remaining.Left + margin.Left,
                    remaining.Bottom - margin.Bottom - height,
                    remaining.Right - margin.Right,
                    remaining.Bottom - margin.Bottom);
                child.SetArrangedBoundsPreservingRequest(bounds);
                return new SKRect(remaining.Left, remaining.Top, remaining.Right, bounds.Top - margin.Top);
            }

            case DockStyle.Left:
            {
                float width = child.SizeOwnsAxis(vertical: false) ? desired.Width : MathF.Max(desired.Width, 0f);
                var bounds = new SKRect(
                    remaining.Left + margin.Left,
                    remaining.Top + margin.Top,
                    remaining.Left + margin.Left + width,
                    remaining.Bottom - margin.Bottom);
                child.SetArrangedBoundsPreservingRequest(bounds);
                return new SKRect(bounds.Right + margin.Right, remaining.Top, remaining.Right, remaining.Bottom);
            }

            case DockStyle.Right:
            {
                float width = child.SizeOwnsAxis(vertical: false) ? desired.Width : MathF.Max(desired.Width, 0f);
                var bounds = new SKRect(
                    remaining.Right - margin.Right - width,
                    remaining.Top + margin.Top,
                    remaining.Right - margin.Right,
                    remaining.Bottom - margin.Bottom);
                child.SetArrangedBoundsPreservingRequest(bounds);
                return new SKRect(remaining.Left, remaining.Top, bounds.Left - margin.Left, remaining.Bottom);
            }

            case DockStyle.Fill:
                child.SetArrangedBoundsPreservingRequest(new SKRect(
                    remaining.Left + margin.Left,
                    remaining.Top + margin.Top,
                    remaining.Right - margin.Right,
                    remaining.Bottom - margin.Bottom));
                return SKRect.Empty;

            default:
                return remaining;
        }
    }
}
