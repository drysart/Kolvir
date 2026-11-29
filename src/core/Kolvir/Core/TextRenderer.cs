using SkiaSharp;

namespace Kolvir;

/// <summary>
/// Minimal text layout engine: measurement, greedy word wrapping, alignment and drawing.
/// Kept intentionally small (and allocation-light) so the library stays AOT friendly.
/// </summary>
public static class TextRenderer
{
    /// <summary>
    /// Measures the space <paramref name="text"/> occupies: the width of its widest line and the
    /// height of the block it lays out into. With no <paramref name="textBoxSpec"/> that height is
    /// the line count times the font's line height; a trimmed one reports what the trimming
    /// arithmetic leaves. It uses the same line breaking as <see cref="Draw"/>, so the two agree.
    /// </summary>
    /// <param name="text">
    /// The text to measure. Null or empty measures <see cref="SKSize.Empty"/>.
    /// </param>
    /// <param name="font">The font it will be drawn with.</param>
    /// <param name="maxWidth">The width available, which only matters when wrapping.</param>
    /// <param name="wrap">True to break lines that do not fit into <paramref name="maxWidth"/>.</param>
    /// <param name="textBoxSpec">
    /// Which outer edges of the block are trimmed, and to what. The default trims nothing, which is
    /// the height every caller measured before this parameter existed.
    /// </param>
    /// <param name="lineHeight">
    /// The distance between baselines, or null for the font's own. It never decides the outer edges:
    /// an untrimmed edge comes from the font's ascent, descent and leading, and a trimmed one from
    /// <paramref name="textBoxSpec"/>.
    /// </param>
    /// <returns>The size of the laid-out text.</returns>
    public static SKSize Measure(
        string? text,
        Font font,
        float maxWidth,
        bool wrap,
        TextBoxSpec textBoxSpec = default,
        float? lineHeight = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return SKSize.Empty;
        }

        var lines = BuildTextLines(text, font, maxWidth, wrap);
        float width = 0f;
        foreach (var line in lines)
        {
            width = MathF.Max(width, font.MeasureWidth(line.Text));
        }

