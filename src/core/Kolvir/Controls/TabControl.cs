using SkiaSharp;

namespace Kolvir;

/// <summary>
/// What a <see cref="TabControl"/> does with its tabs when they are wider than the space for the
/// strip.
/// </summary>
public enum TabOverflowMode
{
    /// <summary>
    /// Wrap the tabs onto further lines, growing the strip down over the page. The default.
    /// </summary>
    Multiline = 0,

    /// <summary>
    /// Keep the tabs on one line and show scroll arrows at the end of the strip while they overflow.
    /// </summary>
    ScrollArrows = 1,
}

/// <summary>
/// A container that shows one <see cref="TabPage"/> at a time, with a strip of tabs along its
/// top edge to choose between them.
/// </summary>
/// <remarks>
/// Pages are ordinary children, so they are added through <see cref="TabPages"/>, which is the same
/// collection as <see cref="Control.Controls"/>. Only the selected page is visible, which is
/// what keeps a tab control with many pages cheap: the pages that are not showing are neither
/// painted nor hit tested. When the captions do not fit on one line the strip either wraps them
/// onto further lines (the default) or keeps one line and shows scroll arrows, according to
/// <see cref="OverflowMode"/>. A page may give its tab a <see cref="TabPage.TitleControl"/>
/// instead of a caption; the tab then sizes to that control and the control is painted and hit
/// tested in the strip, while the page itself stays hidden until selected.
/// </remarks>
public class TabControl : Control
{
    private const float TabGap = 2f;
    private const float TabPadding = 12f;
    private const float MinTabWidth = 56f;
    private const float MaxTabWidth = 220f;
    private const float StripHeight = 34f;
    private const float IndicatorHeight = 2f;
    private const float ScrollArrowWidth = 18f;

    /// <summary>The frame is one pixel thick, and the control draws it rather than the border.</summary>
    private const float FrameWidth = 1f;

    private readonly List<SKRect> _tabRects = [];
    private readonly List<IDisposable> _captionTokens = [];
    private readonly List<string> _captions = [];
    private readonly List<Control?> _titleControls = [];
    private readonly List<TabPage> _titleTokens = [];
    private Action<object>? _selectedIndexChanged;
    private int _selectedIndex = -1;
    private int _hotIndex = -1;
    private int _hotScrollArrow = -1;
    private float _stripOffset;
    private float _stripHeight = StripHeight;
    private float _maxStripOffset;
    private TabOverflowMode _overflowMode = TabOverflowMode.Multiline;
    private bool _showScrollArrows;
    private bool _ensureSelectionVisible = true;
    private bool _tabsDirty = true;
    private SKRect _tabViewport;
    private SKRect _scrollLeftRect;
    private SKRect _scrollRightRect;

    /// <summary>
    /// The frame is drawn by the control, because the strip and the pages share its edges, so the
    /// border carries the shape without taking room or painting a stroke of its own.
    /// </summary>
    private static readonly SimpleBorder DefaultBorder = SimpleBorder.Thin.WithWidth(0f).WithCornerRadius(8f);

    /// <summary>
    /// Creates an empty tab control: a focusable tab stop on a surface background, with a one-pixel
    /// frame and a default size of 360 by 220.
    /// </summary>
    public TabControl()
    {
        Focusable = true;
        TabStop = true;
        Border = DefaultBorder;
        Padding = new Thickness(0f);
        MinimumSize = new SKSize(160f, 90f);
        Size = new SKSize(360f, 220f);

        // A press that lands on a control inside a tab's title control is claimed by that control
        // (a button begins its press and stops the bubble), so selection happens here, on the
        // capture pass, ahead of the target's own handling and without stopping it.
        AddInputCaptureHandler(OnInputCapture);
    }

    /// <summary>A tab control is a raised surface until <see cref="Control.BackColor"/> is assigned.</summary>
    protected override Union<SKColor, ThemeColor> DefaultBackColor => ThemeColor.Surface;

    /// <summary>The pages of the control, in tab order.</summary>
    public ControlCollection TabPages => Controls;

