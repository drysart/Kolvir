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
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;

    /// <summary>
    /// The band is read back from the screen, so a window behind another window is a window whose
    /// pixels are not on the screen. Pop-up, not activated, but above everything: the probe asks what
    /// the compositor did with its own window, and it cannot answer that from underneath a console.
    /// </summary>
    private static readonly IntPtr HwndTopmost = new(-1);

    /// <summary>
    /// Puts the probe under everything else, which is the only way to demonstrate what an occluded
    /// run measures: the pixels of whatever is on top of it, in a band along its right and bottom.
    /// </summary>
    private static readonly IntPtr HwndBottom = new(1);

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

    [DllImport("user32.dll", EntryPoint = "GetDC")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "ReleaseDC")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

    [DllImport("user32.dll", EntryPoint = "ClientToScreen")]
    private static extern bool ClientToScreen(IntPtr hwnd, ref POINT point);

    /// <summary>
    /// Which window owns a point on the screen - the only way to know that a sampled pixel is the
    /// probe's and not another window's.
    /// </summary>
    [DllImport("user32.dll", EntryPoint = "WindowFromPoint")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int count);

    [DllImport("user32.dll", EntryPoint = "GetWindowRect")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("gdi32.dll", EntryPoint = "CreateCompatibleDC")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll", EntryPoint = "CreateCompatibleBitmap")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);

    [DllImport("gdi32.dll", EntryPoint = "SelectObject")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr handle);

    [DllImport("gdi32.dll", EntryPoint = "DeleteObject")]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("gdi32.dll", EntryPoint = "DeleteDC")]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll", EntryPoint = "BitBlt")]
    private static extern bool BitBlt(IntPtr destination, int x, int y, int width, int height, IntPtr source, int sourceX, int sourceY, uint operation);

    [DllImport("gdi32.dll", EntryPoint = "GetPixel")]
    private static extern uint GetPixel(IntPtr dc, int x, int y);

    /// <summary>
    /// Asks the compositor to draw a window - its own content, not a GDI reconstruction - into a DC.
    /// </summary>
    /// <remarks>
    /// <c>PW_RENDERFULLCONTENT</c> is what makes this useful for a window whose picture arrives through
    /// a swap chain: without it the call sends <c>WM_PRINTCLIENT</c> and a tier that never paints
    /// through GDI answers with nothing. It is the one source that shows what the window believes it
    /// is displaying, as opposed to what the screen is displaying at this instant.
    /// </remarks>
    [DllImport("user32.dll", EntryPoint = "PrintWindow")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);

    /// <summary>
    /// Blocks until the compositor has composed once, which is the only pacing a probe should assume.
    /// </summary>
    /// <remarks>
    /// Timing successive calls gives this machine's composition rate without a documented-nowhere refresh
    /// guess, and returning immediately is itself an answer: a session in which the compositor is not
    /// pacing has no composition lag to measure.
    /// </remarks>
    [DllImport("dwmapi.dll", EntryPoint = "DwmFlush")]
    private static extern int DwmFlush();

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

    /// <summary>
    /// Whether the two pixels the edge scans sample are actually the probe's window.
    /// </summary>
    /// <remarks>
    /// A band is read off the composed desktop, so anything on top of the probe's right or bottom edge
    /// is indistinguishable from an unpainted one - and the control pixel in the middle does not catch
    /// it, because a window can cover an edge without covering the middle. Measured here: the same
    /// binary reports a 16px "band" on 640 of 641 frames at the bottom of the Z order and on none of
    /// 641 on top of it, with the band's colour being the neighbouring window's.
    /// </remarks>
    private static bool EdgeIsOurs(IntPtr hwnd, POINT origin, int width, int height)
    {
        var right = new POINT { X = origin.X + width - 6, Y = origin.Y + (height / 2) };
        var bottom = new POINT { X = origin.X + (width / 2), Y = origin.Y + height - 6 };

        return AtPoint(right) == hwnd && AtPoint(bottom) == hwnd;
    }

    /// <summary>The top-level window a point belongs to, since a child window answers for its parent.</summary>
    private static IntPtr AtPoint(POINT point)
    {
        IntPtr found = WindowFromPoint(point);

        return found == IntPtr.Zero ? IntPtr.Zero : found;
    }

    private static string ClassOf(IntPtr hwnd)
    {
        var name = new System.Text.StringBuilder(64);
        return hwnd == IntPtr.Zero || GetClassName(hwnd, name, 64) == 0 ? "?" : name.ToString();
    }

    private static string RectOf(IntPtr hwnd)
    {
        var rect = default(RECT);
        return hwnd != IntPtr.Zero && GetWindowRect(hwnd, out rect) ? $"{rect.Left},{rect.Top} {rect.Right - rect.Left}x{rect.Bottom - rect.Top}" : "?";
    }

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
        string sizeTracePath = string.Empty;
        bool edgeScan = false;
        bool diagnose = false;
        bool bottom = false;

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
                case "--trace-sizes": sizeTracePath = args[++index]; break;
                case "--edge-scan": edgeScan = true; break;
                case "--diagnose": diagnose = true; break;
                case "--bottom": bottom = true; break;
                case "--help":
                    PrintUsage();
                    return 0;
            }
        }

        if (allTiers)
        {
            return RunEveryTier(width, height, seconds, settleSeconds, intervalMilliseconds, swingPercent, oscillations, bordered, collectAtEnd, csvPath, sizeTracePath, edgeScan, diagnose);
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

        // Above everything, or the screen readback measures whatever window is on top of the probe.
        // --bottom is the control that shows what that mistake looks like.
        SetWindowPos(hwnd, bottom ? HwndBottom : HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);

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
                    csvPath,
                    sizeTracePath,
                    edgeScan,
                    diagnose);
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
        string csvPath,
        string sizeTracePath,
        bool edgeScan,
        bool diagnose)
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

            if (edgeScan)
            {
                start.ArgumentList.Add("--edge-scan");
            }

            if (diagnose)
            {
                start.ArgumentList.Add("--diagnose");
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

            if (!string.IsNullOrEmpty(sizeTracePath))
            {
                string directory = Path.GetDirectoryName(sizeTracePath) ?? ".";
                string name = Path.GetFileNameWithoutExtension(sizeTracePath);
                string extension = Path.GetExtension(sizeTracePath);
                start.ArgumentList.Add("--trace-sizes");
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
        string csvPath,
        string sizeTracePath,
        bool edgeScan,
        bool diagnose)
    {
        using var csv = string.IsNullOrEmpty(csvPath) ? null : new StreamWriter(csvPath);
        csv?.WriteLine("second,phase,private_bytes,working_set_bytes,handles,gc_heap_bytes,gc0,gc1,gc2,skia_cache_bytes,skia_cache_resources,retained_outstanding,trim_ms,presents_per_second,resizes_per_second,video_used_bytes,video_budget_bytes,retained_surface");

        using var sizeCsv = string.IsNullOrEmpty(sizeTracePath) ? null : new StreamWriter(sizeTracePath);
        var sizes = new SizeTrace(sizeCsv);
        using var edges = edgeScan ? new EdgeScan((int)(width * 1.25f), (int)(height * 1.25f)) : null;
        using var diagnoseScan = diagnose ? new Diagnose((int)(width * 1.25f), (int)(height * 1.25f)) : null;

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
        int previousWidth = width;
        int previousHeight = height;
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

            bool shrinking = resizedWidth < previousWidth || resizedHeight < previousHeight;

            int tierWidth = PrivateInt(surface, "_width");
            int tierHeight = PrivateInt(surface, "_height");
            var (surfaceWidth, surfaceHeight) = RetainedSize(surface);
            var (chainWidth, chainHeight) = ChainSize(surface);
            var atPresent = ClientSize(hwnd);

            sizes.Frame(
                step,
                shrinking,
                resizedWidth,
                resizedHeight,
                atPresent,
                (tierWidth, tierHeight),
                (surfaceWidth, surfaceHeight),
                (chainWidth, chainHeight),
                surface.HasRetainedBuffer);

            previousWidth = resizedWidth;
            previousHeight = resizedHeight;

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

            edges?.Check(hwnd, step, shrinking);

            // The same pixels, read from three surfaces and timed: which of them shows a band, and for
            // how long, is what separates a picture the compositor is behind from paint that never
            // happened at all.
            diagnoseScan?.Check(hwnd, step, shrinking);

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

        sizes.Report();

        if (edges is not null)
        {
            // One scan after the size messages have stopped: the artifact is meant to be gone by then,
            // so a scan that still finds it is a different defect from one that clears with the drag.
            Pump();
            edges.Check(hwnd, step, shrinking: false, settled: true);
            edges.Report();
        }

        if (diagnoseScan is not null)
        {
            Pump();
            diagnoseScan.Check(hwnd, step, shrinking: false, settled: true);
            diagnoseScan.Report();
        }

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
        var extent = canvas.DeviceClipBounds;

        // A full frame, every time: a resize allocates a new buffer whose contents are undefined, so
        // the window's own paint is a full paint on the frame that follows one. Painting only part of
        // it would measure a cheaper frame than the defect is about - and, worse, would leave the
        // probe's own unpainted band looking exactly like the artifact this tool is meant to catch.
        canvas.DrawRect(0f, 0f, extent.Width, extent.Height, background);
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

    /// <summary>
    /// Reads the same right and bottom edge from three surfaces, and times how long a band survives.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="EdgeScan"/> reads the composed desktop, so a band it reports is a band that was on the
    /// screen at the instant it was sampled - but "on the screen for one composition" and "on the screen
    /// while a person is dragging" are different claims, and only the second is what was reported. This
    /// asks the questions that separate them.
    /// </para>
    /// <para>
    /// Three sources per frame: the composed desktop (<c>GetDC(NULL)</c>, what the display showed), the
    /// window's own DC (what GDI ever painted into it, which a swap-chain tier never touches), and
    /// <c>PrintWindow</c> with <c>PW_RENDERFULLCONTENT</c> (what the window believes it is displaying).
    /// A band that only the desktop shows was composed late; a band the window sources show too was
    /// never painted. Then the same edge is re-read every millisecond while the band is there, which
    /// dates it against this machine's composition period instead of assuming one.
    /// </para>
    /// <para>
    /// This mode slows the loop: it reads four to eighty extra frames and blocks on the compositor when
    /// it starts. It is a shape measurement, not a memory measurement, and it is off by default.
    /// </para>
    /// </remarks>
    private sealed class Diagnose : IDisposable
    {
        private const uint Srccopy = 0x00CC0020;
        private const uint PwClientOnly = 0x00000001;
        private const uint PwRenderFullContent = 0x00000002;
        private const uint ClrInvalid = 0xFFFFFFFF;
        private const double LifetimeCeilingMilliseconds = 80.0;

        /// <summary>The colour every frame is filled with before anything is drawn on it.</summary>
        private static readonly SKColor Background = new(24, 26, 32);

        private readonly IntPtr _screen;
        private readonly IntPtr _memory;
        private readonly IntPtr _bitmap;
        private readonly IntPtr _previous;
        private readonly int _capacityWidth;
        private readonly int _capacityHeight;
        private readonly double _compositionPeriod;
        private readonly List<double> _lifetimes = [];
        private readonly List<(int Band, double Compositions)> _samples = [];
        private readonly Dictionary<string, int> _patterns = [];
        private readonly List<string> _examples = [];
        private long _previousCheck;
        private bool _firstFrameReported;
        private double _captureMilliseconds;
        private int _captures;

        internal Diagnose(int capacityWidth, int capacityHeight)
        {
            _capacityWidth = Math.Max(64, capacityWidth);
            _capacityHeight = Math.Max(64, capacityHeight);
            _screen = GetDC(IntPtr.Zero);
            _memory = CreateCompatibleDC(_screen);
            _bitmap = CreateCompatibleBitmap(_screen, _capacityWidth, _capacityHeight);
            _previous = _bitmap == IntPtr.Zero ? IntPtr.Zero : SelectObject(_memory, _bitmap);
            _compositionPeriod = MeasureComposition();
        }

        internal int Frames { get; private set; }
        internal int DesktopBands { get; private set; }
        internal int WindowBands { get; private set; }
        internal int PrintBands { get; private set; }
        internal int SettledDesktopBands { get; private set; }

        /// <summary>
        /// Asks the compositor to compose, and times how long it takes to do it again.
        /// </summary>
        /// <remarks>
        /// The median of forty gaps, not an assumed refresh: this VM's compositor does not necessarily
        /// pace at all, and a chain that lags by "one composition" lags by nothing if the compositor is
        /// composing on demand the moment a window changes.
        /// </remarks>
        private static double MeasureComposition()
        {
            var gaps = new List<double>();

            // The first return is not a gap - it may complete without waiting at all.
            DwmFlush();
            long previous = Stopwatch.GetTimestamp();

            for (int index = 0; index < 40; index++)
            {
                DwmFlush();
                long now = Stopwatch.GetTimestamp();
                gaps.Add(Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds);
                previous = now;
            }

            gaps.Sort();

            return gaps[gaps.Count / 2];
        }

        /// <summary>Reads the edge from all three surfaces, then times the band if the screen has one.</summary>
        internal void Check(IntPtr hwnd, int frame, bool shrinking, bool settled = false)
        {
            var client = ClientSize(hwnd);

            if (client.Width < 64 || client.Height < 64 || _memory == IntPtr.Zero || _bitmap == IntPtr.Zero)
            {
                return;
            }

            int width = Math.Min(client.Width, _capacityWidth);
            int height = Math.Min(client.Height, _capacityHeight);

            var origin = default(POINT);

            if (!ClientToScreen(hwnd, ref origin))
            {
                return;
            }

            long now = Stopwatch.GetTimestamp();
            double interval = _previousCheck == 0 ? 0 : Stopwatch.GetElapsedTime(_previousCheck, now).TotalMilliseconds;
            _previousCheck = now;
            Frames++;

            // One rectangle copy of the screen per frame is already more than a drag can afford; the
            // other two surfaces are slower still (PrintWindow makes the compositor render again), so
            // they are read only when there is a band to attribute, or every eighth clean frame as a
            // control - a probe that samples by slowing the drag is measuring a different drag.
            uint desktopControl = ClrInvalid;
            int desktop;

            if (!EdgeIsOurs(hwnd, origin, width, height) && OccludedFrames++ == 0)
            {
                var right = new POINT { X = origin.X + width - 6, Y = origin.Y + (height / 2) };
                Console.Error.WriteLine(
                    $"probe: warning - the sampled edge belongs to {ClassOf(AtPoint(right))} at {RectOf(AtPoint(right))}, not to this window; "
                    + "if the screen shows a band that PrintWindow does not, suspect that window before the tier");
            }

            desktop = ReadScreenEdge(origin, width, height, out desktopControl);

            if (desktop < 0)
            {
                ScreenUnverified++;
            }

            int window = -1;
            int print = -1;
            bool compared = desktop > 0 || Frames % 8 == 0;

            if (compared)
            {
                window = Read(hwnd, Capture.Window, default, width, height, out uint windowControl);
                print = Read(hwnd, Capture.Print, default, width, height, out uint printControl);

                if (!_firstFrameReported)
                {
                    // Which colour each surface holds in the middle of the window separates "the probe
                    // cannot see its own window" from "the window is not showing the frame".
                    _firstFrameReported = true;
                    Console.WriteLine(
                        $"probe: first frame read back - screen {Describe(desktopControl)}, window DC {Describe(windowControl)}, PrintWindow {Describe(printControl)}; "
                        + $"the frame's background is {Describe(unchecked((uint)((Background.Blue << 16) | (Background.Green << 8) | Background.Red)))}");
                }

                if (window < 0)
                {
                    WindowUnverified++;
                }

                if (print < 0)
                {
                    PrintUnverified++;
                }

                string pattern = $"screen {(desktop > 0 ? $"{desktop}px" : desktop == 0 ? "clean" : "n/a")}, "
                    + $"window DC {(window > 0 ? $"{window}px" : window == 0 ? "clean" : "n/a")}, "
                    + $"PrintWindow {(print > 0 ? $"{print}px" : print == 0 ? "clean" : "n/a")}";
                _patterns[pattern] = _patterns.TryGetValue(pattern, out int seen) ? seen + 1 : 1;
            }

            if (desktop > 0)
            {
                DesktopBands++;
            }

            if (window > 0)
            {
                WindowBands++;
            }

            if (print > 0)
            {
                PrintBands++;
            }

            if (desktop > 0)
            {
                _samples.Add((desktop, interval / Math.Max(0.001, _compositionPeriod)));

                if (settled)
                {
                    SettledDesktopBands++;
                }

                double lifetime = PollUntilClean(hwnd, origin, width, height);
                _lifetimes.Add(lifetime);

                if (_examples.Count < 6)
                {
                    _examples.Add(
                        $"frame {frame}: the screen had a {desktop}px band for {lifetime:F0} ms after a resize {(interval / Math.Max(0.001, _compositionPeriod)):F1} compositions long"
                        + $" (window {Name(window)}, print {Name(print)})");
                }
            }
        }

        internal int ScreenUnverified { get; private set; }
        internal int OccludedFrames { get; private set; }
        internal int WindowUnverified { get; private set; }
        internal int PrintUnverified { get; private set; }

        /// <summary>
        /// Re-reads the screen every millisecond until the band is gone, and returns how long that took.
        /// </summary>
        /// <remarks>
        /// The measurement that matters is a duration, not a count: a band visible for one composition
        /// period is the compositor being behind, and a band that is still there after eighty
        /// milliseconds is something visible to a person. Sampling once per present cannot tell them
        /// apart, and a count of "frames that had a band" mixes the two.
        /// </remarks>
        private double PollUntilClean(IntPtr hwnd, POINT origin, int width, int height)
        {
            long started = Stopwatch.GetTimestamp();

            while (Stopwatch.GetElapsedTime(started).TotalMilliseconds < LifetimeCeilingMilliseconds)
            {
                Thread.Sleep(1);

                int band = ReadScreenEdge(origin, width, height, out _);

                if (band == 0)
                {
                    return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                }
            }

            return LifetimeCeilingMilliseconds;
        }

        /// <summary>
        /// Reads the same edge from the screen with six single-pixel calls, which costs a resize loop
        /// almost nothing and so can run on every frame.
        /// </summary>
        /// <remarks>
        /// The copy-a-rectangle version exists because a pixel needs a control colour; this one reads
        /// the control too, from the same surface, and refuses the frame if the middle is not the
        /// frame's background.
        /// </remarks>
        private int ScreenBand(POINT origin, int width, int height)
        {
            if (!IsBackground(GetPixel(_screen, origin.X + (width / 2), origin.Y + (height / 2))))
            {
                return -1;
            }

            int band = 0;

            foreach (int inset in new[] { 2, 6, 16 })
            {
                int rightX = width - inset;

                if (rightX > width / 2 && !IsBackground(GetPixel(_screen, origin.X + rightX, origin.Y + (height / 2))))
                {
                    band = Math.Max(band, inset);
                }

                int bottomY = height - inset;

                if (bottomY > height / 2 && !IsBackground(GetPixel(_screen, origin.X + (width / 2), origin.Y + bottomY)))
                {
                    band = Math.Max(band, inset);
                }
            }

            return band;
        }

        /// <summary>
        /// Reads the control and both edges from the screen as three small boxes, which is the only
        /// way this can run on every frame.
        /// </summary>
        /// <remarks>
        /// A rectangle copy of the whole client area costs 26 ms on the machine this was measured on,
        /// which caps the resize loop below the compositor's own rate - a probe that samples by
        /// slowing the drag measures a drag that is not slower than the compositor, and then reports
        /// that nothing is ever behind. Three 24-pixel boxes cost about a thousandth of that and let
        /// the loop keep the rate the memory figures were taken at.
        /// </remarks>
        private int ReadScreenEdge(POINT origin, int width, int height, out uint control)
        {
            const int Box = 24;

            control = ClrInvalid;

            int centreX = origin.X + (width / 2) - (Box / 2);
            int centreY = origin.Y + (height / 2) - (Box / 2);

            if (!Small(centreX, centreY, Box, Box))
            {
                return -1;
            }

            control = GetPixel(_memory, Box / 2, Box / 2);

            if (!IsBackground(control))
            {
                return -1;
            }

            int band = 0;
            int rightX = origin.X + width - Box;
            int bottomY = origin.Y + height - Box;

            if (!Small(rightX, origin.Y + (height / 2) - (Box / 2), Box, Box))
            {
                return -1;
            }

            foreach (int inset in new[] { 2, 6, 16 })
            {
                if (!IsBackground(GetPixel(_memory, Box - inset, Box / 2)))
                {
                    band = Math.Max(band, inset);
                }
            }

            if (!Small(origin.X + (width / 2) - (Box / 2), bottomY, Box, Box))
            {
                return -1;
            }

            foreach (int inset in new[] { 2, 6, 16 })
            {
                if (!IsBackground(GetPixel(_memory, Box / 2, Box - inset)))
                {
                    band = Math.Max(band, inset);
                }
            }

            return band;
        }

        /// <summary>Copies one small rectangle of the screen into the top-left of the memory bitmap.</summary>
        private bool Small(int x, int y, int width, int height)
        {
            long started = Stopwatch.GetTimestamp();
            bool copied = BitBlt(_memory, 0, 0, width, height, _screen, x, y, Srccopy);
            _captureMilliseconds += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            _captures++;

            return copied;
        }

        /// <summary>Returns the band width in pixels, 0 for none, or -1 when the surface could not be read.</summary>
        private int Read(IntPtr hwnd, Capture source, POINT clientOrigin, int width, int height, out uint control)        {
            IntPtr dc = source == Capture.Desktop ? _screen : GetDC(hwnd);
            control = ClrInvalid;

            if (dc == IntPtr.Zero)
            {
                return -1;
            }

            long startedCapture = Stopwatch.GetTimestamp();

            try
            {
                bool captured = source == Capture.Print
                    ? PrintWindow(hwnd, _memory, PwClientOnly | PwRenderFullContent)
                    : BitBlt(_memory, 0, 0, width, height, dc, clientOrigin.X, clientOrigin.Y, Srccopy);

                if (source == Capture.Desktop)
                {
                    _captureMilliseconds += Stopwatch.GetElapsedTime(startedCapture).TotalMilliseconds;
                    _captures++;
                }

                if (!captured)
                {
                    return -1;
                }
            }
            finally
            {
                if (source != Capture.Desktop)
                {
                    ReleaseDC(hwnd, dc);
                }
            }

            // The control: the middle is background and must read as background, or this surface is
            // not showing the probe's window and says nothing either way.
            control = GetPixel(_memory, width / 2, height / 2);

            if (!IsBackground(control))
            {
                return -1;
            }

            int band = 0;

            foreach (int inset in new[] { 2, 6, 16 })
            {
                int rightX = width - inset;

                if (rightX > width / 2 && !IsBackground(GetPixel(_memory, rightX, height / 2)))
                {
                    band = Math.Max(band, inset);
                }

                int bottomY = height - inset;

                if (bottomY > height / 2 && !IsBackground(GetPixel(_memory, width / 2, bottomY)))
                {
                    band = Math.Max(band, inset);
                }
            }

            return band;
        }

        internal void Report()
        {
            if (Frames == 0)
            {
                return;
            }

            if (ScreenUnverified * 2 > Frames)
            {
                // Same rule as the size readback: a run that could not see the window says nothing,
                // and "0% banded" from an unreadable surface is the most misleading line this tool
                // could print.
                Console.WriteLine(
                    $"probe: the composed screen was unreadable on {Percent(ScreenUnverified)} of {Frames} frames - the window was occluded, minimised, or off a composed desktop - "
                    + "so this run says nothing about what the screen showed and none of the band figures below should be quoted");
            }

            Console.WriteLine(_compositionPeriod < 0.5
                ? "probe: DwmFlush returned immediately, so this session's compositor is not pacing at a refresh rate - there is no composition period to lag behind here, and any band is paint, not composition"
                : $"probe: the compositor composes every {_compositionPeriod:F1} ms ({(1000.0 / _compositionPeriod):F0}/s), measured with DwmFlush");

            Console.WriteLine(
                $"probe: of {Frames} frames - the composed screen had a band on {DesktopBands} ({Percent(DesktopBands)}), PrintWindow on {PrintBands} ({Percent(PrintBands)}), "
                + $"the window's own DC on {WindowBands} ({Percent(WindowBands)})");

            // A swap-chain tier never paints through GDI, so its window DC is expected to be stale or
            // empty. Saying so here stops a reader reading "window DC n/a" as a failed measurement.
            Console.WriteLine(
                $"probe: readable on {Frames - ScreenUnverified}/{Frames} frames by the screen, {Frames - PrintUnverified}/{Frames} by PrintWindow, "
                + $"{Frames - WindowUnverified}/{Frames} by the window's own DC (a tier that presents a swap chain does not paint there)");

            if (_captures > 0)
            {
                Console.WriteLine($"probe: a screen capture of the client area cost {_captureMilliseconds / _captures:F1} ms on average over {_captures} captures - that is the sampling overhead the resize rate above pays");
            }

            if (OccludedFrames > 0)
            {
                Console.WriteLine(
                    $"probe: on {OccludedFrames} of {Frames} frames another window covered the edge being sampled, and those frames were refused rather than counted - "
                    + "the probe puts itself above everything else, so this means something is genuinely over it (a --bottom run, or a full-screen application)");
            }

            Console.WriteLine("probe: what each surface showed, most common first: "
                + string.Join(", ", _patterns.OrderByDescending(pair => pair.Value).Take(5).Select(pair => $"{pair.Key} {pair.Value}x")));

            if (_lifetimes.Count > 0)
            {
                var sorted = _lifetimes.OrderBy(value => value).ToList();
                double median = sorted[sorted.Count / 2];
                int pastCeiling = sorted.Count(value => value >= LifetimeCeilingMilliseconds);
                int pastOneComposition = sorted.Count(value => value >= _compositionPeriod);

                Console.WriteLine(
                    $"probe: the band lasted a median {median:F0} ms ({median / Math.Max(0.001, _compositionPeriod):F1} compositions), longest {sorted[^1]:F0} ms; "
                    + $"{pastOneComposition} of {sorted.Count} outlasted one composition, {pastCeiling} of {sorted.Count} were still there after {LifetimeCeilingMilliseconds:F0} ms");

                Console.WriteLine(_examples.Count > 0 ? "probe: examples: " + string.Join(" | ", _examples) : "probe: no examples");
            }
            else
            {
                Console.WriteLine("probe: the composed screen never showed a band, so there is nothing to time");
            }

            if (_samples.Count > 0)
            {
                Console.WriteLine("probe: band width against how many compositions the resize interval was worth (a lag would fall to zero as that count rises):");

                foreach (var bucket in _samples
                    .GroupBy(sample => sample.Compositions < 1 ? "under 1" : sample.Compositions < 2 ? "1 to 2" : sample.Compositions < 4 ? "2 to 4" : "4 or more")
                    .OrderBy(group => group.Key))
                {
                    var bands = bucket.Where(sample => sample.Band > 0).Select(sample => sample.Band).ToList();

                    Console.WriteLine(
                        $"probe:   {bucket.Key,-9} compositions: {bucket.Count(),4} frames, {bands.Count,4} banded ({100.0 * bands.Count / bucket.Count(),5:F1}%), "
                        + (bands.Count == 0 ? "no band" : $"median width {bands.OrderBy(value => value).ElementAt(bands.Count / 2)}px, widest {bands.Max()}px"));
                }
            }
        }

        private string Percent(int count) => $"{100.0 * count / Math.Max(1, Frames):F0}%";

        private static string Name(int band) => band > 0 ? $"{band}px band" : band == 0 ? "clean" : "unreadable";

        /// <summary>Names a captured colour in the one form a reader can compare with the frame.</summary>
        private static string Describe(uint colorRef) =>
            colorRef == ClrInvalid
                ? "unreadable"
                : $"#{colorRef & 0xFF:X2}{(colorRef >> 8) & 0xFF:X2}{(colorRef >> 16) & 0xFF:X2}";

        private static bool IsBackground(uint colorRef)
        {
            if (colorRef == ClrInvalid)
            {
                return false;
            }

            int red = (int)(colorRef & 0xFF);
            int green = (int)((colorRef >> 8) & 0xFF);
            int blue = (int)((colorRef >> 16) & 0xFF);

            return Math.Abs(red - Background.Red) <= 10
                && Math.Abs(green - Background.Green) <= 10
                && Math.Abs(blue - Background.Blue) <= 10;
        }

        public void Dispose()
        {
            if (_bitmap != IntPtr.Zero)
            {
                SelectObject(_memory, _previous);
                DeleteObject(_bitmap);
            }

            if (_memory != IntPtr.Zero)
            {
                DeleteDC(_memory);
            }

            if (_screen != IntPtr.Zero)
            {
                ReleaseDC(IntPtr.Zero, _screen);
            }
        }
    }

    private enum Capture
    {
        Desktop,
        Window,
        Print,
    }

    /// <summary>
    /// Reads the window's own pixels back and asks whether the frame reached its right and bottom edge.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The size trace says the tier's target and the window agree; this says whether the picture did.
    /// A swap chain presented at one-to-one (<c>DXGI_SCALING_NONE</c>) shows black wherever its buffer
    /// is smaller than the window, and a frame laid out for the previous size leaves whatever the last
    /// frame had in the band it does not cover. Both look identical from the console and different from
    /// the screen, which is why the check is a pixel and not an inference.
    /// </para>
    /// <para>
    /// A pixel well inside the client area is read as a control: if it is not the colour the probe
    /// painted, the window was not captured (occluded, minimised, or a session with no composed
    /// desktop) and the frame is counted as unverified rather than as clean.
    /// </para>
    /// </remarks>
    private sealed class EdgeScan : IDisposable
    {
        private const uint Srccopy = 0x00CC0020;
        private const uint ClrInvalid = 0xFFFFFFFF;

        /// <summary>The colour every frame is filled with before anything is drawn on it.</summary>
        private static readonly SKColor Background = new(24, 26, 32);

        private readonly List<string> _examples = [];
        private readonly IntPtr _screen;
        private readonly IntPtr _memory;
        private readonly IntPtr _bitmap;
        private readonly IntPtr _previous;
        private readonly int _capacityWidth;
        private readonly int _capacityHeight;

        /// <summary>
        /// Builds the capture surface once, big enough for the largest size the run will ask for.
        /// </summary>
        /// <remarks>
        /// Once, because this runs inside a memory measurement: a compatible bitmap the size of the
        /// window allocated and freed sixty times a second would be several megabytes a frame of the
        /// probe's own churn, in the columns that are supposed to describe the tier.
        /// </remarks>
        internal EdgeScan(int capacityWidth, int capacityHeight)
        {
            _capacityWidth = Math.Max(64, capacityWidth);
            _capacityHeight = Math.Max(64, capacityHeight);
            _screen = GetDC(IntPtr.Zero);
            _memory = CreateCompatibleDC(_screen);
            _bitmap = CreateCompatibleBitmap(_screen, _capacityWidth, _capacityHeight);
            _previous = _bitmap == IntPtr.Zero ? IntPtr.Zero : SelectObject(_memory, _bitmap);
        }

        internal int Scanned { get; private set; }
        internal int Unverified { get; private set; }
        internal int ShrinkBands { get; private set; }
        internal int GrowBands { get; private set; }
        internal int SettledBands { get; private set; }
        internal int SettledScans { get; private set; }
        internal int WidestBand { get; private set; }
        internal int Occluded { get; private set; }

        /// <summary>Reads the right and bottom edges, and the middle as a control.</summary>
        internal void Check(IntPtr hwnd, int frame, bool shrinking, bool settled = false)
        {
            var client = ClientSize(hwnd);

            if (client.Width < 64 || client.Height < 64 || _memory == IntPtr.Zero || _bitmap == IntPtr.Zero)
            {
                return;
            }

            int width = Math.Min(client.Width, _capacityWidth);
            int height = Math.Min(client.Height, _capacityHeight);
            Scanned++;

            if (settled)
            {
                SettledScans++;
            }

            var origin = default(POINT);

            if (!ClientToScreen(hwnd, ref origin))
            {
                Unverified++;
                return;
            }

            if (!EdgeIsOurs(hwnd, origin, width, height) && Occluded++ == 0)
            {
                // Advisory, not a refusal: this VM's hit-testing and its composed image can disagree,
                // so the samples are still taken and reported - but the reader is told that the point
                // at the edge belongs to a window that is not this one, which is the state that
                // produced this probe's first (wrong) band counts.
                var right = new POINT { X = origin.X + width - 6, Y = origin.Y + (height / 2) };
                Console.Error.WriteLine(
                    $"probe: warning - the sampled edge belongs to {ClassOf(AtPoint(right))} at {RectOf(AtPoint(right))}, not to this window "
                    + $"({ClassOf(hwnd)} at {RectOf(hwnd)}); if a band is reported, suspect that window's pixels rather than the tier's");
            }

            if (!BitBlt(_memory, 0, 0, width, height, _screen, origin.X, origin.Y, Srccopy))
            {
                Unverified++;
                return;
            }

            // The control: the middle of the window is background and must read as background, or the
            // capture is of something else entirely.
            if (!IsBackground(GetPixel(_memory, width / 2, height / 2)))
            {
                Unverified++;
                return;
            }

            int band = 0;
            uint sample = ClrInvalid;

            foreach (int inset in new[] { 2, 6, 16 })
            {
                int rightX = width - inset;

                if (rightX > width / 2 && !IsBackground(sample = GetPixel(_memory, rightX, height / 2)))
                {
                    band = Math.Max(band, inset);
                    continue;
                }

                int bottomY = height - inset;

                if (bottomY > height / 2 && !IsBackground(sample = GetPixel(_memory, width / 2, bottomY)))
                {
                    band = Math.Max(band, inset);
                }
            }

            if (band == 0)
            {
                return;
            }

            WidestBand = Math.Max(WidestBand, band);

            if (settled)
            {
                SettledBands++;
            }
            else if (shrinking)
            {
                ShrinkBands++;
            }
            else
            {
                GrowBands++;
            }

            if (_examples.Count < 8)
            {
                _examples.Add(
                    $"frame {frame} {(settled ? "settled" : shrinking ? "shrink" : "grow")} {client.Width}x{client.Height}: an edge at {band}px is {Describe(sample)}, not the frame's colour");
            }
        }

        internal void Report()
        {
            if (Scanned == 0)
            {
                return;
            }

            if (Unverified == Scanned)
            {
                Console.WriteLine("probe: the edge scan could not capture the window at all (occluded, minimised, or no composed desktop), so it says nothing");
                return;
            }

            int bands = ShrinkBands + GrowBands + SettledBands;

            Console.WriteLine(bands == 0
                ? $"probe: the edge scan read the frame's own colour at the right and bottom edge on all {Scanned - Unverified} captured frames, "
                    + $"{SettledScans} of them after the drag stopped - no uncovered band, in either direction"
                : $"probe: the edge scan found an uncovered band on {ShrinkBands} shrinking, {GrowBands} growing and {SettledBands} settled frames of {Scanned - Unverified} captured (widest {WidestBand}px): {string.Join(" | ", _examples)}");

            if (Unverified > 0)
            {
                Console.WriteLine($"probe: {Unverified} of {Scanned} frames could not be read back and are not counted either way" + (Occluded > 0 ? $", {Occluded} of them because another window covered the edge being sampled - the probe puts itself on top for exactly this reason, and --bottom is the control that shows the difference" : string.Empty));
            }
        }

        /// <summary>Names a captured colour in the one form a reader can compare with the frame.</summary>
        private static string Describe(uint colorRef) =>
            colorRef == ClrInvalid
                ? "unreadable"
                : $"#{colorRef & 0xFF:X2}{(colorRef >> 8) & 0xFF:X2}{(colorRef >> 16) & 0xFF:X2}";

        private static bool IsBackground(uint colorRef)
        {
            if (colorRef == ClrInvalid)
            {
                return false;
            }

            // COLORREF is 0x00BBGGRR, and the chain is 8-bit SDR unless the window opted into another
            // working space, so a tolerance of a few codes covers rounding without hiding a band.
            int red = (int)(colorRef & 0xFF);
            int green = (int)((colorRef >> 8) & 0xFF);
            int blue = (int)((colorRef >> 16) & 0xFF);

            return Math.Abs(red - Background.Red) <= 10
                && Math.Abs(green - Background.Green) <= 10
                && Math.Abs(blue - Background.Blue) <= 10;
        }

        public void Dispose()
        {
            if (_bitmap != IntPtr.Zero)
            {
                SelectObject(_memory, _previous);
                DeleteObject(_bitmap);
            }

            if (_memory != IntPtr.Zero)
            {
                DeleteDC(_memory);
            }

            if (_screen != IntPtr.Zero)
            {
                ReleaseDC(IntPtr.Zero, _screen);
            }
        }
    }

    /// <summary>
    /// One present's geometry, and whether the four sizes that have to agree disagreed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A frame laid out for a different size than the window is the mechanism behind a stale strip
    /// along the right and bottom edge: the tier draws the snapshot at the origin into a target of its
    /// own size, so anything outside that target keeps whatever the previous frame left there. The four
    /// sizes are the ones that decide it - what the probe asked for, what the window's client area is,
    /// the extent the tier thinks it has, the retained surface it paints into, and (where the tier can
    /// be asked) the swap chain's own buffers.
    /// </para>
    /// <para>
    /// A difference of one pixel counts, which is why these are compared exactly rather than with a
    /// tolerance: an edge that is one pixel short is one pixel of something else.
    /// </para>
    /// </remarks>
    private sealed class SizeTrace
    {
        private readonly StreamWriter? _csv;
        private readonly List<string> _examples = [];

        internal SizeTrace(StreamWriter? csv)
        {
            _csv = csv;
            _csv?.WriteLine("frame,shrinking,requested_w,requested_h,client_w,client_h,tier_w,tier_h,surface_w,surface_h,chain_w,chain_h,retained,violation");
        }

        /// <summary>Size changes that went down, and disagreed.</summary>
        internal int ShrinkingViolations { get; private set; }

        /// <summary>Size changes that went up, and disagreed.</summary>
        internal int GrowingViolations { get; private set; }

        internal int Frames { get; private set; }

        internal void Frame(
            int frame,
            bool shrinking,
            int requestedWidth,
            int requestedHeight,
            (int Width, int Height) client,
            (int Width, int Height) tier,
            (int Width, int Height) surface,
            (int Width, int Height) chain,
            bool retained)
        {
            Frames++;

            var problems = new List<string>(3);

            if (tier.Width != client.Width || tier.Height != client.Height)
            {
                problems.Add("tier");
            }

            if (retained && (surface.Width != client.Width || surface.Height != client.Height))
            {
                problems.Add("retained");
            }

            if (chain.Width != client.Width || chain.Height != client.Height)
            {
                problems.Add("chain");
            }

            string violation = problems.Count == 0 ? "none" : string.Join("+", problems);

            if (problems.Count > 0)
            {
                if (shrinking)
                {
                    ShrinkingViolations++;
                }
                else
                {
                    GrowingViolations++;
                }

                if (_examples.Count < 8)
                {
                    _examples.Add(
                        $"frame {frame} {(shrinking ? "shrink" : "grow")}: asked {requestedWidth}x{requestedHeight}, client {client.Width}x{client.Height}, "
                        + $"tier {tier.Width}x{tier.Height}, retained {(retained ? $"{surface.Width}x{surface.Height}" : "none")}, chain {chain.Width}x{chain.Height}");
                }
            }

            _csv?.WriteLine(
                $"{frame},{(shrinking ? 1 : 0)},{requestedWidth},{requestedHeight},{client.Width},{client.Height},{tier.Width},{tier.Height},{surface.Width},{surface.Height},{chain.Width},{chain.Height},{(retained ? 1 : 0)},{violation}");
        }

        /// <summary>Prints what the four sizes did, and names the frames where they disagreed.</summary>
        internal void Report()
        {
            if (Frames == 0)
            {
                return;
            }

            Console.WriteLine(
                ShrinkingViolations + GrowingViolations == 0
                    ? $"probe: geometry agreed at all {Frames} presents - the client area, the tier's extent, the retained surface and the chain's buffers were the same size every frame"
                    : $"probe: geometry DISAGREED at {ShrinkingViolations} shrinking and {GrowingViolations} growing presents of {Frames}; the first are: {string.Join(" | ", _examples)}");
        }
    }

    /// <summary>
    /// The retained surface the tier paints into, or (0, 0) when it has none - which is a tier painting
    /// straight into the window and is reported as such rather than as a size of zero.
    /// </summary>
    private static (int Width, int Height) RetainedSize(IWin32GpuSurface surface)
    {
        object? retained = FieldOf<object>(surface, "_offscreen") ?? FieldOf<object>(surface, "_retained");

        return retained is SKSurface skia
            ? (skia.Canvas.DeviceClipBounds.Width, skia.Canvas.DeviceClipBounds.Height)
            : (0, 0);
    }

    /// <summary>
    /// The chain's own buffer size, where the tier can be asked for one. Direct3D 12 can; the GL tier's
    /// present target is the window's framebuffer and the Vulkan tier's extent is the chain's, so both
    /// answer with the extent they hold.
    /// </summary>
    private static (int Width, int Height) ChainSize(IWin32GpuSurface surface)
    {
        if (surface is Win32D3D12Surface d3d12)
        {
            var chain = d3d12.Chain;
            return (chain.Width, chain.Height);
        }

        return (PrivateInt(surface, "_width"), PrivateInt(surface, "_height"));
    }

    /// <summary>Reads a private int field, or -1 when it is not there.</summary>
    private static int PrivateInt(object instance, string name) =>
        instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(instance) is int value
            ? value
            : -1;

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
          --trace-sizes PATH write one row per present with what the probe asked for, the window's
                             client area, the tier's extent, the retained surface and the swap chain's
                             own buffers, and count the frames where they disagreed. This is the
                             evidence for a stale edge at the right and bottom: a frame laid out for a
                             size the window no longer has
          --edge-scan        read the window's pixels back off the composed desktop after each present
                             and count the frames whose right or bottom edge never reached the colour
                             the probe painted - an uncovered band, as opposed to a stale one. The probe
                             puts itself above every other window: a window at the bottom of the Z order
                             measures whatever covers it, which is what --bottom demonstrates
          --diagnose         read the same edge from the composed desktop, the window's own DC and
                             PrintWindow, and time how long a band survives against this machine's
                             measured composition rate. Slower than a drag - use it to characterise a
                             band, not to measure memory
          --bottom           put the probe under every other window - the control for --edge-scan and
                             --diagnose. Run it once to see what an occluded measurement looks like
        """);
}
