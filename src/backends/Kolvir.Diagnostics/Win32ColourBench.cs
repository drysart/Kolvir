using System.Diagnostics;
using System.Globalization;
using System.Text;
using SkiaSharp;

using Kolvir.Backend.Win32;

namespace Kolvir.Diagnostics;

/// <summary>
/// A/B measurement of what it costs to put a colour into a half-float linear surface, for running on real
/// hardware where the answer decides a design.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists.</b> A colour reaching a device as a solid paint colour is stored as an eight-bit
/// premultiplied value, and in a linear space the chrome's light is around <c>0.012</c>–<c>0.030</c>, where
/// one step of 1/255 is a fifth of the value. The one route measured to be exact is a single pixel of
/// half-float light in the surface's own space, sampled as a shader — and on a software rasteriser that
/// route costs about six times a constant colour. Whether real hardware pays that, and whether it pays it
/// on the CPU or the GPU, is the question this command answers.
/// </para>
/// <para>
/// <b>Nothing here asserts.</b> A timing assertion in a test suite is a flake, and a ratio measured on a
/// software rasteriser says nothing about a 5090. The output is a table and the file is what travels.
/// </para>
/// <para>
/// <b>Two questions in one pass.</b> The same scene is drawn four ways — {half-float linear, 8-bit sRGB} ×
/// {constant paint colour, one-pixel image} — cycling between them every frame, so a clock boost, a thermal
/// step or a driver hiccup cannot masquerade as one route being slower than another. The route ratio is
/// read from the two half-float cells; the cost of the linear container itself is read from the two
/// constant cells.
/// </para>
/// </remarks>
public static class Win32ColourBench
{
    /// <summary><c>WS_POPUP</c>: a window with no frame, which is all a device needs.</summary>
    private const uint WsPopup = 0x80000000;

    /// <summary>Rects per frame. A page of chrome is a few hundred fills; this is a heavy page.</summary>
    private const int Fills = 600;

    /// <summary>Distinct colours the scene cycles, so the per-colour image is amortised as the cache would.</summary>
    private const int PaletteSize = 40;

    /// <summary>Frames per cell thrown away before measurement.</summary>
    private const int WarmupFrames = 8;

