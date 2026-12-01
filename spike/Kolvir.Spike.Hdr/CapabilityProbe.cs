using System.Text;
using SkiaSharp;

namespace Kolvir.Spike.Hdr;

/// <summary>
/// Step 1 of the spike: prove or disprove that each surface can be created and drawn into, before
/// anything else is built on it.
/// </summary>
internal static class CapabilityProbe
{
    /// <summary>The colours the probe paints, in the order it paints them.</summary>
    private static readonly (string Name, SKColor Color, int X)[] Swatches =
    [
        ("red", new SKColor(255, 0, 0), 0),
        ("green", new SKColor(0, 255, 0), 1),
        ("blue", new SKColor(0, 0, 255), 2),
        ("white", new SKColor(255, 255, 255), 3),
        ("50% grey", new SKColor(128, 128, 128), 4),
        ("25% grey", new SKColor(64, 64, 64), 5),
        ("near black", new SKColor(1, 1, 1), 6),
        ("black", new SKColor(0, 0, 0), 7),
    ];

    internal static void Run(StringBuilder log)
    {
        var pipelines = Pipelines.Build();

        log.AppendLine("## 1. Capability probe");
        log.AppendLine();

        ReportApiSurface(log);

        foreach (var pipeline in pipelines)
        {
            ProbeRaster(log, pipeline);
        }

        D3D12Probe.Run(log);

        VulkanProbe.Run(log);
    }

    /// <summary>
    /// Records what the pinned SkiaSharp does and does not express. This is a compile-time question:
    /// the code below would not build if a member were missing, so the note is about behaviour rather
    /// than existence.
    /// </summary>
    private static void ReportApiSurface(StringBuilder log)
    {
        log.AppendLine("### 1.1 What the pinned SkiaSharp can express");
        log.AppendLine();
        log.AppendLine("| API the brief names | Present in SkiaSharp 4.154.0 | Behaviour measured |");
        log.AppendLine("|---|---|---|");

        string CreateRgb = Pipelines.CreationFailures.Count == 0 ? "non-null, tagged" : "FAILED";
        log.AppendLine($"| `SKColorSpace.CreateRgb` | yes | {CreateRgb} |");

        var pq = Pipelines.PqRec2020;
        var linear = Pipelines.LinearRec2020;

        log.AppendLine($"| `SKColorSpaceTransferFn.Pq()` | yes | {(pq is null ? "n/a" : $"accepted; created space `GammaIsLinear`={pq.GammaIsLinear}, `IsSrgb`={pq.IsSrgb}, `IsNumericalTransferFunction`={pq.IsNumericalTransferFunction}")} |");
        log.AppendLine($"| `SKColorSpaceTransferFn.Linear()` | yes | {(linear is null ? "n/a" : $"accepted; created space `GammaIsLinear`={linear.GammaIsLinear}, `IsSrgb`={linear.IsSrgb}")} |");
        log.AppendLine("| `SKColorSpaceTransferFn.Srgb()` | yes | present; used only as a comparison, not as a candidate |");

        if (pq is not null)
        {
            var xyz = pq.ToColorSpaceXyz();
            log.AppendLine($"| `SKColorSpaceXyz.Rec2020()` | yes | PQ space round-trips to XYZ `{Describe(xyz)}`; equals `SKColorSpaceXyz.Rec2020` = {xyz == SKColorSpaceXyz.Rec2020} |");
        }

        log.AppendLine($"| `SKColorSpaceXyz.ToColorSpaceXyz()` | yes | the readback used above; there is no `ToXYZD50()` in this version, and it is not needed because `Rec2020()` is expressible directly |");
        log.AppendLine($"| `SKColorType.Rgba1010102` | yes | {SKColorType.Rgba1010102} |");
        log.AppendLine($"| `SKColorType.RgbaF16` | yes | {SKColorType.RgbaF16} (and `RgbaF16Clamped`) |");
        log.AppendLine();

        foreach (var failure in Pipelines.CreationFailures)
        {
            log.AppendLine($"> **Colour space creation failed:** `{failure}`");
        }

        if (Pipelines.CreationFailures.Count > 0)
        {
            log.AppendLine();
        }

        log.AppendLine("| Pipeline | Colour type | Tag | Bytes/px |");
        log.AppendLine("|---|---|---|---|");

        foreach (var pipeline in Pipelines.Build())
        {
            string tag = pipeline.ColorSpace is null
                ? "null"
                : $"gammaIsLinear={pipeline.ColorSpace.GammaIsLinear}, isSrgb={pipeline.ColorSpace.IsSrgb}, xyz={Describe(pipeline.ColorSpace.ToColorSpaceXyz())}";

            log.AppendLine($"| {pipeline.Id} | `{pipeline.ColorType}` | {tag} | {pipeline.BytesPerPixel} |");
        }

        log.AppendLine();
    }

