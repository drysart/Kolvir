using System.Globalization;
using SkiaSharp;

namespace Kolvir.Spike.Hdr;

/// <summary>
/// The scene the present window shows: the clipping ladder built <b>twice</b>, once with small patches and once
/// with large bars, each stepping 1.00x to 5.00x SDR white in 0.25x steps with a 50% scrimmed twin under every
/// bar - plus the gradient, a highlight pair and a backdrop blur.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why twice.</b> A QD-OLED's advertised peak is a small-window figure (about a 3% average-picture-level
/// patch); the sustained ceiling on a screen lit like a dialog box is far lower, because the panel dims as more
/// of it lights up. One ladder would measure one of those and silently pretend to measure the other. The small
/// row puts each patch at a fraction of a percent of the window, so it approaches the small-window peak; the
/// large row lights most of the window, so it runs into the sustained clamp.
/// </para>
/// <para>
/// <b>What the readings mean.</b> In each row the upper bar carries the value and the lower bar is the same value
/// under a 50% black scrim, which carries half the light. That gives two comparisons and two numbers per row:
/// </para>
/// <list type="bullet">
/// <item>the multiple at which <b>a bar and its scrimmed twin stop being distinguishable</b> is where both have
/// clipped, so the effective ceiling is about half of it;</item>
/// <item>the multiple at which <b>adjacent bars stop being distinguishable</b> is the ceiling itself, because
/// above it every bar is pinned to the same output.</item>
/// </list>
/// <para>
/// If a scrimmed twin disappears while its bar is still there, that is not clipping - something is re-mapping
/// the scrim - and two comparisons per row separate those cases instead of leaving them as an impression.
/// </para>
/// </remarks>
internal static class LadderScene
{
    internal const int Width = 1200;
    internal const int Height = 800;

    internal const double FirstMultiple = 1.00;

    internal const double LastMultiple = 5.00;

    internal const double Step = 0.25;

    /// <summary>Reference white, so a multiple can be turned into nits in a caption.</summary>
    internal const double ReferenceWhiteNits = 203.0;

    private const int Left = 24;
    private const int ColumnWidth = 64;
    private const int ColumnGap = 4;

    // The small row: 64x64 patches, so one patch is a fraction of a percent of the window.
    private const int SmallLabelBaseline = 72;
    private const int SmallTop = 78;
    private const int SmallHeight = 64;

    // The large row: the full width at 120 px tall, so most of the window is lit and a panel's sustained clamp
    // is engaged rather than its small-window peak.
    private const int LargeLabelBaseline = 262;
    private const int LargeTop = 268;
    private const int LargeHeight = 120;

    private static readonly SKRectI GradientBand = new(24, 558, 1176, 608);

    internal static int Columns => (int)Math.Round((LastMultiple - FirstMultiple) / Step) + 1;

    internal static int ColumnLeft(int index) => Left + (index * (ColumnWidth + ColumnGap));

    internal static int ColumnCenter(int index) => ColumnLeft(index) + (ColumnWidth / 2);

    internal static int IndexOf(double multiple) => (int)Math.Round((multiple - FirstMultiple) / Step);

    internal static double MultipleOf(int index) => FirstMultiple + (index * Step);

    internal static int SmallBarY => SmallTop + (SmallHeight / 2);

    internal static int SmallTwinY => SmallTop + SmallHeight + (SmallHeight / 2);

    internal static int LargeBarY => LargeTop + (LargeHeight / 2);

    internal static int LargeTwinY => LargeTop + LargeHeight + (LargeHeight / 2);

    /// <summary>
    /// The percentage of the window each row lights. Printed rather than asserted, so a reader can see that
    /// neither row is a full-screen white field - which is what a true sustained-limit test would need.
    /// </summary>
    internal static (double Small, double Large) LitAreaPercent()
    {
        double window = Width * (double)Height;
        double small = Columns * ColumnWidth * (SmallHeight * 2.0) / window * 100.0;
        double large = Columns * ColumnWidth * (LargeHeight * 2.0) / window * 100.0;

        return (small, large);
    }

