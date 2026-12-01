using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using SkiaSharp;

namespace Kolvir.Spike.Hdr;

/// <summary>
/// Steps 4 and 6: what a window's surfaces cost in bytes, and what the format costs to fill.
/// </summary>
/// <remarks>
/// <para>
/// <b>Memory.</b> The table is arithmetic from the three surfaces a D3D12 window actually holds, and it
/// says so. The measured column is what the driver reports for this process's own use of the adapter's
/// local segment before and after those surfaces exist - measured where a driver reports it, and marked
/// unavailable where it does not, rather than substituted.
/// </para>
/// <para>
/// <b>Performance.</b> This machine is a Hyper-V guest with no display adapter, so the only Direct3D 12
/// device is WARP, which rasterises on the CPU. A timing taken here is a measurement of Skia's
/// blend-and-convert cost per pixel, not of a GPU's fill rate, and it is reported as the former. What
/// it can still answer is the question the brief asks when a format is slower: by how much.
/// </para>
/// </remarks>
internal static class PerfAndMemory
{
    private static readonly (int Width, int Height)[] Sizes = [(1024, 600), (1920, 1080), (3840, 2160)];

    /// <summary>The window's surfaces, as <c>Win32D3D12Surface</c> holds them.</summary>
    private const int SwapChainBuffers = 3;

    private const int RetainedSurfaces = 1;

    /// <summary>
    /// One offscreen surface for a backdrop blur, because a backdrop filter cannot be applied in place
    /// on the same surface it reads. A window with no blur holds none; the column is included because
    /// the brief asks for it and a page that uses one must not be a surprise.
    /// </summary>
    private const int OffscreenSurfaces = 1;

    internal static void Run(StringBuilder log, bool includePerf)
    {
        Memory(log);

        if (includePerf)
        {
            Performance(log);
        }
    }

    private static void Memory(StringBuilder log)
    {
        log.AppendLine("## 4. Memory per window");
        log.AppendLine();
        log.AppendLine("Surfaces a D3D12 window holds, per `Win32D3D12Surface`: the flip-discard swap chain "
            + $"({SwapChainBuffers} buffers), the retained texture the frame is composed into "
            + $"({RetainedSurfaces}), and one offscreen surface for a backdrop blur or a fade "
            + $"({OffscreenSurfaces}). Everything below is **arithmetic**: `width * height * bytesPerPixel` "
            + "for each surface, summed.");
        log.AppendLine();

        foreach (var (width, height) in Sizes)
        {
            double pixels = (double)width * height;

            log.AppendLine($"### {width}x{height}");
            log.AppendLine();
            log.AppendLine("| Format | Bytes/px | Swap chain (3) | Retained | Offscreen | Total | Total MiB |");
            log.AppendLine("|---|---|---|---|---|---|---|");

            foreach (var pipeline in Pipelines.Build())
            {
                long swapChain = (long)(pixels * SwapChainBuffers * pipeline.BytesPerPixel);
                long retained = (long)(pixels * RetainedSurfaces * pipeline.BytesPerPixel);
                long offscreen = (long)(pixels * OffscreenSurfaces * pipeline.BytesPerPixel);
                long total = swapChain + retained + offscreen;

                log.AppendLine($"| {pipeline.Id} ({pipeline.ColorType}) | {pipeline.BytesPerPixel} | "
                    + $"{swapChain:N0} | {retained:N0} | {offscreen:N0} | {total:N0} | "
                    + $"{(total / 1048576.0).ToString("F1", CultureInfo.InvariantCulture)} |");
            }

            double p0 = pixels * (SwapChainBuffers + RetainedSurfaces + OffscreenSurfaces) * 4;
            double p2 = p0 * 2;

            log.AppendLine();
            log.AppendLine($"P2 and P3 hold twice P0's bytes: **{p2:N0} vs {p0:N0}** at this size, "
                + $"a difference of {(p2 - p0) / 1048576.0:F1} MiB for the window.");
            log.AppendLine();
        }

        log.AppendLine("### Measured against estimated");
        log.AppendLine();
        MeasureVideoMemory(log);
    }

