using SkiaSharp;

namespace Kolvir;

/// <summary>
/// Displays read-only text. Supports single- or multi-line content, alignment,
/// word wrapping and auto-sizing.
/// </summary>
public class Label : Control
{
    private bool _wrapText;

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
        DrawText(canvas, Text, EffectiveForeColor, content, TextAlign, WrapText);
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
        TextRenderer.BuildTextLines(Text, EffectiveFont, content.Width, WrapText);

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
