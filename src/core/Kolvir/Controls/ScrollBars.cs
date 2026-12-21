using SkiaSharp;

namespace Kolvir;

/// <summary>
/// The scrollbar plumbing shared by the scrolling containers: it owns the two
/// <see cref="ScrollBar"/> children, works out how much of the client area they take, and
/// keeps the offsets clamped to the range the content actually has.
/// </summary>
/// <remarks>
/// <para>
/// A visible scrollbar takes a gutter out of the client area (classic, non-overlay style) and the
/// remaining <see cref="Viewport"/> clips the content. Bar visibility depends on the extent, the
/// extent depends on the viewport and the viewport depends on visibility, so <see cref="Layout"/>
/// repeats until all three agree.
/// </para>
/// <para>
/// The container decides what the extent is by returning it from the arrange callback, which is
/// also where it positions whatever it scrolls. That is the only thing the two containers disagree
/// about: a panel measures its children, a list box measures its rows.
/// </para>
/// </remarks>
internal sealed class ScrollBars
{
    private const float Epsilon = 0.5f;

    private readonly Control _owner;

    private ScrollStyle _horizontal = ScrollStyle.None;
    private ScrollStyle _vertical = ScrollStyle.None;
    private float _thickness = ScrollBar.DefaultThickness;

    private ScrollBar? _horizontalBar;
    private ScrollBar? _verticalBar;

    private float _horizontalOffset;
    private float _verticalOffset;
    private float _displayHorizontal;
    private float _displayVertical;
    private SKPoint _childOffset;
    private SKRect _client;
    private SKRect _viewport;
    private SKRect _contentArea;
    private SKSize _extent;

    // The visibility the last pass settled on. It is kept so a bar can be placed and read between
    // passes, but a pass never seeds from it: with content that wraps to the width it is offered,
    // a bar shown last time narrows the area, the narrower area needs one more line, and the bar
    // then looks required by its own existence - a steady state an auto-sizing field can never
    // leave. Deciding Automatic bars at the full width first keeps "fits" reachable, and a bar
    // that is still needed at the narrowed width turns itself back on in a later pass.
    private bool _showHorizontal;
    private bool _showVertical;

    private bool _hasLayout;
    private bool _layingOut;

    // The hand-over: whether a handler has taken the displayed pair, and the one handler that can.
    // One field each, tested for null at the top of every scroll, so a container nobody subscribed
    // to takes the same path through ScrollTo it always did - one comparison longer.
    private bool _displayOwned;
    private Func<ScrollRequest, bool>? _scrollRequested;

    // Raised after any of the four offsets changed, so the owner can announce the change once the
    // new values have been assigned and applied.
    private Action? _offsetsChanged;

    public ScrollBars(Control owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        _owner = owner;
    }

    /// <summary>The epsilon used when deciding whether an axis can still move.</summary>
    public static float ScrollEpsilon => Epsilon;

    public ScrollStyle Horizontal
    {
        get => _horizontal;
        set
        {
            if (_horizontal == value)
            {
                return;
            }

            _horizontal = value;
            _owner.PerformLayout();
            _owner.Invalidate();
        }
    }

    public ScrollStyle Vertical
    {
        get => _vertical;
        set
        {
            if (_vertical == value)
            {
                return;
            }

            _vertical = value;
            _owner.PerformLayout();
            _owner.Invalidate();
        }
    }

    public float Thickness
    {
        get => _thickness;
        set
        {
            var clamped = MathF.Max(0f, value);
            if (_thickness == clamped)
            {
                return;
            }

            _thickness = clamped;
            _owner.PerformLayout();
            _owner.Invalidate();
        }
    }

    /// <summary>
    /// Re-reads the theme on both bars after an assignment above them, and re-lays out the geometry
    /// the theme decides.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The theme is not stored here, and it is not pushed into a bar when one is made. A bar reads
    /// the nearest container's answer through its own parent, which is this helper's owner, so a bar
    /// created later when the content starts to overflow paints like the ones that were already
    /// there without anybody copying a value into it.
    /// </para>
    /// <para>
    /// That is also why this method exists rather than the bars being reached by the ordinary
    /// invalidation: they are parented to the owner but are not in its child collection - the
    /// container positions them itself - so the walk <see cref="Control.InvalidateAppearanceTree"/>
    /// makes never reaches them.
    /// </para>
    /// </remarks>
    public void RefreshThemes()
    {
        _verticalBar?.RefreshTheme();
        _horizontalBar?.RefreshTheme();
    }