    /// <summary>
    /// Asks the driver what this process is using, which is the only measured memory figure available
    /// without a hardware adapter to count against.
    /// </summary>
    private static void MeasureVideoMemory(StringBuilder log)
    {
        try
        {
            using var device = D3D12Probe.CreateDevice(allowSoftware: true);

            if (device is null)
            {
                log.AppendLine("**No D3D12 device, so nothing could be measured.** The table above is arithmetic.");
                log.AppendLine();
                return;
            }

            var interop = Assembly.Load("Kolvir.Backend.Win32").GetType("Kolvir.Backend.Win32.D3D12")!;
            var flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            // 0 is the local segment, 1 the non-local one.
            var query = interop.GetMethod("GetVideoMemoryInfo", flags)!;
            object?[] arguments = [device.Adapter, 0, null];
            int result = (int)query.Invoke(null, arguments)!;

            if (result < 0)
            {
                log.AppendLine($"- `IDXGIAdapter3::QueryVideoMemoryInfo` returned 0x{result:X8}: the driver on "
                    + "this machine does not report a budget for the software device, so **no memory figure "
                    + "could be measured** and the arithmetic table stands alone.");
                log.AppendLine();
                return;
            }

            var info = arguments[2]!;
            ulong budget = (ulong)info.GetType().GetField("Budget")!.GetValue(info)!;
            ulong usage = (ulong)info.GetType().GetField("CurrentUsage")!.GetValue(info)!;

            log.AppendLine($"- `QueryVideoMemoryInfo` before any surface: **{usage:N0} bytes** in use "
                + $"(budget {budget:N0} bytes).");

            // Allocate one window's worth of surfaces at 1920x1080 and ask again.
            const int Width = 1920;
            const int Height = 1080;
            var created = new List<IntPtr>();

            foreach (var pipeline in Pipelines.Build())
            {
                (int format, _) = pipeline.Id switch
                {
                    PipelineId.P0 => (87, 0),
                    PipelineId.P1 => (24, 0),
                    _ => (10, 0),
                };

                for (var index = 0; index < SwapChainBuffers + RetainedSurfaces + OffscreenSurfaces; index++)
                {
                    int created2 = D3D12Probe.CreateCommittedTexture(
                        device.D3D12Device, Width, Height, format, out IntPtr texture);

                    if (created2 >= 0 && texture != IntPtr.Zero)
                    {
                        created.Add(texture);
                    }
                }
            }

            object?[] afterArguments = [device.Adapter, 0, null];
            int afterResult = (int)query.Invoke(null, afterArguments)!;
            var after = afterArguments[2]!;
            ulong afterUsage = (ulong)after.GetType().GetField("CurrentUsage")!.GetValue(after)!;

            log.AppendLine($"- after creating {created.Count} textures (four formats' worth of a 1920x1080 "
                + $"window): **{afterUsage:N0} bytes**, a change of {afterUsage - usage:N0} bytes.");
            log.AppendLine($"- arithmetic for those {created.Count} surfaces: "
                + $"{(1080.0 * 1920 * ((4 * 2 * (SwapChainBuffers + RetainedSurfaces + OffscreenSurfaces)) + (8 * 2 * (SwapChainBuffers + RetainedSurfaces + OffscreenSurfaces)))):N0} bytes.");
            log.AppendLine();

            foreach (IntPtr texture in created)
            {
                D3D12Probe.Release(texture);
            }
        }
        catch (Exception exception)
        {
            log.AppendLine($"- the memory measurement could not run: `{exception.GetType().Name}: {exception.Message}`. "
                + "The table above is arithmetic.");
            log.AppendLine();
        }
    }

