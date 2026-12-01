using System.Globalization;
using System.Text;
using SkiaSharp;

namespace Kolvir.Spike.Hdr;

/// <summary>
/// Step 3: does anything above SDR white survive, and what does it look like.
/// </summary>
/// <remarks>
/// A PNG cannot carry HDR, so three things are done for the one purpose-built scene: the raw values
/// at named points are dumped (the objective proof), the scene is tone-mapped through one documented
/// operator (the picture), and the scrim-over-highlight result is reported on its own because it is
/// the case where the choice of encoding changes the answer by a factor of two.
/// </remarks>
internal static class HdrScene
{
    internal const int Width = 1200;
    internal const int Height = 800;

    /// <summary>Where each bar sits and how bright it is, in multiples of SDR white.</summary>
    private static readonly (string Name, double Multiple, SKRectI Rect)[] Bars =
    [
        ("1x", 1.0, new SKRectI(40, 90, 180, 200)),
        ("2x", 2.0, new SKRectI(200, 90, 340, 200)),
        ("4x", 4.0, new SKRectI(360, 90, 500, 200)),
        ("10x", 10.0, new SKRectI(520, 90, 660, 200)),
    ];

    private static readonly SKRectI GradientBand = new(40, 220, 1160, 300);
    private static readonly SKRectI Highlight = new(40, 330, 260, 460);
    private static readonly SKRectI ScrimOverHighlight = new(280, 330, 500, 460);
    private static readonly SKRectI Bar4x = new(520, 330, 660, 460);
    private static readonly SKRectI Bar4xScrimmed = new(680, 330, 820, 460);
    private static readonly SKRectI BlurPanel = new(40, 490, 560, 700);
    private static readonly SKRectI Backdrop = new(580, 490, 1160, 700);