    /// <summary>
    /// What the strip does when the tabs are wider than the control: wrap them onto further lines,
    /// or keep one line and show scroll arrows. Defaults to <see cref="TabOverflowMode.Multiline"/>.
    /// </summary>
    public TabOverflowMode OverflowMode
    {
        get => _overflowMode;
        set
        {
            if (_overflowMode == value)
            {
                return;
            }

            _overflowMode = value;
            _stripOffset = 0f;
            _hotIndex = -1;
            _hotScrollArrow = -1;
            _tabsDirty = true;
            _ensureSelectionVisible = true;
            RequestLayout();
            Invalidate();
        }
    }

    /// <summary>The captions are measured with the effective font, so a font change re-measures them.</summary>
    protected override void OnAppearanceChanged() => _tabsDirty = true;

    /// <summary>Index of the selected page, or -1 when there are no pages.</summary>
    /// <remarks>
    /// A virtual-DOM node assigns this after its children so that a render can add a page and select
    /// it in the same pass: the setter clamps against the pages present when it runs.
    /// </remarks>
    [PropertyAssignmentOrder(1)]
    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            int index = Controls.Count == 0 ? -1 : Math.Clamp(value, 0, Controls.Count - 1);

            if (_selectedIndex == index)
            {
                return;
            }

            _selectedIndex = index;
            ApplySelection();
            _tabsDirty = true;
            _ensureSelectionVisible = true;
            Invalidate();
            _selectedIndexChanged?.Invoke(this);
        }
    }

    /// <summary>The selected page, or null when there are no pages.</summary>
    public TabPage? SelectedTab =>
        _selectedIndex >= 0 && _selectedIndex < Controls.Count ? Controls[_selectedIndex] as TabPage : null;

    /// <summary>Raised when <see cref="SelectedIndex"/> changed.</summary>
    public IDisposable AddSelectedIndexChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _selectedIndexChanged += handler;
        return new HandlerToken<Action<object>>(RemoveSelectedIndexChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddSelectedIndexChangedHandler"/> added.</summary>
    public void RemoveSelectedIndexChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _selectedIndexChanged -= handler;
    }

    /// <summary>A tab control asks for its default 360 by 220 whatever its pages ask for.</summary>
    protected override SKSize MeasureContent(SKSize availableSize) => new(360f, 220f);

    /// <summary>
    /// Keeps the selected index inside the page list, shows only the selected page and gives every
    /// page the content area below the strip.
    /// </summary>
    protected override void OnLayout()
    {
        base.OnLayout();

        if (_selectedIndex >= Controls.Count)
        {
            _selectedIndex = Controls.Count - 1;
        }

        if (_selectedIndex < 0 && Controls.Count > 0)
        {
            _selectedIndex = 0;
        }

        _tabsDirty = true;
        _ensureSelectionVisible = true;
        ApplySelection();

        // Lay the strip out before placing the pages: in multiline mode its row count decides how
        // tall it is, and so where the pages begin.
        EnsureTabs();

        var content = ContentArea;

        for (int i = 0; i < Controls.Count; i++)
        {
            Controls[i].SetArrangedBounds(content);
        }

        // Rebuild the strip against the fresh page positions, which also places each title
        // control over its tab.
        ArrangeTitleControls();
    }

    /// <summary>
    /// Places each page's title control over its tab, in the page's own space: the strip rect
    /// translated by the page's position, which every page shares, so a title control's bounds
    /// are stable whichever page is showing.
    /// </summary>
    private void ArrangeTitleControls()
    {
        for (int i = 0; i < _titleControls.Count && i < Controls.Count; i++)
        {
            var title = _titleControls[i];
            if (title is null || i >= _tabRects.Count)
            {
                continue;
            }

            var page = Controls[i];
            var tab = _tabRects[i];
            var area = new SKRect(
                tab.Left - page.Left + TabPadding,
                tab.Top - page.Top,
                tab.Right - page.Left - TabPadding,
                tab.Bottom - page.Top - IndicatorHeight);

            var measured = title.Measure(new SKSize(
                MathF.Max(0f, area.Width),
                MathF.Max(0f, area.Height)));

            float width = Math.Min(measured.Width, area.Width);
            float height = Math.Min(measured.Height, area.Height);
            float left = area.Left + MathF.Max(0f, (area.Width - width) / 2f);
            float top = area.Top + MathF.Max(0f, (area.Height - height) / 2f);

            title.SetArrangedBounds(new SKRect(left, top, left + width, top + height));
        }
    }

    /// <summary>
    /// Fills the surface and draws the frame, both behind the strip and the pages, and greys the fill
    /// out while the control is disabled.
    /// </summary>
    protected override void OnPaintBackground(SKCanvas canvas, SKRect rect)
    {
        Painter.Fill(canvas, rect, EffectiveEnabled ? EffectiveBackColor : Theme.DisabledBackground, Border.Corners);
        Painter.DrawBorder(canvas, rect, Theme.Border, FrameWidth, Border.Corners);
    }

    /// <summary>
    /// Lays the tabs out if they are dirty, draws the rule under the strip, then paints the tabs
    /// clipped to the strip - and to the tab viewport, which leaves the arrow buttons clear - and
    /// the focus ring around the selected one.
    /// </summary>
    protected override void OnPaint(SKCanvas canvas, SKRect rect)
    {
        EnsureTabs();

        var content = ContentArea;

        // The rule under the strip runs the full width, so the tabs read as sitting on the content
        // surface rather than floating above it.
        Painter.Fill(
            canvas,
            new SKRect(rect.Left + FrameWidth, content.Top - IndicatorHeight, rect.Right - FrameWidth, content.Top),
            Theme.Border);

        canvas.Save();
        canvas.ClipRect(new SKRect(rect.Left, rect.Top, rect.Right, content.Top));
        canvas.Save();
        canvas.ClipRect(_tabViewport);

        for (int i = 0; i < _tabRects.Count; i++)
        {
            PaintTab(canvas, i, _tabRects[i]);
        }

        PaintTitleControls(canvas, content);
        canvas.Restore();

        if (_showScrollArrows)
        {
            PaintScrollArrows(canvas);
        }

        canvas.Restore();

        if (IsFocused && _selectedIndex >= 0 && _selectedIndex < _tabRects.Count)
        {
            Painter.DrawFocusRing(canvas, _tabRects[_selectedIndex], Theme.FocusRing, 1f, 4f);
        }
    }

    /// <summary>
    /// Selects the tab a press landed on, and tracks the hot tab under a move, ahead of the
    /// targeted control's own handling. A press on a control inside a title control is claimed by
    /// that control before it can bubble here, and the tab should still come to the front; a move
    /// over such a control likewise never reaches <see cref="OnMouseMove"/>, which is dispatched at
    /// the target only, so the capture pass is the one point that sees the pointer over a title
    /// control. Presses and moves are left unclaimed so the control they target - a title's close
    /// button, say - still receives them in full.
    /// </summary>
    private void OnInputCapture(object sender, InputEventArgs args)
    {
        if (args is not MouseEventArgs mouse || !EffectiveEnabled)
        {
            return;
        }

        if (mouse.Kind == InputEventKind.PointerPress && mouse.Button == MouseButtons.Left)
        {
            EnsureTabs();

            int arrow = ScrollArrowAt(mouse.Location);
            if (arrow >= 0)
            {
                Focus();

                if (arrow == 0)
                {
                    if (CanScrollLeft)
                    {
                        ScrollStripByTab(-1);
                    }
                }
                else if (CanScrollRight)
                {
                    ScrollStripByTab(1);
                }

                mouse.Handled = true;
                return;
            }

            int index = TabIndexFromPoint(mouse.Location);
            if (index >= 0)
            {
                SelectedIndex = index;
            }
        }
        else if (mouse.Kind == InputEventKind.PointerMove)
        {
            UpdateHover(mouse.Location);
        }
    }

    /// <summary>Takes the focus and selects the tab under the pointer, when there is one.</summary>
    /// <remarks>
    /// The bubble half of tab selection, for presses nothing below claimed: a press on the strip
    /// itself, or on a title area that holds no control. Presses a descendant claims are selected
    /// earlier, on the capture pass - see <see cref="OnInputCapture"/>.
    /// </remarks>
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);

        if (e.Button != MouseButtons.Left || !EffectiveEnabled)
        {
            return;
        }

        Focus();

        int index = TabIndexFromPoint(e.Location);
        if (index >= 0)
        {
            SelectedIndex = index;
        }
    }

    /// <summary>Tracks the tab or scroll arrow under the pointer so it can be painted hot.</summary>
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        UpdateHover(e.Location);
    }

    /// <summary>Clears the hot tab and scroll arrow when the pointer leaves the control.</summary>
    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);

        if (_hotIndex == -1 && _hotScrollArrow == -1)
        {
            return;
        }

        _hotIndex = -1;
        _hotScrollArrow = -1;
        Invalidate();
    }

    /// <summary>
    /// Scrolls the strip when the pointer is over it, the overflow mode is
    /// <see cref="TabOverflowMode.ScrollArrows"/> and the tabs overflow; leaves the wheel alone
    /// for the page below otherwise.
    /// </summary>
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);

        if (e.Handled)
        {
            return;
        }

        EnsureTabs();

        if (OverflowMode != TabOverflowMode.ScrollArrows
            || _maxStripOffset <= 0f
            || _tabRects.Count == 0
            || e.Location.Y > ContentArea.Top)
        {
            return;
        }

        float next = Math.Clamp(_stripOffset - MathF.Sign(e.Delta) * StripHeight, 0f, _maxStripOffset);

        if (MathF.Abs(next - _stripOffset) < 0.01f)
        {
            return;
        }

        ScrollStripTo(next);
        e.Handled = true;
    }

    /// <summary>
    /// Moves the selection with Left, Right, Home and End, and steps it with Tab and Shift+Tab, which
    /// stay inside the tab list rather than leaving the control.
    /// </summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (!EffectiveEnabled || e.Handled)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Left:
                SelectedIndex = _selectedIndex - 1;
                e.Handled = true;
                break;

            case Key.Right:
                SelectedIndex = _selectedIndex + 1;
                e.Handled = true;
                break;

            case Key.Home:
                SelectedIndex = 0;
                e.Handled = true;
                break;

            case Key.End:
                SelectedIndex = Controls.Count - 1;
                e.Handled = true;
                break;

            case Key.Tab when (e.Modifiers & Modifiers.Shift) != 0:
                SelectedIndex = _selectedIndex - 1;
                e.Handled = true;
                break;

            case Key.Tab:
                SelectedIndex = _selectedIndex + 1;
                e.Handled = true;
                break;
        }
    }

    /// <inheritdoc />
    protected override void OnGotFocus()
    {
        base.OnGotFocus();
        Invalidate();
    }

    /// <inheritdoc />
    protected override void OnLostFocus()
    {
        base.OnLostFocus();
        Invalidate();
    }

    /// <inheritdoc />
    protected override void OnEnabledChanged()
    {
        base.OnEnabledChanged();
        Invalidate();
    }

    internal override void OnControlAdded(Control control)
    {
        base.OnControlAdded(control);

        _captionTokens.Add(control.AddTextChangedHandler(OnPageCaptionChanged));

        if (control is TabPage page)
        {
            page.TitleControlChanged += OnPageTitleControlChanged;
            _titleTokens.Add(page);
        }

        _tabsDirty = true;
        _ensureSelectionVisible = true;

        if (_selectedIndex < 0)
        {
            _selectedIndex = 0;
        }

        ApplySelection();
        Invalidate();
    }

    internal override void OnControlRemoved(Control control)
    {
        base.OnControlRemoved(control);

        if (control is TabPage removedPage)
        {
            removedPage.TitleControlChanged -= OnPageTitleControlChanged;
            _titleTokens.Remove(removedPage);
        }

        if (_selectedIndex >= Controls.Count)
        {
            _selectedIndex = Controls.Count - 1;
        }

        _tabsDirty = true;
        _ensureSelectionVisible = true;
        ApplySelection();
        Invalidate();
    }

    /// <summary>Releases the caption subscriptions it holds on the pages it added.</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var token in _captionTokens)
            {
                token.Dispose();
            }

            _captionTokens.Clear();

            foreach (var page in _titleTokens)
            {
                page.TitleControlChanged -= OnPageTitleControlChanged;
            }

            _titleTokens.Clear();
        }

        base.Dispose(disposing);
    }

    private SKRect ContentArea
    {
        get
        {
            float inset = FrameWidth;
            var inner = Geometry.Deflate(ClientRect, new Thickness(inset));

            return new SKRect(
                inner.Left,
                MathF.Min(inner.Bottom, inner.Top + _stripHeight),
                inner.Right,
                inner.Bottom);
        }
    }

    private bool CanScrollLeft => _showScrollArrows && _stripOffset > 0.5f;

    private bool CanScrollRight => _showScrollArrows && _stripOffset < _maxStripOffset - 0.5f;

    private void ApplySelection()
    {
        for (int i = 0; i < Controls.Count; i++)
        {
            Controls[i].Visible = i == _selectedIndex;
        }
    }

    private void OnPageCaptionChanged(object? sender)
    {
        _tabsDirty = true;
        _ensureSelectionVisible = true;
        RequestLayout();
        Invalidate();
    }

    private void OnPageTitleControlChanged()
    {
        _tabsDirty = true;
        _ensureSelectionVisible = true;
        RequestLayout();
        Invalidate();
    }

    private void UpdateHover(SKPoint location)
    {
        EnsureTabs();

        int index = TabIndexFromPoint(location);
        int arrow = ScrollArrowAt(location);

        if (index == _hotIndex && arrow == _hotScrollArrow)
        {
            return;
        }

        _hotIndex = index;
        _hotScrollArrow = arrow;
        Invalidate();
    }

    private int ScrollArrowAt(SKPoint point)
    {
        if (!_showScrollArrows)
        {
            return -1;
        }

        if (Geometry.Contains(_scrollLeftRect, point))
        {
            return 0;
        }

        return Geometry.Contains(_scrollRightRect, point) ? 1 : -1;
    }

    private void ScrollStripByTab(int direction)
    {
        if (_tabRects.Count == 0)
        {
            return;
        }

        float inset = FrameWidth;
        float viewportWidth = _tabViewport.Width;
        float target;

        if (direction < 0)
        {
            target = 0f;

            for (int i = 0; i < _tabRects.Count; i++)
            {
                float left = (_tabRects[i].Left - inset) + _stripOffset;

                if (left < _stripOffset - 0.5f && left > target)
                {
                    target = left;
                }
            }
        }
        else
        {
            float rightEdge = _stripOffset + viewportWidth;
            target = _maxStripOffset;

            for (int i = 0; i < _tabRects.Count; i++)
            {
                float right = (_tabRects[i].Right - inset) + _stripOffset;

                if (right > rightEdge + 0.5f)
                {
                    target = right - viewportWidth;
                    break;
                }
            }
        }

        ScrollStripTo(target);
    }

    private void ScrollStripTo(float offset)
    {
        offset = Math.Clamp(offset, 0f, _maxStripOffset);

        if (MathF.Abs(offset - _stripOffset) < 0.01f)
        {
            return;
        }

        _stripOffset = offset;
        _tabsDirty = true;
        EnsureTabs();
        Invalidate();
    }

    private void EnsureTabs()
    {
        if (!_tabsDirty)
        {
            return;
        }

        _tabsDirty = false;
        _tabRects.Clear();
        _captions.Clear();
        _titleControls.Clear();

        float inset = FrameWidth;
        float stripWidth = MathF.Max(0f, ClientRect.Width - (inset * 2f));
        var widths = new List<float>(Controls.Count);
        float total = 0f;

        for (int i = 0; i < Controls.Count; i++)
        {
            var caption = Controls[i].Text;
            _captions.Add(caption);

            // A page with a title control sizes its tab to the control's measured width, clamped
            // to the same bounds as a caption; the caption is only a fallback.
            var title = Controls[i] is TabPage page ? page.TitleControl : null;
            _titleControls.Add(title);

            float contentWidth = title is not null
                ? title.Measure(new SKSize(float.PositiveInfinity, StripHeight)).Width
                : TextRenderer.Measure(caption, EffectiveFont, float.PositiveInfinity, false).Width;

            float width = Math.Clamp(contentWidth + (TabPadding * 2f), MinTabWidth, MaxTabWidth);
            widths.Add(width);
            total += width + TabGap;
        }

        if (widths.Count > 0)
        {
            total -= TabGap;
        }

        if (OverflowMode == TabOverflowMode.ScrollArrows)
        {
            LayoutScrollingTabs(widths, total, stripWidth, inset);
        }
        else
        {
            LayoutMultilineTabs(widths, stripWidth, inset);
        }

        _ensureSelectionVisible = false;

        // The rects just moved - a caption changed, a title control was assigned, the strip
        // scrolled - so the title controls follow them now rather than waiting for a layout pass
        // that may not come: selection changes scroll the strip without laying anything out.
        ArrangeTitleControls();
    }

    private void LayoutMultilineTabs(List<float> widths, float stripWidth, float inset)
    {
        _stripOffset = 0f;
        _maxStripOffset = 0f;
        _showScrollArrows = false;
        _scrollLeftRect = default;
        _scrollRightRect = default;

        float x = inset;
        float y = inset;
        int rows = 1;

        for (int i = 0; i < widths.Count; i++)
        {
            float width = widths[i];

            if (x > inset && x + width > inset + stripWidth + 0.01f)
            {
                x = inset;
                y += StripHeight;
                rows++;
            }

            _tabRects.Add(new SKRect(x, y, x + width, y + StripHeight));
            x += width + TabGap;
        }

        _stripHeight = rows * StripHeight;
        _tabViewport = new SKRect(inset, inset, inset + stripWidth, inset + _stripHeight);
    }

    private void LayoutScrollingTabs(List<float> widths, float total, float stripWidth, float inset)
    {
        _stripHeight = StripHeight;
        _showScrollArrows = total > stripWidth + 0.01f;
        _scrollLeftRect = default;
        _scrollRightRect = default;

        float arrowSpace = _showScrollArrows ? MathF.Min(ScrollArrowWidth * 2f, stripWidth) : 0f;
        float viewportWidth = MathF.Max(0f, stripWidth - arrowSpace);

        _maxStripOffset = MathF.Max(0f, total - viewportWidth);
        _stripOffset = Math.Clamp(_stripOffset, 0f, _maxStripOffset);

        if (_ensureSelectionVisible)
        {
            EnsureSelectedTabVisible(widths, viewportWidth);
            _stripOffset = Math.Clamp(_stripOffset, 0f, _maxStripOffset);
        }

        float x = inset - _stripOffset;
        for (int i = 0; i < widths.Count; i++)
        {
            _tabRects.Add(new SKRect(x, inset, x + widths[i], inset + StripHeight));
            x += widths[i] + TabGap;
        }

        float viewportRight = inset + viewportWidth;
        _tabViewport = new SKRect(inset, inset, viewportRight, inset + StripHeight);

        if (_showScrollArrows)
        {
            float buttonWidth = arrowSpace / 2f;
            _scrollLeftRect = new SKRect(viewportRight, inset, viewportRight + buttonWidth, inset + StripHeight);
            _scrollRightRect = new SKRect(viewportRight + buttonWidth, inset, inset + stripWidth, inset + StripHeight);
        }
    }

    private void EnsureSelectedTabVisible(List<float> widths, float viewportWidth)
    {
        if (_selectedIndex < 0 || _selectedIndex >= widths.Count)
        {
            return;
        }

        float left = 0f;

        for (int i = 0; i < _selectedIndex; i++)
        {
            left += widths[i] + TabGap;
        }

        float right = left + widths[_selectedIndex];

        if (left < _stripOffset)
        {
            _stripOffset = left;
        }
        else if (right > _stripOffset + viewportWidth)
        {
            _stripOffset = right - viewportWidth;
        }
    }

    private int TabIndexFromPoint(SKPoint point)
    {
        EnsureTabs();

        if (!Geometry.Contains(_tabViewport, point))
        {
            return -1;
        }

        for (int i = 0; i < _tabRects.Count; i++)
        {
            if (Geometry.Contains(_tabRects[i], point))
            {
                return i;
            }
        }

        return -1;
    }

    private void PaintTab(SKCanvas canvas, int index, SKRect tab)
    {
        bool selected = index == _selectedIndex;
        bool hot = index == _hotIndex && !selected && EffectiveEnabled;

        if (hot)
        {
            Painter.Fill(canvas, tab, Theme.Splitter, 6f);
        }

        // A tab with a title control shows that control instead of its caption; the control is
        // painted afterwards, over the hot fill, by PaintTitleControls.
        if (_titleControls[index] is null)
        {
            var color = !EffectiveEnabled
                ? Theme.DisabledForeground
                : selected ? EffectiveForeColor : Theme.MutedForeground;

            TextRenderer.Draw(canvas, _captions[index], EffectiveFont, color, tab, ContentAlignment.MiddleCenter);
        }

        if (selected)
        {
            Painter.Fill(
                canvas,
                new SKRect(tab.Left + 8f, tab.Bottom - IndicatorHeight, tab.Right - 8f, tab.Bottom),
                EffectiveEnabled ? Theme.Accent : Theme.DisabledForeground,
                1f);
        }
    }

    private void PaintScrollArrows(SKCanvas canvas)
    {
        if (_scrollLeftRect.Width <= 0f || _scrollRightRect.Width <= 0f)
        {
            return;
        }

        Painter.Fill(
            canvas,
            new SKRect(_scrollLeftRect.Left - 1f, _scrollLeftRect.Top, _scrollLeftRect.Left, _scrollLeftRect.Bottom),
            Theme.Border);

        PaintScrollArrow(canvas, _scrollLeftRect, left: true, CanScrollLeft, _hotScrollArrow == 0);
        PaintScrollArrow(canvas, _scrollRightRect, left: false, CanScrollRight, _hotScrollArrow == 1);
    }

    private void PaintScrollArrow(SKCanvas canvas, SKRect rect, bool left, bool active, bool hot)
    {
        if (hot && active)
        {
            Painter.Fill(canvas, Geometry.Deflate(rect, 2f), Theme.Splitter, 4f);
        }

        var color = !EffectiveEnabled || !active ? Theme.DisabledForeground : Theme.MutedForeground;
        float centerX = rect.MidX;
        float centerY = rect.MidY;
        const float halfWidth = 3f;
        const float halfHeight = 4f;
        float direction = left ? -1f : 1f;

        using var builder = new SKPathBuilder();
        builder.MoveTo(centerX + (direction * halfWidth), centerY - halfHeight);
        builder.LineTo(centerX - (direction * halfWidth), centerY);
        builder.LineTo(centerX + (direction * halfWidth), centerY + halfHeight);

        using var path = builder.Snapshot();
        using var paint = new SKPaint
        {
            Color = color,
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.6f,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
        };

        canvas.DrawPath(path, paint);
    }

    /// <summary>
    /// Paints each page's title control over its tab. The canvas is in this control's space and
    /// a title control's bounds are in its page's space, so the canvas is translated by the
    /// page's offset (into this control's space) first; the caller has already clipped to the
    /// strip.
    /// </summary>
    private void PaintTitleControls(SKCanvas canvas, SKRect pageBounds)
    {
        for (int i = 0; i < _titleControls.Count && i < Controls.Count; i++)
        {
            var title = _titleControls[i];
            if (title is null || i >= _tabRects.Count || !title.Visible)
            {
                continue;
            }

            // Tabs scrolled fully out of the strip need no paint; partially visible ones are
            // handled by the caller's clip.
            if (_tabRects[i].Right <= _tabViewport.Left
                || _tabRects[i].Left >= _tabViewport.Right
                || _tabRects[i].Bottom <= _tabViewport.Top
                || _tabRects[i].Top >= _tabViewport.Bottom)
            {
                continue;
            }

            canvas.Save();
            canvas.Translate(pageBounds.Left, pageBounds.Top);
            title.Render(canvas);
            canvas.Restore();
        }
    }

    /// <summary>
    /// Tests the title controls before the pages: a title control belongs to a page that may be
    /// hidden, so the ordinary child walk would never reach it, and the strip is this control's
    /// own space rather than any page's.
    /// </summary>
    protected override Control? HitTestChildren(SKPoint local)
    {
        EnsureTabs();

        if (!Geometry.Contains(_tabViewport, local))
        {
            return base.HitTestChildren(local);
        }

        for (int i = _titleControls.Count - 1; i >= 0 && i < Controls.Count; i--)
        {
            var title = _titleControls[i];
            if (title is null)
            {
                continue;
            }

            var page = Controls[i];
            var pagePoint = new SKPoint(local.X - page.Left, local.Y - page.Top);
            var hit = title.HitTest(pagePoint);

            if (hit is not null)
            {
                return hit;
            }
        }

        return base.HitTestChildren(local);
    }
}
