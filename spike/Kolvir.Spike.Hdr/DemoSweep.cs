using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Kolvir.Backend.Headless;
using Kolvir.Demo;
using Kolvir.Feature.AssetLoading;
using Kolvir.Feature.WoffFonts;
using SkiaSharp;

namespace Kolvir.Spike.Hdr;

/// <summary>
/// Step 2: what an existing page looks like when the surface it is painted into changes.
/// </summary>
/// <remarks>
/// Every pipeline paints the <b>same control tree</b> from the <b>same assembly</b>: the demo's own
/// <see cref="DemoUi"/>, its own pages, its own headless backend. Only the <c>SKImageInfo</c> the
/// surface is created from differs. Each result is converted to 8-bit sRGB by
/// <see cref="PixelReader.ToSrgb8"/>, which is the one documented conversion, and only then compared.
/// </remarks>
internal static class DemoSweep
{
    internal const int Width = 1200;
    internal const int Height = 800;

    /// <summary>One page of the demo, by the id the sample itself gives it.</summary>
    internal sealed record Page(int Index, string Id, string Title);

    /// <summary>How one pipeline's render of one page differs from P0's.</summary>
    internal sealed record Difference(int Differing, int MaxDelta, double MeanDelta, double SignedMean, int TotalPixels);

    /// <summary>The demo's own page table, read from the type rather than copied.</summary>
    internal static IReadOnlyList<Page> Pages { get; } = ReadPages();

    internal static void Run(StringBuilder log)
    {
        Directory.CreateDirectory(Path.Combine(Program.OutDirectory, "sdr"));

        var pipelines = Pipelines.Build();
        var pages = Pages;

        log.AppendLine("## 2. SDR fidelity: what an existing page looks like in each working space");
        log.AppendLine();
        log.AppendLine($"All {pages.Count} demo pages rendered at {Width}x{Height} through one control tree per "
            + "pipeline, from the same assembly. Every render is converted to 8-bit sRGB by the conversion "
            + "in section 2.1 before anything is compared, so a difference in the table is a difference a "
            + "reader could see on an SDR display.");
        log.AppendLine();

        log.AppendLine("### 2.1 The conversion used on every pipeline");
        log.AppendLine();
        log.AppendLine("| Pipeline | Conversion to 8-bit sRGB |");
        log.AppendLine("|---|---|");
        log.AppendLine($"| P0 | {PipelineCodec.P0} |");
        log.AppendLine($"| P1 | {PipelineCodec.P1} |");
        log.AppendLine($"| P2 | {PipelineCodec.P2} |");
        log.AppendLine($"| P3 | {PipelineCodec.P3} |");
        log.AppendLine();
        log.AppendLine("**Dithering: none.** Every sample is clamped to 0..1, scaled to 255 and rounded half "
            + "away from zero, with no ordered dither and no error diffusion. Dither would move counts in the "
            + "table below by a few percent per page in both directions and make two pipelines look closer "
            + "than they are, so none is applied and the rounding rule is stated instead.");
        log.AppendLine();

        var results = new Dictionary<(string, int), Difference>();
        var baselines = new Dictionary<int, byte[]>();

        // P0 is rendered twice. Without that control, a page that is not deterministic between runs -
        // an image that finishes loading, an animation that advances - reads as a pipeline difference,
        // and the worst pages in section 2.2 would be the non-deterministic ones. The second P0 pass
        // is the noise floor, and every other column is read against it.
        Pass[] runs =
        [
            new(PipelineId.P0, "P0", Save: true),
            new(PipelineId.P0, "P0 twice", Save: false),
            .. pipelines.Where(pipeline => pipeline.Id != PipelineId.P0)
                .Select(pipeline => new Pass(pipeline.Id, pipeline.Id.ToString(), Save: true)),
        ];

        foreach (var run in runs)
        {
            var pipeline = pipelines.First(candidate => candidate.Id == run.Id);
            string directory = Path.Combine(Program.OutDirectory, "sdr", run.Label.Replace(' ', '-'));
            Directory.CreateDirectory(directory);

            for (var index = 0; index < pages.Count; index++)
            {
                var page = pages[index];

                using var bitmap = RenderPage(index, pipeline, menuOpen: false);

                if (run.Save)
                {
                    Save(bitmap, Path.Combine(directory, $"{index:00}-{page.Id}.png"));
                }

                byte[] bytes = ExtractBgra(bitmap);

                if (run.Label == "P0")
                {
                    baselines[index] = bytes;
                }
                else
                {
                    results[(run.Label, index)] = Compare(baselines[index], bytes);
                }

                Console.WriteLine($"  {run.Label} {index + 1}/{pages.Count} {page.Id}");
            }
        }

        WriteTables(log, pipelines, pages, results);

        LevelRoundTrip.Run(log);

        log.AppendLine("Every PNG is in `spike-out/sdr/<pipeline>/<index>-<page id>.png`.");
        log.AppendLine();
    }

