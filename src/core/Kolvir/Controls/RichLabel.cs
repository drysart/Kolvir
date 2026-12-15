using System.Globalization;
using System.Text;
using SkiaSharp;

namespace Kolvir;

/// <summary>
/// A label that renders rich text: a sequence of <see cref="TextSpan"/> items that each
/// carry their own formatting (bold, italic, underline, strikethrough, colour, size) and may
/// also place a live control in the text flow - the equivalent of CSS <c>inline-block</c>.
/// </summary>
/// <remarks>
/// <para>
/// Text wraps at the control's width (see <see cref="WrapText"/>) using a greedy line breaker
/// that mixes formatted runs and inline controls. All runs on a line share one natural baseline, so
/// differently sized text stays aligned, unless a span asks to leave it with
/// <see cref="TextSpan.VerticalShift"/>; the line box grows to keep such a run inside the label.
/// Inline controls are aligned to that line's text box using <see cref="TextSpan.InlineAlignment"/>.
/// </para>
/// <para>
/// Spans are not controls: they are lightweight objects owned by the label. A span raises
/// mouse events, which is what makes hyperlinks possible.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var label = new RichLabel { Dock = DockStyle.Top, WrapText = true };
/// label.AddText("Read the ");
/// label.AddLink("documentation", span => OpenDocs()).Tag = "docs";
/// label.AddText(" for details.");
/// label.AddInlineControl(new Button("Retry"), InlineAlignment.Center);
/// </code>
/// </example>
public partial class RichLabel : Control
{
    private Action<object, SpanEventArgs>? _spanClick;
    private enum FragmentKind
    {
        Word,
        Space,
        Break,
        Control,
    }

    private const float HighlightRadius = 2f;

    private readonly TextSpanCollection _spans;

    /// <summary>Fonts derived from a span's style, by the description they were derived at.</summary>
    private readonly Dictionary<(string Family, float Size, int Weight, bool Italic), Font> _derivedFonts = new();
    private Layout? _layout;
    private List<Fragment>? _fragments;

    /// <summary>
    /// Whether a label tokenizes its spans on a threadpool thread as soon as it joins a tree and
    /// knows its font, so a channel full of long messages shapes its glyphs in parallel instead of
    /// one label at a time on the UI thread. On by default; labels with inline controls are always
    /// tokenized during layout, because measuring a control is UI-thread work.
    /// </summary>
    public static bool PreMeasureEnabled { get; set; } = true;

    /// <summary>
    /// Labels with less text than this stay on the synchronous path: queueing a threadpool item
    /// costs more than measuring a handful of words inline.
    /// </summary>
    internal static int PreMeasureMinTextLength { get; set; } = 256;

    private int _premeasureGeneration;
    private int _pendingGeneration;
    private Task<List<Fragment>>? _pendingFragments;
    private readonly IDisposable _addedToTreeToken;
    private readonly IDisposable _removedFromTreeToken;
    private bool _disposed;

    /// <summary>Whether a background tokenize is in flight for the current text and font.</summary>
    internal bool HasPendingPreMeasure => _pendingFragments is not null || _pendingSk is not null;
    private TextSpan? _hoverSpan;
    private TextSpan? _pressedSpan;
    private bool _wrapText = true;
    private float _lineSpacing;

    /// <summary>
    /// Creates an empty label: it auto-sizes, wraps at the control's width and selects partially.
    /// </summary>
    public RichLabel()
    {
        _spans = new TextSpanCollection(this);
        _addedToTreeToken = AddAddedToTreeHandler(_ => TrySchedulePreMeasure());
        _removedFromTreeToken = AddRemovedFromTreeHandler(_ => ClearLayoutCache());
        AutoSize = true;
        SelectionStyle = SelectionStyle.Partial;
    }

    /// <summary>Creates a label from a set of spans.</summary>
    public RichLabel(params TextSpan[] spans)
        : this()
    {
        _spans.AddRange(spans);
    }

