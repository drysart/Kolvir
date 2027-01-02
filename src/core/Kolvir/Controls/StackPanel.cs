using SkiaSharp;

namespace Kolvir;

/// <summary>
/// A container that runs its children along one axis - top to bottom, or left to right - and places
/// each one across the other axis according to its <see cref="Control.HorizontalAlignment"/> or
/// <see cref="Control.VerticalAlignment"/>.
/// </summary>
/// <remarks>
/// <para>
/// A child gets its preferred size along the stacking axis and is, by default, stretched across the
/// stack: the full width of the panel for <see cref="StackOrientation.Vertical"/>, the full
/// height for <see cref="StackOrientation.Horizontal"/>. Setting the matching alignment on a
/// child to <see cref="Alignment.Near"/>, <see cref="Alignment.Center"/> or
/// <see cref="Alignment.Far"/> leaves it at its preferred size across the stack instead, and
/// places it at that edge or in the middle. A child whose <see cref="Control.AutoSize"/> is
/// false keeps the size it was given along the stacking axis, which is how a stack of fixed-height
/// rows is built.
/// </para>
/// <para>
/// Margins still apply: they separate one child from the next along the stack and inset it from the
/// edges across the stack. <see cref="Spacing"/> adds a gap between children without also adding one
/// at the ends of the run.
/// </para>
/// <para>
/// A docked child is not part of the stack. It is placed against the panel's edge the way a docked
/// child of an <see cref="Panel"/> is, and the stack fills what is left, which is how a header
/// or a footer is added to a stack.
/// </para>
/// <para>
/// A child's length along the run is the length the run makes room for: a number of pixels is that
/// number, a share is that fraction of the room the panel has, and <c>auto</c> is what the child
/// measures at. A share is settled by the panel rather than by the child's own pass afterwards, so
/// the slot a child is given is the slot the run advances by - three children at <c>33%</c> sit side
/// by side rather than on top of one another.
/// </para>
/// <para>
/// The run of children is the scrollable content, so the panel scrolls like any other:
/// <see cref="Panel.VerticalScroll"/> for a vertical stack, and
/// <see cref="Panel.HorizontalScroll"/> for a horizontal one. A stack that scrolls arranges only the
/// band of its run that can be seen, one viewport either side of it; the rest is placed when a scroll
/// reaches it. The run keeps the slot it worked out for every child, so painting, hit testing and the
/// scrollable extent are the same as before - what is saved is the pass each unseen child would run
/// over content nothing can paint. A run nested inside one of those children culls by the same rule,
/// against the band its ancestor handed down.
/// </para>
/// </remarks>
public class StackPanel : Panel
{
    private StackOrientation _orientation = StackOrientation.Vertical;
    private float _spacing;
    private bool _alignBaselines;

    // The plans for one pass over the run, kept between passes so a layout does not allocate once
    // per child. Only the horizontal baseline path uses them, so a stack that never turns the
    // feature on never touches the array.
    private RowPlan[] _rowPlans = [];

    // The children of the run, by index, in the order the last arrange pass placed them. A run is
    // ordered along the stacking axis and does not overlap there, so hit testing and painting can
    // binary search for the children that matter instead of walking every one of them. Only the
    // order is kept: the geometry is read back from each child, so a child that is resized or moved
    // outside of a layout pass cannot leave the search looking in the wrong place.
    private readonly List<int> _run = [];

    // Where each of those children was placed, position for position with _run. The slots are kept
    // rather than read back from the children because a child outside the arranged band is given no
    // rectangle at all: it keeps whatever the last pass that could see it left, which is nothing or
    // a position that no longer applies. The run's own copy is what the searches use, so hit testing
    // and painting still put every child where this pass would have put it.
    private readonly List<SKRect> _runSlots = [];

    // The band of content the last pass arranged, along the stacking axis, in content space. A scroll
    // that takes the viewport outside it asks for a pass; anything inside it is already arranged.
    private float _bandStart;
    private float _bandEnd;

    // One viewport of content above and below the visible band is arranged ahead of the scroll, so
    // dragging or wheeling through a screenful costs no pass at all.
    private float _overscan;

    // True while a pass is arranging the band a settled offset left the viewport on, rather than the
    // one the content was first arranged at.
    private bool _repairingBand;

    // The content area the last arrange pass was given, which is the viewport the band was measured
    // against. A band check that runs inside a pass cannot ask the scrollbars for it: they publish the
    // new viewport only after the pass that arranges against it.
    private SKRect _arrangedArea;

    private bool _runValid;

    /// <summary>
    /// Creates a vertical stack with no padding of its own, so that its bounds are exactly the run of
    /// its children.
    /// </summary>
    public StackPanel()
    {
        // A stack is a layout container: its bounds are exactly the run of its children.
        Padding = Thickness.Empty;
    }

    /// <summary>The axis the children are stacked along. Defaults to <see cref="StackOrientation.Vertical"/>.</summary>
    public StackOrientation Orientation
    {
        get => _orientation;
        set
        {
            if (_orientation == value)
            {
                return;
            }

            _orientation = value;
            PerformLayout();
            Invalidate();
        }
    }

    /// <summary>The gap left between one child and the next, in logical pixels. Defaults to zero.</summary>
    public float Spacing
    {
        get => _spacing;
        set
        {
            var clamped = MathF.Max(0f, value);
            if (MathF.Abs(_spacing - clamped) < 0.01f)
            {
                return;
            }

            _spacing = clamped;
            PerformLayout();
            Invalidate();
        }
    }