    /// <summary>
    /// Fill cost per format: a fill-heavy stress scene (large layered translucent rectangles) and a
    /// page-shaped one, timed at 1920x1080 and 3840x2160.
    /// </summary>
    private static void Performance(StringBuilder log)
    {
        log.AppendLine("## 6. Performance");
        log.AppendLine();
        log.AppendLine("**This is fill-rate measurement, not a general benchmark.** Two scenes: **fill-heavy** is "
            + "40 large translucent rectangles over each other, the worst case for bandwidth because every pixel "
            + "is read and written repeatedly; **page** is a recorded demo page drawn once as an image, which is "
            + "what a real frame mostly is. Two warm-up frames then 24 measured frames per cell, synchronous "
            + "submit between frames, at 1920x1080 and 3840x2160.");
        log.AppendLine();
        log.AppendLine("The adapter is identified below so these numbers cannot be mistaken for another machine's. "
            + "A hardware adapter is always tried before WARP.");
        log.AppendLine();

        using var device = D3D12Probe.CreateDevice(allowSoftware: true);

        if (device is null)
        {
            log.AppendLine("**No D3D12 device could be created, so no timing could be taken.**");
            log.AppendLine();
            return;
        }

        using var context = GRContext.CreateDirect3D(new GRD3DBackendContext
        {
            Device = device.D3D12Device,
            Queue = device.Queue,
            Adapter = device.Adapter,
        });

        if (context is null)
        {
            log.AppendLine("**`GRContext.CreateDirect3D` returned null, so no timing could be taken.**");
            log.AppendLine();
            return;
        }

        log.AppendLine($"- device: **{device.Describe()}**.");
        log.AppendLine(device.Hardware
            ? "- This is a hardware adapter, so the times below are GPU times and the ratios are the fill-rate answer."
            : "- **This is WARP, not a GPU.** The machine had no hardware adapter, so every pixel below was "
                + "rasterised on the CPU. Format support is still measured correctly; the *times* are not a GPU "
                + "measurement and only the ratios between formats are worth reading.");
        log.AppendLine();

        // One page image, rasterised once, that every format draws.
        SKImage? page;

        using (var bitmap = DemoSweep.RenderPage(29, Pipelines.Get(PipelineId.P0), menuOpen: false))
        {
            page = SKImage.FromBitmap(bitmap);
        }

        log.AppendLine("| Scene | Size | Format | Draw median ms | Total median ms | Total p95 ms | Frames/s | vs P0 |");
        log.AppendLine("|---|---|---|---|---|---|---|---|");

        double[] baselines = new double[4];

        var scenes = new (string Name, int Width, int Height, int Index)[]
        {
            ("fill-heavy", 1920, 1080, 0),
            ("page", 1920, 1080, 1),
            ("fill-heavy", 3840, 2160, 2),
            ("page", 3840, 2160, 3),
        };

        foreach (var (sceneName, width, height, sceneIndex) in scenes)
        {
            foreach (var pipeline in Pipelines.Build())
            {
                (int format, _) = pipeline.Id switch
                {
                    PipelineId.P0 => (87, 0),
                    PipelineId.P1 => (24, 0),
                    _ => (10, 0),
                };

                int created = D3D12Probe.CreateCommittedTexture(
                    device.D3D12Device, width, height, format, out IntPtr texture);

                if (created < 0 || texture == IntPtr.Zero)
                {
                    log.AppendLine($"| {sceneName} | {width}x{height} | {pipeline.Id} | texture creation failed 0x{created:X8} | - | - | - | - |");
                    continue;
                }

                try
                {
                    using var info = new GRD3DTextureResourceInfo
                    {
                        Resource = texture,
                        ResourceState = 0,
                        Format = (uint)format,
                        SampleCount = 1,
                        LevelCount = 1,
                    };

                    using var renderTarget = new GRBackendRenderTarget(width, height, info);
                    using var surface = SKSurface.Create(context, renderTarget, GRSurfaceOrigin.TopLeft, pipeline.ColorType, pipeline.ColorSpace);

                    if (surface is null)
                    {
                        log.AppendLine($"| {sceneName} | {width}x{height} | {pipeline.Id} | Skia refused the surface | - | - | - | - |");
                        continue;
                    }

                    // Two warm-up frames, then the measured ones. 200 frames, because the totals are a
                    // fraction of a millisecond on a real GPU and a 24-frame mean is inside the noise:
                    // the median and the 95th percentile are what the ratios are computed from.
                    for (var frame = 0; frame < 2; frame++)
                    {
                        PaintFrame(surface.Canvas, pipeline, page, sceneName, width, height);
                    }

                    context.Flush();
                    context.Submit(synchronous: true);
                    Thread.Sleep(20);

                    const int Frames = 200;
                    var drawMs = new double[Frames];
                    var totalMs = new double[Frames];

                    for (var frame = 0; frame < Frames; frame++)
                    {
                        long started = Stopwatch.GetTimestamp();
                        PaintFrame(surface.Canvas, pipeline, page, sceneName, width, height);
                        context.Flush();
                        long drawn = Stopwatch.GetTimestamp();
                        context.Submit(synchronous: true);
                        long submitted = Stopwatch.GetTimestamp();

                        drawMs[frame] = Ticks(drawn - started);
                        totalMs[frame] = Ticks(submitted - started);
                    }

                    double drawMedian = Median(drawMs);
                    double median = Median(totalMs);
                    double p95 = Percentile(totalMs, 0.95);
                    double submitMedian = median - drawMedian;

                    if (pipeline.Id == PipelineId.P0)
                    {
                        baselines[sceneIndex] = median;
                    }

                    double ratio = baselines[sceneIndex] > 0 ? median / baselines[sceneIndex] : 1.0;

                    log.AppendLine($"| {sceneName} | {width}x{height} | {pipeline.Id} | "
                        + $"{drawMedian.ToString("F3", CultureInfo.InvariantCulture)} | "
                        + $"{median.ToString("F3", CultureInfo.InvariantCulture)} | "
                        + $"{p95.ToString("F3", CultureInfo.InvariantCulture)} | "
                        + $"{(median > 0 ? (1000.0 / median).ToString("F0", CultureInfo.InvariantCulture) : "-")} | "
                        + $"{ratio.ToString("F2", CultureInfo.InvariantCulture)}x |");

                    if (pipeline.Id == PipelineId.P0)
                    {
                        log.AppendLine();
                        log.AppendLine($"({sceneName} {width}x{height}: submit median "
                            + $"{submitMedian.ToString("F3", CultureInfo.InvariantCulture)} ms, p95/median "
                            + $"{(median > 0 ? (p95 / median).ToString("F2", CultureInfo.InvariantCulture) : "-")}.)");
                        log.AppendLine();
                    }
                }
                finally
                {
                    D3D12Probe.Release(texture);
                }
            }
        }

        log.AppendLine();
        log.AppendLine("Draw is recording and flushing the frame; total is draw plus waiting for the device to finish it. "
            + "`200` frames per cell after 2 warm-up frames, synchronous submit between frames. The median is what "
            + "`vs P0` is computed from, and the p95 is there so a reader can see how much of the difference is spread "
            + "rather than shift: when the median is a fraction of a millisecond, a ratio inside a few tens of percent "
            + "is not a result. The submit median for P0 in each cell is printed under the table.");
        log.AppendLine();

        page?.Dispose();
    }