    /// <summary>Adds a handler that runs when a span is clicked (pressed and released over the same span).</summary>
    public IDisposable AddSpanClickHandler(Action<object, SpanEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _spanClick += handler;
        return new HandlerToken<Action<object, SpanEventArgs>>(RemoveSpanClickHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddSpanClickHandler"/> added.</summary>
    public void RemoveSpanClickHandler(Action<object, SpanEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _spanClick -= handler;
    }

    /// <summary>The formatted runs of this label, in flow order.</summary>
    public TextSpanCollection Spans => _spans;

    /// <summary>
    /// Spans derive their own font from the effective font, and the layout is built from those, so
    /// a font change - assigned here, inherited from an ancestor, or a new theme face - throws both
    /// away. The layout pass that follows re-tokenizes with the new font.
    /// </summary>
    protected override void OnAppearanceChanged()
    {
        ClearDerivedFonts();
        ClearLayoutCache();
        TrySchedulePreMeasure();
    }

    /// <summary>When true (the default) lines break at the control's width.</summary>
    public bool WrapText
    {
        get => _wrapText;
        set
        {
            if (_wrapText == value)
            {
                return;
            }

            _wrapText = value;
            InvalidateLayout();
        }
    }

    /// <summary>Extra vertical space between two lines, in logical pixels.</summary>
    public float LineSpacing
    {
        get => _lineSpacing;
        set
        {
            value = MathF.Max(0f, value);
            if (MathF.Abs(_lineSpacing - value) < 0.01f)
            {
                return;
            }

            _lineSpacing = value;
            InvalidateLayout();
        }
    }

    /// <summary>Placement of the text block inside the content area.</summary>
    public ContentAlignment TextAlign { get; set; } = ContentAlignment.TopLeft;

    /// <summary>
    /// Concatenation of the span texts. Assigning replaces the spans with a single plain span.
    /// </summary>
    public override string Text
    {
        get
        {
            if (_spans.Count == 0)
            {
                return string.Empty;
            }

            if (_spans.Count == 1)
            {
                return _spans[0].Text;
            }

            var builder = new System.Text.StringBuilder();
            foreach (var span in _spans)
            {
                if (span.Control is null)
                {
                    builder.Append(span.Text);
                }
            }

            return builder.ToString();
        }

        set
        {
            var text = value ?? string.Empty;
            if (string.Equals(text, Text, StringComparison.Ordinal))
            {
                return;
            }

            _spans.Clear();
            if (text.Length > 0)
            {
                _spans.Add(new TextSpan(text));
            }

            OnTextChanged();
        }
    }

    /// <summary>Adds a plain span and returns it.</summary>
    public TextSpan AddText(string? text) => AddSpan(new TextSpan(text));

    /// <summary>
    /// Adds a span styled as a hyperlink: accent colour, underlined and a hand cursor.
    /// </summary>
    public TextSpan AddLink(string? text, Action<TextSpan>? onClick = null)
    {
        var span = new TextSpan(text)
        {
            ForeColor = ThemeColor.Accent,
            Underline = true,
            HoverBackColor = ThemeColor.Accent,
            Cursor = Kolvir.Cursor.Hand,
        };

        if (onClick is not null)
        {
            span.AddClickHandler((_, e) => onClick(e.Span));
        }

        return AddSpan(span);
    }

    /// <summary>
    /// Adds a control that takes part in the text flow. The control becomes a child of this
    /// label and is positioned by the layout engine.
    /// </summary>
    public TextSpan AddInlineControl(Control control, InlineAlignment alignment = InlineAlignment.Bottom) =>
        AddSpan(TextSpan.ForControl(control, alignment));

    /// <summary>Adds an existing span and returns it.</summary>
    public TextSpan AddSpan(TextSpan span)
    {
        ArgumentNullException.ThrowIfNull(span);
        _spans.Add(span);
        return span;
    }

    /// <summary>Removes every span (and the inline controls they contributed).</summary>
    public void ClearSpans() => _spans.Clear();

    /// <inheritdoc />
    protected override bool MeasureIgnoresHeight => true;

    /// <inheritdoc />
    internal override bool WrapsToItsWidth => _wrapText;

    /// <inheritdoc />
    protected override SKSize MeasureContent(SKSize availableSize)
    {
        if (SkParagraphActive)
        {
            var skLayout = HasInlineControl
                ? RebuildSkLayout(NormalizeWrapWidth(availableSize.Width))
                : EnsureSkLayout(availableSize.Width);
            if (skLayout is not null)
            {
                return new SKSize(MathF.Ceiling(skLayout.Width), MathF.Ceiling(skLayout.Height));
            }
        }

        // A layout is reused for a width because the only other thing it depends on is the text,
        // and a change to that drops it. An inline control is the exception: it is measured as part
        // of the text flow, so its own size at this moment is part of the answer, and a layout built
        // before it changed is the wrong answer.
        var layout = HasInlineControl
            ? _layout = BuildLayout(NormalizeWrapWidth(availableSize.Width))
            : EnsureLayout(availableSize.Width)!;

        return new SKSize(MathF.Ceiling(layout.Width), MathF.Ceiling(layout.Height));
    }

    /// <summary>
    /// Reports where the first laid-out line's baseline would sit at <paramref name="size"/>, using
    /// the same layout and block placement <see cref="OnPaint"/> draws with.
    /// </summary>
    /// <param name="size">The size the label is about to be arranged at.</param>
    /// <param name="baseline">The first line's baseline, measured from the label's top edge.</param>
    /// <returns>True when the label has a line of text to align; false when it has none.</returns>
    /// <remarks>
    /// <para>
    /// A mixed line reports an ascent taken across every run font on it, which is the ascent the
    /// line is drawn at, so the answer stays right when the first line mixes sizes.
    /// </para>
    /// <para>
    /// This is the line's <em>natural</em> baseline - the one a run with no
    /// <see cref="TextSpan.VerticalShift"/> sits on - not the shifted baseline of its first run. A
    /// shifted run is the exception to the line, not the line itself, and a neighbour aligning to this
    /// label should line up with the text as a whole. A rise may have grown the line's ascent, and when
    /// it did the natural baseline sits lower by as much as the line grew: the number describes where
    /// the line's box is, which is what a neighbour has to agree with.
    /// </para>
    /// </remarks>
    internal override bool TryGetBaseline(SKSize size, out float baseline)
    {
        baseline = 0f;
        if (size.Height <= 0f)
        {
            return false;
        }

        var content = Geometry.Deflate(new SKRect(0f, 0f, size.Width, size.Height), Padding);
        if (content.Width <= 0f || content.Height <= 0f)
        {
            return false;
        }

        if (SkParagraphActive && TryGetBaselineSk(content, out baseline))
        {
            return true;
        }

        var layout = EnsureLayout(content.Width);
        if (layout is null || layout.Lines.Count == 0)
        {
            return false;
        }

        var first = layout.Lines[0];
        baseline = GetBlockTop(layout, content) + first.Top + first.Ascent;
        return true;
    }

    /// <inheritdoc />
    protected override void OnLayout()
    {
        var content = ContentRect;
        if (content.Width <= 0f)
        {
            _layout = null;
            return;
        }

        if (SkParagraphActive)
        {
            var skLayout = EnsureSkLayout(content.Width);
            if (skLayout is not null)
            {
                PlaceSk(skLayout, content, arrangeControls: true);
                return;
            }
        }

        // The measure that decided this control's height already built the layout for this width in
        // most cases; a width that arrived another way rebuilds it here instead.
        var layout = EnsureLayout(content.Width)!;
        Place(layout, content);
        ApplyInlineBounds(layout);
    }

    /// <inheritdoc />
    public override Cursor GetCursorAt(SKPoint pointInLocal)
    {
        var span = SpanAt(pointInLocal);
        if (span is not null && span.Cursor != Kolvir.Cursor.Default)
        {
            return span.Cursor;
        }

        return base.GetCursorAt(pointInLocal);
    }

    /// <summary>
    /// Paints every line: the hover and press washes first, then the glyphs, then the underlines and
    /// strike-throughs, all in the positions the layout gave them.
    /// </summary>
    protected override void OnPaint(SKCanvas canvas, SKRect rect)
    {
        var content = Geometry.Deflate(rect, Padding);
        if (content.Width <= 0f || content.Height <= 0f)
        {
            return;
        }

        if (SkParagraphActive && TryPaintSk(canvas, content))
        {
            return;
        }

        var layout = EnsureLayout(content.Width);
        if (layout is null)
        {
            return;
        }

        Place(layout, content);

        using var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        using var textPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };

        foreach (var line in layout.Lines)
        {
            DrawSpanHighlights(canvas, layout, line, fill);

            int end = line.Start + line.Count;
            for (int i = line.Start; i < end; i++)
            {
                var fragment = layout.Fragments[i];
                if (fragment.Kind is FragmentKind.Control or FragmentKind.Space || fragment.Length == 0)
                {
                    continue;
                }

                float baseline = fragment.Baseline;
                textPaint.Color = ResolveSpanColor(fragment.Span);
                fragment.Font.Realize().DrawText(
                    canvas,
                    fragment.Source ?? string.Empty,
                    fragment.SourceStart,
                    fragment.Length,
                    fragment.Bounds.Left,
                    baseline,
                    textPaint);
            }

            DrawSpanDecorations(canvas, layout, line, fill);
        }
    }

    /// <summary>
    /// Moves the hover state to the span under the pointer - telling the span it left to raise its
    /// mouse-leave and the one it entered to raise its mouse-enter - and forwards the move to that
    /// span.
    /// </summary>
    protected override void OnMouseMove(MouseEventArgs e)
    {
        var span = SpanAt(e.Location);
        if (!ReferenceEquals(span, _hoverSpan))
        {
            SetHoverSpan(span);
        }

        span?.RaiseMouseMove(new SpanEventArgs(span, e.Location, e.Button, e.Modifiers, e.ClickCount));
        base.OnMouseMove(e);
    }

    /// <summary>
    /// Presses the span under the pointer, if there is one, so it paints as pressed and its own
    /// mouse-down handlers run. Inline controls are excluded, because they receive the mouse
    /// themselves.
    /// </summary>
    protected override void OnMouseDown(MouseEventArgs e)
    {
        var span = SpanAt(e.Location);
        if (span is not null)
        {
            span.IsPressed = true;
            _pressedSpan = span;
            span.RaiseMouseDown(new SpanEventArgs(span, e.Location, e.Button, e.Modifiers, e.ClickCount));
            Invalidate();
        }

        base.OnMouseDown(e);
    }

    /// <summary>
    /// Releases the span that was pressed and, when the release lands on that same span, raises a
    /// click on it and then the label's own span-click event.
    /// </summary>
    protected override void OnMouseUp(MouseEventArgs e)
    {
        var pressed = _pressedSpan;
        _pressedSpan = null;

        if (pressed is not null)
        {
            pressed.IsPressed = false;
            pressed.RaiseMouseUp(new SpanEventArgs(pressed, e.Location, e.Button, e.Modifiers, e.ClickCount));

            if (ReferenceEquals(pressed, SpanAt(e.Location)))
            {
                var args = new SpanEventArgs(pressed, e.Location, e.Button, e.Modifiers, e.ClickCount);
                pressed.RaiseClick(args);
                _spanClick?.Invoke(this, args);
            }

            Invalidate();
        }

        base.OnMouseUp(e);
    }

    /// <summary>
    /// Clears the hovered span, so its highlight goes away and its mouse-leave handler runs.
    /// </summary>
    protected override void OnMouseLeave()
    {
        SetHoverSpan(null);
        base.OnMouseLeave();
    }

    /// <summary>
    /// Clears the hovered and pressed spans when the label is disabled: a disabled control receives
    /// no mouse-leave, so a span hovered at the time would otherwise keep its highlight.
    /// </summary>
    protected override void OnEnabledChanged()
    {
        // Disabling a control does not send it a mouse-leave, so a span hovered or pressed at the
        // time would keep its highlight - and keep painting it, since nothing would clear it.
        if (!EffectiveEnabled)
        {
            _pressedSpan = null;
            SetHoverSpan(null);
        }

        base.OnEnabledChanged();

        if (SkParagraphActive)
        {
            ClearLayoutCache();
            Invalidate();
            TrySchedulePreMeasure();
        }
    }

    internal override void OnControlAdded(Control control)
    {
        ClearLayoutCache();
        base.OnControlAdded(control);
    }

    internal override void OnControlRemoved(Control control)
    {
        ClearLayoutCache();
        base.OnControlRemoved(control);
    }

    /// <summary>Called when one of this label's spans changed and the layout must be rebuilt.</summary>
    internal void OnSpanChanged(TextSpan span)
    {
        if (ReferenceEquals(span, _hoverSpan) || ReferenceEquals(span, _pressedSpan))
        {
            SetHoverSpan(null);
        }

        InvalidateLayout();
    }

    /// <summary>Called when a span moved in the collection but did not change its content.</summary>
    internal void OnSpanMoved() => InvalidateLayout();

    internal void OnSpanAdded(TextSpan span)
    {
        if (span.Control is { } control && !ReferenceEquals(control.Parent, this))
        {
            Controls.Add(control);
        }

        InvalidateLayout();
    }

    internal void OnSpanRemoved(TextSpan span)
    {
        if (ReferenceEquals(span, _hoverSpan) || ReferenceEquals(span, _pressedSpan))
        {
            span.IsMouseOver = false;
            span.IsPressed = false;
            _hoverSpan = null;
            _pressedSpan = null;
        }

        if (span.Control is { } control && ReferenceEquals(control.Parent, this))
        {
            Controls.Remove(control);
        }

        InvalidateLayout();
    }

    /// <summary>
    /// Removes every span and releases the fonts derived for them before the base control is
    /// disposed.
    /// </summary>
    /// <param name="disposing">True when the control is being disposed; false is never passed.</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _disposed = true;
            _addedToTreeToken.Dispose();
            _removedFromTreeToken.Dispose();
            _spans.Clear();
            ClearDerivedFonts();
            ClearLayoutCache();
        }