    public ScrollBar? HorizontalBar => _horizontalBar;

    public ScrollBar? VerticalBar => _verticalBar;

    /// <summary>The horizontal offset the container was asked for.</summary>
    public float HorizontalOffset => _horizontalOffset;

    /// <summary>The vertical offset the container was asked for.</summary>
    public float VerticalOffset => _verticalOffset;

    /// <summary>The horizontal offset the content is painted at, which can lag the assigned one.</summary>
    public float DisplayHorizontalOffset => _displayHorizontal;

    /// <summary>The vertical offset the content is painted at, which can lag the assigned one.</summary>
    public float DisplayVerticalOffset => _displayVertical;

    public SKSize Extent => _extent;

    public SKRect Viewport => _viewport;

    public SKRect ContentArea => _contentArea;

    /// <summary>The translation scrolled content is painted at, which is the negated offset.</summary>
    public SKPoint ChildOffset => _childOffset;

    /// <summary>Called after any of the assigned or displayed offsets changed.</summary>
    public Action? OffsetsChanged
    {
        get => _offsetsChanged;
        set => _offsetsChanged = value;
    }

    public bool CanScrollVertically => _verticalOffset < MaxVerticalOffset - Epsilon;

    public bool CanScrollHorizontally => _horizontalOffset < MaxHorizontalOffset - Epsilon;

    // A None axis never scrolls, so it has no reachable offset even if the content overflows.
    public float MaxHorizontalOffset => _horizontal == ScrollStyle.None
        ? 0f
        : MathF.Max(0f, _extent.Width - _contentArea.Width);

    public float MaxVerticalOffset => _vertical == ScrollStyle.None
        ? 0f
        : MathF.Max(0f, _extent.Height - _contentArea.Height);

    /// <summary>
    /// The area the content is clipped to. Falls back to the whole client area before the first
    /// layout has run, so a control can be hit tested or painted without one.
    /// </summary>
    public SKRect EffectiveViewport(SKRect client) =>
        _viewport.Width > 0f && _viewport.Height > 0f ? _viewport : client;

    /// <summary>True when <paramref name="child"/> is one of the bars this helper owns.</summary>
    public bool IsBar(Control child) =>
        ReferenceEquals(child, _verticalBar) || ReferenceEquals(child, _horizontalBar);