    /// <summary>
    /// When true, a horizontal stack lines up the children that declare a text baseline - labels,
    /// rich labels, fields and buttons, among others - along that baseline. Defaults to false, and
    /// does nothing to a vertical stack.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A child that declares a baseline is not stretched across the stack: it keeps the height it
    /// measured and is placed by its own <see cref="Control.VerticalAlignment"/> within the run's
    /// own row box. That is what makes the answer knowable - a stretched child's baseline would be
    /// a function of the panel's height, and the panel's height a function of its children - so a
    /// row of labels at different sizes still resolves when the panel is auto-sized.
    /// </para>
    /// <para>
    /// The baselines are then lined up on the lowest of them: the child whose baseline sits lowest
    /// stays where it was placed, and every other participant moves down to meet it. Nothing moves
    /// up, so a row never rises above the position its tallest-aligned child asked for. A child
    /// that reports no baseline is arranged exactly as it always was, in the box the run grew to.
    /// </para>
    /// <para>
    /// The row grows downwards to hold the shifted children, and <see cref="Control.Measure"/>
    /// reports that grown height, so an auto-sized stack is measured tall enough for the row it
    /// then arranges. Turning the property off restores the ordinary arrangement exactly.
    /// </para>
    /// <para>
    /// A horizontal stack with this on declares a baseline of its own - the line it puts its
    /// children on, measured from its top edge - so a flagged stack around it lines the nested
    /// row's text up with the siblings beside it. A stack that is not flagged, or not horizontal,
    /// declares none and is arranged by its parent exactly as it always was.
    /// </para>
    /// </remarks>
    public bool AlignBaselines
    {
        get => _alignBaselines;
        set
        {
            if (_alignBaselines == value)
            {
                return;
            }

            _alignBaselines = value;
            PerformLayout();
            Invalidate();
        }
    }