    /// <summary>One pass of the sweep: which pipeline, what to call it, and whether its PNGs are kept.</summary>
    private sealed record Pass(PipelineId Id, string Label, bool Save);

    private static void WriteTables(
        StringBuilder log,
        IReadOnlyList<Pipeline> pipelines,
        IReadOnlyList<Page> pages,
        Dictionary<(string, int), Difference> results)
    {
        string[] labels = ["P0 twice", .. pipelines.Where(pipeline => pipeline.Id != PipelineId.P0).Select(pipeline => pipeline.Id.ToString())];

        log.AppendLine("### 2.2 Per-page difference against P0");
        log.AppendLine();
        log.AppendLine("Columns: **differing** is the number of pixels with at least one channel more than "
            + "1/255 away from P0, **max** is the largest single-channel difference in 8-bit steps, **mean** "
            + "is the mean absolute difference over all three channels of every pixel. The `P0 twice` column "
            + "is the same pipeline rendered twice: it is the noise floor, and any page whose pipeline numbers "
            + "sit at that level was not changed by the pipeline at all.");
        log.AppendLine();

        string header = "| # | Page | " + string.Join(" | ", labels.Select(label => $"{label} differing | {label} max | {label} mean")) + " |";
        log.AppendLine(header);
        log.AppendLine("|---|---|" + string.Concat(labels.Select(_ => "---|---|---|")));

        foreach (var page in pages)
        {
            var cells = new List<string>();

            foreach (string label in labels)
            {
                var difference = results[(label, page.Index)];
                cells.Add($"{difference.Differing}");
                cells.Add($"{difference.MaxDelta}");
                cells.Add(difference.MeanDelta.ToString("F4", CultureInfo.InvariantCulture));
            }

            log.AppendLine($"| {page.Index} | {page.Id} | {string.Join(" | ", cells)} |");
        }

        log.AppendLine();

        // The headline: aggregate and worst pages.
        log.AppendLine("### 2.3 Headline");
        log.AppendLine();
        log.AppendLine("| Pipeline | Pages identical to P0 | Worst page (differing pixels) | Worst max delta | Mean delta over all pages | Mean **signed** delta |");
        log.AppendLine("|---|---|---|---|---|---|");

        foreach (string label in labels)
        {
            var all = pages.Select(page => (page, difference: results[(label, page.Index)])).ToList();
            int identical = all.Count(pair => pair.difference.Differing == 0);
            var worst = all.OrderByDescending(pair => pair.difference.Differing).First();
            int worstMax = all.Max(pair => pair.difference.MaxDelta);
            double mean = all.Average(pair => pair.difference.MeanDelta);
            double signed = all.Average(pair => pair.difference.SignedMean);

            log.AppendLine($"| {label} | {identical} of {pages.Count} | "
                + $"{worst.page.Id} ({worst.difference.Differing} of {Width * Height}) | {worstMax} | "
                + $"{mean.ToString("F4", CultureInfo.InvariantCulture)} | "
                + $"{signed.ToString("F4", CultureInfo.InvariantCulture)} |");
        }

        log.AppendLine();
        log.AppendLine("A mean *signed* delta near zero with a large differing-pixel count is a pipeline "
            + "that moves pixels both ways by about one code - rounding. A large negative signed delta is a "
            + "pipeline that is systematically darker, which is a different problem and would show as a "
            + "washed-out or muddy page rather than a noisy one.");
        log.AppendLine();

        foreach (string label in labels)
        {
            log.AppendLine($"**{label} worst five pages**");
            log.AppendLine();

            foreach (var (page, difference) in pages
                .Select(page => (page, difference: results[(label, page.Index)]))
                .OrderByDescending(pair => pair.difference.Differing)
                .ThenByDescending(pair => pair.difference.MaxDelta)
                .Take(5))
            {
                log.AppendLine($"- `{page.Id}` — {difference.Differing} differing pixels, max {difference.MaxDelta}, "
                    + $"mean {difference.MeanDelta.ToString("F4", CultureInfo.InvariantCulture)}");
            }

            log.AppendLine();
        }
    }

