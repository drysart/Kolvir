using System.Globalization;
using System.Text;
using static Kolvir.Backend.Win32.D3D12;

using Kolvir.Backend.Win32;

namespace Kolvir.Diagnostics;

/// <summary>
/// The present ladder's diagnostic: what each display on this machine answers, which rung was chosen,
/// and what the chain and the output ended up reporting.
/// </summary>
/// <remarks>
/// <para>
/// <b>It asks the real question on the real chain.</b> <c>CheckColorSpaceSupport</c> is a method on a
/// swap chain, so a report that has not built one cannot answer it: for every monitor this creates a
/// hidden window on that display, builds the Direct3D 12 device and chain the toolkit would use there,
/// and asks that chain about colour spaces 0, 1 and 12. The answers are printed raw - the
/// <c>HRESULT</c> and the support bits - so a reader can see a refusal rather than a summary of one.
/// </para>
/// <para>
/// <b>It then does what a window does.</b> The ladder runs, the rung's colour space is set, the HDR10
/// metadata is handed over on that rung, and the output's reported colour space is re-read over the
/// same settle window the surface uses. That is what makes the report evidence: the <c>HRESULT</c> only
/// says the chain accepted the request.
/// </para>
/// <para>
/// <b>This is how the spike's open question gets answered.</b> The HDR spike asked
/// <c>CheckColorSpaceSupport(10)</c> - a YCbCr video format - read the refusal as "scRGB is
/// unsupported", and never asked about 1. Whether a particular panel accepts scRGB is still unknown,
/// and this command is what answers it on the hardware in front of the reader.
/// </para>
/// </remarks>
public static class Win32PresentReport
{
    /// <summary>How wide and tall the hidden probe window is, in pixels.</summary>
    private const int ProbeSize = 64;

    /// <summary><c>WS_POPUP</c>: a window with no frame, which is all a swap chain needs.</summary>
    private const uint WsPopup = 0x80000000;

    /// <summary>How many back buffers the report's chain asks for, matching the tier's default.</summary>
    private const uint ProbeBuffers = 3;

    /// <summary>
    /// Describes what every display on this machine answers about presenting, and what the present
    /// ladder does with the answers.
    /// </summary>
    /// <returns>
    /// A multi-line report. A machine with no enumerable display produces a single line saying so rather
    /// than an empty string, so a reader can tell "nothing to report" from "the command did not run".
    /// </returns>
    public static string Describe()
    {
        var report = new StringBuilder();

        report.AppendLine("Kolvir present ladder - what each display answers");
        report.AppendLine("  colour spaces asked: 0 = RGB_FULL_G22_NONE_P709 (sRGB), 1 = RGB_FULL_G10_NONE_P709 (scRGB), 12 = RGB_FULL_G2084_NONE_P2020 (HDR10 PQ)");
        report.AppendLine();

        if (!IsAvailable)
        {
            report.AppendLine("d3d12.dll or dxgi.dll is missing, so no chain can be asked anything on this machine.");
            return report.ToString();
        }

        var monitors = EnumerateMonitors();

        if (monitors.Count == 0)
        {
            report.AppendLine("No display enumerated (a session with no desktop, a service, or a headless runner).");
            return report.ToString();
        }

        for (var index = 0; index < monitors.Count; index++)
        {
            DescribeMonitor(report, index + 1, monitors[index]);
        }

        return report.ToString();
    }