    private static void PaintFrame(SKCanvas canvas, Pipeline pipeline, SKImage? page, string scene, int width, int height)
    {
        canvas.Clear(new SKColor(20, 20, 24));

        if (scene == "page" && page is not null)
        {
            canvas.DrawImage(page, new SKRect(0, 0, width, height),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
            return;
        }

        // Forty large translucent rectangles, overlapping, each an ordinary SKColor - the worst case
        // for bandwidth because every pixel is read and written repeatedly.
        for (var index = 0; index < 40; index++)
        {
            float inset = (index % 20) * (width / 40f);
            using var paint = new SKPaint
            {
                Color = new SKColor(
                    (byte)(40 + ((index * 17) % 200)),
                    (byte)(40 + ((index * 29) % 200)),
                    (byte)(40 + ((index * 41) % 200)),
                    128),
            };

            canvas.DrawRect(
                new SKRect(inset, height * 0.1f, width - inset, height * 0.9f),
                paint);
        }
    }

    private static double Ticks(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    /// <summary>The middle value: half the frames were faster than this, which a mean cannot tell you.</summary>
    private static double Median(double[] values)
    {
        var sorted = (double[])values.Clone();
        Array.Sort(sorted);
        int middle = sorted.Length / 2;

        return sorted.Length % 2 == 1
            ? sorted[middle]
            : (sorted[middle - 1] + sorted[middle]) / 2.0;
    }

    /// <summary>The value 95% of the frames came in under, which is where the stutter lives.</summary>
    private static double Percentile(double[] values, double fraction)
    {
        var sorted = (double[])values.Clone();
        Array.Sort(sorted);
        int index = (int)Math.Ceiling(fraction * sorted.Length) - 1;

        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }
}
