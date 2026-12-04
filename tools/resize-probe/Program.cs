using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Kolvir;
using Kolvir.Backend.Win32;
using SkiaSharp;
using static Kolvir.Backend.Win32.D3D12;

namespace ResizeProbe;

/// <summary>
/// Resizes a real Win32 drawing surface the way a drag does, then stops, and records what the process
/// does with its memory once a second.
/// </summary>
/// <remarks>
/// <para>
/// A diagnostic tool, not a shipped artifact: it is not in <c>Kolvir.slnx</c>, it is not packable and
/// nothing references it. See <c>README.md</c> for the recipe and what the CSV means.
/// </para>
/// <para>
/// The question is what a drag-resize costs and when it is given back. The reporter's shape is memory
/// that climbs to a gigabyte during the drag, is reclaimed about thirty seconds after it stops, and
/// settles above where it started at the same window size. The probe reproduces the drag - a new
/// client size every few milliseconds, oscillating within a few percent and ending where it began -
/// and then keeps sampling with nothing happening, which is the window in which that reclaim shows.
/// </para>
/// <para>
/// One tier per process, because a GL tier's driver pool would otherwise be counted in the Vulkan
/// run's figures; <c>--all-tiers</c> re-launches this executable once per tier so each is isolated.
/// </para>
/// </remarks>
internal static class Program
{
    private const uint WsPopupVisible = 0x90000000;
    private const uint WsOverlappedWindowVisible = 0x10CF0000;
    private const int SwShow = 5;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    private static readonly string[] Tiers = ["gl", "vulkan", "d3d12"];

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string title, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);

    [DllImport("user32.dll", EntryPoint = "DestroyWindow")]
    private static extern int DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "ShowWindow")]
    private static extern int ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll", EntryPoint = "SetWindowPos")]
    private static extern int SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    [DllImport("user32.dll", EntryPoint = "SetProcessDpiAwarenessContext")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll", EntryPoint = "GetDpiForWindow")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "GetClientRect")]
    private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);

    /// <summary>
    /// Whether Windows itself has decided this window is not responding.
    /// </summary>
    /// <remarks>
    /// The compositor stops updating such a window and keeps the last frame it had, so a window that
    /// keeps resizing while its pictures stops moving is this question answering true. Measured on
    /// Windows 11: a thread that resizes every 12 ms without pumping its queue flips this to true at
    /// five seconds - the client rectangle keeps tracking perfectly, which is why this is asked
    /// separately from <see cref="GetClientRect"/>.
    /// </remarks>
    [DllImport("user32.dll", EntryPoint = "IsHungAppWindow")]
    private static extern bool IsHungAppWindow(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "PeekMessageW", CharSet = CharSet.Unicode)]
    private static extern bool PeekMessage(out MSG message, IntPtr hwnd, uint filterMin, uint filterMax, uint remove);

    [DllImport("user32.dll", EntryPoint = "TranslateMessage")]
    private static extern bool TranslateMessage(ref MSG message);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW", CharSet = CharSet.Unicode)]
    private static extern IntPtr DispatchMessage(ref MSG message);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public POINT Point;
    }

    /// <summary>Removes the message from the queue, which is what a pump has to do.</summary>
    private const uint PmRemove = 0x0001;

    /// <summary>How many size changes may miss before the run is refused rather than measured.</summary>
    /// <remarks>
    /// A window that is not the size the probe asked for makes every figure it prints about a surface
    /// nobody asked for, and a plausible-looking table is worse than a failure. One or two misses can be
    /// a rectangle the shell touched at start-up; more than a handful is the window not tracking.
    /// </remarks>
    private const int DivergenceLimit = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    /// <summary>The v2 per-monitor context value; negative, which is why it is not an enum here.</summary>
    private static readonly IntPtr DpiAwarenessPerMonitorV2 = new(-4);

    private static int Main(string[] args)
    {
        int width = 1200;
        int height = 800;
        int seconds = 60;
        int settleSeconds = 60;
        int intervalMilliseconds = 12;
        double swingPercent = 5.0;
        string tierName = "auto";
        bool allTiers = false;
        bool bordered = false;
        bool collectAtEnd = false;
        int oscillations = 40;
        string csvPath = string.Empty;

        for (int index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--width": width = int.Parse(args[++index], CultureInfo.InvariantCulture); break;
                case "--height": height = int.Parse(args[++index], CultureInfo.InvariantCulture); break;
                case "--seconds": seconds = int.Parse(args[++index], CultureInfo.InvariantCulture); break;
                case "--settle": settleSeconds = int.Parse(args[++index], CultureInfo.InvariantCulture); break;
                case "--interval-ms": intervalMilliseconds = int.Parse(args[++index], CultureInfo.InvariantCulture); break;
                case "--swing": swingPercent = double.Parse(args[++index], CultureInfo.InvariantCulture); break;
                case "--oscillations": oscillations = Math.Max(1, int.Parse(args[++index], CultureInfo.InvariantCulture)); break;
                case "--tier": tierName = args[++index].ToLowerInvariant(); break;
                case "--all-tiers": allTiers = true; break;
                case "--bordered": bordered = true; break;
                case "--gc": collectAtEnd = true; break;
                case "--csv": csvPath = args[++index]; break;
                case "--help":
                    PrintUsage();
                    return 0;
            }
        }

        if (allTiers)
        {
            return RunEveryTier(width, height, seconds, settleSeconds, intervalMilliseconds, swingPercent, oscillations, bordered, collectAtEnd, csvPath);
        }

        // WARP is the only device on a Hyper-V or RDP box, and the reported defect is on a real card.
        // The switch only widens the adapter list; a hardware adapter is still chosen when present.
        AllowSoftwareAdapter = true;

        // Per-monitor DPI awareness, so every size on the command line and every rectangle read back
        // is physical pixels. Without it Windows virtualises a DPI-unaware process's coordinates and a
        // window asked for at "1200x800" on a 200% display is 2400x1600 of real pixels.
        bool dpiAware = false;

        try
        {
            dpiAware = SetProcessDpiAwarenessContext(DpiAwarenessPerMonitorV2);
        }
        catch (EntryPointNotFoundException)
        {
            // Older than Windows 10 1703. The line below says the sizes are virtualised.
        }

        IntPtr hwnd = CreateWindowExW(
            0,
            "STATIC",
            "kolvir resize probe",
            bordered ? WsOverlappedWindowVisible : WsPopupVisible,
            40,
            40,
            width,
            height,
            IntPtr.Zero,
            IntPtr.Zero,
            GetModuleHandle(null),
            IntPtr.Zero);

        if (hwnd == IntPtr.Zero)
        {
            Console.Error.WriteLine("probe: the window could not be created");
            return 2;
        }

        ShowWindow(hwnd, SwShow);

        try
        {
            var client = default(RECT);
            GetClientRect(hwnd, out client);
            int clientWidth = Math.Max(1, client.Right - client.Left);
            int clientHeight = Math.Max(1, client.Bottom - client.Top);

            uint dpi = 96;

            try
            {
                uint queried = GetDpiForWindow(hwnd);
                dpi = queried == 0 ? 96u : queried;
            }
            catch (EntryPointNotFoundException)
            {
            }

            Console.WriteLine(
                $"probe: window client {clientWidth}x{clientHeight} physical | dpi {dpi} (scale {dpi / 96.0:F2}) | dpi aware {dpiAware}");

            if (clientWidth != width || clientHeight != height)
            {
                Console.WriteLine($"probe: NOTE asked for {width}x{height} but the client area is {clientWidth}x{clientHeight}; the sizes below are the client area's");
            }

            if (!dpiAware)
            {
                Console.WriteLine("probe: WARNING this process is not per-monitor DPI aware, so the sizes above are virtualised; the same arguments on two machines at different scales are not the same surface");
            }

            if (!TryCreateTier(hwnd, tierName, clientWidth, clientHeight, out var surface, out string refused))
            {
                Console.Error.WriteLine($"probe: tier {tierName} refused: {refused}");
                return 5;
            }

            try
            {
                Console.WriteLine($"probe: tier {surface.Tier} | renderer {surface.Renderer} | retained {surface.HasRetainedBuffer}");

                return Run(
                    hwnd,
                    surface,
                    clientWidth,
                    clientHeight,
                    seconds,
                    settleSeconds,
                    intervalMilliseconds,
                    swingPercent,
                    oscillations,
                    collectAtEnd,
                    csvPath);
            }
            finally
            {
                surface.Dispose();
            }
        }
        finally
        {
            DestroyWindow(hwnd);
        }
    }

    /// <summary>
    /// Re-launches this executable once per tier, so each measurement starts from a process that has
    /// never held any other tier's memory.
    /// </summary>
    private static int RunEveryTier(
        int width,
        int height,
        int seconds,
        int settleSeconds,
        int intervalMilliseconds,
        double swingPercent,
        int oscillations,
        bool bordered,
        bool collectAtEnd,
        string csvPath)
    {
        int result = 0;

        foreach (string tier in Tiers)
        {
            Console.WriteLine();
            Console.WriteLine($"probe: ===== tier {tier}, in its own process =====");

            var start = new ProcessStartInfo(Environment.ProcessPath ?? "Kolvir.Backend.Win32.Tests")
            {
                UseShellExecute = false,
            };

            start.ArgumentList.Add("--tier");
            start.ArgumentList.Add(tier);
            start.ArgumentList.Add("--width");
            start.ArgumentList.Add(width.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add("--height");
            start.ArgumentList.Add(height.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add("--seconds");
            start.ArgumentList.Add(seconds.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add("--settle");
            start.ArgumentList.Add(settleSeconds.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add("--interval-ms");
            start.ArgumentList.Add(intervalMilliseconds.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add("--swing");
            start.ArgumentList.Add(swingPercent.ToString("F2", CultureInfo.InvariantCulture));
            start.ArgumentList.Add("--oscillations");
            start.ArgumentList.Add(oscillations.ToString(CultureInfo.InvariantCulture));

            if (bordered)
            {
                start.ArgumentList.Add("--bordered");
            }

            if (collectAtEnd)
            {
                start.ArgumentList.Add("--gc");
            }

            if (!string.IsNullOrEmpty(csvPath))
            {
                // One file per tier, so the three runs do not overwrite each other's samples.
                string directory = Path.GetDirectoryName(csvPath) ?? ".";
                string name = Path.GetFileNameWithoutExtension(csvPath);
                string extension = Path.GetExtension(csvPath);
                start.ArgumentList.Add("--csv");
                start.ArgumentList.Add(Path.Combine(directory, $"{name}-{tier}{extension}"));
            }

            using var child = Process.Start(start);

            if (child is null)
            {
                Console.Error.WriteLine($"probe: could not start the {tier} run");
                result = 1;
                continue;
            }

            child.WaitForExit();

            // 5 is "this machine has no such tier", which is an answer and not a failure: most
            // machines have one or two of the three.
            if (child.ExitCode != 0 && child.ExitCode != 5 && result == 0)
            {
                result = child.ExitCode;
            }
        }

        return result;
    }

    private static bool TryCreateTier(
        IntPtr hwnd,
        string tierName,
        int width,
        int height,
        out IWin32GpuSurface surface,
        out string refused)
    {
        var order = tierName == "auto" ? Tiers : [tierName];
        var reasons = new List<string>();

        foreach (string tier in order)
        {
            string failure;

            switch (tier)
            {
                case "gl":
                    var gl = Win32GlSurface.TryCreate(hwnd, Win32GlProbe.Instance, width, height, HdrPreference.SdrOnly, out failure);

                    if (gl is not null)
                    {
                        surface = gl;
                        refused = string.Empty;
                        return true;
                    }

                    break;

                case "vulkan":
                    var vulkan = Win32VulkanSurface.TryCreate(hwnd, Win32VulkanProbe.Instance, width, height, HdrPreference.SdrOnly, out failure);

                    if (vulkan is not null)
                    {
                        surface = vulkan;
                        refused = string.Empty;
                        return true;
                    }

                    break;

                case "d3d12":
                    var d3d12 = Win32D3D12Surface.TryCreate(hwnd, Win32D3D12Probe.Instance, width, height, out failure);

                    if (d3d12 is not null)
                    {
                        surface = d3d12;
                        refused = string.Empty;
                        return true;
                    }

                    break;

                default:
                    failure = $"'{tier}' is not one of {string.Join(", ", Tiers)}";
                    break;
            }

            reasons.Add($"{tier}: {failure}");
            Console.WriteLine($"probe: tier {tier} refused ({failure})");
        }

        surface = null!;
        refused = string.Join("; ", reasons);
        return false;
    }

    private static int Run(
        IntPtr hwnd,
        IWin32GpuSurface surface,
        int width,
        int height,
        int seconds,
        int settleSeconds,
        int intervalMilliseconds,
        double swingPercent,
        int oscillations,
        bool collectAtEnd,
        string csvPath)
    {
        using var csv = string.IsNullOrEmpty(csvPath) ? null : new StreamWriter(csvPath);
        csv?.WriteLine("second,phase,private_bytes,working_set_bytes,handles,gc_heap_bytes,gc0,gc1,gc2,skia_cache_bytes,skia_cache_resources,retained_outstanding,trim_ms,presents_per_second,resizes_per_second,video_used_bytes,video_budget_bytes,retained_surface");

        var process = Process.GetCurrentProcess();
        IntPtr adapter = AdapterOf(surface);
        ulong videoBudget = 0;

        if (adapter != IntPtr.Zero && GetVideoMemoryInfo(adapter, 0, out var budget) >= 0)
        {
            videoBudget = budget.Budget;
        }

        using var background = new SKPaint { Color = new SKColor(24, 26, 32), BlendMode = SKBlendMode.Src };
        using var strip = new SKPaint { Color = new SKColor(200, 40, 90), BlendMode = SKBlendMode.Src };
        using var text = new SKPaint { Color = new SKColor(230, 230, 230), IsAntialias = true };
        using var font = new SKFont(SKTypeface.Default, 28f) { Edging = SKFontEdging.Antialias };

        // One paint and one present at the starting size, so the first sample is the cost of a window
        // that has drawn a frame - which is what the reporter's "before" figure is.
        Paint(surface, background, strip, text, font, surface.Tier, width, height, 0);
        var first = surface.Present();
        Console.WriteLine($"probe: first present returned {first}");

        if (first != Win32PresentResult.Presented)
        {
            Console.Error.WriteLine("probe: the tier could not present at its starting size");
            return 4;
        }

        var sampler = new Sampler(surface, process, csv, adapter);
        sampler.Sample("idle", force: true);

        Console.WriteLine($"probe: resizing {seconds} s, a new size every {intervalMilliseconds} ms within +/-{swingPercent:F1}% of {width}x{height},");
        Console.WriteLine($"probe: then {settleSeconds} s with nothing resizing, which is where the reporter's reclaim appears");

        long started = Stopwatch.GetTimestamp();
        int step = 0;
        int diverged = 0;
        int hung = 0;
        bool reportedHung = false;
        var missed = new List<string>();

        while (true)
        {
            double elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;

            if (elapsed >= seconds)
            {
                break;
            }

            // A whole number of oscillations across the run, so the sizes end exactly where they
            // started: the reporter's window finished at its original size, and a run that finished
            // somewhere else would confound "retained" with "still bigger".
            double phase = 2.0 * Math.PI * oscillations * elapsed / seconds;
            double factor = 1.0 + (swingPercent / 100.0) * Math.Sin(phase);
            int resizedWidth = Math.Max(64, (int)Math.Round(width * factor));
            int resizedHeight = Math.Max(64, (int)Math.Round(height * factor));

            // The window first, so the tier's default framebuffer is the size it is told about - which
            // is what a size message means. This is the call the backend makes from WM_SIZE.
            if (SetWindowPos(hwnd, IntPtr.Zero, 0, 0, resizedWidth, resizedHeight, SwpNoZOrder | SwpNoActivate) == 0)
            {
                Console.Error.WriteLine($"probe: SetWindowPos failed at step {step} (error {Marshal.GetLastWin32Error()}); the samples so far are not a measurement of the requested sizes");
                return 6;
            }

            // A window that is not processing its messages is a window Windows stops showing, and one
            // that is not the size the probe asked for makes every column about a surface nobody asked
            // for. Both are checked on every size change rather than discovered in the console summary.
            Pump();

            var actual = ClientSize(hwnd);

            if (IsHungAppWindow(hwnd))
            {
                if (!reportedHung)
                {
                    reportedHung = true;
                    hung++;
                    Console.Error.WriteLine(
                        $"probe: WINDOW NOT RESPONDING at step {step} ({step / Math.Max(1.0, Stopwatch.GetElapsedTime(started).TotalSeconds):F1} size changes/s) - Windows has stopped composing this window, "
                        + "so from here this run is a memory measurement and not an observation of what a window shows. The queue is pumped every iteration in this build, so seeing this means the pump was not enough on this machine.");
                }
            }

            if (actual.Width != resizedWidth || actual.Height != resizedHeight)
            {
                diverged++;
                missed.Add($"{step}: asked {resizedWidth}x{resizedHeight}, window is {actual.Width}x{actual.Height}");

                if (diverged > DivergenceLimit)
                {
                    Console.Error.WriteLine(
                        $"probe: the window stopped tracking the requested size at step {step} - asked {resizedWidth}x{resizedHeight}, client is {actual.Width}x{actual.Height}. "
                        + "The figures above are not a measurement of the sizes this probe claims, so the run is refused.");
                    Console.Error.WriteLine("probe: first divergences: " + string.Join("; ", missed.Take(4)));
                    return 6;
                }
            }

            long resizeStarted = Stopwatch.GetTimestamp();

            if (!surface.Resize(resizedWidth, resizedHeight))
            {
                Console.Error.WriteLine($"probe: resize to {resizedWidth}x{resizedHeight} failed at step {step}; the samples so far are the measurement");
                return 4;
            }

            sampler.Counted();

            Paint(surface, background, strip, text, font, surface.Tier, resizedWidth, resizedHeight, step);

            if (surface.Present() != Win32PresentResult.Presented)
            {
                Console.Error.WriteLine($"probe: present failed at step {step}; the samples so far are the measurement");
                return 4;
            }

            sampler.CountedPresent();
            sampler.Sample("resizing");
            step++;

            // The other half of a pump: the frame the tier just presented is composed when this thread
            // is in its message loop, not while it is in a resize.
            Pump();

            double spent = Stopwatch.GetElapsedTime(resizeStarted).TotalSeconds * 1000.0;
            int pause = intervalMilliseconds - (int)spent;

            if (pause > 0)
            {
                Thread.Sleep(pause);
            }
        }

        // Back to exactly the starting size, one last paint and present - the frame a drag ends on -
        // and then nothing at all while the reclaim is watched.
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, width, height, SwpNoZOrder | SwpNoActivate);
        Pump();

        var finalClient = ClientSize(hwnd);

        if (finalClient.Width != width || finalClient.Height != height)
        {
            diverged++;
            missed.Add($"end: asked {width}x{height}, window is {finalClient.Width}x{finalClient.Height}");
        }

        if (surface.Resize(width, height))
        {
            Paint(surface, background, strip, text, font, surface.Tier, width, height, step);
            surface.Present();
        }

        Console.WriteLine($"probe: resizing stopped after {step} size changes; sampling for {settleSeconds} s");
        Console.WriteLine(diverged == 0
            ? $"probe: the window tracked every one of the {step} requested client sizes"
            : $"probe: the window missed the requested client size {diverged} time(s): {string.Join("; ", missed.Take(4))}");

        if (hung > 0)
        {
            Console.WriteLine("probe: the window was also marked not responding, so this run says what the tier allocated and nothing about what the window showed");
        }

        sampler.Sample("settle", force: true);

        long settleStarted = Stopwatch.GetTimestamp();

        while (Stopwatch.GetElapsedTime(settleStarted).TotalSeconds < settleSeconds)
        {
            Pump();
            Thread.Sleep(50);
            sampler.Sample("settle");
        }

        sampler.Sample("settle", force: true);

        long liveHeapAfterCollection = -1;
        long postCollectionPrivate = -1;

        if (collectAtEnd)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            process.Refresh();
            liveHeapAfterCollection = GC.GetTotalMemory(true);
            postCollectionPrivate = process.PrivateMemorySize64;
            Console.WriteLine($"probe: after a forced collection private {Megabytes(postCollectionPrivate):F1} MiB, working set {Megabytes(process.WorkingSet64):F1} MiB, live managed heap {liveHeapAfterCollection / 1024} KiB");
        }

        csv?.Flush();
        Report(sampler.Samples, surface.Tier, width, height, videoBudget, postCollectionPrivate, diverged, hung);

        return 0;
    }

    /// <summary>
    /// The client area the window actually has, which is the only figure that says whether the probe
    /// is measuring the surface it asked for.
    /// </summary>
    private static (int Width, int Height) ClientSize(IntPtr hwnd)
    {
        var rect = default(RECT);

        if (!GetClientRect(hwnd, out rect))
        {
            return (0, 0);
        }

        return (Math.Max(0, rect.Right - rect.Left), Math.Max(0, rect.Bottom - rect.Top));
    }

    /// <summary>
    /// Drains this thread's message queue.
    /// </summary>
    /// <remarks>
    /// A window's thread that never pumps is a window Windows stops showing: it is marked as not
    /// responding, the compositor keeps the last frame it had, and every size change after that is
    /// applied to a rectangle nothing redraws. That is what "the window stopped resizing and turned
    /// black along the right and bottom" looked like from outside - the tier was resizing to the size
    /// asked for while the window was no longer being composed. Pumping is not optional for a windowed
    /// tool, and it is the one thing this probe used to do without.
    /// </remarks>
    private static void Pump()
    {
        while (PeekMessage(out var message, IntPtr.Zero, 0, 0, PmRemove))
        {
            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }
    }

    private static void Paint(
        IWin32GpuSurface surface,
        SKPaint background,
        SKPaint strip,
        SKPaint text,
        SKFont font,
        string tier,
        int width,
        int height,
        int step)
    {
        SKSurface? target = surface.Surface;

        if (target is null)
        {
            return;
        }

        var canvas = target.Canvas;

        // A full frame, every time: a resize allocates a new buffer whose contents are undefined, so
        // the window's own paint is a full paint on the frame that follows one. Painting only part of
        // it would measure a cheaper frame than the defect is about.
        canvas.DrawRect(0, 0, width, height, background);
        canvas.DrawRect(24, height - 96, Math.Max(16, width / 3), 16, strip);

        // Text, because a glyph atlas is one of the things a purge decides about, and a frame with no
        // text would never show whether resizing is re-rasterising one.
        canvas.DrawText(
            $"{tier} {width}x{height} #{step}",
            24f,
            56f,
            SKTextAlign.Left,
            font,
            text);
    }

    /// <summary>One second's figures, and what the probe was doing in it.</summary>
    private readonly record struct Sample(
        int Second,
        string Phase,
        long Private,
        long Working,
        int Handles,
        long Managed,
        int Gen0,
        int Gen1,
        int Gen2,
        long Cache,
        int CacheResources,
        int Outstanding,
        double TrimMilliseconds,
        double PresentsPerSecond,
        double ResizesPerSecond,
        ulong VideoUsed,
        ulong VideoBudget,
        bool Retained);

    /// <summary>Collects the once-a-second figures, and writes the row the CSV and the console share.</summary>
    private sealed class Sampler
    {
        private readonly IWin32GpuSurface _surface;
        private readonly Process _process;
        private readonly StreamWriter? _csv;
        private readonly IntPtr _adapter;
        private readonly List<Sample> _samples = [];

        private long _windowStarted;
        private int _second;
        private int _presents;
        private int _resizes;

        internal Sampler(IWin32GpuSurface surface, Process process, StreamWriter? csv, IntPtr adapter)
        {
            _surface = surface;
            _process = process;
            _csv = csv;
            _adapter = adapter;
        }

        internal List<Sample> Samples => _samples;

        /// <summary>Counts one size change.</summary>
        internal void Counted() => _resizes++;

        internal void CountedPresent() => _presents++;

        /// <summary>Samples when a second has passed, or now when <paramref name="force"/> is set.</summary>
        internal void Sample(string phase, bool force = false)
        {
            long now = Stopwatch.GetTimestamp();

            if (_windowStarted == 0)
            {
                _windowStarted = now;
            }

            double since = Stopwatch.GetElapsedTime(_windowStarted, now).TotalSeconds;

            if (!force && since < 1.0)
            {
                return;
            }

            if (since <= 0)
            {
                since = 1.0;
            }

            _windowStarted = now;
            _second++;
            _process.Refresh();

            ulong videoUsed = 0;
            ulong videoBudget = 0;

            if (_adapter != IntPtr.Zero && GetVideoMemoryInfo(_adapter, 0, out var info) >= 0)
            {
                videoUsed = info.CurrentUsage;
                videoBudget = info.Budget;
            }

            var (cacheBytes, cacheResources) = SkiaCache(_surface);
            var (outstanding, trimMilliseconds) = ReleaseOf(_surface);

            double presentsPerSecond = _presents / since;
            double resizesPerSecond = _resizes / since;

            var sample = new Sample(
                _second,
                phase,
                _process.PrivateMemorySize64,
                _process.WorkingSet64,
                _process.HandleCount,
                GC.GetTotalMemory(false),
                GC.CollectionCount(0),
                GC.CollectionCount(1),
                GC.CollectionCount(2),
                cacheBytes,
                cacheResources,
                outstanding,
                trimMilliseconds,
                presentsPerSecond,
                resizesPerSecond,
                videoUsed,
                videoBudget,
                _surface.HasRetainedBuffer);

            _samples.Add(sample);
            _presents = 0;
            _resizes = 0;

            string line = string.Create(
                CultureInfo.InvariantCulture,
                $"{sample.Second},{sample.Phase},{sample.Private},{sample.Working},{sample.Handles},{sample.Managed},{sample.Gen0},{sample.Gen1},{sample.Gen2},{sample.Cache},{sample.CacheResources},{sample.Outstanding},{sample.TrimMilliseconds:F2},{sample.PresentsPerSecond:F1},{sample.ResizesPerSecond:F1},{sample.VideoUsed},{sample.VideoBudget},{(sample.Retained ? 1 : 0)}");

            Console.WriteLine(line);
            _csv?.WriteLine(line);
        }
    }

    /// <summary>
    /// Prints the shape of the run, and the shape of the decay once resizing stopped.
    /// </summary>
    /// <remarks>
    /// The decay is the point. A step in the first second after the size messages stop is a collection
    /// or a trim that was waiting for the work to end; a step at a known later second is something
    /// periodic; a straight line is the driver giving memory back as the memory manager asks for it.
    /// Each of those names a different reclaimer, which is why the shape is printed and not just the
    /// difference between the first and last figures.
    /// </remarks>
    private static void Report(
        List<Sample> samples,
        string tier,
        int width,
        int height,
        ulong videoBudget,
        long postCollectionPrivate,
        int diverged,
        int hung)
    {
        if (samples.Count < 4)
        {
            Console.WriteLine("probe: too few samples to report");
            return;
        }

        var idle = samples.Where(s => s.Phase == "idle").ToList();
        var resizing = samples.Where(s => s.Phase == "resizing").ToList();
        var settle = samples.Where(s => s.Phase == "settle").ToList();

        long baseline = idle.Count > 0 ? idle[0].Private : samples[0].Private;
        long peak = resizing.Count > 0 ? resizing.Max(s => s.Private) : baseline;
        long peakCache = resizing.Count > 0 ? resizing.Max(s => s.Cache) : 0;
        long peakWorking = resizing.Count > 0 ? resizing.Max(s => s.Working) : baseline;
        int peakHandles = resizing.Count > 0 ? resizing.Max(s => s.Handles) : 0;
        double rate = resizing.Count > 0 ? resizing.Average(s => s.ResizesPerSecond) : 0;

        Console.WriteLine();
        Console.WriteLine($"probe: tier {tier} at {width}x{height} physical, {resizing.Count} s of resizing at an average {rate:F1} size changes/s");
        Console.WriteLine($"probe: private {Megabytes(baseline):F1} MiB before -> {Megabytes(peak):F1} MiB peak during -> {Megabytes(settle.Count > 0 ? settle[^1].Private : peak):F1} MiB at the end");

        if (videoBudget > 0)
        {
            Console.WriteLine($"probe: this process's video memory peaked at {Megabytes(resizing.Count > 0 ? (long)resizing.Max(s => (long)s.VideoUsed) : 0):F1} MiB of a {Megabytes((long)videoBudget):F1} MiB budget");
        }
        else
        {
            Console.WriteLine("probe: video memory not reported by this tier (no IDXGIAdapter3 answer); process memory is the figure that stands");
        }

        Console.WriteLine($"probe: skia resource cache peaked at {Megabytes(peakCache):F1} MiB while resizing; working set peaked at {Megabytes(peakWorking):F1} MiB; handles peaked at {peakHandles}");

        if (diverged > 0)
        {
            Console.WriteLine(
                $"probe: WARNING the window missed the requested client size {diverged} time(s), so the sizes this run measured are not the sizes it asked for");
        }

        Console.WriteLine(hung == 0
            ? "probe: the window stayed responsive for the whole run, so it was composed throughout"
            : "probe: the window was marked NOT RESPONDING during the run - the memory figures are still the tier's, but nothing here says what the window showed");

        var withoutRetained = samples.Where(s => !s.Retained).ToList();

        if (withoutRetained.Count > 0)
        {
            // A tier that drops its retained buffer is painting straight into the framebuffer from then
            // on, which is a different frame and, on the GL tier, is what a present that failed looks
            // like. It is reported rather than fixed here: it is a separate defect from the memory.
            Console.WriteLine(
                $"probe: the tier reported no retained buffer at second(s) {string.Join(", ", withoutRetained.Select(s => s.Second).Take(6))} - it fell back to painting directly, which is a separate defect and makes those rows a different kind of frame");
        }

        if (resizing.Count > 0)
        {
            // Only the GL and Vulkan tiers count what a rebuild owes; Direct3D 12 releases in its own
            // reallocation and has no such counter, so its observable is the cache figure above.
            bool counted = resizing.Any(s => s.Outstanding > 0 || s.TrimMilliseconds > 0);

            if (counted)
            {
                double trimAverage = resizing.Average(s => s.TrimMilliseconds);
                double rateAverage = resizing.Average(s => s.ResizesPerSecond);

                Console.WriteLine(
                    $"probe: a purge cost {trimAverage:F2} ms at the last sample, at {rateAverage:F1} size changes/s, so about "
                    + $"{trimAverage * rateAverage / 10.0:F2}% of the second was spent purging");

                Console.WriteLine(resizing.All(s => s.Outstanding <= 2)
                    ? "probe: the tier's outstanding retained sets never exceeded two, so no size's objects were left for the cache"
                    : $"probe: the tier reported up to {resizing.Max(s => s.Outstanding)} outstanding retained sets, which is the accumulation");
            }
            else
            {
                Console.WriteLine("probe: this tier reports no outstanding-retained-set counter or purge time; its Skia cache figure above is the observable");
            }
        }

        if (settle.Count < 3)
        {
            Console.WriteLine("probe: no settle phase sampled, so the decay is not described");
            return;
        }

        long startedSettle = settle[0].Private;
        long endedSettle = settle[^1].Private;
        long reclaimed = Math.Max(0, startedSettle - endedSettle);
        long retainedAboveStart = endedSettle - baseline;

        Console.WriteLine(
            $"probe: after resizing stopped, private {Megabytes(startedSettle):F1} -> {Megabytes(endedSettle):F1} MiB over {settle.Count} s "
            + $"({Megabytes(reclaimed):F1} MiB reclaimed, {Megabytes(retainedAboveStart):F1} MiB still above where the run began)");

        if (endedSettle > startedSettle + 1024 * 1024)
        {
            Console.WriteLine("probe: NOTE the figure still grew after the size messages stopped, so nothing was released at all in this window");
        }

        if (retainedAboveStart > 0)
        {
            Console.WriteLine(
                $"probe: that residual is the retention the report is about: the window is back at {width}x{height} and this much is not");
        }

        // The shape, sample by sample: the largest single-second fall and when it happened.
        long largestDrop = 0;
        int largestDropAt = -1;

        for (int index = 1; index < settle.Count; index++)
        {
            long drop = settle[index - 1].Private - settle[index].Private;

            if (drop > largestDrop)
            {
                largestDrop = drop;
                largestDropAt = index;
            }
        }

        if (reclaimed <= 4L * 1024 * 1024)
        {
            Console.WriteLine("probe: DECAY none - nothing came back after the size messages stopped; this is memory held, not memory queued");
        }
        else if (largestDrop >= reclaimed / 2 && largestDropAt == 1)
        {
            Console.WriteLine($"probe: DECAY immediate - {Megabytes(largestDrop):F1} MiB of the {Megabytes(reclaimed):F1} MiB came back in the first second after resizing stopped, which is a collection or a trim that ran when the work ended");
        }
        else if (largestDrop >= reclaimed / 2)
        {
            Console.WriteLine($"probe: DECAY step at t={settle[largestDropAt].Second - settle[0].Second} s after the stop - {Megabytes(largestDrop):F1} MiB of {Megabytes(reclaimed):F1} MiB in one second, which is something periodic rather than pressure");
        }
        else
        {
            Console.WriteLine($"probe: DECAY gradual - no single second returned more than half of it ({Megabytes(reclaimed):F1} MiB over {settle.Count} s, largest second {Megabytes(largestDrop):F1} MiB), which is a reclaimer working as memory is asked for rather than one event");
        }

        if (postCollectionPrivate >= 0)
        {
            Console.WriteLine(
                $"probe: a forced collection left the process at {Megabytes(postCollectionPrivate):F1} MiB, so "
                + (postCollectionPrivate > baseline + 64L * 1024 * 1024
                    ? "most of the residual is not managed garbage"
                    : "little of the residual was collectable"));
        }
        Console.WriteLine($"probe: believe the columns over the shape line if they disagree; the CSV holds every sample of both phases");
    }

    private static double Megabytes(long bytes) => bytes / 1024.0 / 1024.0;

    /// <summary>
    /// Skia's own resource cache, read from the tier's context - the number that says whether a
    /// rebuild's memory was given back or merely moved into the cache.
    /// </summary>
    private static (long Bytes, int Resources) SkiaCache(IWin32GpuSurface surface)
    {
        // GL calls its context _contextState, the swap chain tiers call theirs _skia.
        var context = FieldOf<GRContext>(surface, "_contextState") ?? FieldOf<GRContext>(surface, "_skia");

        if (context is null)
        {
            return (0, 0);
        }

        context.GetResourceCacheUsage(out int resources, out long cached);
        return (cached, resources);
    }

    /// <summary>
    /// The tier's own count of per-size sets still waiting for a purge, and its last trim cost.
    /// </summary>
    /// <remarks>
    /// Read by name and by reflection over the value, not by naming its type: the two-run recipe builds
    /// this file against the build that has not got the counter at all, and a probe that only compiles
    /// against the fixed tree cannot be the control half of the comparison. A tree without it answers
    /// (0, 0), which the report line says out loud.
    /// </remarks>
    private static (int Outstanding, double TrimMilliseconds) ReleaseOf(IWin32GpuSurface surface)
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;

        object? release = surface.GetType().GetField("_release", Any)?.GetValue(surface);

        if (release is null)
        {
            return (0, 0);
        }

        var type = release.GetType();
        int outstanding = type.GetProperty("Outstanding", Any)?.GetValue(release) is int counted ? counted : 0;
        double trimmed = type.GetProperty("LastTrimMilliseconds", Any)?.GetValue(release) is double milliseconds ? milliseconds : 0;

        return (outstanding, trimmed);
    }

    /// <summary>The D3D12 device's adapter, for the video-memory query only.</summary>
    private static IntPtr AdapterOf(IWin32GpuSurface surface)
    {
        if (FieldOf<object>(surface, "_device") is Win32D3D12Device device && device.ReportsMemory)
        {
            return device.Adapter;
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// Reads a private field by name. A diagnostic's privilege: the tier's counters are internal, and
    /// the alternative is a public seam in production code that exists for this tool alone.
    /// </summary>
    private static T? FieldOf<T>(object instance, string name)
        where T : class =>
        instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(instance) as T;

    private static void PrintUsage() => Console.WriteLine(
        """
        resize-probe - measures what a drag-resize costs a Win32 drawing tier, and when it is given back.

          --tier NAME        gl | vulkan | d3d12 | auto (default auto: the first that builds). A tier
                             that cannot be built says why and exits 5.
          --all-tiers        re-launch this executable once per tier, so each run starts from a process
                             that has never held another tier's memory
          --width N          client width in PHYSICAL pixels (default 1200)
          --height N         client height in PHYSICAL pixels (default 800)
          --seconds N        how long to keep resizing (default 60)
          --settle N         how long to keep sampling after resizing stops (default 60), which is the
                             window in which a late reclaim shows
          --interval-ms N    pause between size changes (default 12, the 8-16 ms a drag produces)
          --swing PCT        how far the size oscillates either side of the start (default 5)
          --oscillations N   how many full swings across the resizing phase (default 40); a whole
                             number, so the window ends at the size it began at
          --bordered         create the window with a frame instead of borderless; the frame's insets
                             make the client area differ from the size given
          --gc               collect at the end and report what is left, which separates collectable
                             garbage from memory that is actually held
          --csv PATH         also write the samples to PATH (with --all-tiers: one file per tier)
        """);
}