    /// <summary>
    /// Prints the report on the console that started this command and saves it to a file whose path it
    /// prints last.
    /// </summary>
    /// <returns>The full path of the file the report was written to, or an empty string if it could not be written.</returns>
    /// <remarks>
    /// <para>
    /// <b>A windowed executable has no console.</b> <c>Kolvir.Demo.App</c> is a <c>WinExe</c> on
    /// Windows, so <c>Console.WriteLine</c> writes to nothing when the reader starts it from
    /// <c>cmd</c>: the first version of this command printed a blank screen and no report. Attaching to
    /// the launching console - or creating one when nothing launched it - and rebinding standard
    /// output is what makes the command's output arrive at all.
    /// </para>
    /// <para>
    /// <b>The file is the part that travels.</b> The whole question this command exists to answer is
    /// asked on a machine this one cannot see, so the report is also written to
    /// <c>%LOCALAPPDATA%\Kolvir\present-ladder.txt</c> and its path is printed, which is what the
    /// reader sends back.
    /// </para>
    /// </remarks>
    public static string Show()
    {
        BindConsole();

        string report = Describe();
        Console.WriteLine(report);

        string path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kolvir",
            "present-ladder.txt");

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

    /// <summary>
    /// Points this process's standard output at a console, whether it was started from one or not.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The standard handles are reset rather than assumed: a <c>WinExe</c> was created with invalid
    /// ones, and attaching to a console does not repair a handle that was bound to nothing. Opening
    /// <c>CONOUT$</c> and handing it to <c>SetStdHandle</c> is what a rebind actually takes, and the
    /// writer is replaced because <see cref="Console.Out"/> caches the stream it was first asked for.
    /// </para>
    /// <para>
    /// A handle that is already there is left alone. <c>&gt; report.txt</c> and a pipe are real
    /// handles, and they are the output the reader asked for - rebinding those to the console would
    /// throw away the redirection.
    /// </para>
    /// </remarks>
    internal static void BindConsole()
    {
        IntPtr existing = NativeMethods.GetStdHandle(NativeMethods.StdOutputHandle);

        if (existing != IntPtr.Zero && existing != new IntPtr(-1))
        {
            return;
        }

        if (!NativeMethods.AttachConsole(NativeMethods.AttachParentProcess))
        {
            NativeMethods.AllocConsole();
        }

        IntPtr console = NativeMethods.CreateFileW(
            "CONOUT$",
            NativeMethods.GenericRead | NativeMethods.GenericWrite,
            NativeMethods.FileShareReadWrite,
            IntPtr.Zero,
            NativeMethods.OpenExisting,
            0,
            IntPtr.Zero);

        if (console != IntPtr.Zero && console != new IntPtr(-1))
        {
            NativeMethods.SetStdHandle(NativeMethods.StdOutputHandle, console);
        }

        Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true });
    }

    private static void DescribeMonitor(StringBuilder report, int number, MonitorInfo monitor)
    {
        int x = monitor.Rect.Left + ((monitor.Rect.Right - monitor.Rect.Left) / 2) - (ProbeSize / 2);
        int y = monitor.Rect.Top + ((monitor.Rect.Bottom - monitor.Rect.Top) / 2) - (ProbeSize / 2);

        report.AppendLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Display {number}: {monitor.DeviceName}  {monitor.Rect.Right - monitor.Rect.Left}x{monitor.Rect.Bottom - monitor.Rect.Top} at ({monitor.Rect.Left},{monitor.Rect.Top})"));

        IntPtr hwnd = NativeMethods.CreateWindowExW(0, "STATIC", "kolvir-present-report", WsPopup, x, y, ProbeSize, ProbeSize, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

        if (hwnd == IntPtr.Zero)
        {
            report.AppendLine("  no window could be created on this display, so its chain cannot be asked anything");
            report.AppendLine();
            return;
        }

        try
        {
            DescribeChainOn(report, hwnd);
        }
        finally
        {
            NativeMethods.DestroyWindow(hwnd);
            report.AppendLine();
        }
    }

    private static void DescribeChainOn(StringBuilder report, IntPtr hwnd)
    {
        var device = Win32D3D12Device.TryCreate(hwnd, adapterKey: null, out string failure);

        if (device is null)
        {
            report.AppendLine($"  {failure}");

            if (failure.Contains("no hardware adapter", StringComparison.Ordinal))
            {
                report.AppendLine("  the tier could not be built; its answers say nothing about this display");
            }

            return;
        }

        IntPtr factory = CreateFactory1(out _);
        IntPtr chain = IntPtr.Zero;

        if (factory == IntPtr.Zero)
        {
            report.AppendLine("  no DXGI factory, so no chain can be created");
            device.Dispose();
            return;
        }

        try
        {
            chain = CreateSwapChainForHwnd(factory, device.Queue, hwnd, ProbeSize, ProbeSize, SwapEffectFlipDiscard, ProbeBuffers, 0, out int chainResult);

            if (chain == IntPtr.Zero)
            {
                report.AppendLine($"  the chain could not be created on this adapter (0x{chainResult:X8})");
                return;
            }

            report.AppendLine($"  adapter: {device.Renderer}");

            var capabilities = Win32DisplayCapabilities.Query(hwnd, chain);

            var answers = DescribePresentSupport(report, chain);
            DescribeDisplay(report, capabilities);

            // This chain is already a throwaway 64x64 one, so it is the chain the sampling was taken
            // on and the ladder decides from those answers.
            var probe = new Win32PresentProbe(hwnd, chain, ProbeBuffers, Win32D3D12Surface.ForcedPresentChain);
            var negotiation = probe.Decide(answers, out capabilities, out int status);

            if (negotiation is null)
            {
                report.AppendLine($"  the ladder found no presentable chain format (0x{status:X8})");
                return;
            }

            if (!probe.Holds(negotiation.Format, ProbeSize, ProbeSize))
            {
                probe.ResizeTo(negotiation.Format, ProbeSize, ProbeSize, out _);
            }

            DescribeDecision(report, negotiation);
            DescribeChainInUse(report, chain, probe.Format);

            // The surface makes no colour-space call at all on the SDR rung, because that is what an
            // HWND flip chain is in by construction; the report says so rather than claiming a call it
            // would not make.
            if (negotiation.Rung == PresentRung.Sdr && !negotiation.IsForced)
            {
                report.AppendLine("  colour space set: none (the rung is 0, which is the chain's own default)");
            }
            else
            {
                var applied = Win32PresentProbe.Apply(chain, negotiation, capabilities);

                report.AppendLine(
                    applied.ColorSpaceResult < 0
                        ? $"  colour space set: {(int)applied.ColorSpace} refused (0x{applied.ColorSpaceResult:X8})"
                        : $"  colour space set: {(int)applied.ColorSpace} (0x{applied.ColorSpaceResult:X8})");

                if (negotiation.Rung == PresentRung.Hdr10Pq)
                {
                    report.AppendLine(
                        applied.MetadataSet && Win32HdrMetadata.For(capabilities.Luminance) is { } metadata
                            ? $"  HDR metadata: {metadata.MinMasteringLuminance}-{metadata.MaxMasteringLuminance} nits, CLL/FALL {metadata.MaxContentLightLevel} nits (0x{applied.MetadataResult:X8})"
                            : "  HDR metadata: none - the display reported no luminance to fill it from");
                }
            }

            DescribeSettle(report, hwnd, chain, negotiation, capabilities.Color.IsKnown ? capabilities.Color.ColorSpace : DisplayColorSpace.Unknown);
            DescribeToneMap(report, capabilities);
        }
        finally
        {
            Release(ref chain);
            Release(ref factory);
            device.Dispose();
        }
    }

    /// <summary>
    /// The raw colour-space answers, each asked on the chain format its own rung presents in.
    /// </summary>
    /// <param name="report">Where the answer goes.</param>
    /// <param name="chain">The chain, borrowed.</param>
    /// <remarks>
    /// scRGB is only presentable on a float chain and HDR10 only on a 10-bit one, so one question asked
    /// on whichever chain happens to exist answers something the ladder never asks: on an 8-bit chain
    /// scRGB is guaranteed to answer "not presentable" whatever the hardware is. These answers come from
    /// <see cref="Win32PresentProbe.Sample"/>, the same resize-then-ask the negotiation does, and the
    /// format each was asked on is printed beside it.
    /// </remarks>
    private static IReadOnlyList<PresentRungAnswer> DescribePresentSupport(StringBuilder report, IntPtr chain)
    {
        var answers = Win32PresentProbe.Sample(chain, ProbeBuffers, ProbeSize, ProbeSize);

        if (answers.Count == 0)
        {
            report.AppendLine("  CheckColorSpaceSupport: no chain format could be asked");
            return answers;
        }

        report.AppendLine("  CheckColorSpaceSupport, each asked on its own rung's chain format:");

        foreach (var answer in answers)
        {
            string rung = PresentRungSpecs.For(answer.Rung).Name;
            int format = (int)answer.Format.DxgiFormat();

            if (answer.ResizeResult < 0)
            {
                report.AppendLine(
                    $"    {rung}: the chain refused {answer.Format} (DXGI format {format}, 0x{answer.ResizeResult:X8}), so nothing was asked on it");
                continue;
            }

            report.AppendLine($"    {rung}, on {answer.Format} (DXGI format {format}):");

            foreach (var space in answer.Answers)
            {
                string flags = space.Result < 0
                    ? $"0x00000000 ({Describe(space.Result)})"
                    : $"0x{space.Flags:X2}{((space.Flags & SwapChainColorSpaceSupportPresent) != 0 ? " (present)" : " (not presentable)")}";

                report.AppendLine($"      colour space {space.ColorSpace,2} -> hresult 0x{space.Result:X8}, flags {flags}");
            }
        }

        return answers;
    }

    private static void DescribeDisplay(StringBuilder report, DisplayCapabilities capabilities)
    {
        if (!capabilities.Color.IsKnown)
        {
            report.AppendLine("  display: no colour description reported");
        }
        else
        {
            report.AppendLine(
                $"  display: colour space {(int)capabilities.Color.ColorSpace}{(capabilities.Color.BitsPerColor is { } bits ? $", {bits} bits per colour" : string.Empty)}");
        }

        if (!capabilities.Luminance.IsKnown)
        {
            report.AppendLine("  luminance: not reported (nothing is inferred from its absence)");
        }
        else
        {
            var luminance = capabilities.Luminance;

            report.AppendLine(
                $"  luminance: {luminance.MinLuminanceNits:G4} - {luminance.MaxLuminanceNits:G4} nits peak{(luminance.HasFullFrameInformation ? $", {luminance.MaxFullFrameLuminanceNits:G4} nits full frame" : ", full-frame figure identical to the peak (no information)")}");
        }

        report.AppendLine(
            capabilities.SdrWhiteLevelNits is { } white
                ? $"  SDR white level: {white:F0} nits (the Windows display path)"
                : "  SDR white level: not reported by the display path");

        if (capabilities.MaxLuminanceInSdrWhite is { } relative)
        {
            report.AppendLine($"  peak: {relative:F2}x SDR white, {capabilities.MaxLuminanceInReferenceWhite:F2}x the 203-nit reference white");
        }
    }

    private static void DescribeDecision(StringBuilder report, PresentNegotiation negotiation)
    {
        report.AppendLine($"  rung: {negotiation.Describe()}");

        foreach (var spec in PresentRungSpecs.All)
        {
            if ((int)spec.Rung > (int)negotiation.Rung)
            {
                report.AppendLine($"    {spec.Name}: not tried (a higher rung answered)");
            }
        }
    }

    private static void DescribeChainInUse(StringBuilder report, IntPtr chain, PresentChainFormat format)
    {
        var (width, height, _, dxgiFormat) = DescribeChain(chain);

        report.AppendLine(
            $"  chain: {PresentNegotiation.FormatName(format)} (DXGI format {dxgiFormat}), {width}x{height}, {ProbeBuffers} buffers");
    }

    /// <summary>
    /// Watches the display path for the settle window, the way the surface would.
    /// </summary>
    /// <param name="report">Where the line goes.</param>
    /// <param name="hwnd">The window the chain belongs to.</param>
    /// <param name="chain">The chain, for the capability query.</param>
    /// <param name="negotiation">The rung being presented.</param>
    /// <param name="firstRead">What the path reported when the rung was chosen.</param>
    /// <remarks>
    /// This one blocks, because a diagnostic that returned before its answer would be useless; the
    /// surface never does. It uses the same cadence the surface uses so the report shows the same
    /// window the toolkit would have kept: a read per frame while the window is young, then every
    /// <see cref="PresentSettle.BackOffMilliseconds"/>, and nothing at all when the first read agrees.
    /// </remarks>
    private static void DescribeSettle(
        StringBuilder report,
        IntPtr hwnd,
        IntPtr chain,
        PresentNegotiation negotiation,
        DisplayColorSpace firstRead)
    {
        var settle = PresentSettle.Begin(negotiation.Rung, firstRead);
        long started = System.Diagnostics.Stopwatch.GetTimestamp();

        while (settle.IsPending)
        {
            double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            if (settle.IsSampleDue(elapsed))
            {
                var description = Win32DisplayCapabilities.Query(hwnd, chain).Color;
                settle.Sample(description.IsKnown ? description.ColorSpace : DisplayColorSpace.Unknown, elapsed);
                continue;
            }

            double until = elapsed < PresentSettle.PerFrameMilliseconds ? 16 : PresentSettle.BackOffMilliseconds;
            System.Threading.Thread.Sleep((int)until);
        }

        report.AppendLine($"  {settle.Describe()}");
    }

    private static void DescribeToneMap(StringBuilder report, DisplayCapabilities capabilities)
    {
        var toneMap = ToneMap.For(capabilities);

        report.AppendLine(
            toneMap.IsIdentity
                ? "  tone map: identity (the ceiling is unknown)"
                : $"  tone map: ceiling {toneMap.Ceiling:F2}x SDR white, knee {toneMap.Knee:F2}x");

        // scRGB's 1.0 is 80 cd/m2, not the desktop's white, so the rung's filter scales into those
        // units after the operator. Printed because it is the number that decides whether white looks
        // like white: handed the working space unscaled, the display shows 80 nits whatever the path
        // reports.
        if (capabilities.SdrWhiteLevelNits is { } white && white > 0)
        {
            report.AppendLine(
                $"  scRGB scale: {Win32PresentConversion.ScRgbScale(white):F2}x ({white:F0} nits over scRGB's {Win32PresentConversion.ScRgbWhiteNits:F0}-nit white)");
        }
    }

    private static string Describe(int result) => result switch
    {
        0 => "S_OK",
        unchecked((int)0x887A0001) => "DXGI_ERROR_INVALID_CALL",
        unchecked((int)0x80070057) => "E_INVALIDARG",
        _ => $"failure 0x{result:X8}",
    };

    /// <summary>One enumerated display: its device name and its desktop rectangle.</summary>
    /// <param name="DeviceName">A GDI display name such as <c>\\.\DISPLAY1</c>.</param>
    /// <param name="Rect">The monitor's rectangle in desktop coordinates.</param>
    private readonly record struct MonitorInfo(string DeviceName, NativeMethods.RECT Rect);

    private static List<MonitorInfo> EnumerateMonitors()
    {
        var monitors = new List<MonitorInfo>();

        NativeMethods.EnumDisplayMonitors(
            IntPtr.Zero,
            IntPtr.Zero,
            (IntPtr handle, IntPtr hdc, ref NativeMethods.RECT rect, IntPtr data) =>
            {
                var info = new NativeMethods.MONITORINFOEX
                {
                    cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFOEX>(),
                };

                if (NativeMethods.GetMonitorInfoExW(handle, ref info) && !string.IsNullOrEmpty(info.szDevice))
                {
                    monitors.Add(new MonitorInfo(info.szDevice, info.rcMonitor));
                }

                return true;
            },
            IntPtr.Zero);

        return monitors;
    }
}