    /// <summary>
    /// Positions the bars and the content for the current client area.
    /// </summary>
    /// <param name="client">The area the bars may occupy.</param>
    /// <param name="padding">The container's padding, applied inside the viewport.</param>
    /// <param name="arrange">
    /// Called with the content area; positions whatever the container scrolls and returns the
    /// total size of that content. Called once per visibility pass, so it must be idempotent.
    /// </param>
    /// <param name="settled">
    /// Called once, after the content has been arranged and the extent, viewport and bars describe
    /// it, and before the offsets are clamped to the new range. That is the only point at which a
    /// container knows both what the content became and what it was, which is what anchoring a
    /// scroll position needs. Not called for a control that has no size to scroll in, because that
    /// pass arranges nothing a later layout would agree with.
    /// </param>
    public void Layout(SKRect client, Thickness padding, Func<SKRect, SKSize> arrange, Action? settled = null)
    {
        ArgumentNullException.ThrowIfNull(arrange);

        if (_layingOut)
        {
            return;
        }

        bool finished = false;
        _layingOut = true;
        try
        {
            // A control that has not been given a size yet has no viewport to scroll in, and
            // deflating an empty client still leaves a small non-empty content area behind.
            // Scrolling against that would record an offset that is wrong the moment the control
            // is really laid out, so an unsized client arranges nothing visible.
            if (client.Width <= 0f || client.Height <= 0f)
            {
                _client = client;
                _viewport = SKRect.Empty;
                _contentArea = SKRect.Empty;
                _extent = arrange(SKRect.Empty);
                _showVertical = _vertical == ScrollStyle.Always;
                _showHorizontal = _horizontal == ScrollStyle.Always;
                _hasLayout = true;
                _childOffset = new SKPoint(-_displayHorizontal, -_displayVertical);
                PlaceBars();
                finished = true;
                return;
            }

            // Automatic bars start hidden, never from last pass's verdict (see the fields): the
            // first arrange is at the full width, so content that fits there is never talked into
            // overflowing by a gutter it does not need.
            var showVertical = _vertical == ScrollStyle.Always;
            var showHorizontal = _horizontal == ScrollStyle.Always;

            var viewport = ViewportOf(client, showHorizontal, showVertical);
            var area = Geometry.Deflate(viewport, padding);
            var arrangedAt = new SKPoint(_displayHorizontal, _displayVertical);
            var extent = arrange(area);

            for (int pass = 0; pass < 3; pass++)
            {
                var nextVertical = _vertical switch
                {
                    ScrollStyle.Always => true,
                    ScrollStyle.Automatic => extent.Height > area.Height + Epsilon,
                    _ => false,
                };

                var nextHorizontal = _horizontal switch
                {
                    ScrollStyle.Always => true,
                    ScrollStyle.Automatic => extent.Width > area.Width + Epsilon,
                    _ => false,
                };

                if (nextVertical == showVertical && nextHorizontal == showHorizontal)
                {
                    break;
                }

                showVertical = nextVertical;
                showHorizontal = nextHorizontal;
                viewport = ViewportOf(client, showHorizontal, showVertical);
                area = Geometry.Deflate(viewport, padding);
                arrangedAt = new SKPoint(_displayHorizontal, _displayVertical);
                extent = arrange(area);
            }

            _client = client;
            _viewport = viewport;
            _contentArea = area;
            _extent = extent;
            _showVertical = showVertical;
            _showHorizontal = showHorizontal;
            _hasLayout = true;

            // The offsets are still the ones the user was looking at, and the extent they are
            // clamped against is now the new one: handing over here is what lets a container pin
            // to the end or hold a child still instead of keeping its distance from the top.
            settled?.Invoke();

            _horizontalOffset = Math.Clamp(_horizontalOffset, 0f, MaxHorizontalOffset);
            _verticalOffset = Math.Clamp(_verticalOffset, 0f, MaxVerticalOffset);

            // The paint is clamped into the same range: a displayed position that the content no
            // longer reaches would show content outside the extent until something moved it back.
            _displayHorizontal = Math.Clamp(_displayHorizontal, 0f, MaxHorizontalOffset);
            _displayVertical = Math.Clamp(_displayVertical, 0f, MaxVerticalOffset);
            _childOffset = new SKPoint(-_displayHorizontal, -_displayVertical);

            PlaceBars();

            // The anchor restore and the clamps above can move the displayed offset after the content
            // was arranged, and a container that arranges only the band it can see arranged the band
            // the old offset showed. The pass is not over yet, so the owner arranges the band it now
            // shows rather than waiting for a frame that would paint content it never placed.
            if ((MathF.Abs(arrangedAt.X - _displayHorizontal) >= 0.01f ||
                 MathF.Abs(arrangedAt.Y - _displayVertical) >= 0.01f) &&
                _owner is Panel settleTarget)
            {
                settleTarget.OnContentSettled(area);
            }

            finished = true;
        }
        finally
        {
            _layingOut = false;
            if (finished)
            {
                NotifyOffsetsChanged();
            }
        }
    }

    /// <summary>True while a handler is holding the displayed pair.</summary>
    public bool DisplayOwned => _displayOwned;

    /// <summary>Scrolls to the given offsets, clamped to the scrollable range.</summary>
    public void ScrollTo(float horizontalOffset, float verticalOffset) =>
        ScrollTo(horizontalOffset, verticalOffset, ScrollCause.Programmatic);

