using System.Globalization;
using SkiaSharp;

namespace Kolvir.Spike.Hdr;

/// <summary>
/// The scene the present window shows: the clipping ladder built <b>twice</b>, once with small patches and once
/// with large bars, each stepping 1.00x to 5.00x SDR white in 0.25x steps with a 50% scrimmed twin under every
/// bar - plus a smooth linear-light ramp, the A/B gradient pair, a highlight pair and a backdrop blur.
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

    /// <summary>The top of the smooth ramp, in multiples of SDR white.</summary>
    internal const double RampTopMultiple = 10.0;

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

    /// <summary>Stops used by bar D. See section 4.1.2 for what each stop count costs.</summary>
    private const int EncodedStops = 17;

    /// <summary>The blob row's geometry, shared by the painter, the labels and the ring forecast.</summary>
    /// <remarks>
    /// These are the numbers the ring was first observed with — ten cyan discs of radius 24 px on an 88 px pitch,
    /// extending past the blur region's right edge so the row shows blurred dots on the left and sharp ones on the
    /// right. An intermediate build shrank the discs to radius 18 and tightened the pitch to 56 while changing them
    /// to white, which attenuated every core by about 22 % and removed the chroma that made the contour visible;
    /// the row is restored here because a ring that cannot be reproduced cannot be argued about.
    /// </remarks>
    private const float BlobRadius = 24f;
    private const int BlobFirstX = 60;
    private const int BlobSpacing = 88;
    private const int BlobTopY = 750;
    private const int BlobStagger = 14;

    internal static int BlobX(int index) => BlobFirstX + (index * BlobSpacing);

    internal static int BlobY(int index) => BlobTopY + ((index % 3) * BlobStagger);

    internal static double BlobMultiple(int index) => 1.0 + (index * 0.78);

    /// <summary>The blob radius, so a crossing radius can be quoted as a fraction of its own edge.</summary>
    internal static double BlobRadiusPixels => BlobRadius;

    /// <summary>One blob's centre and brightness, for anything that needs to predict where it will clip.</summary>
    internal static IEnumerable<(int Index, int X, int Y, double Multiple)> Blobs()
    {
        for (var index = 0; index < 10; index++)
        {
            yield return (index, BlobX(index), BlobY(index), BlobMultiple(index));
        }
    }

    /// <summary>The smooth ramp: linear in light, from 0 at the left edge to 10x SDR white at the right.</summary>
    private static readonly SKRect SmoothRamp = new(24, 548, 1176, 576);
    /// <summary>The discrete-multiples bar, kept as the reference for what a step looks like.</summary>
    private static readonly SKRect DiscreteRamp = new(24, 596, 1176, 610);

    /// <summary>Taste pair A: black to white as an ordinary <c>SKColor</c> gradient in the working space.</summary>
    private static readonly SKRect BarA = new(24, 630, 306, 676);

    /// <summary>Taste pair B: the same endpoints interpolated in sRGB-encoded values, then converted.</summary>
    private static readonly SKRect BarB = new(314, 630, 596, 676);

    /// <summary>
    /// C: the API-shaped attempt — <c>SKColorF</c> stops with sRGB declared as their colour space, which is what
    /// <c>SKShader.CreateLinearGradient</c>'s colour-space overload looks like it should fix.
    /// </summary>
    private static readonly SKRect BarC = new(604, 630, 886, 676);

    /// <summary>D: the fix that works — stops pre-interpolated in sRGB, expressed in the working space.</summary>
    private static readonly SKRect BarD = new(894, 630, 1176, 676);

    /// <summary>Where bar A crosses 50%, for the console's sample table.</summary>
    internal static (int X, int Y) MidpointA => Midpoint(BarA);

    /// <summary>Where bar B crosses 50%, for the console's sample table.</summary>
    internal static (int X, int Y) MidpointB => Midpoint(BarB);

    /// <summary>Where bar C crosses 50%, for the console's sample table.</summary>
    internal static (int X, int Y) MidpointC => Midpoint(BarC);

    /// <summary>Where bar D crosses 50%, for the console's sample table.</summary>
    internal static (int X, int Y) MidpointD => Midpoint(BarD);

    private static (int X, int Y) Midpoint(SKRect bar) => ((int)(bar.Left + (bar.Width / 2)), (int)(bar.Top + (bar.Height / 2)));

    /// <summary>Where the smooth ramp crosses a given multiple, for the console's sample table.</summary>
    internal static int RampX(double multiple) => (int)Math.Round(SmoothRamp.Left + (SmoothRamp.Width * (multiple / RampTopMultiple)));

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
    /// <remarks>
    /// The denominator is the whole window, including the control strip below the scene, because average picture
    /// level is about the display rather than about this paint routine. The first version divided by the scene
    /// panel alone (1200x800) and so overstated both rows by a fifth.
    /// </remarks>
    internal static (double Small, double Large) LitAreaPercent(int windowWidth, int windowHeight)
    {
        double window = windowWidth * (double)windowHeight;
        double small = Columns * ColumnWidth * (SmallHeight * 2.0) / window * 100.0;
        double large = Columns * ColumnWidth * (LargeHeight * 2.0) / window * 100.0;

        return (small, large);
    }

    internal static void Paint(Pipeline pipeline, SKCanvas canvas, double clampMultiple, bool blur = true)
    {
        using (var background = new SKPaint { Color = new SKColor(120, 120, 120) })
        {
            canvas.DrawRect(new SKRect(0, 0, Width, Height), background);
        }

        using var face = SKTypeface.FromFamilyName("Segoe UI");
        using var label = new SKFont(face, 12.5f);
        using var small = new SKFont(face, 10.5f);
        using var tiny = new SKFont(face, 9.5f);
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

        // ---------- the smooth ramp, and the discrete bar as its reference ----------

        canvas.DrawText(
            $"SMOOTH RAMP, linear in light: 0 at the left edge to {RampTopMultiple:F1}x SDR white at the right, one "
            + $"column per pixel. The mark is the harness rail at {clampMultiple:F2}x. This is the banding test.",
            24, 540, SKTextAlign.Left, small, ink);

        PaintSmoothRamp(pipeline, canvas);

        using (var railInk = new SKPaint { Color = new SKColor(20, 20, 20), IsAntialias = false, StrokeWidth = 2 })
        {
            int railX = RampX(clampMultiple);

            if (railX > SmoothRamp.Left && railX < SmoothRamp.Right)
            {
                canvas.DrawLine(railX, SmoothRamp.Top - 3, railX, SmoothRamp.Bottom + 3, railInk);
            }
        }

        canvas.DrawText(
            "DISCRETE bar below: the same range in 48 stepped values - what a step looks like, for reference.",
            24, 592, SKTextAlign.Left, small, ink);

        PaintDiscreteRamp(pipeline, canvas);

        // ---------- the taste pair ----------

        canvas.DrawText(
            "A/B/C/D, the same black-to-white gradient four ways - this is the taste question, not a correctness "
            + "one: which looks right?", 24, 624, SKTextAlign.Left, small, ink);

        PaintGradientQuartet(pipeline, canvas);

        canvas.DrawText(
            "A in light (what a linear surface does for free)  |  B sRGB per pixel (today)  |  "
            + "C sRGB colour-space argument (measures as A)  |  D sRGB via pre-interpolated stops (measures as B)",
            24, 690, SKTextAlign.Left, new SKFont(face, 9.5f), ink);

        // ---------- blobs, the highlight pair, and the backdrop blur ----------

        canvas.DrawText(
            "1x to 8x blobs as first observed (cyan, labelled), an 8x highlight and its 50% scrimmed twin, and a "
            + "backdrop blur over the left half of this row"
            + (blur ? string.Empty : " - **BLUR OFF** (press B)"),
            24, 706, SKTextAlign.Left, small, ink);

        for (var index = 0; index < 10; index++)
        {
            // Cyan, exactly as the build that produced the ring drew them. The contour the user saw was a *darker
            // blue* annulus, so the chroma is part of the observation and not decoration: a neutral disc on a
            // neutral field hides the same contour almost completely.
            using var blob = HdrEncoder.Nits(pipeline, BlobMultiple(index), new SKColor(120, 200, 255));
            canvas.DrawCircle(BlobX(index), BlobY(index), BlobRadius, blob);
        }

        using (var paint = HdrEncoder.Nits(pipeline, 8.0, new SKColor(255, 236, 200)))
        {
            canvas.DrawRoundRect(new SKRect(936, 712, 1056, 784), 14f, 14f, paint);
            canvas.DrawRoundRect(new SKRect(1072, 712, 1192, 784), 14f, 14f, paint);
        }

        using (var scrim = HdrEncoder.Scrim(0.5f))
        {
            canvas.DrawRoundRect(new SKRect(1072, 712, 1192, 784), 14f, 14f, scrim);
        }

        // The labels sit on bright highlights, so they get a dark pill the way the ladder's values do - and the
        // pill is drawn after the highlight, or the highlight paints over it.
        using (var pill = new SKPaint { Color = new SKColor(0, 0, 0, 170), IsAntialias = true })
        {
            canvas.DrawRoundRect(new SKRect(944, 756, 990, 772), 3f, 3f, pill);
            canvas.DrawRoundRect(new SKRect(1076, 756, 1150, 772), 3f, 3f, pill);
        }

        canvas.DrawText("8x", 948, 769, SKTextAlign.Left, small, lightInk);
        canvas.DrawText("8x scrim", 1080, 769, SKTextAlign.Left, small, lightInk);

        if (blur)
        {
            using var snapshot = canvas.Surface!.Snapshot();

            canvas.Save();
            canvas.ClipRect(new SKRect(24, 712, 596, 792));

            using var blurred = new SKPaint { ImageFilter = SKImageFilter.CreateBlur(12f, 12f) };
            canvas.DrawImage(snapshot, 0f, 0f, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None), blurred);
            canvas.Restore();
        }

        // Labels last, so the blur does not soften them: the point of a label is to be read, and the point of the
        // row is that a report of "which dots ring" is a number rather than a guess. They sit *above* the discs
        // and outside their radius, because a label over a disc's centre would be sampled as if it were its core.
        for (var index = 0; index < 10; index++)
        {
            int x = BlobX(index);
            int baseline = (int)(BlobY(index) - BlobRadius) - 6;

            using (var labelPill = new SKPaint { Color = new SKColor(0, 0, 0, 170), IsAntialias = true })
            {
                canvas.DrawRoundRect(new SKRect(x - 18, baseline - 11, x + 18, baseline + 2), 3f, 3f, labelPill);
            }

            canvas.DrawText(BlobMultiple(index).ToString("F1", CultureInfo.InvariantCulture) + "x",
                x, baseline, SKTextAlign.Center, tiny, lightInk);
        }
    }


    /// <summary>
    /// A ramp that is linear in light, drawn one pixel column at a time. A shader cannot carry it: SkiaSharp's
    /// gradient stops are 8-bit <c>SKColor</c>, which cannot express 10x SDR white at all, so the "smooth" version
    /// has to be built from values rather than stops — and building it from values is also the only way to be sure
    /// it is linear in light rather than merely looking gradual.
    /// </summary>
    private static void PaintSmoothRamp(Pipeline pipeline, SKCanvas canvas)
    {
        int width = (int)SmoothRamp.Width;

        for (var column = 0; column < width; column++)
        {
            double multiple = RampTopMultiple * column / (width - 1.0);
            float x = SmoothRamp.Left + column;

            using var paint = HdrEncoder.Nits(pipeline, multiple);
            canvas.DrawRect(new SKRect(x, SmoothRamp.Top, x + 1, SmoothRamp.Bottom), paint);
        }
    }

    /// <summary>The stepped bar: the same range as the smooth ramp, in 48 discrete multiples.</summary>
    private static void PaintDiscreteRamp(Pipeline pipeline, SKCanvas canvas)
    {
        const int Steps = 48;
        float stepWidth = DiscreteRamp.Width / Steps;

        for (var step = 0; step < Steps; step++)
        {
            double multiple = Math.Pow(RampTopMultiple, step / (double)(Steps - 1));
            float left = DiscreteRamp.Left + (step * stepWidth);

            using var paint = HdrEncoder.Nits(pipeline, multiple);
            canvas.DrawRect(new SKRect(left, DiscreteRamp.Top, left + stepWidth + 1f, DiscreteRamp.Bottom), paint);
        }
    }

    /// <summary>
    /// The A/B/C/D quartet, which is the one scene item that cannot be settled by a number: P2's largest
    /// non-correctness consequence is that an ordinary gradient interpolates in the <b>destination</b> space, so in
    /// a linear working surface every black-to-white gradient gets brighter through the middle than it is today.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A is a real <c>SKShader</c> linear gradient over two <c>SKColor</c> stops drawn into the working surface, so
    /// whatever Skia does with it is what an application would get for free. B is built by interpolating the encoded
    /// value and converting afterwards, which is exactly what an 8-bit sRGB surface does today.
    /// </para>
    /// <para>
    /// C is the obvious-looking remedy and the reason this quartet exists: SkiaSharp's
    /// <c>CreateLinearGradient(SKPoint, SKPoint, SKColorF[], SKColorSpace, SKTileMode)</c> takes a colour space, and
    /// passing sRGB there <b>does not change where the 50% point lands</b> — measured here at 0.5049, identical to
    /// A, because that argument declares the *colours'* space and Skia converts them to the destination before
    /// interpolating in it. D is the remedy that works: interpolate in the encoded domain yourself, emit the result
    /// as stops, and let the shader interpolate between values that are already right. See section 4.1.2.
    /// </para>
    /// </remarks>
    private static void PaintGradientQuartet(Pipeline pipeline, SKCanvas canvas)
    {
        // A: the ordinary case. Skia interpolates between the stops in the destination's own space.
        using (var paint = new SKPaint())
        {
            paint.Shader = SKShader.CreateLinearGradient(
                new SKPoint(BarA.Left, BarA.MidY),
                new SKPoint(BarA.Right, BarA.MidY),
                [SKColors.Black, SKColors.White],
                null,
                SKShaderTileMode.Clamp);

            canvas.DrawRect(BarA, paint);
        }

        // B: the same endpoints interpolated in sRGB-encoded values, converted per column - what today's
        // pipeline produces, and the reference D has to reproduce through a shader.
        PaintEncodedRamp(pipeline, canvas, BarB);

        // C: the colour-space argument, passed sRGB. Included because it is the obvious remedy and it does
        // not work; the number beside it says so.
        using (var paint = new SKPaint())
        {
            using var srgb = SKColorSpace.CreateSrgb();

            paint.Shader = SKShader.CreateLinearGradient(
                new SKPoint(BarC.Left, BarC.MidY),
                new SKPoint(BarC.Right, BarC.MidY),
                [new SKColorF(0f, 0f, 0f, 1f), new SKColorF(1f, 1f, 1f, 1f)],
                srgb,
                SKShaderTileMode.Clamp);

            canvas.DrawRect(BarC, paint);
        }

        // D: stops pre-interpolated in the encoded domain and expressed in the working space, so a shader that
        // interpolates in the destination still produces an sRGB-shaped ramp. 17 stops is well past the point
        // where the error can be seen; section 4.1.2 has the deviations per stop count.
        using (var paint = new SKPaint())
        {
            var stops = new SKColorF[EncodedStops];

            for (var index = 0; index < stops.Length; index++)
            {
                double encoded = index / (double)(stops.Length - 1);
                var value = (float)ColorMath.SrgbToLinear(encoded);
                stops[index] = new SKColorF(value, value, value, 1f);
            }

            // The working space, so the stops are already in the destination's units and the shader's own
            // interpolation between them lands on the encoded-within-linear ramp.
            SKColorSpace stopsSpace = pipeline.ColorSpace ?? SKColorSpace.CreateSrgb();

            paint.Shader = SKShader.CreateLinearGradient(
                new SKPoint(BarD.Left, BarD.MidY),
                new SKPoint(BarD.Right, BarD.MidY),
                stops,
                stopsSpace,
                SKShaderTileMode.Clamp);

            canvas.DrawRect(BarD, paint);
        }

        using var face = SKTypeface.FromFamilyName("Segoe UI");
        using var label = new SKFont(face, 11f);
        using var ink = new SKPaint { Color = new SKColor(255, 255, 255), IsAntialias = true };

        foreach (var (text, bar) in new[] { ("A", BarA), ("B", BarB), ("C", BarC), ("D", BarD) })
        {
            canvas.DrawText(text, bar.Left + 6, bar.Bottom - 5, SKTextAlign.Left, label, ink);
        }
    }

    /// <summary>
    /// The reference ramp: interpolate the encoded value across the bar and convert each column, which is what an
    /// 8-bit sRGB surface produces and therefore what a corrected gradient has to match.
    /// </summary>
    private static void PaintEncodedRamp(Pipeline pipeline, SKCanvas canvas, SKRect bar)
    {
        int width = (int)bar.Width;

        for (var column = 0; column < width; column++)
        {
            double encoded = column / (width - 1.0);
            float x = bar.Left + column;

            using var paint = HdrEncoder.Nits(pipeline, ColorMath.SrgbToLinear(encoded));
            canvas.DrawRect(new SKRect(x, bar.Top, x + 1, bar.Bottom), paint);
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