    internal static void Run(StringBuilder log)
    {
        Directory.CreateDirectory(Path.Combine(Program.OutDirectory, "hdr"));

        var pipelines = Pipelines.Build();

        log.AppendLine("## 3. HDR headroom");
        log.AppendLine();

        var rows = new List<(Pipeline Pipeline, SKBitmap Scene, SKBitmap ToneMapped, Reading[] Samples)>();

        foreach (var pipeline in pipelines)
        {
            using var surface = SKSurface.Create(pipeline.Info(Width, Height))
                ?? throw new InvalidOperationException($"SKSurface.Create refused {pipeline.Name}");

            PaintScene(pipeline, surface.Canvas);
            surface.Canvas.Flush();

            using var raw = PixelReader.ReadRaw(pipeline, surface);

            var samples = new Reading[]
            {
                Sample("1x white bar", pipeline, raw, Bars[0].Rect),
                Sample("2x white bar", pipeline, raw, Bars[1].Rect),
                Sample("4x white bar", pipeline, raw, Bars[2].Rect),
                Sample("10x white bar", pipeline, raw, Bars[3].Rect),
                Sample("gradient, quarter way", pipeline, raw, new SKRectI(320, 250, 340, 270)),
                Sample("gradient, half way", pipeline, raw, new SKRectI(600, 250, 620, 270)),
                Sample("gradient, far end", pipeline, raw, new SKRectI(1140, 250, 1160, 270)),
                Sample("highlight (8x)", pipeline, raw, Highlight),
                Sample("highlight + 50% scrim", pipeline, raw, ScrimOverHighlight),
                Sample("4x bar", pipeline, raw, Bar4x),
                Sample("4x bar + 50% scrim", pipeline, raw, Bar4xScrimmed),
                Sample("backdrop blur over highlight", pipeline, raw, new SKRectI(560, 690, 580, 700)),
            };

            // Clamped: what an SDR display shows. Reinhard: what a tone mapper would show.
            using var scene = PixelReader.ToSrgb8(pipeline, surface, ToneMap.Clamp);
            using var toneMapped = PixelReader.ToSrgb8(pipeline, surface, ToneMap.Reinhard);

            rows.Add((pipeline, scene.Copy(), toneMapped.Copy(), samples));

            DemoSweep.Save(scene, Path.Combine(Program.OutDirectory, "hdr", $"scene-clamped-{pipeline.Id}.png"));
            DemoSweep.Save(toneMapped, Path.Combine(Program.OutDirectory, "hdr", $"scene-reinhard-{pipeline.Id}.png"));
        }

        // 3.1 raw values
        log.AppendLine("### 3.1 Raw values at sampled points");
        log.AppendLine();
        log.AppendLine("Linear luminance as a multiple of SDR white, decoded from each pipeline's own samples "
            + "by the conversion in section 2.1. 1.00 means \"as bright as white\"; anything above it is "
            + "headroom the display would have to reproduce.");
        log.AppendLine();
        log.AppendLine("| Sample | " + string.Join(" | ", rows.Select(row => row.Pipeline.Id)) + " |");
        log.AppendLine("|---|" + string.Concat(rows.Select(_ => "---|")));

        foreach (var name in rows[0].Samples.Select(sample => sample.Name))
        {
            var cells = rows.Select(row =>
            {
                var sample = row.Samples.First(candidate => candidate.Name == name);
                return $"{sample.Linear.ToString("F3", CultureInfo.InvariantCulture)}";
            });

            log.AppendLine($"| {name} | {string.Join(" | ", cells)} |");
        }

        log.AppendLine();

        log.AppendLine("**The raw sample as stored**, for the bar that matters most:");
        log.AppendLine();
        log.AppendLine("| Sample | " + string.Join(" | ", rows.Select(row => row.Pipeline.Id)) + " |");
        log.AppendLine("|---|" + string.Concat(rows.Select(_ => "---|")));

        foreach (var name in new[] { "4x white bar", "10x white bar" })
        {
            var cells = rows.Select(row => $"`{row.Samples.First(sample => sample.Name == name).Stored}`");
            log.AppendLine($"| {name} | {string.Join(" | ", cells)} |");
        }

        log.AppendLine();

        // 3.2 tone map
        log.AppendLine("### 3.2 Tone-mapped pictures");
        log.AppendLine();
        log.AppendLine("Tone map operator: **Reinhard**, `L / (1 + L)` applied to linear light per channel, then "
            + "sRGB-encoded and rounded. It is the same operator for every pipeline, so the four pictures differ "
            + "only where the stored light differs. The `scene-clamped-*.png` beside each one is the same scene "
            + "with a plain clamp, which is what an SDR display does.");
        log.AppendLine();
        log.AppendLine("| File | What it is |");
        log.AppendLine("|---|---|");

        foreach (var row in rows)
        {
            log.AppendLine($"| `hdr/scene-reinhard-{row.Pipeline.Id}.png` | {row.Pipeline.Id} through Reinhard |");
            log.AppendLine($"| `hdr/scene-clamped-{row.Pipeline.Id}.png` | {row.Pipeline.Id} clamped at 1.0 |");
        }

        log.AppendLine();

        // 3.3 the scrim question
        log.AppendLine("### 3.3 What a 50% black scrim leaves of a highlight");
        log.AppendLine();
        log.AppendLine("This is the case that separates an encoded working space from a linear one. A 50% black "
            + "scrim is drawn with an ordinary `SKColor(0,0,0,128)`; the compositor mixes it with whatever is "
            + "underneath **in the destination's storage encoding**. In a linear space that is half the light. "
            + "In an encoded space it is half the *code*, and decoding half a code is much darker than half "
            + "the light.");
        log.AppendLine();
        log.AppendLine("| Pipeline | 4x bar | 4x bar under a 50% scrim | Fraction of the bar left | Highlight (8x) | Highlight under scrim | Fraction left |");
        log.AppendLine("|---|---|---|---|---|---|---|");

        foreach (var row in rows)
        {
            double bar = row.Samples.First(sample => sample.Name == "4x bar").Linear;
            double scrimmed = row.Samples.First(sample => sample.Name == "4x bar + 50% scrim").Linear;
            double highlight = row.Samples.First(sample => sample.Name == "highlight (8x)").Linear;
            double highlightScrimmed = row.Samples.First(sample => sample.Name == "highlight + 50% scrim").Linear;

            log.AppendLine($"| {row.Pipeline.Id} | {bar.ToString("F3", CultureInfo.InvariantCulture)} | "
                + $"{scrimmed.ToString("F3", CultureInfo.InvariantCulture)} | "
                + $"{(bar <= 0 ? "n/a" : (scrimmed / bar).ToString("F3", CultureInfo.InvariantCulture))} | "
                + $"{highlight.ToString("F3", CultureInfo.InvariantCulture)} | "
                + $"{highlightScrimmed.ToString("F3", CultureInfo.InvariantCulture)} | "
                + $"{(highlight <= 0 ? "n/a" : (highlightScrimmed / highlight).ToString("F3", CultureInfo.InvariantCulture))} |");
        }

        log.AppendLine();

        // The arithmetic the measurement is checked against, so a reader can see whether the
        // expectation and the result agree and by how much.
        double halfLinear = 4.0 * 0.5;
        double halfEncoded = ColorMath.SrgbToLinear(ColorMath.LinearToSrgb(4.0) * 0.5);
        double halfPq = ColorMath.PqToLinearRelativeTo10000Nits(
            ColorMath.LinearToPqRelativeTo10000Nits(4.0 * ColorMath.Hdr10SdrWhiteNits / 10000.0) * 0.5)
            * 10000.0 / ColorMath.Hdr10SdrWhiteNits;

        log.AppendLine("Arithmetic for the same question, so the measurement can be checked against theory:");
        log.AppendLine();
        log.AppendLine("| Blending done in | 4x bar under a 50% scrim |");
        log.AppendLine("|---|---|");
        log.AppendLine($"| linear light | {halfLinear.ToString("F3", CultureInfo.InvariantCulture)} |");
        log.AppendLine($"| sRGB-encoded values | {halfEncoded.ToString("F3", CultureInfo.InvariantCulture)} |");
        log.AppendLine($"| PQ-encoded values | {halfPq.ToString("F3", CultureInfo.InvariantCulture)} |");
        log.AppendLine();

        foreach (var bitmap in rows.SelectMany(row => new[] { row.Scene, row.ToneMapped }))
        {
            bitmap.Dispose();
        }
    }

