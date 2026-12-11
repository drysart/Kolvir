using SkiaSharp;

namespace Kolvir;

/// <summary>
/// Displays read-only text. Supports single- or multi-line content, alignment,
/// word wrapping and auto-sizing.
/// </summary>
public class Label : Control
{
    /// <summary>The ellipsis the built-in shortening appends: a single horizontal ellipsis.</summary>
    private const string Ellipsis = "…";

    private bool _wrapText;
    private bool _autoEllipsis;
    private EllipsisHandler? _ellipsisHandler;

    /// <summary>Creates a label with no text. It auto-sizes and uses partial selection.</summary>
    public Label()
    {
        AutoSize = true;
        SelectionStyle = SelectionStyle.Partial;
    }

    /// <summary>Creates a label showing <paramref name="text"/>.</summary>
    /// <param name="text">The text to display.</param>
    public Label(string text)
        : this()
    {
        Text = text;
    }

    /// <summary>
    /// Where the text sits inside the content area. Defaults to
    /// <see cref="ContentAlignment.MiddleLeft"/>.
    /// </summary>
    public ContentAlignment TextAlign { get; set; } = ContentAlignment.MiddleLeft;

    /// <summary>When true the text wraps at the control's width.</summary>
    /// <remarks>
    /// Wrapping is what the text is measured at, so switching it changes the height the label answers
    /// with at the room it is given. Assigning it repaints and asks for the layout pass that can give
    /// the label that height; assigning the value it already holds does neither.
    /// </remarks>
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
            Invalidate();
            RequestLayout();
        }
    }

    /// <summary>
    /// When true, text that does not fit the width this label was arranged at is shortened with an
    /// ellipsis instead of being clipped at the edge - or, when <see cref="EllipsisHandler"/> is
    /// set, shortened however that handler decides.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The shortening answers the arranged size, so it is a paint-time decision: a label measured
    /// unlimited keeps its full measured width, and the same label in a narrower cell shortens.
    /// <see cref="WrapText"/> wins over this - a wrapping label reflows instead of truncating - so
    /// the two are never both in effect.
    /// </para>
    /// <para>
    /// With no handler the text is cut at the end: the longest prefix that fits with an ellipsis
    /// appended after it, or nothing at all when even the ellipsis is wider than the room. Assigning
    /// it repaints, because what is displayed changes without the text changing.
    /// </para>
    /// </remarks>
    public bool AutoEllipsis
    {
        get => _autoEllipsis;
        set
        {
            if (_autoEllipsis == value)
            {
                return;
            }

            _autoEllipsis = value;
            Invalidate();
        }
    }

    /// <summary>
    /// How a label with <see cref="AutoEllipsis"/> on shortens text that does not fit: the custom
    /// shortening for cases the built-in end cut does not suit, such as keeping a file name's
    /// extension visible by eliding its middle. Null - the default - uses the built-in end
    /// ellipsis. Assigning a handler while <see cref="AutoEllipsis"/> is off has no visible
    /// effect until it is turned on.
    /// </summary>
    /// <remarks>
    /// The handler receives exactly what it needs to shorten by width rather than by character
    /// count - see <see cref="EllipsisEventArgs"/> - and returns the string to display. It runs on
    /// the paint path, so it should be cheap and side-effect free; if it throws, the built-in
    /// shortening is used instead so a faulty handler cannot take painting down with it.
    /// </remarks>
    public EllipsisHandler? EllipsisHandler
    {
        get => _ellipsisHandler;
        set
        {
            if (_ellipsisHandler == value)
            {
                return;
            }

            _ellipsisHandler = value;
            Invalidate();
        }
    }

    /// <summary>
    /// The text as laid out to be drawn in <paramref name="content"/>: the full <see cref="Control.Text"/>
    /// normally, or its shortened form when <see cref="AutoEllipsis"/> is on, the label is not
    /// wrapping, and the text is wider than the content.
    /// </summary>
    /// <param name="content">The content area the text would be drawn in.</param>
    /// <returns>The string paint, selection and baseline reporting all agree on.</returns>
    /// <remarks>
    /// One computation for all three callers, so the ink, the rectangles a selection gets and the
    /// baseline a row aligns on cannot disagree about which shortening is on screen. A handler's
    /// answer is not cached across paints: the handler runs per paint at a given size, and caching
    /// it against the size would need the same invalidation bookkeeping the measurement cache
    /// already carries for a result that costs a handful of font measurements.
    /// </remarks>
    private string DisplayText(SKRect content)
    {
        var text = Text;
        if (string.IsNullOrEmpty(text) || !AutoEllipsis || WrapText || content.Width <= 0f)
        {
            return text;
        }

        float Measure(string? candidate) => EffectiveFont.MeasureWidth(candidate);

        if (Measure(text) <= content.Width)
        {
            return text;
        }

        var handler = EllipsisHandler;
        if (handler is not null)
        {
            try
            {
                return handler(new EllipsisEventArgs(text, content.Width, content.Size, Measure)) ?? text;
            }
            catch (Exception)
            {
                // A handler is the application's code running on the paint path: if it faults, the
                // label falls back to the built-in shortening rather than failing the whole frame.
            }
        }

        return EndEllipsis(text, content.Width, Measure);
    }

    /// <summary>
    /// The built-in shortening: the longest prefix of <paramref name="text"/> that fits
    /// <paramref name="availableWidth"/> with an ellipsis appended, by binary search over prefixes
    /// so an overlong label costs a measurement per halving rather than one per character.
    /// </summary>
    /// <param name="text">The text that did not fit.</param>
    /// <param name="availableWidth">The content width it has to fit.</param>
    /// <param name="measure">How wide a candidate string measures in this label's font.</param>
    /// <returns>The shortened text, or empty when even the ellipsis alone is too wide.</returns>
    private static string EndEllipsis(string text, float availableWidth, Func<string?, float> measure)
    {
        if (measure(Ellipsis) > availableWidth)
        {
            return string.Empty;
        }

        int lo = 0;
        int hi = text.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (measure(text[..mid] + Ellipsis) <= availableWidth)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return lo == 0 ? Ellipsis : text[..lo] + Ellipsis;
    }

    /// <summary>
    /// The text as it would be drawn at <paramref name="size"/>: the full text, or its shortened
    /// form when <see cref="AutoEllipsis"/> is on and it does not fit that size. Exposed for tests
    /// so the shortening can be asserted without reading pixels back off a surface.
    /// </summary>
    /// <param name="size">The size the label is arranged at.</param>
    /// <returns>The string <see cref="OnPaint"/> draws in that box.</returns>
    internal string DisplayedTextAt(SKSize size) =>
        DisplayText(Geometry.Deflate(new SKRect(0f, 0f, size.Width, size.Height), Padding));

    /// <inheritdoc />
    protected override bool MeasureIgnoresHeight => true;

    /// <inheritdoc />
    protected override SKSize MeasureContent(SKSize availableSize)
    {
        float maxWidth = WrapText
            ? MathF.Max(0f, availableSize.Width)
            : float.PositiveInfinity;

        var measured = MeasureText(Text, maxWidth, WrapText && !float.IsInfinity(maxWidth));
        return new SKSize(MathF.Ceiling(measured.Width), MathF.Ceiling(measured.Height));
    }

    /// <summary>
    /// Reports where the first line of the label's text would sit at <paramref name="size"/>, using
    /// the same layout and alignment <see cref="OnPaint"/> draws with.
    /// </summary>
    /// <param name="size">The size the label is about to be arranged at.</param>
    /// <param name="baseline">The first line's baseline, measured from the label's top edge.</param>
    /// <returns>True when the label has text to align; false for an empty label.</returns>
    internal override bool TryGetBaseline(SKSize size, out float baseline)
    {
        baseline = 0f;
        if (string.IsNullOrEmpty(Text) || size.Height <= 0f)
        {
            return false;
        }

        var content = Geometry.Deflate(new SKRect(0f, 0f, size.Width, size.Height), Padding);
        if (content.Width <= 0f || content.Height <= 0f)
        {
            return false;
        }

        var lines = BuildLines(content);
        if (lines.Count == 0)
        {
            return false;
        }

        baseline = GetTextBaseline(content, lines.Count, TextAlign);
        return true;
    }

    /// <summary>
    /// Draws the text inside the content area, aligned by <see cref="TextAlign"/> and wrapped at the
    /// content width when <see cref="WrapText"/> is set.
    /// </summary>
    protected override void OnPaint(SKCanvas canvas, SKRect rect)
    {
        if (string.IsNullOrEmpty(Text))
        {
            return;
        }

        var content = Geometry.Deflate(rect, Padding);
        DrawText(canvas, DisplayText(content), EffectiveForeColor, content, TextAlign, WrapText);
    }

    /// <summary>
    /// Snaps the point to the nearest line and then to the nearest character boundary on it, so a
    /// drag reads like ordinary text selection over the label's own string.
    /// </summary>
    public override float GetSelectionOffset(SKPoint pointInLocal)
    {
        var content = ContentRect;
        var lines = BuildLines(content);
        if (lines.Count == 0)
        {
            return 0f;
        }

        float lineHeight = TextLineHeight;
        if (lineHeight <= 0f)
        {
            return 0f;
        }

        float top = GetTextTop(content, lines.Count, TextAlign);
        int index = Math.Clamp((int)MathF.Floor((pointInLocal.Y - top) / lineHeight), 0, lines.Count - 1);

        var line = lines[index];
        float left = TextRenderer.GetLineLeft(content, EffectiveFont, line.Text, TextAlign);
        return line.Start + OffsetInLine(line.Text, pointInLocal.X - left);
    }

    /// <summary>Adds one rectangle per line the selection touches, clipped to the text on it.</summary>
    public override void GetSelectionRects(int start, int length, List<SKRect> output)
    {
        ArgumentNullException.ThrowIfNull(output);

        if (length <= 0)
        {
            return;
        }

        var content = ContentRect;
        var lines = BuildLines(content);
        if (lines.Count == 0)
        {
            return;
        }

        int end = start + length;
        float lineHeight = TextLineHeight;
        float top = GetTextTop(content, lines.Count, TextAlign);

        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            int from = Math.Max(start, line.Start);
            int to = Math.Min(end, line.End);
            if (to <= from)
            {
                continue;
            }

            float left = TextRenderer.GetLineLeft(content, EffectiveFont, line.Text, TextAlign);
            float x1 = left + EffectiveFont.MeasureWidth(line.Text[..(from - line.Start)]);
            float x2 = left + EffectiveFont.MeasureWidth(line.Text[..(to - line.Start)]);
            float lineTop = top + (i * lineHeight);
            output.Add(new SKRect(x1, lineTop, MathF.Max(x1, x2), lineTop + lineHeight));
        }
    }

    private List<TextLine> BuildLines(SKRect content) =>
        TextRenderer.BuildTextLines(DisplayText(content), EffectiveFont, content.Width, WrapText);

    /// <summary>Index of the character boundary in <paramref name="line"/> nearest to <paramref name="x"/>.</summary>
    private int OffsetInLine(string line, float x)
    {
        int best = 0;
        float bestDistance = MathF.Abs(x);
        for (int i = 1; i <= line.Length; i++)
        {
            float distance = MathF.Abs(EffectiveFont.MeasureWidth(line[..i]) - x);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = i;
            }
        }

        return best;
    }
}