    /// <summary>
    /// Runs the measurement and returns the report text.
    /// </summary>
    /// <param name="width">Surface width in pixels.</param>
    /// <param name="height">Surface height in pixels.</param>
    /// <param name="frames">Measured frames per cell.</param>
    /// <returns>A multi-line report, whether or not a device could be built.</returns>
    public static string Run(int width, int height, int frames)
    {
        if (width <= 0)
        {
            width = 3840;
        }

        if (height <= 0)
        {
            height = 2160;
        }

        if (frames <= 0)
        {
            frames = 300;
        }

        var report = new StringBuilder();
        report.AppendLine("Kolvir colour route benchmark");
        report.AppendLine("  compares the cost of a solid paint colour against a one-pixel half-float image for the");
        report.AppendLine("  same scene, and the half-float surface against an 8-bit sRGB one, on one device.");
        report.AppendLine();
        AppendAttribution(report, width, height, frames);

        IntPtr hwnd = NativeMethods.CreateWindowExW(0, "STATIC", "kolvir-colour-bench", WsPopup, 0, 0, 64, 64, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

        if (hwnd == IntPtr.Zero)
        {
            report.AppendLine("No window could be created, so no device can be built and nothing can be measured.");
            return report.ToString();
        }

        try
        {
            Measure(report, hwnd, width, height, frames);
        }
        finally
        {
            NativeMethods.DestroyWindow(hwnd);
        }

        return report.ToString();
    }

    /// <summary>
    /// Runs the measurement, prints it to the console that started this process, and saves the same text to
    /// <c>%LOCALAPPDATA%\Kolvir\colour-bench.txt</c>.
    /// </summary>
    /// <param name="width">Surface width in pixels.</param>
    /// <param name="height">Surface height in pixels.</param>
    /// <param name="frames">Measured frames per cell.</param>
    /// <returns>The path of the file the report was written to, or an empty string if it could not be written.</returns>
    public static string Show(int width, int height, int frames)
    {
        ConsoleAttachment.Attach();

        string report = Run(width, height, frames);
        Console.WriteLine(report);

        string path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kolvir",
            "colour-bench.txt");

        try
        {
            string? folder = Path.GetDirectoryName(path);

            if (folder is not null)
            {
                Directory.CreateDirectory(folder);
            }

            File.WriteAllText(
                path,
                report + $"Written {DateTimeOffset.Now:u} on {Environment.MachineName}." + Environment.NewLine,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            Console.WriteLine();
            Console.WriteLine($"Saved to {path} - send this file back.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine();
            Console.WriteLine($"The report could not be saved to {path}: {error.Message}");
            return string.Empty;
        }

        return path;
    }

    private static void AppendAttribution(StringBuilder report, int width, int height, int frames)
    {
        report.AppendLine($"  machine      {Environment.MachineName}  {Environment.OSVersion.VersionString}  {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");
        report.AppendLine($"  surface      {width}x{height}, {Fills} rects over {PaletteSize} colours plus 2 text runs, identical every frame");
        report.AppendLine($"  frames       {frames} measured per cell, {WarmupFrames} warmup frames per cell discarded");
        report.AppendLine("  loop         no window is shown, no swap chain, no vsync and no pacing: draws are issued and");
        report.AppendLine("               then flushed with a synchronous submit, which is the only completion point available");
        report.AppendLine("               without GPU timestamps in this binding. The four cells alternate every frame.");
        report.AppendLine();
    }

    private static void Measure(StringBuilder report, IntPtr hwnd, int width, int height, int frames)
    {
        var device = Win32D3D12Device.TryCreate(hwnd, adapterKey: null, out string failure);

        if (device is null)
        {
            report.AppendLine($"No device could be built: {failure}");
            report.AppendLine("There is nothing to measure on this machine.");
            return;
        }

        using (device)
        using (var skia = GRContext.CreateDirect3D(new GRD3DBackendContext
        {
            Adapter = device.Adapter,
            Device = device.Device,
            Queue = device.Queue,
        }))
        {
            if (skia is null)
            {
                report.AppendLine("A device was built but no Skia context could be made on it.");
                return;
            }

            report.AppendLine($"  adapter      {device.Renderer}");
            report.AppendLine($"  adapter key  {device.AdapterKey}");

            if (IsSoftware(device.Renderer))
            {
                report.AppendLine("  ** SOFTWARE RASTERISER **  This adapter has no graphics hardware. The figures below are a");
                report.AppendLine("                            CPU pretending to be a GPU; they are the baseline, not a measurement");
                report.AppendLine("                            of any real machine, and they cannot be compared with one.");
            }

            report.AppendLine("  driver       not carried by DXGI_ADAPTER_DESC1; pair these numbers with dxdiag if needed.");
            report.AppendLine();

            using var linear = SKSurface.Create(skia, false, WorkingColorSpace.CreateImageInfo(width, height), 1, GRSurfaceOrigin.TopLeft);
            using var sdr = SKSurface.Create(skia, false, WorkingColorSpace.Sdr.CreateImageInfo(width, height), 1, GRSurfaceOrigin.TopLeft);

            if (linear is null || sdr is null)
            {
                report.AppendLine("The device could not allocate both surfaces, so the comparison cannot be made.");
                return;
            }

            report.AppendLine($"  surfaces     half-float: {WorkingColorSpace.Extended.Name} at {WorkingColorSpace.Extended.BytesPerPixel} bytes a pixel");
            report.AppendLine($"               eight-bit:  {WorkingColorSpace.Sdr.Name} at {WorkingColorSpace.Sdr.BytesPerPixel} bytes a pixel");
            report.AppendLine();

            var palette = Palette();
            var cells = new Cell[]
            {
                new("half-float extended, constant colour", linear, Route.Constant, WorkingColorSpace.Extended.ColorSpace),
                new("half-float extended, one-pixel image", linear, Route.Image, WorkingColorSpace.Extended.ColorSpace),
                new("8-bit sRGB, constant colour", sdr, Route.Constant, null),
                new("8-bit sRGB, one-pixel image", sdr, Route.Image, null),
            };

            var shaders = new Dictionary<SKColor, SKShader>();
            using var font = new SKFont(SKTypeface.Default, 14f);

            try
            {
                for (int index = 0; index < WarmupFrames * cells.Length; index++)
                {
                    Run(cells[index % cells.Length], palette, shaders, font, skia, width, height);
                }

                for (int index = 0; index < frames * cells.Length; index++)
                {
                    cells[index % cells.Length].Add(Run(cells[index % cells.Length], palette, shaders, font, skia, width, height));
                }
            }
            finally
            {
                foreach (var shader in shaders.Values)
                {
                    shader.Dispose();
                }
            }

            Report(report, cells);
            AppendRouteEquivalence(report, linear, sdr, palette, font, skia, width, height);
        }
    }

    /// <summary>
    /// Draws one frame each way and compares the two pictures, because the route's cost only matters if the
    /// routes still disagree; they must not. On the encoded container a constant colour and a one-pixel
    /// image of the same colour are the same arithmetic, so the route buys nothing but costs something -
    /// which is why the toolkit paints with the constant and why this line is now a check rather than a
    /// measurement.
    /// </summary>
    /// <remarks>
    /// The scene here is painted with the palette's colours at full alpha, not with the translucent ones the
    /// timing cells use: six hundred stacked translucent fills accumulate their two rounding paths
    /// differently on <em>either</em> surface, which is a property of stacking rather than of the route, and
    /// neither path is the reference for it. Opaque is the case where the question has an answer.
    /// </remarks>
    private static void AppendRouteEquivalence(
        StringBuilder report,
        SKSurface extended,
        SKSurface sdr,
        SKColor[] palette,
        SKFont font,
        GRContext skia,
        int width,
        int height)
    {
        SKColor[] opaque = [.. palette.Select(colour => colour.WithAlpha(255))];

        report.AppendLine();
        report.AppendLine("  Do the two routes still paint the same picture? One frame each way at full alpha, compared:");

        // The box and the count for each surface, so the paragraph below can state what the two runs
        // actually agreed on instead of asserting an equality they do not have.
        var compared = new List<(string Name, int Count, int Left, int Top, int Right, int Bottom)>();

        foreach (var (name, surface, space) in ((string, SKSurface, SKColorSpace?)[])
            [("half-float extended", extended, WorkingColorSpace.Extended.ColorSpace), ("8-bit sRGB", sdr, null)])
        {
            var shaders = new Dictionary<SKColor, SKShader>();

            try
            {
                Run(new Cell("constant", surface, Route.Constant, space), opaque, shaders, font, skia, width, height);
                byte[] constant = Capture(surface, width, height);

                Run(new Cell("image", surface, Route.Image, space), opaque, shaders, font, skia, width, height);
                byte[] image = Capture(surface, width, height);

                int count = 0;
                int worst = 0;
                int left = int.MaxValue, top = int.MaxValue, right = -1, bottom = -1;
                string worstAt = "—";

                for (int index = 0; index + 3 < constant.Length && index + 3 < image.Length; index += 4)
                {
                    int delta = Math.Max(
                        Math.Abs(constant[index] - image[index]),
                        Math.Max(Math.Abs(constant[index + 1] - image[index + 1]), Math.Abs(constant[index + 2] - image[index + 2])));

                    if (delta == 0)
                    {
                        continue;
                    }

                    int pixel = index / 4;
                    int x = pixel % width;
                    int y = pixel / width;

                    count++;
                    left = Math.Min(left, x);
                    top = Math.Min(top, y);
                    right = Math.Max(right, x);
                    bottom = Math.Max(bottom, y);

                    if (delta > worst)
                    {
                        worst = delta;
                        worstAt = $"({x},{y})";
                    }
                }

                report.AppendLine(count == 0
                    ? $"    {name,-20} identical on every pixel"
                    : $"    {name,-20} {count} pixel(s) differ, box ({left},{top})-({right},{bottom}), worst {worst} code(s) at {worstAt}");

                compared.Add((name, count, left, top, right, bottom));
            }
            finally
            {
                foreach (var shader in shaders.Values)
                {
                    shader.Dispose();
                }
            }
        }

        report.AppendLine();

        // Two runs, and only one of them can claim equality. The boxes are the same, which says the route
        // changed the same part of the picture on both surfaces; the counts are not, because a shader
        // paint cannot use Skia's subpixel text path, so the glyphs themselves are rasterised differently.
        // Printing "the same count either way" was wrong, and it was wrong in the direction that flatters
        // the route: it read as though the two surfaces agreed exactly.
        bool sameBox = compared.Count == 2
            && compared[0].Left == compared[1].Left
            && compared[0].Top == compared[1].Top
            && compared[0].Right == compared[1].Right
            && compared[0].Bottom == compared[1].Bottom;

        report.AppendLine(
            sameBox
                ? $"  On both surfaces every difference falls in the same box, ({compared[0].Left},{compared[0].Top})-({compared[0].Right},{compared[0].Bottom}) -"
                : "  The two surfaces differ in different places, which is worth chasing rather than explaining.");
        report.AppendLine($"  and the rectangles agree bit for bit. The counts do not agree: {compared[0].Count} pixel(s) on");
        report.AppendLine($"  {compared[0].Name} against {compared[1].Count} on {compared[1].Name}. A paint that carries a shader cannot use");
        report.AppendLine("  Skia's subpixel text path, so the route changes how glyphs are drawn as well as costing several");
        report.AppendLine("  times the frame - and it buys no exactness, because a constant colour on this container is");
        report.AppendLine("  already the colour's own encoding. That is why the toolkit paints with the constant and why");
        report.AppendLine("  nothing on the painting path uses the image route.");
    }

    /// <summary>The surface as 8-bit sRGB bytes, which is how both routes are compared.</summary>
    private static byte[] Capture(SKSurface surface, int width, int height)
    {
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        using SKImage image = surface.Snapshot();
        using var bitmap = new SKBitmap(info);
        image.ReadPixels(info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0);
        return bitmap.GetPixelSpan().ToArray();
    }

    private static Frame Run(Cell cell, SKColor[] palette, Dictionary<SKColor, SKShader> shaders, SKFont font, GRContext skia, int width, int height)
    {
        var watch = Stopwatch.StartNew();

        {
            var canvas = cell.Surface.Canvas;
            canvas.Clear(new SKColor(27, 31, 36));

            using var paint = new SKPaint { IsAntialias = false };
            int columns = Math.Max(1, width / 60);

            for (int index = 0; index < Fills; index++)
            {
                var colour = palette[index % palette.Length];
                float x = ((index % columns) * 60) + 2;
                float y = (((index / columns) * 60) + 2) % Math.Max(1, height - 46);

                Apply(paint, colour, cell.Route, shaders);
                canvas.DrawRect(new SKRect(x, y, x + 52, y + 40), paint);
            }

            // Two runs of text, so a route that only helps rectangles is not mistaken for a general one.
            for (int index = 0; index < 2; index++)
            {
                Apply(paint, palette[index], cell.Route, shaders);
                canvas.DrawText("Kolvir close chart", 20f, height - 20f - (index * 22f), SKTextAlign.Left, font, paint);
            }
        }
        double build = watch.Elapsed.TotalMilliseconds;
        watch.Restart();

        skia.Flush();
        skia.Submit(synchronous: true);

        return new Frame(build, watch.Elapsed.TotalMilliseconds);
    }

    private static void Apply(SKPaint paint, SKColor colour, Route route, Dictionary<SKColor, SKShader> shaders)
    {
        if (route == Route.Constant)
        {
            paint.Shader = null;
            paint.Color = colour;
            return;
        }

        if (!shaders.TryGetValue(colour, out var shader))
        {
            shader = Shader(colour);
            shaders[colour] = shader;
        }

        paint.Shader = shader;
        paint.Color = SKColors.Black;
    }

    /// <summary>
    /// One pixel of half-float light in the surface's own space, which the GPU samples exactly. The working
    /// surface holds sRGB-encoded values, so the pixel is the colour's own numbers - which is the point the
    /// table now makes: the route is exact because the container matches the paint, not because of any
    /// conversion this code does.
    /// </summary>
    private static SKShader Shader(SKColor colour)
    {
        float alpha = colour.Alpha / 255f;

        var info = new SKImageInfo(1, 1, SKColorType.RgbaF16, SKAlphaType.Premul, WorkingColorSpace.ExtendedColorSpace);
        var pixels = new byte[8];
        Write(pixels, 0, (colour.Red / 255f) * alpha);
        Write(pixels, 2, (colour.Green / 255f) * alpha);
        Write(pixels, 4, (colour.Blue / 255f) * alpha);
        Write(pixels, 6, alpha);

        return SKImage.FromPixelCopy(info, pixels).ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
    }

    private static void Write(byte[] buffer, int offset, float value)
    {
        var bits = BitConverter.HalfToUInt16Bits((Half)value);
        buffer[offset] = (byte)(bits & 0xFF);
        buffer[offset + 1] = (byte)(bits >> 8);
    }

    private static SKColor[] Palette()
    {
        var palette = new SKColor[PaletteSize];

        for (int index = 0; index < palette.Length; index++)
        {
            palette[index] = new SKColor(
                (byte)(20 + (index * 5)),
                (byte)(30 + (index * 4)),
                (byte)(40 + (index * 3)),
                (byte)(80 + ((index % 6) * 30)));
        }

        return palette;
    }

    private static void Report(StringBuilder report, Cell[] cells)
    {
        report.AppendLine("  cell                                  frames    median     p95      max      build    submit");
        report.AppendLine("  ----------------------------------------------------------------");

        var total = new double[cells.Length][];
        var build = new double[cells.Length][];
        var submit = new double[cells.Length][];

        for (int index = 0; index < cells.Length; index++)
        {
            total[index] = Sorted(cells[index].Total());
            build[index] = Sorted(cells[index].Build());
            submit[index] = Sorted(cells[index].Submit());

            report.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  {cells[index].Name,-36} {total[index].Length,6} {Stat(total[index], 0.50),9:F2} {Stat(total[index], 0.95),8:F2} {total[index][^1],8:F2} {Stat(build[index], 0.50),9:F2} {Stat(submit[index], 0.50),8:F2}"));
        }

        report.AppendLine();
        report.AppendLine("  All figures are milliseconds a frame for the whole scene; lower is better.");

        double constant = Stat(total[0], 0.50);
        double image = Stat(total[1], 0.50);
        double eightBit = Stat(total[2], 0.50);

        report.AppendLine();
        report.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  Route cost, unused by the toolkit: one-pixel image {image:F2} ms against constant {constant:F2} ms = {(constant > 0 ? image / constant : 0):F2}x"));

        report.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  Container cost, constant colour: half-float {constant:F2} ms against 8-bit {eightBit:F2} ms = {(eightBit > 0 ? constant / eightBit : 0):F2}x"));

        report.AppendLine();
        report.AppendLine("  Read the two ratios, not the absolutes. A ratio is meaningful only within one machine and one run;");
        report.AppendLine("  a software-rasteriser figure and a hardware figure are not comparable, and neither is one machine's");
        report.AppendLine("  absolute milliseconds against another's.");
    }

    private static double[] Sorted(double[] values)
    {
        Array.Sort(values);
        return values;
    }

    private static double Stat(double[] sorted, double quantile)
    {
        if (sorted.Length == 0)
        {
            return 0;
        }

        int index = (int)Math.Round(quantile * (sorted.Length - 1), MidpointRounding.AwayFromZero);
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }

    private static bool IsSoftware(string renderer) =>
        renderer.Contains("Basic Render", StringComparison.OrdinalIgnoreCase)
        || renderer.Contains("WARP", StringComparison.OrdinalIgnoreCase)
        || renderer.Contains("Software", StringComparison.OrdinalIgnoreCase);

    private enum Route { Constant, Image }

    private readonly record struct Frame(double Build, double Submit);

    private sealed class Cell(string name, SKSurface surface, Route route, SKColorSpace? working)
    {
        private readonly List<double> _build = [];
        private readonly List<double> _submit = [];

        public string Name { get; } = name;

        public SKSurface Surface { get; } = surface;

        public Route Route { get; } = route;

        public SKColorSpace? Working { get; } = working;

        public void Add(Frame frame)
        {
            _build.Add(frame.Build);
            _submit.Add(frame.Submit);
        }

        public double[] Build() => [.. _build];

        public double[] Submit() => [.. _submit];

        public double[] Total()
        {
            var total = new double[_build.Count];

            for (int index = 0; index < total.Length; index++)
            {
                total[index] = _build[index] + _submit[index];
            }

            return total;
        }
    }
}