    /// <summary>
    /// The full layout box the last completed run gave <paramref name="child"/>, including its margin,
    /// in the stack's content coordinates.
    /// </summary>
    /// <remarks>
    /// The run works out a slot for every visible, non-docked child before band culling decides
    /// whether to arrange that child's subtree. This reads the run's own slot, so it is correct even
    /// when the child was skipped by culling and its <see cref="Control.Bounds"/> is stale. Returns
    /// false before the first completed arrangement and when the child is not part of the run.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="child"/> is null.</exception>
    public bool TryGetChildBounds(Control child, out SKRect bounds)
    {
        ArgumentNullException.ThrowIfNull(child);
        bounds = default;

        if (!_runValid)
        {
            return false;
        }

        for (int slot = 0; slot < _run.Count; slot++)
        {
            if (ReferenceEquals(Controls[_run[slot]], child))
            {
                bounds = OuterBoundsOf(slot);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Finds the bottom-most vertical run child whose outer top is before <paramref name="contentY"/>.
    /// </summary>
    /// <param name="contentY">A vertical position in the stack's content coordinates.</param>
    /// <param name="child">The selected child, or null when the position is before the first child.</param>
    /// <param name="bounds">The selected child's full run box, including its margin.</param>
    /// <returns>True when a child was found; false for a horizontal stack, before layout, or before the first child.</returns>
    /// <remarks>
    /// The top comparison is strict, so an item starting exactly at <paramref name="contentY"/> is
    /// not selected. A position in the spacing after an item selects the preceding item, which is
    /// what an anchor needs to preserve a viewport whose bottom lies in that gap. The search is over
    /// the run's own slots, so it works for children band culling left unarranged.
    /// </remarks>
    public bool TryGetChildAtOrBefore(float contentY, out Control? child, out SKRect bounds)
    {
        child = null;
        bounds = default;

        if (!_runValid || Orientation != StackOrientation.Vertical || _run.Count == 0)
        {
            return false;
        }

        int low = 0;
        int high = _run.Count - 1;
        int found = -1;

        while (low <= high)
        {
            int mid = low + ((high - low) / 2);
            var outer = OuterBoundsOf(mid);

            if (outer.Top < contentY)
            {
                found = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        if (found < 0)
        {
            return false;
        }

        child = Controls[_run[found]];
        bounds = OuterBoundsOf(found);
        return true;
    }

    private SKRect OuterBoundsOf(int runSlot) =>
        Geometry.Inflate(_runSlots[runSlot], Controls[_run[runSlot]].Margin);

    /// <summary>
    /// Reports where the line this stack puts its children on would sit at <paramref name="size"/>,
    /// measured from the stack's top edge, so a flagged container around this stack lines the
    /// nested row's text up with the siblings beside it.
    /// </summary>
    /// <param name="size">The size this stack is about to be arranged at.</param>
    /// <param name="baseline">Its row's shared baseline, measured from its top edge.</param>
    /// <returns>
    /// True only for a horizontal stack with <see cref="AlignBaselines"/> on and at least one child
    /// in the run that declares a baseline; false otherwise, so the stack is arranged by its
    /// parent exactly as a child with no text is.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The answer is the arrange pass's own planning done without arranging: every child is given
    /// the slot <see cref="ArrangeHorizontalBaselines"/> would plan at this size, asked for its
    /// baseline there, and the lowest provisional line - margin and the child's own
    /// <see cref="Control.VerticalAlignment"/> included, by <see cref="AlignedTop"/> - is reported
    /// from the top of the run's area rather than from the stack's edge. Nothing is arranged, so a
    /// container may ask at any size and the line has to be the one the real arrangement draws at
    /// that size: the two passes plan alike or the outer row aligns on a line the inner row never
    /// paints, which is what the shared planning in <see cref="PlanRun"/> keeps from happening.
    /// </para>
    /// <para>
    /// Two frame offsets ride on top of that line. The run starts below the stack's border and
    /// padding, which is <see cref="Control.ContentRect"/>'s top at this size. And a child docked
    /// to the top takes its band before the run starts, which pushes the line down by the height
    /// that band occupies in <see cref="Panel.LayoutDockedChildren"/> - measured here, because the
    /// band is not part of the run and nothing else records how tall it was. Children docked to
    /// the other edges take no vertical room from the run and do not move the line.
    /// </para>
    /// <para>
    /// Asking changes no bounds, but it does measure the children, and a measure is not free of
    /// the last pass: a child whose own size owns an axis is planned at that size here exactly as
    /// the arrange pass plans it, so the answer agrees with the arrangement this stack will make
    /// when - and only when - it is arranged at <paramref name="size"/>.
    /// </para>
    /// </remarks>
    internal override bool TryGetBaseline(SKSize size, out float baseline)
    {
        baseline = 0f;
        if (Orientation != StackOrientation.Horizontal || !AlignBaselines || size.Height <= 0f || size.Width <= 0f)
        {
            return false;
        }

        var chrome = Border.Insets(this) + Padding;
        var content = new SKRect(chrome.Left, chrome.Top, size.Width - chrome.Right, size.Height - chrome.Bottom);
        var dockedBand = DockedTopBand(content);
        var area = new SKRect(content.Left, content.Top + dockedBand, content.Right, content.Bottom);

        var row = PlanRun(area, out _, out _);
        if (row.IsEmpty)
        {
            return false;
        }

        baseline = chrome.Top + dockedBand + row.Reference;
        return true;
    }

    /// <summary>
    /// How tall the band at the top of <paramref name="content"/> is, once the children docked to
    /// the top have taken their heights from it.
    /// </summary>
    /// <param name="content">The area the stack's docked children are arranged in.</param>
    /// <returns>The distance from the content's top to where the run starts.</returns>
    /// <remarks>
    /// This is the top-docked share of <see cref="Panel.LayoutDockedChildren"/> alone: each such
    /// child contributes its measured height and its vertical margins, in declaration order, and
    /// nothing here arranges it - asking for a baseline must not move a child. The remaining area
    /// then shrinks from the top by exactly the band, which matches the docking pass whenever the
    /// stack is arranged at the size this band was measured for: the pass gives a top-docked child
    /// the height it measures at the width the pass offers it, which is the width asked here.
    /// </remarks>
    private float DockedTopBand(SKRect content)
    {
        float band = 0f;
        float availableHeight = MathF.Max(0f, content.Height);

        foreach (var child in Controls)
        {
            if (!child.Visible || child.Dock != DockStyle.Top || ExcludedFromLayout(child))
            {
                continue;
            }

            var margin = child.Margin;
            float remaining = MathF.Max(0f, availableHeight - band);
            var available = new SKSize(
                MathF.Max(0f, content.Width - margin.Horizontal),
                MathF.Max(0f, remaining - margin.Vertical));

            float height;
            if (child.SizeOwnsAxis(vertical: false) && child.SizeOwnsAxis(vertical: true))
            {
                height = child.Size.Height;
            }
            else
            {
                var measured = child.Measure(available);
                height = child.SizeOwnsAxis(vertical: true) ? child.Size.Height : MathF.Max(measured.Height, 0f);
            }

            band += margin.Top + height + margin.Bottom;
        }

        return band;
    }

    /// <summary>
    /// An auto-sized stack is as long as the run of its children and as wide (or tall) as the widest
    /// of them. A child that asked for a size in pixels contributes that size rather than a
    /// measurement, which is the size it is drawn at; one that asked for anything else - <c>auto</c>, a
    /// share, or nothing at all - is measured, because that is the only answer available for it. Docked
    /// children are left out: they would fill the panel instead.
    /// </summary>
    /// <remarks>
    /// The request is what is read, never the rectangle this panel arranged the child into: an
    /// arrangement is this panel's decision about the last pass, so a run measured from its own
    /// previous answer can only grow, and a child arranged tall once would keep the stack tall after
    /// its content had come back down. What an <c>auto</c> request means is precisely the measurement
    /// this leaves it to, and a share can only be resolved against the room the panel has.
    /// </remarks>
    protected override SKSize MeasureContent(SKSize availableSize)
    {
        bool vertical = Orientation == StackOrientation.Vertical;
        bool baselines = !vertical && AlignBaselines;
        float length = 0f;
        float breadth = 0f;
        bool first = true;
        int planned = 0;

        if (baselines && _rowPlans.Length < Controls.Count)
        {
            Array.Resize(ref _rowPlans, Controls.Count);
        }

        foreach (var child in Controls)
        {
            if (!child.Visible || child.Dock != DockStyle.None)
            {
                continue;
            }

            // Only a number of pixels is a size of the child's own. Each axis is answered on its own,
            // so a field given a width and nothing else is still as wide as it asked and as tall as it
            // measures.
            bool ownWidth = child.SizeOwnsAxis(vertical: false);
            bool ownHeight = child.SizeOwnsAxis(vertical: true);

            SKSize measured = default;
            if (baselines || !ownWidth || !ownHeight)
            {
                measured = child.Measure(availableSize);
            }

            var size = new SKSize(
                ownWidth ? child.Width.Value : measured.Width,
                ownHeight ? child.Height.Value : measured.Height);

            // A share along the run is a fraction of the room the stack was offered, and the run has
            // to count it as that fraction: the arrange pass places the child at the share, so a
            // measurement that reported its content instead would leave the stack claiming a length
            // its own children do not fit in. Only an unbounded offer has nothing to take a share
            // of, and there the measurement is the only answer there is.
            var shareAlong = vertical ? child.Height : child.Width;
            float along = vertical ? size.Height : size.Width;
            float offerAlong = vertical ? availableSize.Height : availableSize.Width;
            if (shareAlong.IsPercent && float.IsFinite(offerAlong))
            {
                along = MathF.Max(0f, shareAlong.Resolve(offerAlong, along));
                size = vertical ? new SKSize(size.Width, along) : new SKSize(along, size.Height);
            }

            if (!first)
            {
                length += Spacing;
            }

            first = false;
            length += along + (vertical ? child.Margin.Vertical : child.Margin.Horizontal);

            float cross = vertical ? size.Width : size.Height;
            if (baselines)
            {
                // The arrange pass asks for the height the same way, so a child that opted out of
                // auto-sizing without deciding a height of its own has the measurement stand in -
                // a field given a width and nothing else, for one.
                cross = BaselineCrossOf(child, measured);
            }

            breadth = MathF.Max(breadth, cross +
                                         (vertical ? child.Margin.Horizontal : child.Margin.Vertical));

            if (baselines)
            {
                bool measuresMain = child.AutoSize || child.LengthIsMeasured(vertical: false) || !child.SizeOwnsAxis(vertical: false);
                _rowPlans[planned++] = new RowPlan
                {
                    Child = child,
                    Margin = child.Margin,
                    MainLength = MathF.Max(0f, measuresMain ? measured.Width : child.Size.Width),
                    CrossLength = cross,
                    Alignment = child.VerticalAlignment,
                };
            }
        }

        if (baselines && planned > 0)
        {
            breadth = MathF.Max(breadth, BaselineBreadth(planned, breadth));
        }

        var content = vertical ? new SKSize(breadth, length) : new SKSize(length, breadth);

        if (VerticalScroll == ScrollStyle.Always)
        {
            content.Width += ScrollBarThickness;
        }

        if (HorizontalScroll == ScrollStyle.Always)
        {
            content.Height += ScrollBarThickness;
        }

        return content;
    }

    /// <summary>
    /// Runs the children along the stacking axis and places each one across it. Docked children are
    /// placed first and are not part of the run.
    /// </summary>
    protected override SKSize ArrangeChildren(SKRect area)
    {
        // Docked children take their edges first; the stack runs inside what is left of the panel.
        var content = area;
        SetResolveArea(content);

        // A band belongs to one pass. Nothing that is not placed by the run below keeps the band the
        // last pass gave it, or a child that moved out of the run would go on arranging nothing.
        ClearVisibleBands();
        area = LayoutDockedChildren(area);

        _run.Clear();
        _runSlots.Clear();
        _runValid = false;

        // A stack nobody has sized yet has no room to place its run in, and a pass that runs anyway
        // gives every child a zero-length slot. That would overwrite the bounds of a child that chose
        // its own size with zeroes, and the measure that follows would then ask a 0x30 image what it
        // is - which is exactly the size the application assigned, lost. Leave the children alone
        // until there is room; the first pass that has any arranges the run.
        if (area.Width <= 0f || area.Height <= 0f)
        {
            _runValid = true;
            return MeasureExtent(content);
        }

        if (!HasChildren)
        {
            _runValid = true;
            return MeasureExtent(content);
        }

        bool vertical = Orientation == StackOrientation.Vertical;

        if (!vertical && AlignBaselines)
        {
            return ArrangeHorizontalBaselines(area, content);
        }

        float MainStart(SKRect rect) => vertical ? rect.Top : rect.Left;
        float CrossStart(SKRect rect) => vertical ? rect.Left : rect.Top;
        float CrossLength(SKRect rect) => vertical ? rect.Width : rect.Height;
        float MainOf(SKSize size) => vertical ? size.Height : size.Width;
        float CrossOf(SKSize size) => vertical ? size.Width : size.Height;

        SKRect Slot(float mainPosition, float mainLength, float crossPosition, float crossLength) =>
            vertical
                ? new SKRect(crossPosition, mainPosition, crossPosition + crossLength, mainPosition + mainLength)
                : new SKRect(mainPosition, crossPosition, mainPosition + mainLength, crossPosition + crossLength);

        float main = MainStart(area);
        float crossOrigin = CrossStart(area);
        float crossAvailable = CrossLength(area);
        bool first = true;

        // The extent is the union of the run, so it is taken from the same pass that places the
        // children instead of walking them all a second time.
        float right = content.Right;
        float bottom = content.Bottom;

        // What can be seen, in the same space the slots are in, plus one viewport either side. A
        // child whose slot misses it is not given a rectangle: nothing can paint it, and arranging
        // it would cost the child's own pass over content that is not on screen.
        bool cull = BandForArrangement(area, vertical, out float bandStart, out float bandEnd);

        for (int i = 0; i < Controls.Count; i++)
        {
            var child = Controls[i];
            if (!child.Visible || child.Dock != DockStyle.None)
            {
                continue;
            }

            var margin = child.Margin;
            float crossBox = MathF.Max(0f, crossAvailable - (vertical ? margin.Horizontal : margin.Vertical));
            float crossPosition = crossOrigin + (vertical ? margin.Left : margin.Top);

            var alignment = vertical ? child.HorizontalAlignment : child.VerticalAlignment;
            bool stretch = alignment == Alignment.Stretch;

            // A wrapping label measures against the width it is given, so the cross axis has to be
            // the real one even though the stacking axis is free to grow.
            var available = vertical
                ? new SKSize(crossBox, area.Height)
                : new SKSize(area.Width, crossBox);

            // Nothing across the stack has to be measured when the child fills it on the axis being
            // answered and the child keeps its own size on it. Each axis is answered on its own: a
            // child given only its height still has to be measured for its width, and reading the
            // width it started at - zero - would arrange it into nothing. A child that asked for its
            // length along the stack does, though: the length it has was measured at the width of the
            // last pass, and a narrower stack needs more lines, so without this the run is placed one
            // line short and the extent the scrollbar ranges over comes up short with it.
            bool measuresMain = child.AutoSize || child.LengthIsMeasured(vertical) || !child.SizeOwnsAxis(vertical);
            bool measuresCross = child.AutoSize || child.LengthIsMeasured(!vertical) || !child.SizeOwnsAxis(!vertical);
            var desired = measuresMain || measuresCross || !stretch ? child.Measure(available) : default;

            float mainLength = MathF.Max(0f, measuresMain ? MainOf(desired) : MainOf(child.Size));

            // A share along the run is settled here and not left to the child's own pass: the slot is
            // what the run advances by, so a box worked out afterwards from the same share would grow
            // past the slot and be drawn over its neighbour. The basis is the area the child's pass
            // will use, so the two agree rather than merely being close.
            var shareAlong = vertical ? child.Height : child.Width;
            if (shareAlong.IsPercent)
            {
                mainLength = MathF.Max(0f, shareAlong.Resolve(vertical ? content.Height : content.Width, mainLength));
            }

            float crossLength = crossBox;

            if (!stretch)
            {
                var own = MathF.Max(0f, measuresCross ? CrossOf(desired) : CrossOf(child.Size));

                // A child that wraps across the stack was measured against the full cross length, so
                // that is the width it is drawn at. Anything else wraps again inside the narrower box
                // and the height it asked for - the length along the run - was computed for another
                // width, which comes up short by a line.
                crossLength = vertical && child.WrapsToItsWidth ? crossBox : MathF.Min(own, crossBox);
                crossPosition += alignment switch
                {
                    Alignment.Center => (crossBox - crossLength) / 2f,
                    Alignment.Far => crossBox - crossLength,
                    _ => 0f,
                };
            }

            if (!first)
            {
                main += Spacing;
            }

            first = false;

            float mainPosition = main + (vertical ? margin.Top : margin.Left);
            var slot = Slot(mainPosition, mainLength, crossPosition, crossLength);

            if (!cull || InBand(slot, bandStart, bandEnd))
            {
                // This child can be seen, so a run inside it arranges against the part of it the band
                // covers rather than against its whole, mostly invisible, height.
                var band = cull ? BandWithin(slot, bandStart, bandEnd) : (SKRect?)null;
                bool placed = band == child.VisibleBand && slot.Equals(child.Bounds);

                child.SetVisibleBand(band);

                // A repair pass that a settled offset asked for places the children the new band
                // brought in. Everything it placed already, at the same rectangle and against the
                // same band, is left alone: re-arranging it would start the child's whole layout
                // again for a rectangle it already has, once per level of nesting.
                if (!_repairingBand || !placed)
                {
                    child.SetArrangedBounds(slot);
                }
            }
            else
            {
                // Nothing about this child can be painted, so nothing inside it needs placing either.
                child.SetVisibleBand(SKRect.Empty);
            }

            main = mainPosition + mainLength + (vertical ? margin.Bottom : margin.Right);

            _run.Add(i);
            _runSlots.Add(slot);

            var outer = Geometry.Inflate(slot, margin);
            right = MathF.Max(right, outer.Right);
            bottom = MathF.Max(bottom, outer.Bottom);
        }

        RecordBand(bandStart, bandEnd, area);

        _runValid = true;
        return new SKSize(MathF.Max(0f, right - content.Left), MathF.Max(0f, bottom - content.Top));
    }

    /// <summary>
    /// Arranges a horizontal run with <see cref="AlignBaselines"/> on: the children keep their own
    /// widths along the run, the ones that declare a baseline are placed on a shared one, and the
    /// rest are placed by their own alignment.
    /// </summary>
    /// <param name="area">The run's area, after the docked children took their edges.</param>
    /// <param name="content">The panel's content area, which the extent is measured against.</param>
    /// <returns>The size of what the run covers, in the same shape the ordinary pass reports.</returns>
    /// <remarks>
    /// The pass is two walks over the children. The first measures each one, remembers the
    /// rectangle it would get and works out how tall the run's own row box is - the tallest child,
    /// not the panel, so that a panel taller than its content cannot move the baselines. The second
    /// uses that to ask each child for its baseline, picks the lowest as the one to share, and
    /// places everything. Placing in the second walk rather than the first is what lets nothing
    /// move up: the shared baseline is only known once every child has answered.
    /// </remarks>
    private SKSize ArrangeHorizontalBaselines(SKRect area, SKRect content)
    {
        var row = PlanRun(area, out int planned, out float crossAvailable);

        float right = content.Right;
        float bottom = content.Bottom;

        for (int i = 0; i < planned; i++)
        {
            ref var plan = ref _rowPlans[i];

            float top;
            if (plan.Participates)
            {
                // The shared baseline is the lowest any child's own baseline wanted to be, so this
                // is at or below where the child's alignment put it.
                top = area.Top + row.Reference - plan.Baseline;
            }
            else
            {
                if (plan.Alignment == Alignment.Stretch)
                {
                    plan.CrossLength = MathF.Max(0f, crossAvailable - plan.Margin.Vertical);
                }

                float crossBox = MathF.Max(0f, crossAvailable - plan.Margin.Vertical);
                top = area.Top + AlignedTop(plan, crossBox);
            }

            var slot = new SKRect(
                plan.MainPosition,
                top,
                plan.MainPosition + plan.MainLength,
                top + plan.CrossLength);

            plan.Child.SetArrangedBounds(slot);
            _run.Add(plan.Index);
            _runSlots.Add(slot);

            var outer = Geometry.Inflate(slot, plan.Margin);
            right = MathF.Max(right, outer.Right);
            bottom = MathF.Max(bottom, outer.Bottom);
        }

        _runValid = true;
        return new SKSize(MathF.Max(0f, right - content.Left), MathF.Max(0f, bottom - content.Top));
    }

    /// <summary>
    /// Works out the band of content this pass may leave unarranged, in the space the slots are in.
    /// </summary>
    /// <param name="area">The run's area, which is the viewport the panel draws into.</param>
    /// <param name="vertical">True when the run is vertical, so the band is measured down it.</param>
    /// <param name="start">The low end of the band, one viewport below the top of the visible range.</param>
    /// <param name="end">The high end of the band, one viewport above the bottom of it.</param>
    /// <returns>
    /// False when this panel arranges everything: it does not scroll along the run, or the viewport has
    /// no length to measure against, and then there is no band worth keeping anything out of.
    /// </returns>
    /// <remarks>
    /// The visible range is the viewport moved by the content offset, which is the same pair the
    /// painting pass uses to decide what to draw - so whatever the band leaves out could not have been
    /// painted anyway. It is widened by one viewport at each end because a scroll is not a layout
    /// pass: the children a wheel brings in are already arranged, and the pass that arranges more is
    /// only asked for when the viewport leaves this band entirely.
    /// </remarks>
    private bool BandForArrangement(SKRect area, bool vertical, out float start, out float end)
    {
        start = 0f;
        end = 0f;

        var style = vertical ? VerticalScroll : HorizontalScroll;
        float viewportStart = vertical ? area.Top : area.Left;
        float viewportEnd = vertical ? area.Bottom : area.Right;
        float length = viewportEnd - viewportStart;
        float shift = 0f;

        if (style != ScrollStyle.None)
        {
            var offset = ContentOffset;
            shift = vertical ? offset.Y : offset.X;
        }
        else if (VisibleBand is { } inherited)
        {
            // Nothing here scrolls, so the band is the one an ancestor handed down: the part of this
            // run its scroller can actually show, in this panel's own coordinates. A section of a
            // user list is taller than the viewport, so its own rows are culled by the same rule the
            // outer run used on the section.
            viewportStart = vertical ? inherited.Top : inherited.Left;
            viewportEnd = vertical ? inherited.Bottom : inherited.Right;
            length = viewportEnd - viewportStart;
        }
        else
        {
            return false;
        }

        if (length <= 0f)
        {
            return false;
        }

        _overscan = length;
        start = viewportStart - shift - length;
        end = viewportEnd - shift + length;
        return true;
    }

    private void RecordBand(float start, float end, SKRect area)
    {
        _bandStart = start;
        _bandEnd = end;
        _arrangedArea = area;
    }

    /// <summary>Drops the band every child was given, so only this pass's run hands them out again.</summary>
    private void ClearVisibleBands()
    {
        if (!HasChildren)
        {
            return;
        }

        foreach (var child in Controls)
        {
            if (child.VisibleBand is not null)
            {
                child.SetVisibleBand(null);
            }
        }
    }

    /// <summary>True when a slot overlaps the band, along the stacking axis.</summary>
    private bool InBand(SKRect slot, float start, float end)
    {
        bool vertical = Orientation == StackOrientation.Vertical;
        float slotStart = vertical ? slot.Top : slot.Left;
        float slotEnd = vertical ? slot.Bottom : slot.Right;
        return slotEnd > start && slotStart < end;
    }

    /// <summary>
    /// The part of a slot the band covers, along the stacking axis, in the child's own coordinates.
    /// The child spans its whole cross extent: the band only answers which of its children can be
    /// seen, not how wide the ones that can are.
    /// </summary>
    private SKRect BandWithin(SKRect slot, float start, float end)
    {
        if (Orientation == StackOrientation.Vertical)
        {
            float top = MathF.Max(slot.Top, start) - slot.Top;
            float bottom = MathF.Min(slot.Bottom, end) - slot.Top;
            return new SKRect(0f, top, slot.Width, bottom);
        }

        float left = MathF.Max(slot.Left, start) - slot.Left;
        float right = MathF.Min(slot.Right, end) - slot.Left;
        return new SKRect(left, 0f, right, slot.Height);
    }

    /// <summary>
    /// Adds the children a scroll just brought into the band, and leaves the pass alone while the
    /// viewport is still inside what was already arranged.
    /// </summary>
    protected internal override void OnContentMoved()
    {
        if (NeedsBandArrange())
        {
            PerformLayout();
        }
    }

    /// <summary>
    /// The pass ended at a different offset from the one it arranged at, so the band it placed is not
    /// the band the frame will paint. Placing the new one here keeps that inside the same pass.
    /// </summary>
    protected internal override void OnContentSettled(SKRect area)
    {
        if (!NeedsBandArrange())
        {
            return;
        }

        _repairingBand = true;
        try
        {
            ArrangeChildren(area);
        }
        finally
        {
            _repairingBand = false;
        }
    }

    /// <summary>
    /// True when the viewport shows a band this panel has not arranged - the whole point of the
    /// overscan being that a scroll within it costs nothing.
    /// </summary>
    private bool NeedsBandArrange()
    {
        if (!_runValid || _overscan <= 0f)
        {
            return false;
        }

        // The area the last pass arranged in, not the panel's current viewport: inside a pass the
        // scrollbars have not published the new one yet, and reading it would compare against the
        // previous frame's geometry.
        var area = _arrangedArea;
        if (area.Width <= 0f || area.Height <= 0f)
        {
            return false;
        }

        bool vertical = Orientation == StackOrientation.Vertical;
        var offset = ContentOffset;
        float shift = vertical ? offset.Y : offset.X;

        float visibleStart = (vertical ? area.Top : area.Left) - shift;
        float visibleEnd = (vertical ? area.Bottom : area.Right) - shift;

        return visibleStart < _bandStart || visibleEnd > _bandEnd;
    }

    /// <summary>
    /// The first walk of a baseline run: measure every child, remember the rectangle it would
    /// get, work out the run's row box, and ask each child for its baseline at that size.
    /// </summary>
    /// <remarks>
    /// Shared by the arrange pass, which places the children afterwards, and by
    /// <see cref="TryGetBaseline"/>, which calls it to learn where the run's shared line would
    /// fall at a size it is only being asked about. The two must plan the run the same way or
    /// the line this panel declares to its parent would not be the one its children end up on,
    /// so asking measures children at the asked size (cached by epoch and size, as measuring
    /// anywhere is) and quietly re-plans; nothing is arranged, and the next arrange rebuilds
    /// the plans before it uses them.
    /// </remarks>
    /// <param name="area">The run's area, after the docked children took their edges.</param>
    /// <param name="planned">How many children the run holds.</param>
    /// <param name="crossAvailable">
    /// The run's height, which the placement walk aligns and stretches the non-participants in.
    /// </param>
    /// <returns>The row the run's children share, empty when none declares a baseline.</returns>
    private BaselineRow PlanRun(SKRect area, out int planned, out float crossAvailable)
    {
        if (_rowPlans.Length < Controls.Count)
        {
            Array.Resize(ref _rowPlans, Controls.Count);
        }

        float main = area.Left;
        crossAvailable = area.Height;
        bool first = true;
        planned = 0;
        float rowCross = 0f;

        for (int i = 0; i < Controls.Count; i++)
        {
            var child = Controls[i];
            if (!child.Visible || child.Dock != DockStyle.None)
            {
                continue;
            }

            var margin = child.Margin;
            float crossBox = MathF.Max(0f, crossAvailable - margin.Vertical);
            var available = new SKSize(area.Width, crossBox);

            // Everything is measured, including a child that would have been stretched: whether it
            // declares a baseline decides whether it is stretched at all, and only its own size can
            // answer that question.
            bool measuresMain = child.AutoSize || child.LengthIsMeasured(vertical: false) || !child.SizeOwnsAxis(vertical: false);
            var desired = child.Measure(available);
            float mainLength = MathF.Max(0f, measuresMain ? desired.Width : child.Size.Width);
            float ownCross = MathF.Max(0f, BaselineCrossOf(child, desired));

            if (!first)
            {
                main += Spacing;
            }

            first = false;

            float mainPosition = main + margin.Left;
            main = mainPosition + mainLength + margin.Right;

            float crossLength = MathF.Min(ownCross, crossBox);
            _rowPlans[planned++] = new RowPlan
            {
                Child = child,
                Index = i,
                Margin = margin,
                MainPosition = mainPosition,
                MainLength = mainLength,
                CrossLength = crossLength,
                Alignment = child.VerticalAlignment,
            };

            rowCross = MathF.Max(rowCross, crossLength + margin.Vertical);
        }

        return PlanBaselines(planned, rowCross);
    }

    /// <summary>
    /// Asks every child in the run for its baseline at the size it will get, records the answer on
    /// its plan, and collects the row they share.
    /// </summary>
    /// <remarks>
    /// The child's place in the row is its margin plus whatever its own
    /// <see cref="Control.VerticalAlignment"/> says, which is what <see cref="AlignedTop"/> answers;
    /// the rest of the rule is <see cref="BaselineRow"/>'s, so the table asks the same one.
    /// </remarks>
    /// <param name="count">How many plans the run holds.</param>
    /// <param name="rowCross">
    /// The height of the run's own row box - the tallest child and its margins - which is what a
    /// participant's alignment is resolved in.
    /// </param>
    /// <returns>
    /// The row, with every participant that declared a baseline included. Its
    /// <see cref="BaselineRow.Reference"/> is negative infinity when no child declares one.
    /// </returns>
    private BaselineRow PlanBaselines(int count, float rowCross)
    {
        var row = new BaselineRow(rowCross);

        for (int i = 0; i < count; i++)
        {
            ref var plan = ref _rowPlans[i];
            plan.Participates = plan.Child.TryGetBaseline(
                new SKSize(plan.MainLength, plan.CrossLength),
                out plan.Baseline);

            if (!plan.Participates)
            {
                continue;
            }

            float rowBox = MathF.Max(0f, rowCross - plan.Margin.Vertical);
            row.Include(AlignedTop(plan, rowBox), plan.Baseline);
        }

        return row;
    }

    /// <summary>
    /// The height the run needs so that its children share a baseline, given the run's own row box.
    /// </summary>
    /// <remarks>
    /// This is the measure half of the same rule the arrange pass applies: the shared baseline is
    /// the lowest provisional one, and every participant's box reaches from it down by that child's
    /// own descent plus its bottom margin. Using one rule in both passes is what keeps an
    /// auto-sized panel from measuring short and clipping the arranged row.
    /// </remarks>
    /// <param name="count">How many plans the run holds.</param>
    /// <param name="rowCross">The height of the run's own row box.</param>
    /// <returns>The height the run needs, never less than <paramref name="rowCross"/>.</returns>
    private float BaselineBreadth(int count, float rowCross)
    {
        var row = PlanBaselines(count, rowCross);
        if (row.IsEmpty)
        {
            return rowCross;
        }

        for (int i = 0; i < count; i++)
        {
            ref var plan = ref _rowPlans[i];
            if (plan.Participates)
            {
                row.Reserve(plan.Baseline, plan.CrossLength, plan.Margin.Bottom);
            }
        }

        return row.NeededHeight;
    }

    /// <summary>
    /// The height a child contributes to a baseline row: its own when it has decided one, and the
    /// height it measures at otherwise.
    /// </summary>
    /// <remarks>
    /// A control that opted out of auto-sizing may still not have a height - a field given only a
    /// width is the usual case - and a height of zero is the absence of a decision rather than a
    /// request to collapse, so the measurement stands in for it. Without this the child would be
    /// asked for its baseline at a zero-height size, answer that it has none, and be stretched
    /// after all.
    /// </remarks>
    /// <param name="child">The child being planned.</param>
    /// <param name="desired">What it measured at.</param>
    /// <returns>The height its slot should have, before the run's own box caps it.</returns>
    private static float BaselineCrossOf(Control child, SKSize desired) =>
        !child.AutoSize && child.HasOwnHeight && child.Height.IsAbsolute && child.Size.Height > 0f
            ? child.Size.Height
            : desired.Height;

    /// <summary>
    /// The top of a child's box inside a box <paramref name="crossBox"/> tall, before the
    /// baseline shift.
    /// </summary>
    /// <param name="plan">The child's plan.</param>
    /// <param name="crossBox">The height the child has to be placed in.</param>
    /// <returns>The distance from the top of that box to the child's top, margins included.</returns>
    /// <remarks>
    /// <see cref="Alignment.Stretch"/> reads as <see cref="Alignment.Near"/>: a child that reports a
    /// baseline is precisely the one that is not stretched, so there is no larger box for it to fill.
    /// </remarks>
    private static float AlignedTop(in RowPlan plan, float crossBox)
    {
        float offset = plan.Alignment switch
        {
            Alignment.Center => (crossBox - plan.CrossLength) / 2f,
            Alignment.Far => crossBox - plan.CrossLength,
            _ => 0f,
        };

        return plan.Margin.Top + offset;
    }

    /// <summary>
    /// One child's place in a horizontal baseline run: the rectangle along the run that it will
    /// get, and what it answered about its baseline.
    /// </summary>
    private struct RowPlan
    {
        /// <summary>The child this plan arranges.</summary>
        public Control Child;

        /// <summary>Its index in <see cref="ControlCollection"/>, for the paint and hit-test cache.</summary>
        public int Index;

        /// <summary>Its margins, which the panel applies to the slot rather than to the child.</summary>
        public Thickness Margin;

        /// <summary>Where its slot starts along the run.</summary>
        public float MainPosition;

        /// <summary>How long its slot is along the run.</summary>
        public float MainLength;

        /// <summary>How tall its slot is, across the run.</summary>
        public float CrossLength;

        /// <summary>The alignment it asked for across the run.</summary>
        public Alignment Alignment;

        /// <summary>The baseline it reported, from the top of its own box, when it has one.</summary>
        public float Baseline;

        /// <summary>True when the child reported a baseline and takes part in the alignment.</summary>
        public bool Participates;
    }

    /// <summary>Paints the children that can be seen, in the order they were declared.</summary>
    protected override void RenderScrolledChildren(SKCanvas canvas)
    {
        if (!_runValid)
        {
            base.RenderScrolledChildren(canvas);
            return;
        }

        var docked = DockedChildren;
        var (first, last) = VisibleRun();

        if (first > last)
        {
            for (int i = 0; i < docked.Count; i++)
            {
                docked[i].Control.Render(canvas);
            }

            return;
        }

        int firstOrder = _run[first];
        int lastOrder = _run[last];

        // Docked children are not part of the run, so they are painted either side of it. They are
        // few: a stack docks a header or a footer, not a run.
        for (int i = 0; i < docked.Count; i++)
        {
            if (docked[i].Order < firstOrder)
            {
                docked[i].Control.Render(canvas);
            }
        }

        // The run children between the first and last visible one are exactly the visible ones,
        // because the run is in declaration order and the visible children are a contiguous part of
        // it. Walking the declaration order through that span keeps docked children in the right
        // place and paints the rest of the run not at all.
        for (int i = firstOrder; i <= lastOrder; i++)
        {
            Controls[i].Render(canvas);
        }

        for (int i = 0; i < docked.Count; i++)
        {
            if (docked[i].Order > lastOrder)
            {
                docked[i].Control.Render(canvas);
            }
        }
    }

    /// <summary>
    /// Finds the child under a point by searching the run along the stacking axis instead of
    /// walking every child.
    /// </summary>
    protected override Control? HitTestChildren(SKPoint local)
    {
        if (!_runValid)
        {
            return base.HitTestChildren(local);
        }

        // Children are positioned in content coordinates and painted through the offset, so the
        // point is moved into that space to match them.
        var offset = ContentOffset;
        var content = new SKPoint(local.X - offset.X, local.Y - offset.Y);
        float main = Orientation == StackOrientation.Vertical ? content.Y : content.X;

        // Docked children are not in the run, so they are checked one at a time, topmost first.
        var docked = DockedChildren;
        Control? dockedHit = null;
        int dockedOrder = -1;
        for (int i = docked.Count - 1; i >= 0; i--)
        {
            if (docked[i].Control.HitTest(content) is { } hit)
            {
                dockedHit = hit;
                dockedOrder = docked[i].Order;
                break;
            }
        }

        var slot = RunAt(main);
        if (slot >= 0)
        {
            // The run does not overlap along the stacking axis, so this is the only child of the
            // run that can contain the point; declaration order only decides it against a docked
            // child that happens to cover the same place.
            int order = _run[slot];
            if (order > dockedOrder && Controls[order].HitTest(content) is { } hit)
            {
                return hit;
            }
        }

        return dockedHit;
    }

    internal override void OnControlAdded(Control control)
    {
        _runValid = false;
        base.OnControlAdded(control);
    }

    internal override void OnControlRemoved(Control control)
    {
        _runValid = false;
        base.OnControlRemoved(control);
    }

    internal override void OnChildVisibleChanged(Control child)
    {
        // The layout pass a visibility change asks for is deferred to the next frame, so until it
        // runs the cached run would keep painting and hit testing the child where it used to be.
        // Dropping the cache falls back to walking the children until the next arrange pass rebuilds
        // it.
        _runValid = false;
        base.OnChildVisibleChanged(child);
    }

    /// <summary>The run slots that can be seen, as an inclusive range; empty when none can.</summary>
    private (int First, int Last) VisibleRun()
    {
        if (_run.Count == 0)
        {
            return (0, -1);
        }

        bool vertical = Orientation == StackOrientation.Vertical;
        var offset = ContentOffset;

        // The run's slot positions and the offset are content space, so the viewport is taken in
        // that space too: a zoomed panel's viewport covers less content than panel space.
        var viewport = ContentViewportInContentSpace;

        // Content is painted at the offset, so a child is on screen when its own band, shifted by
        // the offset, overlaps the viewport.
        float shift = vertical ? offset.Y : offset.X;
        float low = (vertical ? viewport.Top : viewport.Left) - shift;
        float high = (vertical ? viewport.Bottom : viewport.Right) - shift;

        int first = FirstSlotEndingAfter(low);
        int last = LastSlotStartingBefore(high);
        return (first, last);
    }

    private int FirstSlotEndingAfter(float position)
    {
        int low = 0;
        int high = _run.Count - 1;
        int found = _run.Count;

        while (low <= high)
        {
            int mid = (low + high) >> 1;
            if (MainEndOf(mid) > position)
            {
                found = mid;
                high = mid - 1;
            }
            else
            {
                low = mid + 1;
            }
        }

        return found;
    }

    private int LastSlotStartingBefore(float position)
    {
        int low = 0;
        int high = _run.Count - 1;
        int found = -1;

        while (low <= high)
        {
            int mid = (low + high) >> 1;
            if (MainStartOf(mid) < position)
            {
                found = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return found;
    }

    /// <summary>The run slot whose band contains a position along the stacking axis, or -1.</summary>
    private int RunAt(float main)
    {
        int low = 0;
        int high = _run.Count - 1;

        while (low <= high)
        {
            int mid = (low + high) >> 1;

            if (main < MainStartOf(mid))
            {
                high = mid - 1;
            }
            else if (main >= MainEndOf(mid))
            {
                low = mid + 1;
            }
            else
            {
                return mid;
            }
        }

        return -1;
    }

    private float MainStartOf(int slot)
    {
        var bounds = _runSlots[slot];
        return Orientation == StackOrientation.Vertical ? bounds.Top : bounds.Left;
    }

    private float MainEndOf(int slot)
    {
        var bounds = _runSlots[slot];
        return Orientation == StackOrientation.Vertical ? bounds.Bottom : bounds.Right;
    }
}