    /// <summary>Scrolls to the given offsets, clamped to the scrollable range, and says why.</summary>
    /// <param name="horizontalOffset">The horizontal offset to scroll to.</param>
    /// <param name="verticalOffset">The vertical offset to scroll to.</param>
    /// <param name="cause">What prompted the scroll, reported to the handler if one is subscribed.</param>
    public void ScrollTo(float horizontalOffset, float verticalOffset, ScrollCause cause)
    {
        var horizontal = MathF.Max(0f, horizontalOffset);
        var vertical = MathF.Max(0f, verticalOffset);

        // The range comes from the extent and the viewport, so it only exists once something has
        // been arranged. Before that the offsets are kept as asked and the layout below clamps them.
        if (_hasLayout)
        {
            horizontal = MathF.Min(horizontal, MaxHorizontalOffset);
            vertical = MathF.Min(vertical, MaxVerticalOffset);
        }

        // A scroll that changes nothing does nothing - except while the display is held, where the
        // request is the whole point: ScrollTo is exact, so asking for the offset that is already
        // assigned is how a caller cancels a motion that is on its way to it.
        if (MathF.Abs(horizontal - _horizontalOffset) < 0.01f &&
            MathF.Abs(vertical - _verticalOffset) < 0.01f &&
            !_displayOwned)
        {
            return;
        }

        var targetDeltaHorizontal = horizontal - _horizontalOffset;
        var targetDeltaVertical = vertical - _verticalOffset;

        _horizontalOffset = horizontal;
        _verticalOffset = vertical;

        // In a layout pass there is no hand-over: an anchor restoring the offset inside one lands on
        // the target. If an owner is already driving the display, move both the assigned target and
        // the displayed position by the same layout correction: content sizes changing during a
        // layout shift the whole coordinate space for both, so the paint keeps showing the same
        // content while the owner retargets the remainder of its motion. With no owner the paint
        // follows the target immediately, as it always did.
        if (_layingOut)
        {
            if (_displayOwned)
            {
                _displayHorizontal += targetDeltaHorizontal;
                _displayVertical += targetDeltaVertical;
            }
            else
            {
                SnapDisplay();
            }

            return;
        }

        if (_scrollRequested is not null && _scrollRequested(new ScrollRequest(cause, horizontal, vertical)))
        {
            _displayOwned = true;
            NotifyOffsetsChanged();
            return;
        }

        // No handler, a decline, or a pass: the paint goes to the target exactly as it always did.
        // A decline while the display was held is a cancel, and this is where it snaps.
        SnapDisplay();
    }

    /// <summary>
    /// Puts the displayed pair on the assigned one and applies it, which is what a scroll does when
    /// nobody is holding the display and what a decline or a release does when somebody was.
    /// </summary>
    /// <remarks>
    /// The snap is exact, and deliberately not deduped the way a motion's frame is
    /// (<see cref="SetDisplayOffset"/>). A snap is not a scroll: there is no next frame to correct it,
    /// so a threshold here leaves the paint a thousandth of a pixel off the assigned pair for good -
    /// which is what a glide's last frame being dropped used to leave behind, and, because the moved
    /// tail is what notifies, it also swallowed the settle's layout-completed notification. Nothing
    /// moved <em>exactly</em> means nothing to do; any difference at all is written and announced.
    /// </remarks>
    private void SnapDisplay()
    {
        _displayOwned = false;

        if (_displayHorizontal == _horizontalOffset && _displayVertical == _verticalOffset)
        {
            NotifyOffsetsChanged();
            return;
        }

        _displayHorizontal = _horizontalOffset;
        _displayVertical = _verticalOffset;

        // Scrolling slides the content under a viewport that does not move, so it changes nothing
        // the arrange callback computes: whatever the container scrolls is positioned in content
        // coordinates and painted through the offset. Re-arranging on a scroll would walk every
        // child of a large content extent to end up exactly where the last pass left it, so only
        // the bars and the frame are touched. The first scroll before any layout still needs one,
        // because there is no viewport or extent to place the bars against yet.
        if (!_hasLayout)
        {
            _owner.PerformLayout();
            _owner.Invalidate();
            NotifyOffsetsChanged();
            NotifyScrolled();
            return;
        }

        MoveDisplay();
    }