        return new SKSize(width, GetBlockHeight(font, lines.Count, textBoxSpec, lineHeight));
    }

    /// <summary>
    /// Draws <paramref name="text"/> inside <paramref name="bounds"/>, breaking it into lines and
    /// aligning the resulting block both ways. Nothing is drawn when the text is empty or the
    /// bounds have no area, so a caller does not have to guard the call.
    /// </summary>
    /// <param name="canvas">The canvas to draw into.</param>
    /// <param name="text">The text to draw, which may contain CR, LF or CRLF line breaks.</param>
    /// <param name="font">The font to draw with.</param>
    /// <param name="color">The colour of the text.</param>
    /// <param name="bounds">The box the text is laid out and aligned in.</param>
    /// <param name="alignment">
    /// Where the text sits in the box, both horizontally and vertically. The default puts it against
    /// the middle of the left edge.
    /// </param>
    /// <param name="wrap">True to break lines that do not fit the width of the box.</param>
    /// <param name="textBoxSpec">
    /// Which outer edges of the block are trimmed, and to what. The default trims nothing.
    /// </param>
    /// <param name="lineHeight">
    /// The distance between baselines, or null for the font's own. <see cref="Measure"/> and
    /// <see cref="GetBlockBaseline"/> take the same pair, which is what keeps a control's measurement,
    /// its ink and its reported baseline one piece of arithmetic.
    /// </param>
    public static void Draw(
        SKCanvas canvas,
        string? text,
        Font font,
        SKColor color,
        SKRect bounds,
        ContentAlignment alignment = ContentAlignment.MiddleLeft,
        bool wrap = false,
        TextBoxSpec textBoxSpec = default,
        float? lineHeight = null)
    {
        if (string.IsNullOrEmpty(text) || bounds.Width <= 0f || bounds.Height <= 0f)
        {
            return;
        }

        var lines = BuildTextLines(text, font, bounds.Width, wrap);
        if (lines.Count == 0)
        {
            return;
        }

        float step = lineHeight ?? font.LineHeight;
        float blockBaseline = GetBlockBaseline(bounds, font, lines.Count, alignment, textBoxSpec, lineHeight);

        using var paint = new SKPaint
        {
            Color = color,
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
        };

        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            float x = GetLineLeft(bounds, font, line.Text, alignment);
            float baseline = blockBaseline + (i * step);
            font.Realize().DrawText(canvas, line.Text, x, baseline, paint);
        }
    }

    /// <summary>
    /// The distance from the top of <paramref name="bounds"/> to the baseline of the first line of a
    /// block laid out in it, which is where <see cref="Draw"/> paints that line.
    /// </summary>
    /// <param name="bounds">The box the text is laid out and aligned in.</param>
    /// <param name="font">The font the block is drawn with.</param>
    /// <param name="lineCount">How many lines the block has been laid out into.</param>
    /// <param name="alignment">
    /// Where the block sits in the box, both horizontally and vertically. The default puts it against
    /// the middle of the left edge.
    /// </param>
    /// <param name="textBoxSpec">
    /// Which outer edges of the block are trimmed, and to what. The default trims nothing.
    /// </param>
    /// <param name="lineHeight">
    /// The distance between baselines, or null for the font's own. The first line sits a fixed
    /// distance below the top of the block, but the step decides the block's height, so a centred or
    /// bottom-aligned block starts at a different place and its baseline moves with it.
    /// </param>
    /// <returns>The baseline of the first line, in the coordinates of <paramref name="bounds"/>.</returns>
    /// <remarks>
    /// <see cref="Draw"/> takes the first line's baseline from here and steps down by the effective
    /// line height for each line after it, so a caller that asks this question gets the number the ink
    /// is actually drawn at rather than a second piece of arithmetic that can drift from it. A control
    /// that reports its baseline to a container uses this, which is what keeps a baseline-aligned row
    /// aligned with the glyphs rather than with the box - and, trimmed to <c>cap</c>, lines the
    /// capitals up across fonts of different sizes.
    /// </remarks>
    public static float GetBlockBaseline(
        SKRect bounds,
        Font font,
        int lineCount,
        ContentAlignment alignment,
        TextBoxSpec textBoxSpec = default,
        float? lineHeight = null) =>
        GetBlockTop(bounds, font, lineCount, alignment, textBoxSpec, lineHeight) +
        GetBlockTopOffset(font, textBoxSpec);

    /// <summary>
    /// Top of the text block inside <paramref name="bounds" /> for the given alignment.
    /// </summary>
    /// <param name="bounds">The box the text is laid out and aligned in.</param>
    /// <param name="font">The font the block is drawn with.</param>
    /// <param name="lineCount">How many lines the block has been laid out into.</param>
    /// <param name="alignment">Where the block sits in the box.</param>
    /// <param name="textBoxSpec">
    /// Which outer edges of the block are trimmed, and to what. The default trims nothing.
    /// </param>
    /// <param name="lineHeight">
    /// The distance between baselines, or null for the font's own. It does not move the top of the
    /// block; only its height, and therefore where a centred or bottom-aligned block starts.
    /// </param>
    public static float GetBlockTop(
        SKRect bounds,
        Font font,
        int lineCount,
        ContentAlignment alignment,
        TextBoxSpec textBoxSpec = default,
        float? lineHeight = null)
    {
        float blockHeight = GetBlockHeight(font, lineCount, textBoxSpec, lineHeight);
        return alignment switch
        {
            ContentAlignment.MiddleLeft or ContentAlignment.MiddleCenter or ContentAlignment.MiddleRight
                => bounds.Top + ((bounds.Height - blockHeight) / 2f),
            ContentAlignment.BottomLeft or ContentAlignment.BottomCenter or ContentAlignment.BottomRight
                => bounds.Bottom - blockHeight,
            _ => bounds.Top,
        };
    }

    /// <summary>
    /// The height of a block of <paramref name="lineCount"/> lines, which is what <see cref="Measure"/>
    /// reports and where <see cref="GetBlockTop"/> starts from.
    /// </summary>
    /// <param name="font">The font the block is drawn with.</param>
    /// <param name="lineCount">How many lines the block has been laid out into.</param>
    /// <param name="textBoxSpec">Which outer edges are trimmed, and to what.</param>
    /// <param name="lineHeight">The distance between baselines, or null for the font's own.</param>
    /// <remarks>
    /// <para>
    /// The arithmetic is the one every measurement and every paint shares:
    /// <c>(lines - 1) * step + top + bottom</c>, where an untrimmed <c>top</c> is the font's ascent and
    /// an untrimmed <c>bottom</c> is its descent plus leading, and a trimmed one is the edge the
    /// <see cref="TextBoxSpec"/> names.
    /// </para>
    /// <para>
    /// The untrimmed case with the font's own line height takes the old expression - the line count
    /// times the line height - rather than this one. The two are the same arithmetic but not always
    /// the same bits, and a control that never asks for a trim must measure exactly what it always
    /// measured.
    /// </para>
    /// </remarks>
    internal static float GetBlockHeight(Font font, int lineCount, TextBoxSpec textBoxSpec, float? lineHeight)
    {
        var realized = font.Realize();

        if (lineHeight is null && !textBoxSpec.TrimsStart && !textBoxSpec.TrimsEnd)
        {
            return lineCount * realized.LineHeight;
        }

        float step = lineHeight ?? realized.LineHeight;
        float top = GetBlockTopOffset(realized, textBoxSpec);
        float bottom = textBoxSpec.TrimsEnd ? textBoxSpec.EndValue(realized) : realized.Descent + realized.Leading;
        return ((lineCount - 1) * step) + top + bottom;
    }

    /// <summary>
    /// Distance from the top of a block to the baseline of its first line: the trimmed start edge's
    /// value, or the font's ascent when the start is not trimmed.
    /// </summary>
    /// <param name="font">The font the block is drawn with.</param>
    /// <param name="textBoxSpec">Which outer edges are trimmed, and to what.</param>
    internal static float GetBlockTopOffset(Font font, TextBoxSpec textBoxSpec) =>
        GetBlockTopOffset(font.Realize(), textBoxSpec);

    private static float GetBlockTopOffset(RealizedFont font, TextBoxSpec textBoxSpec) =>
        textBoxSpec.TrimsStart ? textBoxSpec.StartValue(font) : font.Ascent;

    /// <summary>Left edge of a single line inside <paramref name="bounds" /> for the given alignment.</summary>
    public static float GetLineLeft(SKRect bounds, Font font, string line, ContentAlignment alignment)
    {
        float lineWidth = font.MeasureWidth(line);
        return alignment switch
        {
            ContentAlignment.TopCenter or ContentAlignment.MiddleCenter or ContentAlignment.BottomCenter
                => bounds.Left + ((bounds.Width - lineWidth) / 2f),
            ContentAlignment.TopRight or ContentAlignment.MiddleRight or ContentAlignment.BottomRight
                => bounds.Right - lineWidth,
            _ => bounds.Left,
        };
    }

    /// <summary>Returns the text of the individual lines that <paramref name="text" /> occupies.</summary>
    public static List<string> BuildLines(string? text, Font font, float maxWidth, bool wrap)
    {
        var lines = BuildTextLines(text, font, maxWidth, wrap);
        var result = new List<string>(lines.Count);
        foreach (var line in lines)
        {
            result.Add(line.Text);
        }

        return result;
    }

    /// <summary>
    /// Lays <paramref name="text" /> out into lines, recording where each line came from so that
    /// callers (such as selection) can map between characters and geometry. Line text is always a
    /// slice of the source, so indices stay meaningful for the caller's own string.
    /// </summary>
    public static List<TextLine> BuildTextLines(string? text, Font font, float maxWidth, bool wrap)
    {
        var lines = new List<TextLine>();
        if (string.IsNullOrEmpty(text))
        {
            return lines;
        }

        int index = 0;
        while (index <= text.Length)
        {
            int breakIndex = -1;
            for (int i = index; i < text.Length; i++)
            {
                if (text[i] == '\n' || text[i] == '\r')
                {
                    breakIndex = i;
                    break;
                }
            }

            int lineEnd = breakIndex < 0 ? text.Length : breakIndex;
            int lineLength = lineEnd - index;
            if (!wrap || maxWidth <= 0f || font.MeasureWidth(text.Substring(index, lineLength)) <= maxWidth)
            {
                lines.Add(new TextLine(index, lineLength, text.Substring(index, lineLength)));
            }
            else
            {
                WrapLine(text, index, lineEnd, font, maxWidth, lines);
            }

            if (breakIndex < 0)
            {
                break;
            }

            index = breakIndex + (text[breakIndex] == '\r' && breakIndex + 1 < text.Length && text[breakIndex + 1] == '\n' ? 2 : 1);
        }

        return lines;
    }

    private static void WrapLine(string source, int lineStart, int lineEnd, Font font, float maxWidth, List<TextLine> output)
    {
        int currentStart = -1;
        int currentEnd = -1;
        int wordStart = -1;

        for (int i = lineStart; i <= lineEnd; i++)
        {
            if (i < lineEnd && source[i] != ' ')
            {
                if (wordStart < 0)
                {
                    wordStart = i;
                }

                continue;
            }

            if (wordStart < 0)
            {
                continue;
            }

            int start = wordStart;
            int end = i;
            wordStart = -1;

            if (currentStart < 0)
            {
                currentStart = start;
                currentEnd = end;
            }
            else if (font.MeasureWidth(source[currentStart..end]) <= maxWidth)
            {
                currentEnd = end;
            }
            else
            {
                Flush();
                currentStart = start;
                currentEnd = end;
            }

            // A single word that is wider than the available space gets hard-broken.
            while (font.MeasureWidth(source[currentStart..currentEnd]) > maxWidth)
            {
                int take = HardBreakIndex(source, currentStart, currentEnd, font, maxWidth);
                if (take <= 0)
                {
                    break;
                }

                output.Add(new TextLine(currentStart, take, source.Substring(currentStart, take)));
                currentStart += take;
            }
        }

        Flush();

        void Flush()
        {
            if (currentStart >= 0 && currentEnd > currentStart)
            {
                output.Add(new TextLine(currentStart, currentEnd - currentStart, source.Substring(currentStart, currentEnd - currentStart)));
            }

            currentStart = -1;
            currentEnd = -1;
        }
    }

    private static int HardBreakIndex(string source, int start, int end, Font font, float maxWidth)
    {
        int best = 0;
        for (int i = 1; start + i <= end; i++)
        {
            if (font.MeasureWidth(source[start..(start + i)]) > maxWidth)
            {
                break;
            }

            best = i;
        }

        return best;
    }
}

/// <summary>
/// One laid-out line of text together with the slice of the source string it was taken from, so
/// callers can map between characters and geometry.
/// </summary>
public readonly struct TextLine
{
    /// <summary>
    /// Records one laid-out line: the slice of the source string it was taken from, and the text of
    /// that slice.
    /// </summary>
    /// <param name="start">Offset of the line's first character in the source string.</param>
    /// <param name="length">Number of characters in the line, excluding the line break.</param>
    /// <param name="text">The text drawn for the line, which is that slice of the source.</param>
    public TextLine(int start, int length, string text)
    {
        Start = start;
        Length = length;
        Text = text;
    }

    /// <summary>Offset of the first character of this line in the source string.</summary>
    public int Start { get; }

    /// <summary>Number of source characters in the line, excluding the line break.</summary>
    public int Length { get; }

    /// <summary>Offset just past the last character of this line.</summary>
    public int End => Start + Length;

    /// <summary>The text drawn for this line.</summary>
    public string Text { get; }
}