    /// <summary>Paints one page into one pipeline's surface and returns the 8-bit sRGB result.</summary>
    internal static SKBitmap RenderPage(int index, Pipeline pipeline, bool menuOpen)
    {
        var demo = new DemoUi();
        demo.SelectPage(index);

        var backend = new HeadlessApplicationBackend();

        using var application = new Application(backend, new ApplicationOptions
        {
            ConfigureServices = services =>
            {
                services.AddWoffFonts().AddAssetLoading();

                // The demo's own loader factory is internal to the sample, so it is created here
                // rather than referenced. It is what stops every SourceUri on the asset page reading
                // as Failed, and leaving it out would be a difference between this render and the
                // sample's own.
                if (CreateDemoAssetLoaderFactory() is { } factory)
                {
                    services.AddAssetLoaderFactory(factory);
                }
            },
        });

        var window = new Window("Kolvir sample", demo.Root)
        {
            ClientSize = new SKSize(Width, Height),
        };

        demo.AttachWindow(window);

        SKBitmap? result = null;

        window.AddShownHandler(_ =>
        {
            if (menuOpen)
            {
                demo.OpenMenuDemo(window);
            }

            using var surface = SKSurface.Create(pipeline.Info(Width, Height))
                ?? throw new InvalidOperationException($"SKSurface.Create refused {pipeline.Name}");

            backend.LastWindow!.RenderTo(surface.Canvas);
            surface.Canvas.Flush();

            result = PixelReader.ToSrgb8(pipeline, surface);
        });

        window.Show();
        application.Run();

        return result ?? throw new InvalidOperationException($"page {index} rendered nothing");
    }

    private static IAssetLoaderFactory? CreateDemoAssetLoaderFactory()
    {
        try
        {
            var type = typeof(DemoUi).Assembly.GetType("Kolvir.Demo.App.DemoAssetLoaderFactory");

            return type is null ? null : Activator.CreateInstance(type, nonPublic: true) as IAssetLoaderFactory;
        }
        catch
        {
            return null;
        }
    }

    internal static void Save(SKBitmap bitmap, string path)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        data.SaveTo(stream);
    }

    private static byte[] ExtractBgra(SKBitmap bitmap)
    {
        int length = bitmap.Width * bitmap.Height * 4;
        var bytes = new byte[length];

        if (bitmap.RowBytes == bitmap.Width * 4)
        {
            System.Runtime.InteropServices.Marshal.Copy(bitmap.GetPixels(), bytes, 0, length);
            return bytes;
        }

        for (var y = 0; y < bitmap.Height; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(
                bitmap.GetPixels() + (y * bitmap.RowBytes),
                bytes,
                y * bitmap.Width * 4,
                bitmap.Width * 4);
        }

        return bytes;
    }

    private static Difference Compare(byte[] reference, byte[] candidate)
    {
        int differing = 0;
        int maxDelta = 0;
        long total = 0;
        long signed = 0;
        int pixels = reference.Length / 4;

        for (var pixel = 0; pixel < pixels; pixel++)
        {
            int offset = pixel * 4;
            bool differs = false;

            // Blue, green and red; alpha is written as 255 by the conversion and carries no colour.
            for (var channel = 0; channel < 3; channel++)
            {
                int delta = Math.Abs(reference[offset + channel] - candidate[offset + channel]);
                total += delta;
                signed += candidate[offset + channel] - reference[offset + channel];

                if (delta > 0)
                {
                    differs = true;
                }

                maxDelta = Math.Max(maxDelta, delta);
            }

            if (differs)
            {
                differing++;
            }
        }

        return new Difference(differing, maxDelta, (double)total / (pixels * 3), (double)signed / (pixels * 3), pixels);
    }

    /// <summary>
    /// Reads the demo's page table. It is a private static field of <see cref="DemoUi"/>, so it is read
    /// by reflection: the alternative is a copied list that drifts from the sample the moment a page
    /// is added, and a spike comparing two different page sets would measure nothing.
    /// </summary>
    private static IReadOnlyList<Page> ReadPages()
    {
        var field = typeof(DemoUi).GetField(
            "Demos",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("DemoUi.Demos not found");

        var table = (Array)field.GetValue(null)!;
        var pages = new List<Page>(table.Length);

        for (var index = 0; index < table.Length; index++)
        {
            var entry = (ITuple)table.GetValue(index)!;
            pages.Add(new Page(index, (string)entry[0]!, (string)entry[1]!));
        }

        return pages;
    }
}