    internal static void Paint(Pipeline pipeline, SKCanvas canvas)
    {
        using (var background = new SKPaint { Color = new SKColor(120, 120, 120) })
        {
            canvas.DrawRect(new SKRect(0, 0, Width, Height), background);
        }

        using var face = SKTypeface.FromFamilyName("Segoe UI");
        using var label = new SKFont(face, 12.5f);
        using var small = new SKFont(face, 10.5f);
        using var ink = new SKPaint { Color = new SKColor(30, 30, 30), IsAntialias = true };
        using var lightInk = new SKPaint { Color = new SKColor(250, 250, 250), IsAntialias = true };

        canvas.DrawText(
            "Clipping ladder, built twice: 1.00x to 5.00x SDR white in 0.25x steps, at 203 nits per multiple.",
            24, 22, SKTextAlign.Left, label, ink);

        canvas.DrawText(
            "In each row the upper bar carries the value and the lower bar is the same value under a 50% black "
            + "scrim, so it carries half the light.",
            24, 38, SKTextAlign.Left, small, ink);

        // ---------- small-area row ----------

        canvas.DrawText(
            "SMALL-AREA row: 64x64 patches, bright enough to approach the small-window peak and not a sustained load.",
            24, 58, SKTextAlign.Left, small, ink);

        PaintLadder(pipeline, canvas, SmallTop, SmallHeight, SmallLabelBaseline, small, lightInk);

        canvas.DrawText(
            "(a) where a patch merges with its neighbour  =  small-window peak,  (b) where a patch merges with its scrimmed twin  =  half of that.",
            24, 220, SKTextAlign.Left, small, ink);
        canvas.DrawText("Report both multiples for this row.", 24, 232, SKTextAlign.Left, small, ink);

        // ---------- large-area row ----------

        canvas.DrawText(
            "LARGE-AREA row: the same seventeen values as bars across the window, most of the window lit, so a panel's sustained clamp shows here.",
            24, 250, SKTextAlign.Left, small, ink);

        PaintLadder(pipeline, canvas, LargeTop, LargeHeight, LargeLabelBaseline, small, lightInk);

        canvas.DrawText(
            "(a) where a bar merges with its neighbour  =  sustained ceiling,  (b) where a bar merges with its scrimmed twin  =  half of that.",
            24, 522, SKTextAlign.Left, small, ink);

        // ---------- the gradient ----------

        canvas.DrawText(
            "gradient: 48 measured multiples from 1x to 10x, left to right, stepped by construction - not banding",
            24, 552, SKTextAlign.Left, small, ink);

        const int Steps = 48;
        float stepWidth = GradientBand.Width / (float)Steps;

        for (var step = 0; step < Steps; step++)
        {
            double multiple = Math.Pow(10.0, step / (double)(Steps - 1));
            float left = GradientBand.Left + (step * stepWidth);

            using var paint = HdrEncoder.Nits(pipeline, multiple);
            canvas.DrawRect(new SKRect(left, GradientBand.Top, left + stepWidth + 1f, GradientBand.Bottom), paint);
        }

        // ---------- blobs, the highlight pair, and the backdrop blur ----------

        canvas.DrawText(
            "1x to 8x blobs, an 8x highlight with its 50% scrimmed twin, and a backdrop blur over the left half",
            24, 628, SKTextAlign.Left, small, ink);

        for (var index = 0; index < 10; index++)
        {
            using var blob = HdrEncoder.Nits(pipeline, 1.0 + (index * 0.78), new SKColor(120, 200, 255));
            canvas.DrawCircle(60 + (index * 88), 690 + ((index % 3) * 32), 34f, blob);
        }

        using (var paint = HdrEncoder.Nits(pipeline, 8.0, new SKColor(255, 236, 200)))
        {
            canvas.DrawRoundRect(new SKRect(936, 650, 1056, 736), 14f, 14f, paint);
            canvas.DrawRoundRect(new SKRect(1072, 650, 1192, 736), 14f, 14f, paint);
        }

        using (var scrim = HdrEncoder.Scrim(0.5f))
        {
            canvas.DrawRoundRect(new SKRect(1072, 650, 1192, 736), 14f, 14f, scrim);
        }

        canvas.DrawText("8x", 942, 730, SKTextAlign.Left, small, lightInk);
        canvas.DrawText("8x scrim", 1078, 730, SKTextAlign.Left, small, lightInk);

        using (var snapshot = canvas.Surface!.Snapshot())
        {
            canvas.Save();
            canvas.ClipRect(new SKRect(24, 636, 596, 752));

            using var blurred = new SKPaint { ImageFilter = SKImageFilter.CreateBlur(12f, 12f) };
            canvas.DrawImage(snapshot, 0f, 0f, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None), blurred);
            canvas.Restore();
        }
    }

    /// <summary>
    /// Paints one ladder: a bar row and, directly beneath it, the same bars under a 50% black scrim. The value is
    /// drawn inside both, in the ordinary SDR range, so it stays readable whichever row has clipped.
    /// </summary>
    private static void PaintLadder(
        Pipeline pipeline,
        SKCanvas canvas,
        int top,
        int height,
        int labelBaseline,
        SKFont font,
        SKPaint ink)
    {
        for (var index = 0; index < Columns; index++)
        {
            double multiple = MultipleOf(index);
            int x = ColumnLeft(index);

            using (var paint = HdrEncoder.White(pipeline, multiple))
            {
                canvas.DrawRect(new SKRect(x, top, x + ColumnWidth, top + height), paint);
                canvas.DrawRect(new SKRect(x, top + height, x + ColumnWidth, top + (height * 2)), paint);
            }

            using (var scrim = HdrEncoder.Scrim(0.5f))
            {
                canvas.DrawRect(new SKRect(x, top + height, x + ColumnWidth, top + (height * 2)), scrim);
            }

            string text = multiple.ToString("F2", CultureInfo.InvariantCulture) + "x";

            // A dark pill behind each value: white text alone vanishes on a white bar and dark text alone
            // vanishes on the scrim, and a label that cannot be read is not a label.
            using (var pill = new SKPaint { Color = new SKColor(0, 0, 0, 170), IsAntialias = true })
            {
                canvas.DrawRoundRect(new SKRect(
                    ColumnCenter(index) - 21,
                    labelBaseline - 11,
                    ColumnCenter(index) + 21,
                    labelBaseline + 4), 3f, 3f, pill);

                canvas.DrawRoundRect(new SKRect(
                    ColumnCenter(index) - 21,
                    top + height + 2,
                    ColumnCenter(index) + 21,
                    top + height + 17), 3f, 3f, pill);
            }

            canvas.DrawText(text, ColumnCenter(index), labelBaseline, SKTextAlign.Center, font, ink);
            canvas.DrawText(text, ColumnCenter(index), top + height + 13, SKTextAlign.Center, font, ink);
        }
    }
}