    private sealed record Reading(string Name, double Linear, string Stored);

    private static Reading Sample(string name, Pipeline pipeline, SKBitmap raw, SKRectI region)
    {
        int x = region.Left + (region.Width / 2);
        int y = region.Top + (region.Height / 2);
        var (r, g, b) = PixelReader.Linear(pipeline, raw, x, y);
        double luminance = (0.2126 * r) + (0.7152 * g) + (0.0722 * b);

        return new Reading(name, luminance, PixelReader.DescribeRaw(pipeline, raw, x, y));
    }

    /// <summary>
    /// Paints the scene. Every over-white element goes through <see cref="HdrEncoder"/>, so the number
    /// written is the same multiple of SDR white in all four pipelines, and every ordinary element -
    /// the background, the scrim, the backdrop - is an ordinary SKColor.
    /// </summary>
    internal static void PaintScene(Pipeline pipeline, SKCanvas canvas)
    {
        // A neutral 18% grey, so both the bars and a scrim have something to sit on.
        using (var background = new SKPaint { Color = new SKColor(120, 120, 120) })
        {
            canvas.DrawRect(new SKRect(0, 0, Width, Height), background);
        }

        using (var label = new SKFont(SKTypeface.FromFamilyName("Segoe UI"), 13f))
        using (var ink = new SKPaint { Color = new SKColor(30, 30, 30), IsAntialias = true })
        {
            canvas.DrawText("1x, 2x, 4x and 10x SDR white", 40, 78, SKTextAlign.Left, label, ink);
            canvas.DrawText("gradient from 0 to 10x", 40, 214, SKTextAlign.Left, label, ink);
            canvas.DrawText("8x highlight, the same highlight under a 50% scrim", 40, 322, SKTextAlign.Left, label, ink);
            canvas.DrawText("4x bar, and the same 4x bar under a 50% scrim", 520, 322, SKTextAlign.Left, label, ink);
            canvas.DrawText("backdrop blur over an 8x highlight", 40, 480, SKTextAlign.Left, label, ink);
        }

        // The four bars.
        foreach (var (_, multiple, rect) in Bars)
        {
            using var paint = HdrEncoder.White(pipeline, multiple);
            canvas.DrawRect(new SKRect(rect.Left, rect.Top, rect.Right, rect.Bottom), paint);
        }

        // The gradient, in two halves. The left half is an ordinary SDR gradient built from ordinary
        // SKColors, which is what a control with a LinearGradientBrush actually paints. The right half
        // is sixteen steps of measured multiples from 1x to 10x SDR white, so the top of the ramp is
        // real light rather than clamped white and a pipeline without headroom shows where it stops.
        using (var shader = SKShader.CreateLinearGradient(
            new SKPoint(GradientBand.Left, 0),
            new SKPoint(GradientBand.Left + (GradientBand.Width * 0.5f), 0),
            [new SKColor(0, 0, 0), new SKColor(90, 90, 90), new SKColor(255, 255, 255)],
            [0f, 0.35f, 1f],
            SKShaderTileMode.Clamp))
        {
            using var paint = new SKPaint { Shader = shader };
            canvas.DrawRect(
                new SKRect(GradientBand.Left, GradientBand.Top, GradientBand.Left + (GradientBand.Width * 0.5f), GradientBand.Bottom),
                paint);
        }

        const int Steps = 16;
        float halfWidth = GradientBand.Width * 0.5f;
        float stepWidth = halfWidth / Steps;

        for (var step = 0; step < Steps; step++)
        {
            // 1x at the left of the ramp, 10x at the right, geometric so the low end is not a single
            // giant step.
            double multiple = Math.Pow(10.0, step / (double)(Steps - 1));
            float left = GradientBand.Left + halfWidth + (step * stepWidth);

            using var paint = HdrEncoder.Nits(pipeline, multiple);
            canvas.DrawRect(new SKRect(left, GradientBand.Top, left + stepWidth, GradientBand.Bottom), paint);
        }

        // The highlight and its scrimmed twin.
        using (var paint = HdrEncoder.Nits(pipeline, 8.0, new SKColor(255, 236, 200)))
        {
            canvas.DrawRoundRect(new SKRect(Highlight.Left, Highlight.Top, Highlight.Right, Highlight.Bottom), 18f, 18f, paint);
            canvas.DrawRoundRect(
                new SKRect(ScrimOverHighlight.Left, ScrimOverHighlight.Top, ScrimOverHighlight.Right, ScrimOverHighlight.Bottom),
                18f, 18f, paint);
        }

        using (var scrim = HdrEncoder.Scrim(0.5f))
        {
            canvas.DrawRoundRect(
                new SKRect(ScrimOverHighlight.Left, ScrimOverHighlight.Top, ScrimOverHighlight.Right, ScrimOverHighlight.Bottom),
                18f, 18f, scrim);
        }

        // The 4x bar and the same bar scrimmed, side by side, so the scrim's arithmetic is visible.
        using (var paint = HdrEncoder.White(pipeline, 4.0))
        {
            canvas.DrawRect(new SKRect(Bar4x.Left, Bar4x.Top, Bar4x.Right, Bar4x.Bottom), paint);
            canvas.DrawRect(new SKRect(Bar4xScrimmed.Left, Bar4xScrimmed.Top, Bar4xScrimmed.Right, Bar4xScrimmed.Bottom), paint);
        }

        using (var scrim = HdrEncoder.Scrim(0.5f))
        {
            canvas.DrawRect(new SKRect(Bar4xScrimmed.Left, Bar4xScrimmed.Top, Bar4xScrimmed.Right, Bar4xScrimmed.Bottom), scrim);
        }

        // The backdrop band: ordinary content at a range of real brightnesses, so a backdrop filter has
        // something with headroom in it to blur.
        for (var index = 0; index < 12; index++)
        {
            using var blob = HdrEncoder.Nits(pipeline, 1.0 + (index * 0.65), new SKColor(120, 200, 255));
            canvas.DrawCircle(
                70 + (index * 92),
                520 + ((index % 3) * 50),
                44f,
                blob);
        }

        // A backdrop filter: the content under the panel, blurred and drawn back over it through a
        // clip. The blur is Skia's own, so what is measured afterwards is what a blurred backdrop
        // filter would actually produce rather than an average of two numbers.
        using (var snapshot = canvas.Surface!.Snapshot())
        {
            canvas.Save();
            canvas.ClipRect(new SKRect(Backdrop.Left, Backdrop.Top, Backdrop.Right, Backdrop.Bottom));

            using var blurred = new SKPaint { ImageFilter = SKImageFilter.CreateBlur(12f, 12f) };
            canvas.DrawImage(snapshot, 0f, 0f, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None), blurred);
            canvas.Restore();
        }
    }
}
