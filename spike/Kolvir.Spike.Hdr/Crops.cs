using System.Text;
using SkiaSharp;

namespace Kolvir.Spike.Hdr;

/// <summary>
/// Step 2.5: the part that is looked at rather than argued about.
/// </summary>
/// <remarks>
/// <para>
/// Each subject is one region of one page, rendered through every pipeline and laid out as a sheet -
/// one row per pipeline, the same pixels magnified with nearest-neighbour sampling so the
/// magnification adds nothing of its own.
/// </para>
/// <para>
/// Beside each sheet is a second one: the same crop, with each pipeline's distance from P0 amplified
/// 16x about mid grey. That is the sheet that answers "can you see it". A pipeline that rounds every
/// pixel by one code reads as a flat mid grey with faint texture; a pipeline that blends in a
/// different space reads as dark and light edges around every glyph and every translucent shape.
/// </para>
/// </remarks>
internal static class Crops
{
    /// <summary>How much the difference sheets multiply a per-channel delta by.</summary>
    private const int Amplification = 16;

    private const int LabelWidth = 116;
    private const int Margin = 8;

    private sealed record Subject(
        string File,
        int Page,
        string PageId,
        string Caption,
        SKRectI Region,
        bool MenuOpen,
        int Magnification = 2);

    /// <summary>
    /// The subjects. Each is chosen for one thing a working-space change could break: the weight of
    /// small text, the antialiasing of a glyph edge, the corner of a rounded fill, and a translucent
    /// scrim over content.
    /// </summary>
    private static Subject[] Subjects() =>
    [
        new("text-menu-paragraph.png", 29, "menus", "small paragraph under the View menu button",
            new SKRectI(248, 340, 790, 400), MenuOpen: false),

        new("text-word-8x.png", 29, "menus", "five words of that paragraph, magnified 8x",
            new SKRectI(250, 344, 372, 358), MenuOpen: false, Magnification: 8),

        new("text-menu-rows.png", 29, "menus", "the View menu, open",
            new SKRectI(248, 148, 700, 300), MenuOpen: true),

        new("text-list-labels.png", 29, "menus", "navigation list rows",
            new SKRectI(16, 155, 200, 300), MenuOpen: false),

        new("text-list-label-8x.png", 29, "menus", "one navigation row, magnified 8x",
            new SKRectI(24, 194, 176, 210), MenuOpen: false, Magnification: 8),

        new("text-list-view-table.png", 23, "list-views", "list view rows and headers",
            new SKRectI(380, 150, 900, 300), MenuOpen: false),

        new("shape-rounded-corner.png", 29, "menus", "rounded corner of a filled button",
            new SKRectI(884, 12, 960, 76), MenuOpen: false, Magnification: 6),

        new("shape-scrim.png", 45, "busy-indicator-and-overlay", "translucent overlay scrim",
            new SKRectI(300, 200, 900, 560), MenuOpen: false),
    ];

    internal static void Run(StringBuilder log)
    {
        Directory.CreateDirectory(Path.Combine(Program.OutDirectory, "crops"));

        var pipelines = Pipelines.Build();
        var cache = new Dictionary<(PipelineId, int, bool), SKBitmap>();
        var produced = new List<(Subject Subject, string Path, string DifferencePath)>();

        foreach (var subject in Subjects())
        {
            var crops = new List<(Pipeline Pipeline, SKBitmap Crop)>();

            foreach (var pipeline in pipelines)
            {
                var key = (pipeline.Id, subject.Page, subject.MenuOpen);

                if (!cache.TryGetValue(key, out var page))
                {
                    page = DemoSweep.RenderPage(subject.Page, pipeline, subject.MenuOpen);
                    cache[key] = page;
                }

                crops.Add((pipeline, Crop(page, subject.Region)));
            }

            string file = Path.Combine(Program.OutDirectory, "crops", subject.File);
            Compose(crops, subject, subject.Caption, file);

            string differenceFile = Path.Combine(
                Program.OutDirectory,
                "crops",
                subject.File.Replace(".png", "-diff.png", StringComparison.Ordinal));

            var differences = new List<(Pipeline Pipeline, SKBitmap Crop)>();
            var reference = crops[0].Crop;

            foreach (var (pipeline, crop) in crops.Skip(1))
            {
                differences.Add((pipeline, Amplify(reference, crop)));
            }

            Compose(differences, subject, $"{subject.Caption} — difference from P0, amplified {Amplification}x", differenceFile);

            produced.Add((subject, file, differenceFile));
            Console.WriteLine($"  crop {subject.File}");
        }

        foreach (var bitmap in cache.Values)
        {
            bitmap.Dispose();
        }

        log.AppendLine("## 2.5 The crops, for looking at");
        log.AppendLine();
        log.AppendLine("One sheet per subject: one row per pipeline, the same pixels cropped from the same page "
            + "index in every pipeline and magnified with nearest-neighbour sampling. The `-diff.png` sheet "
            + $"beside it shows each pipeline's distance from P0 amplified {Amplification}x about mid grey — "
            + "that is the one where a one-code rounding difference and a blending difference look different.");
        log.AppendLine();
        log.AppendLine("| Sheet | Difference sheet | Page | Region | What it shows |");
        log.AppendLine("|---|---|---|---|---|");

        foreach (var (subject, path, difference) in produced)
        {
            log.AppendLine($"| `crops/{subject.File}` | `crops/{Path.GetFileName(difference)}` | `{subject.PageId}` | "
                + $"{subject.Region.Left},{subject.Region.Top} {subject.Region.Width}x{subject.Region.Height} "
                + $"at {subject.Magnification}x | {subject.Caption} |");
        }

        log.AppendLine();
    }