    private static void ProbeRaster(StringBuilder log, Pipeline pipeline)
    {
        log.AppendLine($"### 1.2 Raster surface, {pipeline.Id} — {pipeline.Name}");
        log.AppendLine();

        const int Width = 8;
        const int Height = 1;
        SKSurface? surface = null;

        try
        {
            surface = SKSurface.Create(pipeline.Info(Width, Height));
        }
        catch (Exception exception)
        {
            log.AppendLine($"**Create threw** `{exception.GetType().Name}: {exception.Message}`");
            log.AppendLine();
            return;
        }

        if (surface is null)
        {
            log.AppendLine("**Create returned null.**");
            log.AppendLine();
            return;
        }

        using (surface)
        {
            string actualTag = surface.PeekPixels() is { } pixmap
                ? (pixmap.ColorSpace is null ? "null" : $"gammaIsLinear={pixmap.ColorSpace.GammaIsLinear}")
                : "(no pixmap)";

            log.AppendLine($"- `SKSurface.Create(SKImageInfo(8, 1, {pipeline.ColorType}, Premul, <space>))` succeeded; the surface's own pixmap reports colour space {actualTag}.");
            log.AppendLine($"- Surface info colour type: `{surface.PeekPixels()?.ColorType}`.");

            var canvas = surface.Canvas;

            foreach (var (_, color, x) in Swatches)
            {
                using var paint = new SKPaint { Color = color };
                canvas.DrawRect(new SKRect(x, 0, x + 1, 1), paint);
            }

            canvas.Flush();

            using var raw = PixelReader.ReadRaw(pipeline, surface);
            using var srgb = PixelReader.ToSrgb8(pipeline, surface);

            log.AppendLine();
            log.AppendLine("| Painted `SKColor` | Stored sample | Decoded linear (x SDR white) | Back to 8-bit sRGB |");
            log.AppendLine("|---|---|---|---|");

            foreach (var (name, color, x) in Swatches)
            {
                var (r, g, b) = PixelReader.Linear(pipeline, raw, x, 0);
                var back = srgb.GetPixel(x, 0);
                log.AppendLine($"| {name} ({color.Red},{color.Green},{color.Blue}) | {PixelReader.DescribeRaw(pipeline, raw, x, 0)} | ({r:F5}, {g:F5}, {b:F5}) | ({back.Red},{back.Green},{back.Blue}) |");
            }

            // The question that decides whether an ordinary control is correct with no source change:
            // does an 8-bit SKColor come back as the same 8-bit sRGB value?
            bool roundTrip = true;

            foreach (var (_, color, x) in Swatches)
            {
                var back = srgb.GetPixel(x, 0);

                if (Math.Abs(back.Red - color.Red) > 1 || Math.Abs(back.Green - color.Green) > 1 || Math.Abs(back.Blue - color.Blue) > 1)
                {
                    roundTrip = false;
                }
            }

            log.AppendLine();
            log.AppendLine(roundTrip
                ? "- **Verdict: an ordinary `SKColor` round-trips through this surface within 1/255 of sRGB.**"
                : "- **Verdict: an ordinary `SKColor` does NOT round-trip within 1/255 — see the table.**");
            log.AppendLine();
        }
    }

    private static string Describe(SKColorSpaceXyz xyz)
    {
        var parts = new List<string>();

        for (var row = 0; row < 3; row++)
        {
            parts.Add($"({xyz[row, 0]:F4},{xyz[row, 1]:F4},{xyz[row, 2]:F4})");
        }

        return string.Join(string.Empty, parts);
    }
}