    /// <summary>
    /// Gives the displayed pair back, snapping it onto the assigned one.
    /// </summary>
    public void ReleaseDisplay()
    {
        _displayOwned = false;
        SnapDisplay();
    }

    /// <summary>Registers the one handler every scroll is raised to; the last one installed wins.</summary>
    /// <param name="handler">The handler, which returns true when it has taken the display.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddScrollRequestedHandler(Func<ScrollRequest, bool> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        _scrollRequested = handler;
        return new HandlerToken<Func<ScrollRequest, bool>>(RemoveScrollRequestedHandler, handler);
    }

    /// <summary>Removes the handler <see cref="AddScrollRequestedHandler"/> installed.</summary>
    /// <param name="handler">The handler to remove; removing one that is not installed does nothing.</param>
    public void RemoveScrollRequestedHandler(Func<ScrollRequest, bool> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        // Only the installed one: a handler removed after another replaced it must not take the
        // other one's place away.
        if (_scrollRequested == handler)
        {
            _scrollRequested = null;
        }
    }

    /// <summary>
    /// Moves the position the content is painted at without changing the one that was asked for.
    /// </summary>
    /// <param name="horizontalOffset">The horizontal offset to paint at.</param>
    /// <param name="verticalOffset">The vertical offset to paint at.</param>
    /// <remarks>
    /// It runs the same tail as <see cref="ScrollTo(float, float)"/> - the translation, the bars, the
    /// frame and the layout notification - and clamps to the scrollable range the same way, so a frame of a
    /// motion is one instant scroll. The assigned pair is left alone, which is what keeps the
    /// before-and-after comparisons in the wheel handlers and in <see cref="ScrollAnchor"/> talking
    /// about the target.
    /// </remarks>
    public void SetDisplayOffset(float horizontalOffset, float verticalOffset)
    {
        var horizontal = MathF.Max(0f, horizontalOffset);
        var vertical = MathF.Max(0f, verticalOffset);

        if (_hasLayout)
        {
            horizontal = MathF.Min(horizontal, MaxHorizontalOffset);
            vertical = MathF.Min(vertical, MaxVerticalOffset);
        }

        // A motion's frame is deduped: two frames a hundredth of a pixel apart are the same frame, and
        // painting the second is a repaint for nothing. This is the only place that dedup belongs -
        // the snap that follows the last frame is exact (SnapDisplay), because it has no next frame.
        if (MathF.Abs(horizontal - _displayHorizontal) < 0.01f &&
            MathF.Abs(vertical - _displayVertical) < 0.01f)
        {
            return;
        }

        _displayHorizontal = horizontal;
        _displayVertical = vertical;

        if (!_hasLayout)
        {
            _owner.PerformLayout();
            _owner.Invalidate();
            NotifyOffsetsChanged();
            NotifyScrolled();
            return;
        }

        MoveDisplay();
    }

    /// <summary>
    /// Tells the owner that one of the assigned or displayed offsets changed. Suppressed during a
    /// layout pass, which sends the notification once when the pass completes.
    /// </summary>
    private void NotifyOffsetsChanged()
    {
        if (!_layingOut)
        {
            _offsetsChanged?.Invoke();
        }
    }

    /// <summary>
    /// Applies the displayed pair to the paint: the translation the content is drawn at, the bars
    /// that follow it, the frame and the layout notification. Every scroll ends here.
    /// </summary>
    private void MoveDisplay()
    {
        _childOffset = new SKPoint(-_displayHorizontal, -_displayVertical);
        PlaceBars();
        _owner.Invalidate();

        // The geometry notification runs first because both of the calls below can lay out
        // synchronously - band repair here, and lazy layout becoming live from the layout-completed
        // handler. An application anchor that keeps its state current from ScrollGeometryChanged
        // must see the new position before either pass captures it, or its restore would put the
        // old position back and undo exactly the scroll that made the content visible.
        NotifyOffsetsChanged();

        // The content moved under a fixed viewport, which is not a layout pass: a container that
        // arranges only what can be seen hears about it here, so the children the scroll brought
        // into view are arranged before the frame that shows them. Not from inside a pass, where
        // the tree is half-arranged and the pass completing raises the event itself.
        if (!_layingOut && _owner is Panel panel)
        {
            panel.OnContentMoved();
        }

        NotifyScrolled();
    }

    /// <summary>
    /// Tells the host that the content moved without a layout pass, unless this scroll is part of
    /// one: a pass raises the layout event itself when it completes, and dispatching from inside it
    /// would hand listeners a half-arranged tree.
    /// </summary>
    private void NotifyScrolled()
    {
        if (!_layingOut)
        {
            _owner.Host?.NotifyLayoutCompleted();
        }
    }

    /// <summary>Scrolls by a relative amount, clamped to the scrollable range.</summary>
    public void ScrollBy(float horizontalDelta, float verticalDelta) =>
        ScrollBy(horizontalDelta, verticalDelta, ScrollCause.Programmatic);

    /// <summary>Scrolls by a relative amount, clamped to the scrollable range, and says why.</summary>
    /// <param name="horizontalDelta">The horizontal distance to move by.</param>
    /// <param name="verticalDelta">The vertical distance to move by.</param>
    /// <param name="cause">What prompted the scroll.</param>
    public void ScrollBy(float horizontalDelta, float verticalDelta, ScrollCause cause) =>
        ScrollTo(_horizontalOffset + horizontalDelta, _verticalOffset + verticalDelta, cause);

    /// <summary>
    /// Scrolls so that a rectangle, expressed in content coordinates, is inside the viewport.
    /// </summary>
    public void ScrollRectIntoView(SKRect bounds) =>
        ScrollRectIntoView(bounds, ScrollCause.Programmatic);

    /// <summary>Scrolls a rectangle into the viewport, and says why.</summary>
    /// <param name="bounds">The rectangle to bring into view, in content coordinates.</param>
    /// <param name="cause">What prompted the scroll.</param>
    public void ScrollRectIntoView(SKRect bounds, ScrollCause cause)
    {
        var area = _contentArea;
        float horizontal = _horizontalOffset;
        float vertical = _verticalOffset;

        float left = bounds.Left - area.Left;
        float right = bounds.Right - area.Left;
        if (left < horizontal)
        {
            horizontal = left;
        }
        else if (right > horizontal + area.Width)
        {
            horizontal = right - area.Width;
        }

        float top = bounds.Top - area.Top;
        float bottom = bounds.Bottom - area.Top;
        if (top < vertical)
        {
            vertical = top;
        }
        else if (bottom > vertical + area.Height)
        {
            vertical = bottom - area.Height;
        }

        ScrollTo(horizontal, vertical, cause);
    }

    /// <summary>
    /// Scrolls vertically so that a band of the content, given as a top and a bottom in content
    /// coordinates, is inside the viewport. The horizontal offset is left where it is, which is
    /// what a caller moving a selection one row at a time wants.
    /// </summary>
    public void ScrollVerticalIntoView(float top, float bottom) =>
        ScrollVerticalIntoView(top, bottom, ScrollCause.Programmatic);

    /// <summary>Scrolls a band of the content into the viewport, and says why.</summary>
    /// <param name="top">The top of the band, in content coordinates.</param>
    /// <param name="bottom">The bottom of the band, in content coordinates.</param>
    /// <param name="cause">What prompted the scroll.</param>
    public void ScrollVerticalIntoView(float top, float bottom, ScrollCause cause)
    {
        float vertical = _verticalOffset;

        if (top < vertical)
        {
            vertical = top;
        }
        else if (bottom > vertical + _contentArea.Height)
        {
            vertical = bottom - _contentArea.Height;
        }

        ScrollTo(_horizontalOffset, vertical, cause);
    }

    /// <summary>Clips an invalidation coming from scrolled content to the viewport.</summary>
    /// <remarks>
    /// Scrolled content is clipped to the viewport while painting, so an area outside it cannot
    /// have changed anything on screen. The bars are the exception: they live in the gutter the
    /// viewport excludes and are painted over the content, so their areas are left alone.
    /// </remarks>
    public void ClipInvalidate(Control child, SKRegion region, SKRect client)
    {
        if (IsBar(child))
        {
            return;
        }

        region.Op(Control.ToRectI(EffectiveViewport(client)), SKRegionOperation.Intersect);
    }

    /// <summary>Paints the bars over whatever the container drew.</summary>
    public void RenderBars(SKCanvas canvas)
    {
        _verticalBar?.Render(canvas);
        _horizontalBar?.Render(canvas);
    }

    public void Dispose()
    {
        _horizontalBar = null;
        _verticalBar = null;

        // A host that goes away mid-motion holds nothing afterwards: there is no frame left to
        // arrive, and the closure that would have sent one must not keep the control alive.
        _scrollRequested = null;
        _displayOwned = false;
    }

    private SKRect ViewportOf(SKRect client, bool showHorizontal, bool showVertical)
    {
        var thickness = MathF.Max(0f, _thickness);
        var width = MathF.Max(0f, client.Width - (showVertical ? thickness : 0f));
        var height = MathF.Max(0f, client.Height - (showHorizontal ? thickness : 0f));

        return new SKRect(client.Left, client.Top, client.Left + width, client.Top + height);
    }

    /// <summary>Positions the two bars for the geometry the last layout pass resolved.</summary>
    /// <remarks>
    /// They follow the displayed pair rather than the assigned one: a thumb sitting at the target
    /// while the content is painted somewhere else would be showing a position the content is not
    /// at, which is the one thing a scrollbar is for. With nothing writing the display the two
    /// pairs are the same, so this is where they always were.
    /// </remarks>
    private void PlaceBars()
    {
        PlaceBar(
            ref _verticalBar,
            _showVertical,
            Orientation.Vertical,
            new SKRect(_viewport.Right, _client.Top, _client.Right, _viewport.Bottom),
            _contentArea.Height,
            _extent.Height,
            _displayVertical);

        PlaceBar(
            ref _horizontalBar,
            _showHorizontal,
            Orientation.Horizontal,
            new SKRect(_client.Left, _viewport.Bottom, _viewport.Right, _client.Bottom),
            _contentArea.Width,
            _extent.Width,
            _displayHorizontal);
    }

    private void PlaceBar(
        ref ScrollBar? bar,
        bool visible,
        Orientation orientation,
        SKRect bounds,
        float viewportLength,
        float extentLength,
        float offset)
    {
        if (!visible)
        {
            if (bar is not null)
            {
                bar.Visible = false;
            }

            return;
        }

        if (bar is null)
        {
            bar = new ScrollBar
            {
                Name = orientation == Orientation.Vertical ? "VerticalScrollBar" : "HorizontalScrollBar",
                Orientation = orientation,

                // The bar belongs to the container, so the focus belongs to whatever the user is
                // working in. It still takes clicks and wheel turns, just never the focus.
                Focusable = false,
                Parent = _owner,
            };

            bar.AddScrollHandler(OnBarScrolled);

            // No theme is copied in: the bar's parent is the container, and it reads the container's
            // answer whenever it paints, so a bar born after the assignment is themed like one that
            // was there before it.
            _owner.Own(bar);
        }

        var maximum = MathF.Max(0f, extentLength - viewportLength);

        bar.Visible = true;
        bar.SetArrangedBounds(bounds);
        bar.Minimum = 0f;
        bar.Maximum = maximum;
        bar.LargeChange = MathF.Max(1f, viewportLength);
        bar.SmallChange = MathF.Max(1f, MathF.Min(ScrollBar.DefaultThickness, maximum));
        bar.Value = MathF.Min(offset, maximum);
        bar.Enabled = maximum > 0f;
    }

    private void OnBarScrolled(object sender)
    {
        if (_layingOut)
        {
            return;
        }

        // A drag is always the user's, and always instant: a thumb fighting a motion that is trying
        // to move the same axis is the one thing a scrollbar must never do.
        if (ReferenceEquals(sender, _verticalBar))
        {
            ScrollTo(_horizontalOffset, _verticalBar!.Value, ScrollCause.Thumb);
        }
        else if (ReferenceEquals(sender, _horizontalBar))
        {
            ScrollTo(_horizontalBar!.Value, _verticalOffset, ScrollCause.Thumb);
        }
    }
}
