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
    private const int SwShow = 5;

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string title, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);

    [DllImport("user32.dll", EntryPoint = "DestroyWindow")]
    private static extern int DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "ShowWindow")]
    private static extern int ShowWindow(IntPtr hwnd, int command);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    private static int Main(string[] args)
    {
        int width = 1024;
        int height = 768;
        int seconds = 180;
        int intervalMilliseconds = 0;
        int coolOffSeconds = 0;
        bool idle = false;
        bool collectAtEnd = false;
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
                case "--csv": csvPath = args[++index]; break;
                case "--help":
                    PrintUsage();
                    return 0;
            }
        }

        // WARP is the only device on a Hyper-V/RDP box, and the reported defect is on a real card.
        // The switch only widens the adapter list; a hardware adapter is still chosen when present.
        AllowSoftwareAdapter = true;

        IntPtr hwnd = CreateWindowExW(
            0,
            "STATIC",
            "kolvir present probe",
            WsOverlappedWindowVisible,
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
            var surface = Win32D3D12Surface.TryCreate(hwnd, Win32D3D12Probe.Instance, width, height, out string failure);

            if (surface is null)
            {
                Console.Error.WriteLine($"probe: no d3d12 surface: {failure}");
                return 3;
            }

            try
            {
                return Run(surface, width, height, seconds, intervalMilliseconds, coolOffSeconds, idle, collectAtEnd, csvPath);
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

          --width N          window width in pixels (default 1024)
          --height N         window height in pixels (default 768)
          --seconds N        how long to run (default 180)
          --interval-ms N    pause between presents; 0 (default) presents as fast as pacing allows
          --cool-off N       stop presenting after the run and keep sampling for N seconds, which
                             separates a backlog (it drains) from a leak (it does not)
          --idle             present once, then only sample: the control run
          --gc               collect at the end and report the process after it, which separates
                             collectable managed garbage from memory that is actually held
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
        string csvPath)
    {
        using var csv = string.IsNullOrEmpty(csvPath) ? null : new StreamWriter(csvPath);
        csv?.WriteLine("seconds,private_bytes,working_set_bytes,handles,gc_heap_bytes,gc2,video_used_bytes,video_budget_bytes,presents_per_second,draw_ms,present_ms,retained_surface");

        Console.WriteLine($"probe: tier {surface.Tier} | renderer {surface.Renderer} | chain {surface.Chain.Width}x{surface.Chain.Height} scaling {surface.Chain.Scaling} | retained {surface.HasRetainedBuffer}");
        Console.WriteLine("probe: seconds,private_bytes,working_set_bytes,handles,gc_heap_bytes,gc2,video_used_bytes,video_budget_bytes,presents_per_second,draw_ms,present_ms");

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

        var samples = new List<(double Seconds, double Private, double Working, double Video)>();
        long startedTicks = Stopwatch.GetTimestamp();
        long lastSampleTicks = startedTicks;
        long totalPresents = 0;
        int second = 0;
        double windowDraw = 0;
        double windowPresent = 0;
        int windowPresents = 0;

        int totalSeconds = seconds + coolOffSeconds;
        bool cooling = false;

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

            samples.Add((second, process.PrivateMemorySize64, process.WorkingSet64, videoUsed));

            windowDraw = 0;
            windowPresent = 0;
            windowPresents = 0;
        }

        Report(samples, totalPresents, idle);

        if (collectAtEnd)
        {
            // A figure that falls after this is garbage the collector had not needed yet; a figure
            // that stays is memory something is holding.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            process.Refresh();
            Console.WriteLine($"probe: after a forced collection private {process.PrivateMemorySize64}, working set {process.WorkingSet64}, gc heap {GC.GetTotalMemory(true)}");
        }

        return 0;
    }

    private static void Render(Win32D3D12Surface surface, SKPaint strip, int y, int stripWidth, int stripHeight)
    {
        SKSurface? retained = surface.Surface;

        retained?.Canvas.DrawRect(0, y, stripWidth, stripHeight, strip);
    }

    /// <summary>Prints the slope of each figure, in bytes per minute, and whether it is flat.</summary>
    private static void Report(List<(double Seconds, double Private, double Working, double Video)> samples, long presents, bool idle)
    {
        if (samples.Count < 8)
        {
            Console.WriteLine("probe: too few samples to fit a slope");
            return;
        }

        // The first few seconds are the caches warming up, not the steady state, so they are dropped
        // from the fit rather than being allowed to bend it.
        int skip = Math.Min(5, samples.Count / 4);
        var fit = samples.Skip(skip).ToList();

        double privateSlope = Slope(fit.Select(s => (s.Seconds, (double)s.Private)).ToList());
        double workingSlope = Slope(fit.Select(s => (s.Seconds, (double)s.Working)).ToList());
        double videoSlope = Slope(fit.Select(s => (s.Seconds, (double)s.Video)).ToList());

        Console.WriteLine();
        Console.WriteLine($"probe: run {(idle ? "idle (control)" : "presenting")}, {presents} presents, {fit.Count} fitted samples");
        Console.WriteLine($"probe: private {privateSlope:F0} bytes/min ({privateSlope * 60 / 1024 / 1024:F2} MiB/min)");
        Console.WriteLine($"probe: working set {workingSlope:F0} bytes/min ({workingSlope * 60 / 1024 / 1024:F2} MiB/min)");
        Console.WriteLine($"probe: video used {videoSlope:F0} bytes/min ({videoSlope * 60 / 1024 / 1024:F2} MiB/min)");

        double perPresent = presents > 0 ? privateSlope / presents : 0;
        Console.WriteLine($"probe: {perPresent * 1000:F1} bytes per 1000 presents across the whole run");

        bool flat = Math.Abs(privateSlope) < 512 * 1024 && Math.Abs(videoSlope) < 512 * 1024;
        Console.WriteLine(flat
            ? "probe: VERDICT flat - no per-present growth measured on this box in this run"
            : "probe: VERDICT slope - growth measured; see the per-object measurement before naming it");
    }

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
