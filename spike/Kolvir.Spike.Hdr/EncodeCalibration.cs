using System.Text;
using SkiaSharp;

namespace Kolvir.Spike.Hdr;

/// <summary>
/// Step 1.4: how *do* you put a value above SDR white into a surface?
/// </summary>
/// <remarks>
/// This was measured rather than assumed because the first attempt was wrong. Painting an extended
/// value into a PQ surface with <see cref="SKShader.CreateColor(SKColorF, SKColorSpace)"/> did not
/// store the code it was given, so both candidate mechanisms are swept and the stored sample is
/// printed for each. The report uses whichever mechanism the sweep shows to be the identity.
/// </remarks>
internal static class EncodeCalibration
{
    private static readonly double[] Inputs = [0.25, 0.5, 0.75, 1.0, 1.5, 2.0, 4.0, 10.0];

    internal static void Run(StringBuilder log)
    {
        log.AppendLine("### 1.4 Writing a value above SDR white");
        log.AppendLine();
        log.AppendLine("Two mechanisms are swept: `SKPaint.ColorF` (a float colour, no colour space) and "
            + "`SKShader.CreateColor(SKColorF, space)` with the surface's own colour space. Each row is one "
            + "painted number and what the surface stored for it.");
        log.AppendLine();

        foreach (var pipeline in Pipelines.Build())
        {
            log.AppendLine($"#### {pipeline.Id} — {pipeline.Name}");
            log.AppendLine();

            int count = Inputs.Length;
            using var surface = SKSurface.Create(pipeline.Info(count * 2, 2))!;
            var canvas = surface.Canvas;
            canvas.Clear(SKColors.Black);

            for (var index = 0; index < count; index++)
            {
                using var fromColorF = new SKPaint
                {
                    ColorF = new SKColorF((float)Inputs[index], (float)Inputs[index], (float)Inputs[index], 1f),
                };
                canvas.DrawRect(new SKRect(index * 2, 0, (index * 2) + 1, 1), fromColorF);

                if (pipeline.ColorSpace is not null)
                {
                    using var fromShader = new SKPaint
                    {
                        Shader = SKShader.CreateColor(
                            new SKColorF((float)Inputs[index], (float)Inputs[index], (float)Inputs[index], 1f),
                            pipeline.ColorSpace),
                    };
                    canvas.DrawRect(new SKRect(index * 2, 1, (index * 2) + 1, 2), fromShader);
                }
            }

            canvas.Flush();

            using var raw = PixelReader.ReadRaw(pipeline, surface);

            log.AppendLine("| Painted float | `ColorF` stored | `ColorF` linear (x white) | Shader stored | Shader linear (x white) |");
            log.AppendLine("|---|---|---|---|---|");

            for (var index = 0; index < count; index++)
            {
                int x = index * 2;
                var (cr, _, _) = PixelReader.Linear(pipeline, raw, x, 0);
                string colorFStored = PixelReader.DescribeRaw(pipeline, raw, x, 0);

                string shaderStored = "-";
                string shaderLinear = "-";

                if (pipeline.ColorSpace is not null)
                {
                    var (sr, _, _) = PixelReader.Linear(pipeline, raw, x, 1);
                    shaderStored = PixelReader.DescribeRaw(pipeline, raw, x, 1);
                    shaderLinear = $"{sr:F5}";
                }

                log.AppendLine($"| {Inputs[index]:F2} | {colorFStored} | {cr:F5} | {shaderStored} | {shaderLinear} |");
            }

            log.AppendLine();
        }
    }
}
