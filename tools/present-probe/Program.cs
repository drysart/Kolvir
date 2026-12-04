using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Kolvir.Backend.Win32;
using SkiaSharp;
using static Kolvir.Backend.Win32.D3D12;

namespace PresentProbe;

/// <summary>
/// Drives the real Direct3D 12 present path and records what it costs the process, once a second.
/// </summary>
/// <remarks>
/// <para>
/// A diagnostic tool, not a shipped artifact: it is not in <c>Kolvir.slnx</c>, it is not packable and
/// nothing references it. See <c>README.md</c> for the two-run recipe and what the CSV means.
/// </para>
/// <para>
/// The question is whether a drag's repaint rate leaks native memory or queues GPU work without a
/// bound. Every present paints a moving strip into the retained buffer and presents the whole of it,
/// which is the shape a scrollbar drag produces: a small change, a full present, repeated as fast as
/// the pacing allows.
/// </para>
/// </remarks>
internal static class Program
{
    private const uint WsOverlappedWindowVisible = 0x10CF0000;
    private const uint WsPopupVisible = 0x90000000;
    private const int SwShow = 5;

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string title, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);

    [DllImport("user32.dll", EntryPoint = "DestroyWindow")]
    private static extern int DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "ShowWindow")]
    private static extern int ShowWindow(IntPtr hwnd, int command);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    [DllImport("user32.dll", EntryPoint = "SetProcessDpiAwarenessContext")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll", EntryPoint = "GetDpiForWindow")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "GetClientRect")]
    private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);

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
        int width = 1024;
        int height = 768;
        int seconds = 180;
        int intervalMilliseconds = 0;
        int coolOffSeconds = 0;
        bool idle = false;
        bool collectAtEnd = false;
        int maxPrivateMegabytes = 8192;
        bool borderless = false;
        string csvPath = string.Empty;

        for (int index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--width": width = int.Parse(args[++index]); break;
                case "--height": height = int.Parse(args[++index]); break;
                case "--seconds": seconds = int.Parse(args[++index]); break;
                case "--interval-ms": intervalMilliseconds = int.Parse(args[++index]); break;
                case "--cool-off": coolOffSeconds = int.Parse(args[++index]); break;
                case "--idle": idle = true; break;
                case "--gc": collectAtEnd = true; break;
                case "--max-private-mb": maxPrivateMegabytes = int.Parse(args[++index]); break;
                case "--borderless": borderless = true; break;
                case "--csv": csvPath = args[++index]; break;
                case "--help":
                    PrintUsage();
                    return 0;
            }
        }

        // WARP is the only device on a Hyper-V/RDP box, and the reported defect is on a real card.
        // The switch only widens the adapter list; a hardware adapter is still chosen when present.
        AllowSoftwareAdapter = true;

        // Per-monitor DPI awareness, so the width and height on the command line and every rectangle
        // read back below are physical pixels. Without it Windows virtualises a DPI-unaware process's
        // coordinates and a window asked for at "3840x2160" on a 150% display is 5760x3240 of real
        // pixels - which is how a run labelled 4K can measure a surface spanning two monitors.
        bool dpiAware = false;

        try
        {
            dpiAware = SetProcessDpiAwarenessContext(DpiAwarenessPerMonitorV2);
        }
        catch (EntryPointNotFoundException)
        {
            // Older than 10 1703. The line below says the sizes are virtualised, so a reader is told.
        }

        IntPtr hwnd = CreateWindowExW(
            0,
            "STATIC",
            "kolvir present probe",
            borderless ? WsPopupVisible : WsOverlappedWindowVisible,
            0,
            0,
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

        // The chain is built to the window's real client area, not to what was asked for: a window
        // that the shell made bigger (a DPI-virtualised one, or one clamped to a monitor) must not be
        // presented through a chain of the requested size while the report says otherwise.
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
            Console.WriteLine($"probe: NOTE asked for {width}x{height} but the window's client area is {clientWidth}x{clientHeight}; the chain and the retained surface are built to the client area");
        }

        if (!dpiAware)
        {
            Console.WriteLine("probe: WARNING this process is not per-monitor DPI aware, so the sizes above are virtualised; run the same size on both machines or make the probe aware first");
        }

        try
        {
            var surface = Win32D3D12Surface.TryCreate(hwnd, Win32D3D12Probe.Instance, clientWidth, clientHeight, out string failure);

            if (surface is null)
            {
                Console.Error.WriteLine($"probe: no d3d12 surface: {failure}");
                return 3;
            }

            try
            {
                return Run(surface, clientWidth, clientHeight, seconds, intervalMilliseconds, coolOffSeconds, idle, collectAtEnd, maxPrivateMegabytes, csvPath);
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

    private static void PrintUsage() => Console.WriteLine(
        """
        present-probe - measures the Win32 Direct3D 12 present path.

          --width N          window width in PHYSICAL pixels (default 1024)
          --height N         window height in PHYSICAL pixels (default 768)
          --seconds N        how long to run (default 180)
          --interval-ms N    pause between presents; 0 (default) presents as fast as pacing allows
          --cool-off N       stop presenting after the run and keep sampling for N seconds, which
                             separates a backlog (it drains) from a leak (it does not)
          --idle             present once, then only sample: the control run
          --gc               collect at the end and report the process after it, which separates
                             collectable managed garbage from memory that is actually held
          --max-private-mb N stop presenting once the process holds N MiB (default 8192, 0 = no cap),
                             cool off, report what was sampled and exit 4. The unfixed path on a fast
                             card grew 4.6 GiB in 82 s and then died inside Skia's submit; this is the
                             line that turns that into a measurement instead of a crash.
          --borderless       create the window with no frame, which is how a size equal to the whole
                             display is actually reached
          --csv PATH         also write the samples to PATH
        """);

    private static int Run(
        Win32D3D12Surface surface,
        int width,
        int height,
        int seconds,
        int intervalMilliseconds,
        int coolOffSeconds,
        bool idle,
        bool collectAtEnd,
        int maxPrivateMegabytes,
        string csvPath)
    {
        using var csv = string.IsNullOrEmpty(csvPath) ? null : new StreamWriter(csvPath);
        csv?.WriteLine("seconds,private_bytes,working_set_bytes,handles,gc_heap_bytes,gc2,video_used_bytes,video_budget_bytes,presents_per_second,draw_ms,present_ms,retained_surface");

        Console.WriteLine($"probe: tier {surface.Tier} | renderer {surface.Renderer} | chain {surface.Chain.Width}x{surface.Chain.Height} scaling {surface.Chain.Scaling} | retained {surface.HasRetainedBuffer}");        Console.WriteLine("probe: seconds,private_bytes,working_set_bytes,handles,gc_heap_bytes,gc2,video_used_bytes,video_budget_bytes,presents_per_second,draw_ms,present_ms");

        int stripWidth = Math.Max(16, width / 8);
        int stripHeight = Math.Max(8, height / 40);
        int stripY = 0;
        int stripDirection = 1;

        Process process = Process.GetCurrentProcess();
        IntPtr adapter = AdapterOf(surface);
        bool reportsMemory = adapter != IntPtr.Zero;

        // One paint for the whole run, so the probe itself allocates nothing per present.
        using var strip = new SKPaint { Color = new SKColor(200, 40, 90), BlendMode = SKBlendMode.Src };

        Render(surface, strip, 0, stripWidth, stripHeight);
        Win32PresentResult first = surface.Present();
        Console.WriteLine($"probe: first present returned {first}");

        var samples = new List<Sample>();
        long startedTicks = Stopwatch.GetTimestamp();
        long lastSampleTicks = startedTicks;
        long totalPresents = 0;
        int second = 0;
        double windowDraw = 0;
        double windowPresent = 0;
        int windowPresents = 0;

        int totalSeconds = seconds + coolOffSeconds;
        bool cooling = false;
        bool capped = false;

        while (true)
        {
            double elapsed = Stopwatch.GetElapsedTime(startedTicks).TotalSeconds;

            if (elapsed >= totalSeconds)
            {
                break;
            }

            if (!cooling && !idle && elapsed >= seconds)
            {
                cooling = true;
                Console.WriteLine($"probe: presenting stopped after {totalPresents} presents; cooling off for {coolOffSeconds} s");
                csv?.WriteLine("# cool-off begins");
            }

            if (!idle && !cooling)
            {
                long drawStarted = Stopwatch.GetTimestamp();
                Render(surface, strip, stripY, stripWidth, stripHeight);
                windowDraw += Milliseconds(Stopwatch.GetTimestamp() - drawStarted);

                long presentStarted = Stopwatch.GetTimestamp();
                Win32PresentResult result = surface.Present();
                windowPresent += Milliseconds(Stopwatch.GetTimestamp() - presentStarted);

                totalPresents++;
                windowPresents++;

                if (result != Win32PresentResult.Presented)
                {
                    Console.WriteLine($"probe: present returned {result} after {totalPresents} presents");
                    break;
                }

                stripY += stripDirection * Math.Max(1, height / 240);

                if (stripY > height - stripHeight || stripY < 0)
                {
                    stripDirection = -stripDirection;
                    stripY = Math.Clamp(stripY, 0, Math.Max(0, height - stripHeight));
                }

                if (intervalMilliseconds > 0)
                {
                    Thread.Sleep(intervalMilliseconds);
                }
            }
            else
            {
                Thread.Sleep(10);
            }

            if (Stopwatch.GetElapsedTime(lastSampleTicks).TotalSeconds < 1.0)
            {
                continue;
            }

            double sinceSample = Stopwatch.GetElapsedTime(lastSampleTicks).TotalSeconds;
            lastSampleTicks = Stopwatch.GetTimestamp();
            second++;

            process.Refresh();

            ulong videoUsed = 0;
            ulong videoBudget = 0;

            if (reportsMemory && GetVideoMemoryInfo(adapter, 0, out var info) >= 0)
            {
                videoUsed = info.CurrentUsage;
                videoBudget = info.Budget;
            }

            double drawAverage = windowPresents > 0 ? windowDraw / windowPresents : 0;
            double presentAverage = windowPresents > 0 ? windowPresent / windowPresents : 0;

            string line = string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{second},{process.PrivateMemorySize64},{process.WorkingSet64},{process.HandleCount},{GC.GetTotalMemory(false)},{GC.CollectionCount(2)},{videoUsed},{videoBudget},{(windowPresents / sinceSample):F1},{drawAverage:F3},{presentAverage:F3},{(surface.HasRetainedBuffer ? 1 : 0)}");

            Console.WriteLine(line);
            csv?.WriteLine(line);

            samples.Add(new Sample(second, process.PrivateMemorySize64, process.WorkingSet64, (long)videoUsed, process.HandleCount, idle || cooling ? 0 : windowPresents / sinceSample, !(idle || cooling)));

            windowDraw = 0;
            windowPresent = 0;
            windowPresents = 0;

            // The cap the unfixed path needs: on a fast card the queue grew 4.6 GiB in 82 s and the
            // process then died inside Skia's submit. Stopping here turns that into a measurement.
            if (!cooling && maxPrivateMegabytes > 0 && process.PrivateMemorySize64 > maxPrivateMegabytes * 1024L * 1024L)
            {
                capped = true;
                Console.WriteLine(
                    $"probe: STOPPED presenting at {process.PrivateMemorySize64 / 1024 / 1024} MiB private, above the {maxPrivateMegabytes} MiB cap; the samples so far are the measurement");
                csv?.WriteLine("# stopped at the private-memory cap");

                if (coolOffSeconds > 0)
                {
                    cooling = true;
                    totalSeconds = second + coolOffSeconds;
                    Console.WriteLine($"probe: cooling off for {coolOffSeconds} s; the verdict below is from the samples taken");
                }
                else
                {
                    break;
                }
            }
        }

        long liveHeapAfterCollection = -1;
        long postCollectionPrivate = -1;

        if (collectAtEnd)
        {
            // A figure that falls after this is garbage the collector had not needed yet; a figure
            // that stays is memory something is holding. The live managed heap is the figure that
            // settles it, because the committed pages are not handed back to the OS promptly.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            process.Refresh();
            liveHeapAfterCollection = GC.GetTotalMemory(true);
            postCollectionPrivate = process.PrivateMemorySize64;
            Console.WriteLine($"probe: after a forced collection private {postCollectionPrivate / 1024 / 1024} MiB, working set {process.WorkingSet64 / 1024 / 1024} MiB, live managed heap {liveHeapAfterCollection / 1024} KiB");
        }

        csv?.Flush();
        Report(samples, totalPresents, idle, liveHeapAfterCollection, postCollectionPrivate);

        if (capped)
        {
            Console.WriteLine($"probe: run stopped by --max-private-mb {maxPrivateMegabytes}; the CSV holds every sample taken before the cap");
            return 4;
        }

        return 0;
    }

    private static void Render(Win32D3D12Surface surface, SKPaint strip, int y, int stripWidth, int stripHeight)
    {
        SKSurface? retained = surface.Surface;

        retained?.Canvas.DrawRect(0, y, stripWidth, stripHeight, strip);
    }

    /// <summary>One sample: the figures as they stood at that second, and what the probe was doing.</summary>
    private readonly record struct Sample(double Seconds, long Private, long Working, long Video, int Handles, double PresentsPerSecond, bool Presenting);

    /// <summary>Prints the slope of each figure over the presenting window, and whether it is flat.</summary>
    /// <param name="samples">Everything sampled, in order, tagged with whether presenting was running.</param>
    /// <param name="presents">How many presents were driven.</param>
    /// <param name="idle">Whether the run never presented.</param>
    /// <param name="liveHeapAfterCollection">The live managed heap after a forced collection, or -1 when no collection was asked for.</param>
    /// <param name="postCollectionPrivate">The process's private memory after that collection, or -1.</param>
    private static void Report(List<Sample> samples, long presents, bool idle, long liveHeapAfterCollection, long postCollectionPrivate)
    {
        // Only the presenting window is fitted: the cool-off is a different question (does it come
        // back?) and folding it into the same line would flatten a slope that is real.
        var presenting = samples.Where(s => s.Presenting).ToList();
        var cooling = samples.Where(s => !s.Presenting).ToList();

        if (presenting.Count < 8)
        {
            Console.WriteLine("probe: too few presenting samples to fit a slope");
            return;
        }

        // The first few seconds are the caches warming up, not the steady state, so they are dropped
        // from the fit rather than being allowed to bend it.
        int skip = Math.Min(5, presenting.Count / 4);
        var fit = presenting.Skip(skip).ToList();

        double privateSlope = Slope(fit.Select(s => (s.Seconds, (double)s.Private)).ToList());
        double workingSlope = Slope(fit.Select(s => (s.Seconds, (double)s.Working)).ToList());
        double videoSlope = Slope(fit.Select(s => (s.Seconds, (double)s.Video)).ToList());
        int handleDelta = fit[^1].Handles - fit[0].Handles;

        Console.WriteLine();
        Console.WriteLine($"probe: run {(idle ? "idle (control)" : "presenting")}, {presents} presents, {fit.Count} fitted samples");
        Console.WriteLine($"probe: private {privateSlope:F0} bytes/min ({privateSlope / 1024 / 1024:F2} MiB/min)");
        Console.WriteLine($"probe: working set {workingSlope:F0} bytes/min ({workingSlope / 1024 / 1024:F2} MiB/min)");
        Console.WriteLine($"probe: video used {videoSlope:F0} bytes/min ({videoSlope / 1024 / 1024:F2} MiB/min)");
        Console.WriteLine($"probe: handles {fit[0].Handles} -> {fit[^1].Handles} across the fitted window ({handleDelta:+0;-0;0})");

        double windowPresents = fit.Sum(s => Math.Max(0, s.PresentsPerSecond));

        if (windowPresents > 0)
        {
            double perPresent = (fit[^1].Private - fit[0].Private) / windowPresents;
            Console.WriteLine($"probe: {perPresent:F0} bytes of private memory per present, and {handleDelta / windowPresents:F2} handles per present, across that window");
        }

        // A run that saturates and then settles has a warm-up ramp followed by a flat steady state,
        // and one least-squares line through both reports the ramp as if it were the rate: a run that
        // ended at 241,377,280 then 241,266,688 a hundred seconds later would be printed as
        // 200 MiB/min. The last 60% is the steady state, the verdict uses it, and both are printed.
        int steadyCount = Math.Max(8, (int)Math.Round(presenting.Count * 0.6));
        var steady = presenting.Skip(Math.Max(0, presenting.Count - steadyCount)).ToList();
        double steadyPrivateSlope = Slope(steady.Select(s => (s.Seconds, (double)s.Private)).ToList());
        double steadyVideoSlope = Slope(steady.Select(s => (s.Seconds, (double)s.Video)).ToList());
        double steadyWorkingSlope = Slope(steady.Select(s => (s.Seconds, (double)s.Working)).ToList());
        int steadyHandleDelta = steady[^1].Handles - steady[0].Handles;

        Console.WriteLine(
            $"probe: steady state (last {steady.Count} s, t={steady[0].Seconds:F0}-{steady[^1].Seconds:F0}): private {steadyPrivateSlope / 1024 / 1024:F2} MiB/min, "
            + $"working set {steadyWorkingSlope / 1024 / 1024:F2} MiB/min, video {steadyVideoSlope / 1024 / 1024:F2} MiB/min, "
            + $"handles {steady[0].Handles} -> {steady[^1].Handles} ({steadyHandleDelta:+0;-0;0})");

        if (Math.Abs(privateSlope) >= 2.0 * 1024 * 1024
            && Math.Abs(steadyPrivateSlope) < PrivateSlopeThresholdBytesPerMinute
            && Math.Abs(privateSlope) >= Math.Abs(steadyPrivateSlope) * 4)
        {
            Console.WriteLine("probe: the whole-window private slope is the warm-up, not the rate; from t=" + $"{steady[0].Seconds:F0} s the process is flat");
        }

        if (cooling.Count >= 2)
        {
            // The question a leak has to answer: when the repainting stops, does the figure come back?
            Console.WriteLine(
                $"probe: cool-off {cooling[0].Seconds:F0}-{cooling[^1].Seconds:F0} s: private {cooling[0].Private / 1024 / 1024} -> {cooling[^1].Private / 1024 / 1024} MiB, " +
                $"handles {cooling[0].Handles} -> {cooling[^1].Handles}, video {cooling[0].Video / 1024 / 1024} -> {cooling[^1].Video / 1024 / 1024} MiB");
        }

        bool collected = liveHeapAfterCollection >= 0;
        long firstPrivate = fit[0].Private;

        // Both signatures the same defect produces are growth: on a software adapter the pending
        // submissions showed up as ~1.2 handles per present; on a real card the same queue showed up
        // as private memory alone (292 MB -> 4.93 GB in 82 s) with 498 -> 506 handles, which is why
        // handles must not be required to move for this to read as a slope. All three are measured
        // over the steady state, so a saturated run that then settles is judged on where it settled.
        bool handlesGrowing = Math.Abs(steadyHandleDelta) > 16;
        bool videoGrowing = Math.Abs(steadyVideoSlope) >= VideoSlopeThresholdBytesPerMinute;

        // Private memory counts committed pages, and the runtime does not hand them back at once, so
        // a clean run still drifts a few MiB/min. A slope well above that, or memory still held after
        // a forced collection, is the real thing.
        bool privateGrowing = Math.Abs(steadyPrivateSlope) >= PrivateSlopeThresholdBytesPerMinute
            || (collected && liveHeapAfterCollection >= 8L * 1024 * 1024)
            || (collected && postCollectionPrivate > 0 && postCollectionPrivate - firstPrivate > 128L * 1024 * 1024);

        bool flat = !privateGrowing && !handlesGrowing && !videoGrowing;

        if (flat && Math.Abs(privateSlope) >= 2.0 * 1024 * 1024 && Math.Abs(steadyPrivateSlope) < 2.0 * 1024 * 1024)
        {
            // Say so rather than leaving the number to be read as a leak, but only once the other
            // figures agree - otherwise the sentence would describe a run it is not about.
            Console.WriteLine(
                $"probe: the private-memory drift above is committed pages, not held memory: handles and video memory are flat and the live managed heap after a collection is {liveHeapAfterCollection / 1024} KiB");
        }

        Console.WriteLine(
            $"probe: thresholds - private {PrivateSlopeThresholdBytesPerMinute / 1024 / 1024} MiB/min over the steady state (or >128 MiB held after a collection), "
            + $"handles +/-16 across that window, video {VideoSlopeThresholdBytesPerMinute / 1024 / 1024} MiB/min");

        Console.WriteLine(flat
            ? "probe: VERDICT flat - the steady state grew in nothing beyond the thresholds above"
            : "probe: VERDICT slope - growth that a collection did not take back; the cool-off line says whether it is released when repainting stops");
    }

    /// <summary>Private-memory growth above this, in bytes per minute, is a slope rather than drift.</summary>
    private const double PrivateSlopeThresholdBytesPerMinute = 32.0 * 1024 * 1024;

    /// <summary>Video-memory growth above this, in bytes per minute, is a slope rather than noise.</summary>
    private const double VideoSlopeThresholdBytesPerMinute = 32.0 * 1024 * 1024;

    private static double Slope(List<(double X, double Y)> points)
    {
        double meanX = points.Average(p => p.X);
        double meanY = points.Average(p => p.Y);
        double numerator = 0;
        double denominator = 0;

        foreach (var (x, y) in points)
        {
            numerator += (x - meanX) * (y - meanY);
            denominator += (x - meanX) * (x - meanX);
        }

        return denominator == 0 ? 0 : numerator / denominator * 60;
    }

    private static double Milliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    /// <summary>The device's adapter, read from the surface's private field for the memory query only.</summary>
    private static IntPtr AdapterOf(Win32D3D12Surface surface)
    {
        FieldInfo? field = typeof(Win32D3D12Surface).GetField("_device", BindingFlags.Instance | BindingFlags.NonPublic);

        if (field?.GetValue(surface) is Win32D3D12Device device && device.ReportsMemory)
        {
            return device.Adapter;
        }

        return IntPtr.Zero;
    }
}