        base.Dispose(disposing);
    }

    private void InvalidateLayout()
    {
        ClearLayoutCache();
        PerformLayout();
        Invalidate();
    }

    /// <summary>
    /// Drops the built layout and the tokenized text it was built from.
    /// </summary>
    /// <remarks>
    /// Everything that changes the words or the font they are drawn in lands here: the layout holds
    /// both, so nothing about either survives a change to the text, a span, an inline control or the
    /// face.
    /// </remarks>
    private void ClearLayoutCache()
    {
        _layout = null;
        _fragments = null;
        _pendingFragments = null;
        DisposeSkLayout();

        // Anything tokenized in the background was built from the text and font that are being
        // thrown away here, so its result is dropped rather than adopted: the generation is how
        // the adoption in FragmentsFor tells a stale result from a current one.
        DiscardPendingSk();
        _premeasureGeneration++;
    }

    /// <summary>
    /// Starts tokenizing this label's spans on a threadpool thread, if there is anything worth
    /// measuring and a font to measure it with. Called when the label joins a tree and whenever its
    /// appearance changes - the two moments it reliably knows its effective font.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The snapshot is taken here, on the UI thread: each span's text, the font resolved for it and
    /// its vertical shift. The worker then touches only that snapshot - never this label, its spans
    /// or its derived-font cache - and shaping glyphs is all it does, which is the work that used to
    /// serialize on the UI thread when a channel of long messages was attached at once. Each label
    /// gets its own task, so a tree full of labels tokenizes across the machine's cores.
    /// </para>
    /// <para>
    /// Anything that makes the snapshot stale - a span changing, the font changing, the label
    /// leaving the tree - bumps the generation through <see cref="ClearLayoutCache"/> and the result
    /// is discarded on adoption, so a stale measurement can never be laid out. Scheduling never
    /// throws out of a parent assignment: a label that cannot be pre-measured simply measures
    /// during layout, as it always did.
    /// </para>
    /// </remarks>
    private void TrySchedulePreMeasure()
    {
        try
        {
            if (!PreMeasureEnabled || _disposed || Parent is null)
            {
                return;
            }

            if (SkParagraphActive)
            {
                TryScheduleSkPreMeasure();
                return;
            }

            if (_fragments is not null || _pendingFragments is not null)
            {
                return;
            }

            var snapshot = new List<(TextSpan Span, string Text, Font Font)>(_spans.Count);
            int length = 0;

            foreach (var span in _spans)
            {
                if (span.Control is not null)
                {
                    return;
                }

                var text = span.Text;
                if (text.Length == 0)
                {
                    continue;
                }

                snapshot.Add((span, text, ResolveFont(span)));
                length += text.Length;
            }

            if (length < PreMeasureMinTextLength)
            {
                return;
            }

            int generation = _premeasureGeneration;
            _pendingGeneration = generation;
            _pendingFragments = Task.Run(() =>
            {
                var fragments = new List<Fragment>();
                var builder = new FragmentBuilder(fragments);
                int offset = 0;

                foreach (var (span, text, font) in snapshot)
                {
                    builder.TokenizeSpan(span, text, font, ref offset);
                }

                builder.Flush();

                return fragments;
            });
        }
        catch
        {
            _pendingFragments = null;
        }
    }

    private float NormalizeWrapWidth(float width) =>
        _wrapText && width > 0f && float.IsFinite(width) ? width : float.PositiveInfinity;

    private Layout? EnsureLayout(float width)
    {
        var wrapWidth = NormalizeWrapWidth(width);
        if (_layout is not null && _layout.WrapWidth.Equals(wrapWidth))
        {
            return _layout;
        }

        _layout = BuildLayout(wrapWidth);
        return _layout;
    }

    /// <summary>
    /// Returns the span whose glyphs contain the point (control spans are excluded, because the
    /// control itself receives the mouse), or null when the point is over empty space.
    /// </summary>
    public TextSpan? SpanAt(SKPoint pointInLocal)
    {
        var content = ContentRect;
        if (content.Width <= 0f || content.Height <= 0f)
        {
            return null;
        }

        if (SkParagraphActive)
        {
            var skLayout = EnsureSkPlaced(out _);
            if (skLayout is not null)
            {
                return SpanAtSk(skLayout, pointInLocal);
            }
        }

        var layout = EnsureLayout(content.Width);
        if (layout is null)
        {
            return null;
        }

        Place(layout, content);

        for (int i = layout.Lines.Count - 1; i >= 0; i--)
        {
            var line = layout.Lines[i];
            for (int j = line.Start + line.Count - 1; j >= line.Start; j--)
            {
                var fragment = layout.Fragments[j];
                if (fragment.Kind != FragmentKind.Control && Geometry.Contains(fragment.Bounds, pointInLocal))
                {
                    return fragment.Span;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Maps a point to the nearest character boundary in <see cref="Control.Text"/>. The point
    /// snaps to the closest line first, so dragging above or below the text clamps to its ends.
    /// </summary>
    public override float GetSelectionOffset(SKPoint pointInLocal)
    {
        if (SkParagraphActive)
        {
            var skLayout = EnsureSkPlaced(out _);
            return skLayout is null ? 0f : GetSelectionOffsetSk(skLayout, pointInLocal);
        }

        var layout = EnsurePlaced();
        if (layout is null)
        {
            return 0f;
        }

        int nearest = -1;
        float nearestDistance = float.MaxValue;

        for (int i = 0; i < layout.Lines.Count; i++)
        {
            var line = layout.Lines[i];
            if (!TryGetLineBounds(layout, line, out var bounds))
            {
                continue;
            }

            float distance = pointInLocal.Y < bounds.Top
                ? bounds.Top - pointInLocal.Y
                : pointInLocal.Y > bounds.Bottom
                    ? pointInLocal.Y - bounds.Bottom
                    : 0f;

            if (distance < nearestDistance)
            {
                nearestDistance = distance;
                nearest = i;
            }
        }

        return nearest < 0 ? 0f : OffsetInLine(layout, layout.Lines[nearest], pointInLocal.X);
    }

    /// <summary>
    /// Adds one rectangle per line for the selected text, plus the bounds of inline controls the
    /// selection reaches past on both sides.
    /// </summary>
    public override void GetSelectionRects(int start, int length, List<SKRect> output)
    {
        ArgumentNullException.ThrowIfNull(output);

        if (length <= 0)
        {
            return;
        }

        if (SkParagraphActive)
        {
            var skLayout = EnsureSkPlaced(out _);
            if (skLayout is not null)
            {
                GetSelectionRectsSk(skLayout, start, length, output);
                return;
            }
        }

        var layout = EnsurePlaced();
        if (layout is null)
        {
            return;
        }

        int end = start + length;

        foreach (var line in layout.Lines)
        {
            float runLeft = 0f;
            float runRight = 0f;
            SKRect runBounds = default;
            bool inRun = false;

            void Flush()
            {
                if (inRun)
                {
                    output.Add(new SKRect(runLeft, runBounds.Top, runRight, runBounds.Bottom));
                    inRun = false;
                }
            }

            int lineEnd = line.Start + line.Count;
            for (int i = line.Start; i < lineEnd; i++)
            {
                var fragment = layout.Fragments[i];
                if (fragment.Kind == FragmentKind.Control)
                {
                    // A control carries no text, so it only counts as selected when the selection
                    // starts before it and ends after it.
                    Flush();
                    if (fragment.Start > start && fragment.Start < end)
                    {
                        output.Add(fragment.Bounds);
                    }

                    continue;
                }

                int from = Math.Max(start, fragment.Start) - fragment.Start;
                int to = Math.Min(end, fragment.Start + fragment.Length) - fragment.Start;

                if (to <= from)
                {
                    Flush();
                    continue;
                }

                float left = fragment.Bounds.Left + MeasurePrefix(fragment, from);
                float right = fragment.Bounds.Left + MeasurePrefix(fragment, to);

                // Adjacent fragments on a line form one continuous highlight instead of one box
                // per word and space.
                if (inRun && MathF.Abs(left - runRight) <= 0.5f)
                {
                    runRight = MathF.Max(runRight, right);
                }
                else
                {
                    Flush();
                    runLeft = left;
                    runRight = right;
                    runBounds = fragment.Bounds;
                    inRun = true;
                }
            }

            Flush();
        }
    }

    /// <summary>
    /// The selected text with the tags its spans call for, so a copy carries the formatting:
    /// <c>&lt;b&gt;</c>, <c>&lt;i&gt;</c>, <c>&lt;u&gt;</c>, <c>&lt;s&gt;</c> and a
    /// <c>&lt;span style="..."&gt;</c> for colour and size overrides. A selection can start or
    /// end part way through a span, so only the selected slice of each span is wrapped; spans are
    /// contiguous in <see cref="Text"/>, which is exactly how the selection offsets are counted.
    /// Inline controls contribute no text and so no markup.
    /// </summary>
    public override string? GetSelectionHtml(int start, int length)
    {
        if (length <= 0)
        {
            return null;
        }

        var text = Text;
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        start = Math.Clamp(start, 0, text.Length);
        length = Math.Clamp(length, 0, text.Length - start);
        if (length <= 0)
        {
            return null;
        }

        int end = start + length;
        int offset = 0;
        var builder = new StringBuilder();

        foreach (var span in _spans)
        {
            if (span.Control is not null)
            {
                continue;
            }

            var spanText = span.Text;
            int spanStart = offset;
            offset += spanText.Length;

            int from = Math.Max(start, spanStart);
            int to = Math.Min(end, spanStart + spanText.Length);
            if (to <= from)
            {
                continue;
            }

            builder.Append(WrapInTags(span, Html.Escape(spanText.Substring(from - spanStart, to - from))));
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    /// <summary>Wraps already-escaped content in the tags that reproduce a span's formatting.</summary>
    private static string WrapInTags(TextSpan span, string content)
    {
        if (content.Length == 0)
        {
            return content;
        }

        var builder = new StringBuilder(content.Length + 48);

        if (span.Bold)
        {
            builder.Append("<b>");
        }

        if (span.Italic)
        {
            builder.Append("<i>");
        }

        if (span.Underline)
        {
            builder.Append("<u>");
        }

        if (span.Strikethrough)
        {
            builder.Append("<s>");
        }

        var style = StyleOf(span);
        if (style is not null)
        {
            builder.Append("<span style=\"").Append(style).Append("\">");
        }

        builder.Append(content);

        if (style is not null)
        {
            builder.Append("</span>");
        }

        if (span.Strikethrough)
        {
            builder.Append("</s>");
        }

        if (span.Underline)
        {
            builder.Append("</u>");
        }

        if (span.Italic)
        {
            builder.Append("</i>");
        }

        if (span.Bold)
        {
            builder.Append("</b>");
        }

        return builder.ToString();
    }

    /// <summary>The CSS a span's colour and size overrides need, or null when it overrides neither.</summary>
    private static string? StyleOf(TextSpan span)
    {
        StringBuilder? builder = null;

        if (span.ForeColor.TryGetValue<SKColor>(out var color))
        {
            builder = new StringBuilder();
            builder.Append("color:#")
                .Append(color.Red.ToString("X2", CultureInfo.InvariantCulture))
                .Append(color.Green.ToString("X2", CultureInfo.InvariantCulture))
                .Append(color.Blue.ToString("X2", CultureInfo.InvariantCulture));
        }

        if (span.FontSize is { } size)
        {
            builder ??= new StringBuilder();
            if (builder.Length > 0)
            {
                builder.Append(';');
            }

            builder.Append("font-size:")
                .Append(size.ToString("0.##", CultureInfo.InvariantCulture))
                .Append("px");
        }

        return builder?.ToString();
    }

    /// <summary>Returns the laid-out text, placing fragments when the content size changed.</summary>
    private Layout? EnsurePlaced()
    {
        var content = ContentRect;
        if (content.Width <= 0f || content.Height <= 0f)
        {
            return null;
        }

        var layout = EnsureLayout(content.Width);
        if (layout is null)
        {
            return null;
        }

        Place(layout, content);
        return layout;
    }

    private static float OffsetInLine(Layout layout, Line line, float x)
    {
        if (line.Count == 0)
        {
            return 0f;
        }

        int end = line.Start + line.Count;
        for (int i = line.Start; i < end; i++)
        {
            var fragment = layout.Fragments[i];
            if (x <= fragment.Bounds.Right || i == end - 1)
            {
                return OffsetInFragment(fragment, x);
            }
        }

        return 0f;
    }

    private static float OffsetInFragment(Fragment fragment, float x)
    {
        if (fragment.Kind == FragmentKind.Control || fragment.Length == 0)
        {
            return fragment.Start;
        }

        var text = fragment.Text;
        float left = fragment.Bounds.Left;
        int best = 0;
        float bestDistance = MathF.Abs(x - left);

        for (int i = 1; i <= text.Length; i++)
        {
            float boundary = left + (i == text.Length ? fragment.Width : fragment.Font.MeasureWidth(text[..i]));
            float distance = MathF.Abs(x - boundary);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = i;
            }
        }

        return fragment.Start + best;
    }

    private static float MeasurePrefix(Fragment fragment, int count)
    {
        if (count <= 0)
        {
            return 0f;
        }

        return count >= fragment.Length ? fragment.Width : fragment.Font.MeasureWidth(fragment.Text[..count]);
    }

    private static bool TryGetLineBounds(Layout layout, Line line, out SKRect bounds)
    {
        bounds = default;
        bool any = false;
        int end = line.Start + line.Count;

        for (int i = line.Start; i < end; i++)
        {
            var fragment = layout.Fragments[i];
            bounds = any ? SKRect.Union(bounds, fragment.Bounds) : fragment.Bounds;
            any = true;
        }

        return any;
    }

    private void SetHoverSpan(TextSpan? span)
    {
        if (ReferenceEquals(span, _hoverSpan))
        {
            return;
        }

        if (_hoverSpan is not null)
        {
            _hoverSpan.IsMouseOver = false;
            _hoverSpan.RaiseMouseLeave();
        }

        _hoverSpan = span;

        if (_hoverSpan is not null)
        {
            _hoverSpan.IsMouseOver = true;
            _hoverSpan.RaiseMouseEnter();
        }

        Invalidate();
    }

    private void ApplyInlineBounds(Layout layout)
    {
        foreach (var line in layout.Lines)
        {
            int end = line.Start + line.Count;
            for (int i = line.Start; i < end; i++)
            {
                var fragment = layout.Fragments[i];
                if (fragment.Kind == FragmentKind.Control && fragment.Span.Control is { } control)
                {
                    control.SetArrangedBounds(fragment.Bounds);
                }
            }
        }
    }

    /// <summary>
    /// The top of the laid-out block inside <paramref name="content"/> for the label's
    /// <see cref="RichLabel.TextAlign"/>.
    /// </summary>
    /// <remarks>
    /// This is not <see cref="TextRenderer.GetBlockTop"/>: the block's height is the sum of the
    /// lines' own heights plus the line spacing, which a span's size and any inline control both
    /// change, so it is not the line count times a single font's line height.
    /// </remarks>
    private float GetBlockTop(Layout layout, SKRect content) =>
        content.Top + (TextAlign switch
        {
            ContentAlignment.MiddleLeft or ContentAlignment.MiddleCenter or ContentAlignment.MiddleRight
                => (content.Height - layout.Height) / 2f,
            ContentAlignment.BottomLeft or ContentAlignment.BottomCenter or ContentAlignment.BottomRight
                => content.Height - layout.Height,
            _ => 0f,
        });

    /// <summary>Assigns absolute (label-local) bounds to every fragment.</summary>
    private void Place(Layout layout, SKRect content)
    {
        float blockTop = GetBlockTop(layout, content);

        foreach (var line in layout.Lines)
        {
            float lineTop = blockTop + line.Top;
            float x = content.Left + (TextAlign switch
            {
                ContentAlignment.TopCenter or ContentAlignment.MiddleCenter or ContentAlignment.BottomCenter
                    => (content.Width - line.Width) / 2f,
                ContentAlignment.TopRight or ContentAlignment.MiddleRight or ContentAlignment.BottomRight
                    => content.Width - line.Width,
                _ => 0f,
            });

            int end = line.Start + line.Count;
            for (int i = line.Start; i < end; i++)
            {
                var fragment = layout.Fragments[i];
                fragment.Bounds = fragment.Kind == FragmentKind.Control
                    ? new SKRect(x, lineTop + line.Lead + fragment.OffsetY, x + fragment.Width, lineTop + line.Lead + fragment.OffsetY + fragment.Height)
                    : new SKRect(x, lineTop, x + fragment.Width, lineTop + line.Height);

                // Where the run's text is drawn: the line's natural baseline, moved by the run's own
                // shift. Painting and decorations read this one value, so a moved run takes its
                // underline and strike-through with it. The bounds above are the line box, which the
                // shift has already grown, so hit testing and selection cover the moved run too.
                fragment.Baseline = lineTop + line.Ascent - fragment.BaselineShift;

                x += fragment.Width;
            }
        }
    }

    /// <summary>
    /// Fills the hover/press background once per run of adjacent fragments of the same span, so a
    /// highlighted span reads as one continuous shape instead of one rounded box per word and
    /// space.
    /// </summary>
    private void DrawSpanHighlights(SKCanvas canvas, Layout layout, Line line, SKPaint paint)
    {
        var fragments = layout.Fragments;
        int end = line.Start + line.Count;
        for (int i = line.Start; i < end; i++)
        {
            var first = fragments[i];
            var span = first.Span;
            if (first.Kind is FragmentKind.Break or FragmentKind.Control ||
                (!span.IsMouseOver && !span.IsPressed))
            {
                continue;
            }

            var hoverBack = span.EffectiveHoverBackColor;
            if (hoverBack.Alpha == 0)
            {
                continue;
            }

            i = FindRunEnd(fragments, i, end, out float left, out float right);

            paint.Color = span.IsPressed ? WithAlpha(hoverBack, 0x33) : hoverBack;
            var rect = new SKRect(left, first.Bounds.Top, right, first.Bounds.Bottom);
            canvas.DrawRoundRect(rect, HighlightRadius, HighlightRadius, paint);
        }
    }

    /// <summary>
    /// Draws underlines and strike-throughs once per run of adjacent fragments of the same span,
    /// so a decoration continues across the spaces between words instead of restarting per word.
    /// </summary>
    private void DrawSpanDecorations(SKCanvas canvas, Layout layout, Line line, SKPaint paint)
    {
        var fragments = layout.Fragments;
        int end = line.Start + line.Count;
        for (int i = line.Start; i < end; i++)
        {
            var first = fragments[i];
            var span = first.Span;
            if (first.Kind is FragmentKind.Break or FragmentKind.Control || (!span.Underline && !span.Strikethrough))
            {
                continue;
            }

            i = FindRunEnd(fragments, i, end, out float left, out float right);

            DrawDecorations(canvas, left, right, first.Baseline, first.Font, span, ResolveSpanColor(span), paint);
        }
    }

    /// <summary>
    /// The colour a span's text is painted in: the span's <see cref="TextSpan.EffectiveForeColor"/>,
    /// except while the label is disabled, where every span greys out so a link inside a disabled
    /// panel stops looking live. Resolved while painting so that a link keeps up with the theme
    /// instead of freezing the accent colour it was created with.
    /// </summary>
    private SKColor ResolveSpanColor(TextSpan span) =>
        EffectiveEnabled ? span.EffectiveForeColor : Theme.DisabledForeground;

    /// <summary>
    /// Returns the index of the last fragment in the run of adjacent fragments belonging to the
    /// same span as <paramref name="start"/>, along with the run's horizontal extent. Spaces inside
    /// a run are part of it, so decorations and highlights continue across the gaps between words.
    /// </summary>
    private static int FindRunEnd(List<Fragment> fragments, int start, int limit, out float left, out float right)
    {
        var first = fragments[start];
        left = first.Bounds.Left;
        right = first.Bounds.Right;

        int end = start;
        while (end + 1 < limit)
        {
            var next = fragments[end + 1];
            if (!ReferenceEquals(next.Span, first.Span) ||
                next.Kind is FragmentKind.Break or FragmentKind.Control ||
                next.Bounds.Left > right + 0.5f)
            {
                break;
            }

            right = MathF.Max(right, next.Bounds.Right);
            end++;
        }

        return end;
    }

    private static void DrawDecorations(SKCanvas canvas, float left, float right, float baseline, Font font, TextSpan span, SKColor color, SKPaint paint)
    {
        if (right - left <= 0f)
        {
            return;
        }

        var realized = font.Realize();
        var metrics = realized.SkFont.Metrics;
        float size = font.Size;

        // The fallback for a font that reports no cap height or x-height lives on the realization,
        // so this and a trimmed text box agree about where the letters are.
        float capHeight = realized.CapHeight;
        float xHeight = realized.XHeight;
        float thickness = MathF.Max(1f, metrics.UnderlineThickness ?? 1f);
        paint.Color = color;

        if (span.Underline)
        {
            // Only the magnitude is meaningful: an underline always sits below the baseline.
            float offset = MathF.Abs(metrics.UnderlinePosition.GetValueOrDefault());
            if (offset < 0.01f || offset > size * 0.35f)
            {
                offset = MathF.Max(1.5f, size * 0.12f);
            }

            float y = baseline + offset;
            canvas.DrawRect(new SKRect(left, y - (thickness / 2f), right, y + (thickness / 2f)), paint);
        }

        if (span.Strikethrough)
        {
            // Only the magnitude is meaningful: a strike-through always sits above the baseline,
            // roughly half an x-height up.
            float offset = MathF.Abs(metrics.StrikeoutPosition.GetValueOrDefault());
            if (offset < size * 0.1f || offset > capHeight)
            {
                offset = xHeight * 0.5f;
            }

            float y = baseline - offset;
            canvas.DrawRect(new SKRect(left, y - (thickness / 2f), right, y + (thickness / 2f)), paint);
        }
    }

    private Layout BuildLayout(float wrapWidth)
    {
        if (wrapWidth <= 0f)
        {
            wrapWidth = float.PositiveInfinity;
        }

        var layout = new Layout { WrapWidth = wrapWidth };
        var placed = layout.Fragments;
        bool wrap = float.IsFinite(wrapWidth);

        float x = 0f;
        int lineStart = 0;
        int lineCount = 0;

        void Commit()
        {
            while (lineCount > 0 && placed[placed.Count - 1].Kind == FragmentKind.Space)
            {
                x -= placed[placed.Count - 1].Width;
                placed.RemoveAt(placed.Count - 1);
                lineCount--;
            }

            if (lineCount == 0)
            {
                lineStart = placed.Count;
                x = 0f;
                return;
            }

            layout.Lines.Add(new Line { Start = lineStart, Count = lineCount, Width = x });
            lineStart = placed.Count;
            lineCount = 0;
            x = 0f;
        }

        foreach (var fragment in FragmentsFor(wrapWidth))
        {
            switch (fragment.Kind)
            {
                case FragmentKind.Break:
                {
                    int before = layout.Lines.Count;
                    Commit();
                    if (layout.Lines.Count == before)
                    {
                        // A blank line keeps the paragraph spacing of an empty line.
                        layout.Lines.Add(new Line { Start = placed.Count, Ascent = EffectiveFont.BaselineOffset, Height = EffectiveFont.LineHeight });
                    }

                    break;
                }

                case FragmentKind.Control:
                    if (wrap && x + fragment.Width > wrapWidth && lineCount > 0)
                    {
                        Commit();
                    }

                    placed.Add(fragment);
                    lineCount++;
                    x += fragment.Width;
                    break;

                case FragmentKind.Space:
                    if (lineCount == 0)
                    {
                        break;
                    }

                    placed.Add(fragment);
                    lineCount++;
                    x += fragment.Width;
                    break;

                default:
                    if (wrap && x + fragment.Width > wrapWidth)
                    {
                        if (lineCount > 0)
                        {
                            Commit();
                        }

                        if (fragment.Width > wrapWidth)
                        {
                            var remaining = fragment.Text;
                            int consumed = 0;
                            while (remaining.Length > 0)
                            {
                                int take = FitPrefix(remaining, fragment.Font, wrapWidth);
                                if (take <= 0)
                                {
                                    take = 1;
                                }

                                var piece = new Fragment
                                {
                                    Span = fragment.Span,
                                    Kind = FragmentKind.Word,
                                    Font = fragment.Font,
                                    Shift = fragment.Shift,
                                    Start = fragment.Start + consumed,
                                    Text = remaining[..take],
                                    FontBaselineOffset = fragment.FontBaselineOffset,
                                    FontLineHeight = fragment.FontLineHeight,
                                };
                                piece.Width = fragment.Font.MeasureWidth(piece.Text);

                                placed.Add(piece);
                                lineCount++;
                                x += piece.Width;
                                remaining = remaining[take..];
                                consumed += take;

                                if (remaining.Length > 0)
                                {
                                    Commit();
                                }
                            }

                            break;
                        }
                    }

                    placed.Add(fragment);
                    lineCount++;
                    x += fragment.Width;
                    break;
            }
        }

        Commit();

        float y = 0f;
        for (int i = 0; i < layout.Lines.Count; i++)
        {
            MeasureLine(layout, i);
            var current = layout.Lines[i];
            current.Top = y;
            layout.Lines[i] = current;
            y += current.Height + _lineSpacing;
        }

        layout.Height = layout.Lines.Count > 0 ? y - _lineSpacing : 0f;

        float width = 0f;
        for (int i = 0; i < layout.Lines.Count; i++)
        {
            width = MathF.Max(width, layout.Lines[i].Width);
        }

        layout.Width = width;
        return layout;
    }

    /// <summary>
    /// The text as fragments - one per word, space and break - for the width it is being wrapped at.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Tokenizing does not depend on the width the text is wrapped at: the same words come out of it
    /// whatever room they have, and only where the lines break changes. So it is done once and every
    /// wrap reuses it, which is what turns a resize from re-reading and re-measuring every word into
    /// laying the same fragments out again.
    /// </para>
    /// <para>
    /// An inline control is measured against the width it sits in, so its fragment does depend on
    /// that width and a label holding one tokenizes per wrap instead. Those fragments are one per
    /// control in the text, which is not the cost this avoids.
    /// </para>
    /// </remarks>
    private List<Fragment> FragmentsFor(float wrapWidth)
    {
        if (HasInlineControl)
        {
            return BuildFragments(wrapWidth);
        }

        if (_fragments is not null)
        {
            return _fragments;
        }

        var pending = _pendingFragments;
        if (pending is not null && _pendingGeneration == _premeasureGeneration)
        {
            _pendingFragments = null;

            try
            {
                // The measuring already happened on a threadpool thread, in parallel with every
                // other label attached in the same breath; all that is left here is to wait for
                // this label's share of it, which is normally long finished.
                return _fragments = pending.GetAwaiter().GetResult();
            }
            catch
            {
                // A background tokenize that failed must not fail the layout: fall through and
                // tokenize here, on the UI thread, exactly as a label that never scheduled would.
            }
        }

        return _fragments ??= BuildFragments(wrapWidth);
    }

    private bool HasInlineControl
    {
        get
        {
            foreach (var span in _spans)
            {
                if (span.Control is not null)
                {
                    return true;
                }
            }

            return false;
        }
    }

    private List<Fragment> BuildFragments(float wrapWidth)
    {
        var fragments = new List<Fragment>();
        var builder = new FragmentBuilder(fragments);
        int offset = 0;

        foreach (var span in _spans)
        {
            if (span.Control is { } control)
            {
                var size = MeasureInlineControl(control, wrapWidth);
                builder.AddControl(new Fragment
                {
                    Span = span,
                    Kind = FragmentKind.Control,
                    Start = offset,
                    Width = size.Width,
                    Height = size.Height,
                });
                continue;
            }

            builder.TokenizeSpan(span, span.Text, ResolveFont(span), ref offset);
        }

        builder.Flush();

        return fragments;
    }

    /// <summary>
    /// How many fragments a tokenize buffers before measuring them in one batch: long native calls
    /// are what scale across threadpool threads, so a label of many short spans measures its spans'
    /// words together rather than a span at a time. At ~120 fragments a label's parallel calls were
    /// still short enough to contend; a few hundred fragments is where the parallel calls stop
    /// losing to the serial ones on this platform.
    /// </summary>
    private const int PendingFragmentBatch = 600;

    /// <summary>
    /// Tokenizes spans into a fragment list across both the synchronous path and the threadpool
    /// pre-measure, measuring word and space fragments in batches of one font.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Everything a fragment carries besides its width comes from the arguments - the span itself
    /// for painting identity, its text, its resolved font and its vertical shift - so the same
    /// split runs on a threadpool thread over a snapshot taken while the label was still on the UI
    /// thread, and the two paths cannot disagree about what a fragment holds.
    /// </para>
    /// <para>
    /// Word and space fragments stay buffered until the batch fills or a break or inline control
    /// must come next: those flush first, so fragments always land in the output in reading order.
    /// Within a flush, fragments are measured grouped by the font they are drawn in, not in runs of
    /// consecutive same-font spans: a label that alternates bold and regular word by word is the
    /// common case in rich chat text, and flushing at every font change would measure two fragments
    /// at a time - one short native call per word, which is the slow path this exists to avoid.
    /// Grouping lets every fragment of a font share one long measuring call however many spans of
    /// another font sit between them, which is what makes the native work scale across threads.
    /// </para>
    /// </remarks>
    private sealed class FragmentBuilder
    {
        private readonly List<Fragment> _output;
        private readonly List<FontBatch> _batches = new();
        private int _pendingCount;

        public FragmentBuilder(List<Fragment> output) => _output = output;

        /// <summary>Splits one span's text into word, space and break fragments, in order.</summary>
        public void TokenizeSpan(TextSpan span, string text, Font font, ref int offset)
        {
            var shift = span.VerticalShift is { IsZero: false } value ? value : default(VerticalShift?);
            int index = 0;

            while (index < text.Length)
            {
                char c = text[index];
                if (c == '\r')
                {
                    // A skipped carriage return can never be part of a measured batch: its glyph
                    // advance belongs to no fragment, so buffered fragments measure before it.
                    Flush();
                    index++;
                    offset++;
                    continue;
                }

                if (c == '\n')
                {
                    Flush();
                    _output.Add(new Fragment { Span = span, Kind = FragmentKind.Break, Font = font, Shift = shift, Start = offset });
                    index++;
                    offset++;
                    continue;
                }

                int start = index;
                bool space = char.IsWhiteSpace(c);
                if (space)
                {
                    while (index < text.Length && text[index] != '\n' && char.IsWhiteSpace(text[index]))
                    {
                        index++;
                    }
                }
                else
                {
                    while (index < text.Length && !char.IsWhiteSpace(text[index]))
                    {
                        index++;
                    }
                }

                int length = index - start;

                var batch = BatchFor(font);
                var fragment = new Fragment
                {
                    Span = span,
                    Kind = space ? FragmentKind.Space : FragmentKind.Word,
                    Font = font,
                    Shift = shift,
                    Start = offset,
                    Source = text,
                    SourceStart = start,
                    SourceLength = length,
                    FontBaselineOffset = batch.BaselineOffset,
                    FontLineHeight = batch.LineHeight,
                };

                batch.Add(fragment);
                _output.Add(fragment);
                offset += length;
                _pendingCount++;

                if (_pendingCount >= PendingFragmentBatch)
                {
                    Flush();
                }
            }
        }

        /// <summary>Appends an inline-control fragment, after everything buffered so far.</summary>
        public void AddControl(Fragment fragment)
        {
            Flush();
            _output.Add(fragment);
        }

        /// <summary>Measures whatever is buffered and clears the batches.</summary>
        public void Flush()
        {
            if (_pendingCount == 0)
            {
                return;
            }

            foreach (var batch in _batches)
            {
                batch.Measure();
            }

            foreach (var batch in _batches)
            {
                batch.Clear();
            }

            _pendingCount = 0;
        }

        private FontBatch BatchFor(Font font)
        {
            foreach (var batch in _batches)
            {
                if (ReferenceEquals(batch.Font, font))
                {
                    return batch;
                }
            }

            var created = new FontBatch(font);
            _batches.Add(created);
            return created;
        }

        private sealed class FontBatch
        {
            private readonly List<Fragment> _fragments = new();
            private readonly StringBuilder _joined = new();
            private int[] _starts = new int[16];
            private int[] _lengths = new int[16];
            private float[] _widths = new float[16];

            public FontBatch(Font font)
            {
                Font = font;
                var realized = font.Realize();
                BaselineOffset = realized.BaselineOffset;
                LineHeight = realized.LineHeight;
            }

            public Font Font { get; }

            /// <summary>The font's baseline offset, read once when the batch is created.</summary>
            public float BaselineOffset { get; }

            /// <summary>The font's line height, read once when the batch is created.</summary>
            public float LineHeight { get; }

            public void Add(Fragment fragment) => _fragments.Add(fragment);

            /// <summary>
            /// Measures the buffered fragments as one run: their text is concatenated and the run
            /// measured once, so a flush of hundreds of fragments costs one long native measuring
            /// call however short the spans it came from.
            /// </summary>
            /// <remarks>
            /// Measuring the concatenated runs is an approximation the label already accepts: a
            /// fragment's width can differ from measuring it alone by shaping across a fragment
            /// boundary, and the batched width is the one that is painted. Fragments in one batch
            /// share a font; a formatting change that overlaps them is at most a span away.
            /// </remarks>
            public void Measure()
            {
                int count = _fragments.Count;
                if (count == 0)
                {
                    return;
                }

                if (_starts.Length < count)
                {
                    int size = Math.Max(count, _starts.Length * 2);
                    _starts = new int[size];
                    _lengths = new int[size];
                    _widths = new float[size];
                }

                _joined.Clear();
                int total = 0;
                for (int i = 0; i < count; i++)
                {
                    var fragment = _fragments[i];
                    _starts[i] = total;
                    _lengths[i] = fragment.Length;
                    total += fragment.Length;
                }

                _joined.EnsureCapacity(total);
                for (int i = 0; i < count; i++)
                {
                    var fragment = _fragments[i];
                    if (fragment.Source is { } source)
                    {
                        _joined.Append(source, fragment.SourceStart, fragment.SourceLength);
                    }
                }

                Font.MeasureRunWidths(_joined.ToString(), _starts, _lengths, count, _widths);
                for (int i = 0; i < count; i++)
                {
                    _fragments[i].Width = _widths[i];
                }
            }

            public void Clear() => _fragments.Clear();
        }
    }

    /// <summary>
    /// Measures one line's box: the natural baseline's distance from the top, the extra lead an
    /// overhanging inline control needs, and the total height.
    /// </summary>
    /// <remarks>
    /// A run's <see cref="TextSpan.VerticalShift"/> is resolved here, against the font that run is
    /// painted with, so the line that is measured is the line that is drawn. A rise grows the
    /// ascent and a drop the descent, which is how the box comes to contain the moved run instead of
    /// clipping it. Resolution is not repeated at paint time, which is what keeps the two in step.
    /// </remarks>
    private void MeasureLine(Layout layout, int lineIndex)
    {
        var line = layout.Lines[lineIndex];
        var fragments = layout.Fragments;
        int end = line.Start + line.Count;
        float textAscent = 0f;
        float textDescent = 0f;

        for (int i = line.Start; i < end; i++)
        {
            var fragment = fragments[i];
            if (fragment.Kind is FragmentKind.Word or FragmentKind.Space)
            {
                fragment.BaselineShift = ResolveBaselineShift(fragment);
                textAscent = MathF.Max(textAscent, fragment.FontBaselineOffset + fragment.BaselineShift);
                textDescent = MathF.Max(textDescent, fragment.FontLineHeight - fragment.FontBaselineOffset - fragment.BaselineShift);
            }
        }

        float textHeight = textAscent + textDescent;
        float top = 0f;
        float bottom = textHeight;

        for (int i = line.Start; i < end; i++)
        {
            var fragment = fragments[i];
            if (fragment.Kind != FragmentKind.Control)
            {
                continue;
            }

            fragment.OffsetY = fragment.Span.InlineAlignment switch
            {
                InlineAlignment.Top => 0f,
                InlineAlignment.Center => (textHeight - fragment.Height) / 2f,
                _ => textHeight - fragment.Height,
            };

            top = MathF.Min(top, fragment.OffsetY);
            bottom = MathF.Max(bottom, fragment.OffsetY + fragment.Height);
        }

        line.Ascent = textAscent - top;
        line.Lead = -top;
        line.Height = MathF.Max(bottom - top, textHeight);
        layout.Lines[lineIndex] = line;
    }

    /// <summary>
    /// The distance <paramref name="fragment"/> is painted from its line's natural baseline, positive
    /// up, in logical pixels.
    /// </summary>
    /// <remarks>
    /// The units resolve against the fragment's own font - the one this run is drawn with, derived from
    /// the span's size, weight, slant and family - rather than the label's, so a run that overrides its
    /// <see cref="TextSpan.FontSize"/> is moved by that size's x-height and cap height.
    /// </remarks>
    private static float ResolveBaselineShift(Fragment fragment) =>
        fragment.Shift is { } shift ? shift.Resolve(fragment.Font.Realize()) : 0f;

    private static SKSize MeasureInlineControl(Control control, float wrapWidth)
    {
        var available = new SKSize(
            float.IsFinite(wrapWidth) ? MathF.Max(0f, wrapWidth) : float.PositiveInfinity,
            float.PositiveInfinity);

        var desired = control.Measure(available);
        float width = control.AutoSize || control.Width <= 0f ? desired.Width : control.Width;
        float height = control.AutoSize || control.Height <= 0f ? desired.Height : control.Height;

        return new SKSize(MathF.Max(0f, width), MathF.Max(0f, height));
    }

    /// <summary>Largest prefix of <paramref name="text"/> that fits in <paramref name="maxWidth"/>.</summary>
    private static int FitPrefix(string text, Font font, float maxWidth)
    {
        int low = 0;
        int high = text.Length;

        while (low < high)
        {
            int mid = (low + high + 1) / 2;
            if (font.MeasureWidth(text[..mid]) <= maxWidth)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        return low;
    }

    private Font ResolveFont(TextSpan span)
    {
        if (span.Font is not null)
        {
            return span.Font;
        }

        var effective = EffectiveFont;
        int weight = span.Bold ? Math.Max(700, effective.Weight) : effective.Weight;
        bool italic = span.Italic || effective.Italic;
        float size = span.FontSize is { } spanSize ? spanSize : effective.Size;
        string? family = span.FontFamily;

        if (weight == effective.Weight
            && italic == effective.Italic
            && MathF.Abs(size - effective.Size) < 0.01f
            && (family is null || string.Equals(family, effective.FamilyName, StringComparison.Ordinal)))
        {
            return effective;
        }

        var key = (family ?? effective.FamilyName, MathF.Round(size, 2, MidpointRounding.AwayFromZero), weight, italic);
        if (!_derivedFonts.TryGetValue(key, out var font))
        {
            // A span that names a family asks for a different family and is resolved by name. A span
            // that only changes weight, slant or size is derived from the label's own font, so a face
            // loaded from a file stays on that face instead of being looked up on the machine.
            font = family is null
                ? effective.Derive(size, weight, italic)
                : new Font(family, size, weight, italic);
            _derivedFonts[key] = font;
        }

        return font;
    }

    private void ClearDerivedFonts()
    {
        // Nothing is owned and nothing is disposable: a derived font is a description that
        // re-realizes itself, so dropping the lookup cache is the whole of the cleanup.
        _derivedFonts.Clear();
    }

    private static SKColor WithAlpha(SKColor color, byte alpha) => new(color.Red, color.Green, color.Blue, alpha);

    private sealed class Fragment
    {
        public TextSpan Span = null!;
        public FragmentKind Kind;

        /// <summary>The string the fragment's text was cut from; null when it has no text.</summary>
        public string? Source;

        /// <summary>Where the fragment's text starts in <see cref="Source"/>.</summary>
        public int SourceStart;

        /// <summary>How many characters of <see cref="Source"/> the fragment covers.</summary>
        public int SourceLength;

        private string? _text;

        /// <summary>Assigned while the text is tokenized, from the label's effective font.</summary>
        public Font Font = null!;
        public float Width;
        public float Height;
        public float OffsetY;

        /// <summary>How far the run is painted from its line's natural baseline; positive is up.</summary>
        public float BaselineShift;

        /// <summary>
        /// The span's vertical shift as it was when this fragment was tokenized, or null for none.
        /// Captured with the text so a fragment built off the UI thread resolves the same shift the
        /// synchronous path would, without reading live span state during layout.
        /// </summary>
        public VerticalShift? Shift;

        /// <summary>The absolute baseline the run's text is drawn on, assigned by <see cref="Place"/>.</summary>
        public float Baseline;

        public SKRect Bounds;

        /// <summary>Offset of the fragment's text in the label's <see cref="Text"/>.</summary>
        public int Start;

        /// <summary>The font's baseline offset, captured while the font is realized on whichever thread tokenizes.</summary>
        public float FontBaselineOffset;

        /// <summary>The font's line height, captured with <see cref="FontBaselineOffset"/>.</summary>
        public float FontLineHeight;

        /// <summary>
        /// The fragment's text, cut out of <see cref="Source"/> on first use.
        /// </summary>
        /// <remarks>
        /// Tokenizing and measuring work on the slice in <see cref="Source"/> directly, and painting
        /// draws the slice, so a laid-out label never needs the string. Hit testing, selection and
        /// the rare word split at a wrap boundary ask for it, and pay for it once here.
        /// </remarks>
        public string Text
        {
            get => _text ??= Source is null || SourceLength == 0 ? string.Empty : Source.Substring(SourceStart, SourceLength);
            set
            {
                _text = value;
                Source = value;
                SourceStart = 0;
                SourceLength = value.Length;
            }
        }

        /// <summary>How many characters the fragment covers.</summary>
        public int Length => SourceLength;
    }

    private struct Line
    {
        /// <summary>Index of the line's first fragment in <see cref="Layout.Fragments"/>.</summary>
        public int Start;

        /// <summary>How many of <see cref="Layout.Fragments"/> belong to this line.</summary>
        public int Count;

        public float Width;
        public float Ascent;
        public float Height;
        public float Top;

        /// <summary>How far the line box was pushed down by controls overhanging the text top.</summary>
        public float Lead;
    }

    private sealed class Layout
    {
        /// <summary>The placed fragments of every line, in reading order; each <see cref="Line"/> is a range here.</summary>
        public List<Fragment> Fragments { get; } = new();

        public List<Line> Lines { get; } = new();
        public float Width;
        public float Height;
        public float WrapWidth;
    }
}