    private static SKBitmap Crop(SKBitmap page, SKRectI region)
    {
        var crop = new SKBitmap(new SKImageInfo(region.Width, region.Height, SKColorType.Bgra8888, SKAlphaType.Opaque));

        using var canvas = new SKCanvas(crop);
        canvas.DrawBitmap(page, region, new SKRect(0, 0, region.Width, region.Height),
            new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None));

        return crop;
    }

    /// <summary>
    /// A signed difference picture: mid grey is "identical to P0", lighter is "this pipeline is
    /// brighter here", darker is "darker here", and the delta is multiplied by
    /// <see cref="Amplification"/> before it is clamped.
    /// </summary>
    private static SKBitmap Amplify(SKBitmap reference, SKBitmap candidate)
    {
        var result = new SKBitmap(new SKImageInfo(reference.Width, reference.Height, SKColorType.Bgra8888, SKAlphaType.Opaque));

        unsafe
        {
            for (var y = 0; y < reference.Height; y++)
            {
                var from = (byte*)reference.GetPixels() + (y * reference.RowBytes);
                var to = (byte*)candidate.GetPixels() + (y * candidate.RowBytes);
                var into = (byte*)result.GetPixels() + (y * result.RowBytes);

                for (var x = 0; x < reference.Width; x++)
                {
                    int offset = x * 4;

                    for (var channel = 0; channel < 3; channel++)
                    {
                        int delta = (to[offset + channel] - from[offset + channel]) * Amplification;
                        into[offset + channel] = (byte)Math.Clamp(128 + delta, 0, 255);
                    }

                    into[offset + 3] = 255;
                }
            }
        }

        return result;
    }

    /// <summary>Stacks the pipeline crops into one sheet with a label column on the left.</summary>
    private static void Compose(
        List<(Pipeline Pipeline, SKBitmap Crop)> rows,
        Subject subject,
        string caption,
        string path)
    {
        int cellWidth = rows[0].Crop.Width * subject.Magnification;
        int cellHeight = rows[0].Crop.Height * subject.Magnification;
        const int Gap = 4;

        int width = (Margin * 2) + LabelWidth + cellWidth;
        int height = (Margin * 2) + 18 + (rows.Count * cellHeight) + ((rows.Count - 1) * Gap);

        using var sheet = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using var canvas = new SKCanvas(sheet);

        canvas.Clear(new SKColor(24, 24, 24));

        using var label = new SKFont(SKTypeface.FromFamilyName("Segoe UI"), 12f);
        using var captionFont = new SKFont(SKTypeface.FromFamilyName("Segoe UI"), 11f);
        using var ink = new SKPaint { Color = new SKColor(240, 240, 240), IsAntialias = true };
        using var dim = new SKPaint { Color = new SKColor(150, 150, 150), IsAntialias = true };
        using var edge = new SKPaint { Color = new SKColor(70, 70, 70), Style = SKPaintStyle.Stroke };

        canvas.DrawText(caption, Margin, Margin + 10, SKTextAlign.Left, captionFont, dim);

        for (var index = 0; index < rows.Count; index++)
        {
            var (pipeline, crop) = rows[index];
            float top = Margin + 18 + (index * (cellHeight + Gap));
            float left = Margin + LabelWidth;

            canvas.DrawText(pipeline.Id.ToString(), Margin, top + (cellHeight / 2f) + 4, SKTextAlign.Left, label, ink);
            canvas.DrawText(
                pipeline.Name.Length > 19 ? pipeline.Name[..19] : pipeline.Name,
                Margin,
                top + (cellHeight / 2f) + 18,
                SKTextAlign.Left,
                captionFont,
                dim);

            var destination = new SKRect(left, top, left + cellWidth, top + cellHeight);
            canvas.DrawBitmap(crop, new SKRect(0, 0, crop.Width, crop.Height), destination,
                new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None));

            canvas.DrawRect(destination, edge);
        }

        canvas.Flush();
        DemoSweep.Save(sheet, path);
    }
}
