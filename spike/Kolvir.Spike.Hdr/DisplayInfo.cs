using System.Runtime.InteropServices;
using System.Text;

namespace Kolvir.Spike.Hdr;

/// <summary>
/// What the display itself reports: its luminance limits, its current colour space, its primaries, and
/// what Windows thinks SDR white is on it.
/// </summary>
/// <remarks>
/// <para>
/// This is the piece the first run deliberately skipped, because an unverified slot on an unknown
/// interface would crash the harness on the user's machine. The slot is verified now, twice:
/// </para>
/// <para>
/// <b>From the header.</b> In the 10.0.26100 SDK, <c>IDXGIOutput</c> declares 12 methods, <c>IDXGIOutput1</c>
/// 4, and <c>IDXGIOutput2</c>, <c>IDXGIOutput3</c>, <c>IDXGIOutput4</c>, <c>IDXGIOutput5</c> one each.
/// <c>IDXGIOutput6</c> declares <c>GetDesc1</c> and <c>CheckHardwareCompositionSupport</c>, in that order.
/// With <c>IUnknown</c> (3) and <c>IDXGIObject</c> (4) underneath, <c>GetDesc1</c> is slot
/// <c>3 + 4 + 12 + 4 + 1 + 1 + 1 + 1 = 27</c>.
/// </para>
/// <para>
/// <b>From the same counting method applied to constants that already work in production.</b>
/// <c>Win32D3D12Interop</c> uses <c>SlotAdapterEnumOutputs = 7</c>, <c>SlotOutputGetDesc = 7</c> and
/// <c>SlotAdapterGetDesc1 = 10</c>, and this count reproduces all three exactly (<c>IDXGIAdapter</c> is
/// <c>3 + 4</c> then <c>EnumOutputs</c>, <c>GetDesc</c>, <c>CheckInterfaceSupport</c>; <c>IDXGIAdapter1</c>
/// adds <c>GetDesc1</c> at 10). A method that gets three known-good slots right is a method worth using
/// for the fourth.
/// </para>
/// <para>
/// The struct layouts are checked at run time rather than trusted: <c>DXGI_OUTPUT_DESC1</c> must be 152
/// bytes and <c>DISPLAYCONFIG_PATH_INFO</c> 72, and if either is not, the probe says so and refuses to
/// call the function instead of writing through a wrong-sized structure.
/// </para>
/// </remarks>
internal static unsafe class DisplayInfo
{
    private const int SlotQueryInterface = 0;
    private const int SlotRelease = 2;
    private const int SlotAdapterEnumOutputs = 7;
    private const int SlotOutputGetDesc = 7;

    /// <summary><c>IDXGIAdapter1::GetDesc1</c>: <c>IDXGIAdapter</c> is 3 + 4 + EnumOutputs/GetDesc/CheckInterfaceSupport.</summary>
    private const int SlotAdapterGetDesc1 = 10;

    /// <summary><c>IDXGIFactory1::EnumAdapters1</c>: <c>IDXGIObject</c> (7) + <c>IDXGIFactory</c> (5) + 1.</summary>
    private const int SlotFactoryEnumAdapters1 = 12;

    /// <summary><c>IDXGIOutput6::GetDesc1</c>: 3 + 4 + 12 + 4 + 1 + 1 + 1 + 1.</summary>
    private const int SlotOutput6GetDesc1 = 27;

    private const uint DxgiErrorNotFound = 0x887A0002;

    private const uint QdcOnlyActivePaths = 2;
    private const int DeviceInfoGetSdrWhiteLevel = 11;
    private const int MonitorDefaultToNearest = 2;

    private static readonly Guid Output6Interface = new("068346E8-AAEC-4B84-ADD7-137F513F77A1");

    /// <summary>BT.2408 HDR10 reference white, the same 203 nits the rest of the spike uses.</summary>
    internal const double ReferenceWhiteNits = 203.0;

    // ---------- results ----------

    /// <summary>What the panel answered, or why it could not be asked.</summary>
    internal sealed record Panel
    {
        internal bool Available { get; init; }

        internal string Detail { get; init; } = string.Empty;

        internal string DeviceName { get; init; } = string.Empty;

        /// <summary>The chosen output's adapter LUID, as <c>DXGI_ADAPTER_DESC1</c> actually defines it.</summary>
        internal ulong AdapterLuid { get; init; }

        /// <summary>The monitor's own name from Windows, e.g. <c>SAMSUNG Odyssey G8</c>.</summary>
        internal string MonitorFriendly { get; init; } = string.Empty;

        /// <summary>The monitor's PnP id, e.g. <c>SAM72F0</c>, which is what ties it to an EDID.</summary>
        internal string MonitorPnpId { get; init; } = string.Empty;

        /// <summary>The EDID entry this output's monitor resolved to, or null.</summary>
        internal EdidProbe.Monitor? EdidMatch { get; init; }

        /// <summary>The chosen output's adapter <c>Flags</c>.</summary>
        internal uint AdapterFlags { get; init; }

        internal string AdapterName { get; init; } = string.Empty;

        internal int AdapterIndex { get; init; }

        internal float MinLuminance { get; init; }

        internal float MaxLuminance { get; init; }

        internal float MaxFullFrameLuminance { get; init; }

        internal int ColorSpace { get; init; }

        internal uint BitsPerColor { get; init; }

        internal float RedX { get; init; }

        internal float RedY { get; init; }

        internal float GreenX { get; init; }

        internal float GreenY { get; init; }

        internal float BlueX { get; init; }

        internal float BlueY { get; init; }

        internal float WhiteX { get; init; }

        internal float WhiteY { get; init; }

        /// <summary>Windows' SDR white level for this display in nits, or 0 when it could not be read.</summary>
        internal double SdrWhiteNits { get; init; }

        internal string SdrWhiteDetail { get; init; } = string.Empty;

        /// <summary>The <c>IDXGIOutput6</c>, kept so the colour space can be polled while the mode settles.</summary>
        internal IntPtr Interface { get; init; }

        /// <summary>Every monitor's EDID the registry would give up, whether or not DXGI answered.</summary>
        internal IReadOnlyList<EdidProbe.Monitor> Edid { get; init; } = [];

        /// <summary>The display's advertised peak in nits: DXGI's if it answered, else the EDID's HDR block, else 0.</summary>
        internal double AdvertisedPeakNits
        {
            get
            {
                if (MaxLuminance > 0 && MaxLuminance <= 10000)
                {
                    return Math.Max(MaxLuminance, MaxFullFrameLuminance);
                }

                double edid = 0;

                foreach (var monitor in Edid)
                {
                    if (monitor.HasHdrBlock && monitor.MaxLuminanceNits > edid)
                    {
                        edid = monitor.MaxLuminanceNits;
                    }
                }

                return edid;
            }
        }

        /// <summary>
        /// Where <see cref="AdvertisedPeakNits"/> came from, so no number in the report is unattributed.
        /// </summary>
        /// <remarks>
        /// The three sources are not equally trustworthy and the report must not blur them: DXGI's
        /// <c>GetDesc1</c> is what Windows currently believes, the EDID HDR block is what the display advertised at
        /// the factory, and the harness default is neither — it is what the ladder runs with when nothing answered.
        /// </remarks>
        internal string AdvertisedPeakSource
        {
            get
            {
                if (MaxLuminance > 0 && MaxLuminance <= 10000)
                {
                    return "`IDXGIOutput6::GetDesc1`";
                }

                foreach (var monitor in Edid)
                {
                    if (monitor.HasHdrBlock && monitor.MaxLuminanceNits > 0)
                    {
                        return $"the EDID HDR block of `{monitor.PnpId}` {monitor.ModelName}";
                    }
                }

                return "nothing - the harness default";
            }
        }

        /// <summary>
        /// The rail for the identity tone map: 1.15x the larger of the panel's two reported peaks, never below 6x.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The rail is built from the <b>larger</b> of <c>MaxLuminance</c> and <c>MaxFullFrameLuminance</c>, and it
        /// is deliberately above both. Clamping at the small-patch peak would put the rail below what a small
        /// patch can actually do, and then the small ladder would be measuring this harness rather than the
        /// display; clamping at the full-frame peak would do the same to the large ladder. Above both, every
        /// flattening in the scene is the panel's, and the two peaks are printed so the two clamps can be told
        /// apart afterwards.
        /// </para>
        /// <para>
        /// When DXGI refuses, the EDID's advertised peak stands in, so the rail is still anchored to something the
        /// display said rather than to a constant. On a 1000-nit panel either source gives the same 6.00x floor, and
        /// the measured merge point came in at 4.00x — comfortably below the rail, which is what proves the rail was
        /// never the thing that clamped.
        /// </para>
        /// </remarks>
        internal double ClampMultiple
        {
            get
            {
                double peak = AdvertisedPeakNits;

                return Math.Max(6.0, peak > 0 && peak <= 10000 ? (peak / ReferenceWhiteNits) * 1.15 : 6.0);
            }
        }

        internal string ColorSpaceName(int colorSpace) => colorSpace switch
        {
            0 => "RGB_FULL_G22_NONE_P709 (SDR, the one a desktop normally reports)",
            12 => "RGB_FULL_G2084_NONE_P2020 (HDR10, PQ/Rec.2020)",
            _ => $"DXGI_COLOR_SPACE_TYPE {colorSpace}",
        };
    }

    /// <summary>
    /// One attempt at reading the output's colour space: the value, or the <c>HRESULT</c> that stopped it.
    /// </summary>
    /// <remarks>
    /// The first version of this returned <c>-1</c> for both "the panel was never found" and "the call failed",
    /// and the hand-over run printed <c>DXGI_COLOR_SPACE_TYPE -1</c> — a value that is not a colour space at all.
    /// A read that cannot be distinguished from a reading of zero is worse than no read, so the failure now
    /// carries its own <c>HRESULT</c> and the caller prints it instead of a fake enum.
    /// </remarks>
    internal readonly record struct ColorSpaceReading(bool Ok, int Value, int HResult, string Because)
    {
        internal static ColorSpaceReading Unavailable(string because) => new(false, 0, 0, because);
    }

    // ---------- the probe ----------

    /// <summary>
    /// Finds the output driving <paramref name="hwnd"/> and reads everything it will say.
    /// </summary>
    /// <remarks>
    /// The first version asked <c>EnumOutputs</c> only on the adapter the device was created on and gave up if it
    /// said no. On the hand-over machine it said no, and the harness then reported that the panel could not be
    /// asked — having only looked in one place. This version enumerates <b>every</b> adapter the factory offers,
    /// prints what each one is and what it drives, and picks the output by the window's monitor name
    /// (<c>\\.\DISPLAY1</c> against <c>DXGI_OUTPUT_DESC.DeviceName</c>) rather than by assuming adapter 0 output 0.
    /// If nothing answers, the EDID in the registry still gives the panel's advertised peak.
    /// </remarks>
    /// <param name="adapter">The <c>IDXGIAdapter1</c> the device was created on, used when no factory will enumerate.</param>
    /// <param name="adapterLuid">The adapter's LUID, to mark which row of the table is ours and for display config.</param>
    /// <param name="hwnd">The window, used to pick the monitor the window is on.</param>
    /// <param name="log">Where to report.</param>
    internal static Panel Probe(IntPtr adapter, ulong adapterLuid, IntPtr hwnd, StringBuilder log)
    {
        var edid = EdidProbe.ReadAll(log);

        if (sizeof(OutputDesc1) != 152)
        {
            var sizeFailure = Unavailable(log, $"`sizeof(DXGI_OUTPUT_DESC1)` came out {sizeof(OutputDesc1)}, expected 152");
            EdidProbe.Report(edid, log);
            return sizeFailure with { Edid = edid };
        }

        (IntPtr windowMonitor, string windowMonitorName) = WindowMonitor(hwnd);
        SayMonitor(windowMonitorName, log);

        List<Candidate> candidates = Discover(D3D12Probe.CreateFactory1(out _), adapter, adapterLuid, log, edid);

        Candidate? chosen = Pick(candidates, windowMonitor, windowMonitorName, adapterLuid, log);

        if (chosen is null)
        {
            foreach (var candidate in candidates)
            {
                Release(candidate.Output);
            }

            var none = Unavailable(log, "no adapter enumerated an output, and `EnumOutputs` on the device's own "
                + "adapter did not either");
            EdidProbe.Report(edid, log);
            return none with { Edid = edid };
        }

        foreach (var candidate in candidates)
        {
            if (candidate.Output == chosen.Output)
            {
                continue;
            }

            Release(candidate.Output);
        }

        try
        {
            IntPtr output6 = IntPtr.Zero;
            int qi = QueryInterface(chosen.Output, Output6Interface, out output6);

            if (qi < 0 || output6 == IntPtr.Zero)
            {
                var noInterface = Unavailable(log, $"`IDXGIOutput6` not available on `{chosen.DeviceName}`: "
                    + $"`QueryInterface` = 0x{qi:X8} ({Name(qi)})");
                EdidProbe.Report(edid, log);
                return noInterface with { Edid = edid };
            }

            var getDesc1 = (delegate* unmanaged[Stdcall]<IntPtr, OutputDesc1*, int>)Slot(output6, SlotOutput6GetDesc1);
            OutputDesc1 description;
            int hr = getDesc1(output6, &description);

            if (hr < 0)
            {
                Release(output6);
                var getDescFailed = Unavailable(log, $"`IDXGIOutput6::GetDesc1` = 0x{hr:X8} ({Name(hr)})");
                EdidProbe.Report(edid, log);
                return getDescFailed with { Edid = edid };
            }

            (double sdrWhite, string sdrDetail) = ReadSdrWhiteLevel(chosen.AdapterLuid, log);

            var panel = new Panel
            {
                Available = true,
                Detail = $"read from `{chosen.DeviceName}` on adapter {chosen.AdapterIndex}",
                DeviceName = ReadDeviceName(&description),
                AdapterLuid = chosen.AdapterLuid,
                AdapterFlags = chosen.AdapterFlags,
                AdapterName = chosen.AdapterName,
                AdapterIndex = chosen.AdapterIndex,
                MinLuminance = description.MinLuminance,
                MaxLuminance = description.MaxLuminance,
                MaxFullFrameLuminance = description.MaxFullFrameLuminance,
                ColorSpace = description.ColorSpace,
                BitsPerColor = description.BitsPerColor,
                RedX = description.RedPrimary[0],
                RedY = description.RedPrimary[1],
                GreenX = description.GreenPrimary[0],
                GreenY = description.GreenPrimary[1],
                BlueX = description.BluePrimary[0],
                BlueY = description.BluePrimary[1],
                WhiteX = description.WhitePoint[0],
                WhiteY = description.WhitePoint[1],
                SdrWhiteNits = sdrWhite,
                SdrWhiteDetail = sdrDetail,
                Edid = edid,

                // The caller keeps this alive for the life of the process; the panel object owns it.
                Interface = output6,
            };

            EdidProbe.Report(edid, log);
            return panel;
        }
        finally
        {
            Release(chosen.Output);
        }
    }

    /// <summary>One output found by the sweep, with the adapter it came from and enough to match it to a monitor.</summary>
    private sealed class Candidate
    {
        internal int AdapterIndex { get; init; }

        internal bool IsDeviceAdapter { get; init; }

        internal IntPtr Output { get; init; }

        internal string DeviceName { get; init; } = string.Empty;

        internal IntPtr Monitor { get; init; }

        internal Rect Rect { get; init; }

        internal ulong AdapterLuid { get; set; }

        internal uint AdapterFlags { get; set; }

        internal string AdapterName { get; set; } = string.Empty;
    }

    /// <summary>
    /// Sweeps every adapter and every output and prints the table, so a failure to find the display is diagnosed by
    /// what was there rather than by what was missing.
    /// </summary>
    private static List<Candidate> Discover(
        IntPtr factory,
        IntPtr deviceAdapter,
        ulong deviceLuid,
        StringBuilder log,
        IReadOnlyList<EdidProbe.Monitor> edid,
        bool printTable = true)
    {
        var candidates = new List<Candidate>();

        if (factory == IntPtr.Zero)
        {
            log.AppendLine("- **`IDXGIFactory1` could not be created**, so no adapter could be enumerated. Falling "
                + "back to `EnumOutputs` on the device's own adapter, which is where the first hand-over run looked.");
            log.AppendLine();
            EnumerateOutputs(deviceAdapter, 0, true, candidates, log, out _);
            return candidates;
        }

        log.AppendLine("| Adapter | Description | LUID | Vendor:Device | Outputs |");
        log.AppendLine("|---|---|---|---|---|");

        var seen = 0;

        for (int index = 0; index < 16; index++)
        {
            var enumerate = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)
                Slot(factory, SlotFactoryEnumAdapters1);

            IntPtr candidateAdapter = IntPtr.Zero;
            int hr = enumerate(factory, (uint)index, &candidateAdapter);

            if (hr == unchecked((int)DxgiErrorNotFound))
            {
                break;
            }

            if (hr < 0 || candidateAdapter == IntPtr.Zero)
            {
                log.AppendLine($"| (stopped at {index}) | `EnumAdapters1` = 0x{hr:X8} | - | - | {Name(hr)} |");
                break;
            }

            var getDesc1 = (delegate* unmanaged[Stdcall]<IntPtr, AdapterDesc1*, int>)Slot(candidateAdapter, SlotAdapterGetDesc1);
            AdapterDesc1 description;

            if (getDesc1(candidateAdapter, &description) < 0)
            {
                log.AppendLine($"| {index} | (GetDesc1 failed) | - | - | - |");
                Release(candidateAdapter);
                continue;
            }

            string name = ReadFixedString(description.Description, 128);
            ulong luid = (ulong)(uint)description.AdapterLuid.High << 32 | description.AdapterLuid.Low;

            // The low half is compared too, because the interop's structure is mis-declared in a way that corrupts
            // only the high half; without this the adapter Kolvir actually opened would not be marked.
            bool isDevice = luid == deviceLuid || (uint)luid == (uint)deviceLuid;

            int before = candidates.Count;
            string outputs = EnumerateOutputs(candidateAdapter, index, isDevice, candidates, log, out _);

            foreach (var candidate in candidates.Skip(before))
            {
                candidate.AdapterLuid = luid;
                candidate.AdapterFlags = description.Flags;
                candidate.AdapterName = name;
            }

            log.AppendLine($"| {index}{(isDevice ? " **(ours)**" : string.Empty)} | {name} | `0x{luid:X16}` | "
                + $"{description.VendorId:X4}:{description.DeviceId:X4} | {outputs} |");

            if (candidates.Count != before)
            {
                seen += candidates.Count - before;
            }

            Release(candidateAdapter);
        }

        log.AppendLine();
        log.AppendLine($"- {seen} output(s) across every adapter; {candidates.Count} of them were kept for matching. "
            + $"(`DXGI_ADAPTER_DESC1` laid out at {sizeof(AdapterDesc1)} bytes; the SDK's is 312, and a mismatch here "
            + "would misreport every LUID.)");
        log.AppendLine();

        if (candidates.Count == 0 && edid.Count > 0)
        {
            log.AppendLine("- **Every adapter reported no outputs, so DXGI cannot see the display at all** — this is "
                + "not the harness giving up after one look. The EDID fallback below is what stands in, and it is "
                + "the display's own advertised figure rather than Windows'.");
            log.AppendLine();
        }

        return candidates;
    }

    /// <summary>Enumerates one adapter's outputs, printing them and collecting the ones worth matching.</summary>
    private static string EnumerateOutputs(
        IntPtr adapter,
        int adapterIndex,
        bool isDeviceAdapter,
        List<Candidate> candidates,
        StringBuilder log,
        out int count)
    {
        var parts = new List<string>();
        count = 0;

        for (uint index = 0; index < 8; index++)
        {
            var enumerate = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(adapter, SlotAdapterEnumOutputs);
            IntPtr output = IntPtr.Zero;
            int hr = enumerate(adapter, index, &output);

            if (hr == unchecked((int)DxgiErrorNotFound))
            {
                break;
            }

            if (hr < 0 || output == IntPtr.Zero)
            {
                parts.Add($"`EnumOutputs({index})` = 0x{hr:X8} ({Name(hr)})");
                break;
            }

            var getDesc = (delegate* unmanaged[Stdcall]<IntPtr, OutputDesc*, int>)Slot(output, SlotOutputGetDesc);
            OutputDesc description;

            if (getDesc(output, &description) < 0)
            {
                parts.Add($"output {index}: `GetDesc` failed");
                Release(output);
                continue;
            }

            string deviceName = ReadFixedString(description.DeviceName, 32);
            var rect = description.DesktopCoordinates;

            parts.Add($"`{deviceName}` {(rect.Right - rect.Left)}x{(rect.Bottom - rect.Top)} "
                + $"at ({rect.Left},{rect.Top}) {(description.AttachedToDesktop != 0 ? "attached" : "detached")}");

            candidates.Add(new Candidate
            {
                AdapterIndex = adapterIndex,
                IsDeviceAdapter = isDeviceAdapter,
                Output = output,
                DeviceName = deviceName,
                Monitor = description.Monitor,
                Rect = rect,
            });

            count++;
        }

        return parts.Count == 0 ? "**none** (`DXGI_ERROR_NOT_FOUND` on the first call)" : string.Join("; ", parts);
    }

    /// <summary>
    /// Picks the output driving the window: exact monitor name first, then the monitor handle, then our own
    /// adapter, then anything at all — and prints which rule fired so the answer is never ambiguous.
    /// </summary>
    private static Candidate? Pick(List<Candidate> candidates, IntPtr windowMonitor, string windowMonitorName, ulong deviceLuid, StringBuilder log)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        (Candidate? Chosen, string Rule) choice = (null, string.Empty);

        var byName = candidates.FirstOrDefault(c => string.Equals(c.DeviceName, windowMonitorName, StringComparison.OrdinalIgnoreCase));

        if (byName is not null)
        {
            choice = (byName, $"monitor name match (`{windowMonitorName}`)");
        }
        else
        {
            var byHandle = windowMonitor == IntPtr.Zero ? null : candidates.FirstOrDefault(c => c.Monitor == windowMonitor);

            if (byHandle is not null)
            {
                choice = (byHandle, "monitor handle match");
            }
            else
            {
                var byAdapter = candidates.FirstOrDefault(static c => c.IsDeviceAdapter);

                choice = byAdapter is not null
                    ? (byAdapter, "first output on the adapter the device was created on - **no name or handle matched, "
                        + "so this may be the wrong display**")
                    : (candidates[0], "first output found on any adapter - **no name, handle or adapter matched**");
            }
        }

        log.AppendLine($"- Output used: `{choice.Chosen!.DeviceName}` on adapter {choice.Chosen.AdapterIndex}, "
            + $"selected by {choice.Rule}.");
        log.AppendLine();

        // The interop Kolvir ships declares `long AdapterLuidLow` where the SDK's LUID is two 4-byte fields,
        // which shifts AdapterLuidHigh and Flags four bytes later without changing the structure's size (the
        // extra bytes fit inside the trailing padding). It is worth printing both readings whenever they
        // differ, because everything downstream that matches a display path by LUID depends on which is right.
        if (choice.Chosen.AdapterLuid != deviceLuid)
        {
            log.AppendLine($"- **The device layer and `DXGI_ADAPTER_DESC1` disagree about this adapter's LUID**: it "
                + $"reported `0x{deviceLuid:X16}`, and reading the structure directly gives `0x{choice.Chosen.AdapterLuid:X16}` "
                + $"(flags `0x{choice.Chosen.AdapterFlags:X}`). `DxgiAdapterDesc1` in "
                + "`src/backends/Kolvir.Backend.Win32/Win32D3D12Interop.cs` declares `long AdapterLuidLow` + "
                + "`uint AdapterLuidHigh` + `uint Flags`, which puts `AdapterLuidHigh` at offset 304 (the real "
                + "`Flags`) and `Flags` at 308 (four bytes DXGI never writes). Both layouts are 312 bytes, so a "
                + "size check passes - the shift is invisible. This probe uses the direct reading; the "
                + "display-config match below needs it.");
            log.AppendLine();
        }

        return choice.Chosen;
    }

    /// <summary>The monitor the window is on, and its <c>\\.\DISPLAYn</c> name.</summary>
    private static (IntPtr Handle, string Name) WindowMonitor(IntPtr hwnd)
    {
        IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);

        if (monitor == IntPtr.Zero)
        {
            return (IntPtr.Zero, string.Empty);
        }

        return (monitor, MonitorName(monitor));
    }

    /// <summary>The monitor's <c>\\.\DISPLAYn</c> name, or empty when it cannot be named.</summary>
    internal static string MonitorName(IntPtr monitor)
    {
        if (monitor == IntPtr.Zero)
        {
            return string.Empty;
        }

        var info = new MonitorInfoEx { Size = (uint)Marshal.SizeOf<MonitorInfoEx>() };

        return GetMonitorInfo(monitor, ref info) == 0 ? string.Empty : info.DeviceName ?? string.Empty;
    }

    /// <summary>The monitor the window is on and its name, for the resize/move path.</summary>
    internal static (IntPtr Handle, string Name) MonitorOf(IntPtr hwnd) => WindowMonitor(hwnd);

    /// <summary>The window's client area in physical pixels.</summary>
    internal static (int Width, int Height) ClientSize(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || GetClientRect(hwnd, out Rect rect) == 0)
        {
            return (0, 0);
        }

        return (Math.Max(0, rect.Right - rect.Left), Math.Max(0, rect.Bottom - rect.Top));
    }

    /// <summary>
    /// Reads every output on every adapter, so two monitors can be compared in one transcript.
    /// </summary>
    /// <remarks>
    /// The single-output <see cref="Probe"/> answers "what can the display under this window do". This answers
    /// "what does each display on this machine claim", which is what a monitor change needs and what the spike
    /// needed to compare a second, different panel against the first. Panels are labelled with the monitor name
    /// and, where Windows will say, the monitor's own friendly name and EDID numbers - resolved per output, so
    /// the EDID figure is attached to the display it belongs to rather than listed separately and hopefully
    /// matched by eye.
    /// </remarks>
    /// <param name="adapter">The adapter the device was created on, used only when no factory enumerates.</param>
    /// <param name="adapterLuid">The device adapter's LUID, to mark which adapter is ours.</param>
    /// <param name="log">Where to report.</param>
    /// <param name="printTable">Whether to print the adapter/output table again.</param>
    internal static IReadOnlyList<Panel> ProbeAll(IntPtr adapter, ulong adapterLuid, StringBuilder log, bool printTable = true)
    {
        var edid = EdidProbe.ReadAll(log);
        var candidates = Discover(D3D12Probe.CreateFactory1(out _), adapter, adapterLuid, log, edid, printTable);
        var panels = new List<Panel>();

        foreach (var candidate in candidates)
        {
            try
            {
                if (QueryInterface(candidate.Output, Output6Interface, out IntPtr output6) < 0 || output6 == IntPtr.Zero)
                {
                    continue;
                }

                var getDesc1 = (delegate* unmanaged[Stdcall]<IntPtr, OutputDesc1*, int>)Slot(output6, SlotOutput6GetDesc1);
                OutputDesc1 description;

                if (getDesc1(output6, &description) < 0)
                {
                    Release(output6);
                    continue;
                }

                var (friendly, pnp) = ResolveMonitor(candidate.DeviceName);
                EdidProbe.Monitor? match = pnp.Length == 0
                    ? null
                    : edid.FirstOrDefault(monitor => string.Equals(monitor.MonitorId, pnp, StringComparison.OrdinalIgnoreCase));

                panels.Add(new Panel
                {
                    Available = true,
                    DeviceName = ReadDeviceName(&description),
                    AdapterLuid = candidate.AdapterLuid,
                    AdapterFlags = candidate.AdapterFlags,
                    AdapterName = candidate.AdapterName,
                    AdapterIndex = candidate.AdapterIndex,
                    MinLuminance = description.MinLuminance,
                    MaxLuminance = description.MaxLuminance,
                    MaxFullFrameLuminance = description.MaxFullFrameLuminance,
                    ColorSpace = description.ColorSpace,
                    BitsPerColor = description.BitsPerColor,
                    RedX = description.RedPrimary[0],
                    RedY = description.RedPrimary[1],
                    GreenX = description.GreenPrimary[0],
                    GreenY = description.GreenPrimary[1],
                    BlueX = description.BluePrimary[0],
                    BlueY = description.BluePrimary[1],
                    WhiteX = description.WhitePoint[0],
                    WhiteY = description.WhitePoint[1],
                    Edid = edid,
                    MonitorFriendly = friendly,
                    MonitorPnpId = pnp,
                    EdidMatch = match,
                });
            }
            catch
            {
                // A malformed output is not worth taking the window down for; it simply does not appear.
            }
        }

        foreach (var candidate in candidates)
        {
            Release(candidate.Output);
        }

        return panels;
    }

    /// <summary>Prints every display's numbers side by side, with a marker on the one the window is on.</summary>
    internal static void ReportComparison(IReadOnlyList<Panel> panels, string currentMonitor, StringBuilder log)
    {
        if (panels.Count == 0)
        {
            log.AppendLine("- **No output could be read**, so the two displays cannot be compared here. That is a "
                + "result: it means `EnumOutputs` across every adapter produced nothing, and the EDID table above is "
                + "the only description of a panel available.");
            log.AppendLine();
            return;
        }

        log.AppendLine($"| Monitor | Adapter | Friendly name | `MaxLum` | `MaxFullFrame` | ratio | bits | EDID max | EDID frame-avg | EDID min | EOTF |");
        log.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|");

        foreach (var panel in panels)
        {
            bool current = string.Equals(panel.DeviceName, currentMonitor, StringComparison.OrdinalIgnoreCase);
            double ratio = panel.MaxLuminance > 0 ? panel.MaxFullFrameLuminance / panel.MaxLuminance : 0;

            log.AppendLine($"| {(current ? $"**{panel.DeviceName}** (this window)" : panel.DeviceName)} | "
                + $"{panel.AdapterIndex} | {(panel.MonitorFriendly.Length > 0 ? panel.MonitorFriendly : "-")}"
                + $"{(panel.MonitorPnpId.Length > 0 ? $" (`{panel.MonitorPnpId}`)" : string.Empty)} | "
                + $"{panel.MaxLuminance:F0} nits | {panel.MaxFullFrameLuminance:F0} nits | "
                + $"{(ratio > 0 ? $"{ratio:P0}" : "-")} | {panel.BitsPerColor} | "
                + $"{(panel.EdidMatch is { HasHdrBlock: true } hdr ? $"{hdr.MaxLuminanceNits:F0} nits" : "no HDR block")} | "
                + $"{(panel.EdidMatch is { HasHdrBlock: true } frame ? $"{frame.MaxFrameAverageNits:F0} nits" : "-")} | "
                + $"{(panel.EdidMatch is { HasHdrBlock: true } low ? $"{low.MinLuminanceNits:F3} nits" : "-")} | "
                + $"{(panel.EdidMatch is { HasHdrBlock: true } eotf ? $"{(eotf.SupportsPq ? "PQ" : "-")}{(eotf.SupportsHlg ? "+HLG" : string.Empty)}" : "-")} |");
        }

        log.AppendLine();
        log.AppendLine("- **Two panels, two ceilings.** The `MaxLum`/`MaxFullFrame` gap is each display's own "
            + "average-brightness story, and the EDID column is what each display advertises — so a ladder reading "
            + "on one monitor can be compared against the other's claims without assuming they are alike. Where a "
            + "row says `no HDR block`, that display did not advertise HDR static metadata at all.");
        log.AppendLine();
    }

    /// <summary>
    /// Resolves a <c>\\.\DISPLAYn</c> name to the monitor's friendly name and its PnP id
    /// (<c>SAM72F0</c>), which is what ties a DXGI output to an EDID in the registry.
    /// </summary>
    private static (string Friendly, string PnpId) ResolveMonitor(string deviceName)
    {
        if (deviceName.Length == 0)
        {
            return (string.Empty, string.Empty);
        }

        var device = new DisplayDevice { Size = (uint)Marshal.SizeOf<DisplayDevice>() };

        if (!EnumDisplayDevices(deviceName, 0, ref device, 0))
        {
            return (string.Empty, string.Empty);
        }

        // DeviceID looks like MONITOR\SAM72F0\{4d36e96e-...}\0001, so the second element is the PnP id.
        string[] parts = (device.DeviceId ?? string.Empty).Split('\\');

        return (device.DeviceString ?? string.Empty, parts.Length >= 2 ? parts[1] : string.Empty);
    }

    private static void SayMonitor(string name, StringBuilder log)
    {
        log.AppendLine(name.Length == 0
            ? "- The window's monitor could not be named (`MonitorFromWindow` or `GetMonitorInfo` failed), so the "
                + "output will be matched by handle or adapter instead."
            : $"- The window is on monitor **`{name}`**; outputs are matched against that name.");
        log.AppendLine();
    }

    private static Panel Unavailable(StringBuilder log, string detail)
    {
        log.AppendLine($"- **The display's HDR description could not be read: {detail}.**");
        return new Panel { Available = false, Detail = detail };
    }

    /// <summary>Prints the whole reading, so it can be quoted rather than summarised.</summary>
    internal static void Report(Panel panel, StringBuilder log)
    {
        if (!panel.Available)
        {
            log.AppendLine($"- The display's HDR description: **not readable** ({panel.Detail}).");
            log.AppendLine($"- The advertised peak therefore comes from **{panel.AdvertisedPeakSource}**"
                + (panel.AdvertisedPeakNits > 0 ? $", which says {panel.AdvertisedPeakNits:F0} nits." : "."));
            log.AppendLine($"- The ladder's rail is **{panel.ClampMultiple:F2}x SDR white** "
                + $"({panel.ClampMultiple * ReferenceWhiteNits:F0} nits). Everything below is still a real "
                + "measurement of the display; only the attribution is weaker, and the ladder is what decides the "
                + "effective ceiling regardless.");
            log.AppendLine();
            return;
        }

        log.AppendLine("| What the display reports (`IDXGIOutput6::GetDesc1`) | Value |");
        log.AppendLine("|---|---|");
        log.AppendLine($"| Device | `{panel.DeviceName}` |");
        log.AppendLine($"| `MaxLuminance` (small patch) | **{panel.MaxLuminance:F1} nits** |");
        log.AppendLine($"| `MaxFullFrameLuminance` | {panel.MaxFullFrameLuminance:F1} nits |");
        log.AppendLine($"| `MinLuminance` | {panel.MinLuminance:F4} nits |");
        log.AppendLine($"| `ColorSpace` | {panel.ColorSpaceName(panel.ColorSpace)} |");
        log.AppendLine($"| `BitsPerColor` | {panel.BitsPerColor} |");
        log.AppendLine($"| Red primary | ({panel.RedX:F4}, {panel.RedY:F4}) |");
        log.AppendLine($"| Green primary | ({panel.GreenX:F4}, {panel.GreenY:F4}) |");
        log.AppendLine($"| Blue primary | ({panel.BlueX:F4}, {panel.BlueY:F4}) |");
        log.AppendLine($"| White point | ({panel.WhiteX:F4}, {panel.WhiteY:F4}) |");
        log.AppendLine($"| Windows SDR white level | {(panel.SdrWhiteNits > 0 ? $"{panel.SdrWhiteNits:F0} nits" : "not read")} |");
        log.AppendLine();

        if (panel.SdrWhiteDetail.Length > 0)
        {
            log.AppendLine($"- {panel.SdrWhiteDetail}");
        }

        if (panel.MaxLuminance <= 0 || panel.MaxLuminance > 10000)
        {
            log.AppendLine($"- **`MaxLuminance` is {panel.MaxLuminance:F1} nits, which is not a plausible panel peak.** "
                + "The clamp falls back to the harness default and the ladder's top is not where the panel ends.");
        }
        else
        {
            double multiple = panel.MaxLuminance / ReferenceWhiteNits;
            double fullFrameMultiple = panel.MaxFullFrameLuminance / ReferenceWhiteNits;

            log.AppendLine($"- **Two peaks, and the gap between them is the panel's average-brightness story.** "
                + $"Small patch: {panel.MaxLuminance:F0} nits = **{multiple:F2}x** SDR white. Full frame: "
                + $"{panel.MaxFullFrameLuminance:F0} nits = **{fullFrameMultiple:F2}x**"
                + (panel.MaxFullFrameLuminance > 0 && panel.MaxLuminance > 0
                    ? $" ({panel.MaxFullFrameLuminance / panel.MaxLuminance:P0} of the small-patch figure)."
                    : ".")
                + " Large flat areas will flatten nearer the second number and small patches nearer the first; the two "
                + "ladders in the window are there to show which is which.");
            log.AppendLine($"- The tone map's rail is set above **both** ({panel.ClampMultiple:F2}x "
                + $"= {panel.ClampMultiple * ReferenceWhiteNits:F0} nits) so that neither ladder is measuring this harness.");
        }

        if (panel.SdrWhiteNits > 0 && Math.Abs(panel.SdrWhiteNits - ReferenceWhiteNits) > 20)
        {
            log.AppendLine($"- Windows puts SDR white at **{panel.SdrWhiteNits:F0} nits** on this display, while this "
                + "harness encodes SDR white at 203. The control strip will therefore sit "
                + $"{(panel.SdrWhiteNits > ReferenceWhiteNits ? "dimmer" : "brighter")} in HDR mode than the same "
                + "content on the desktop by that ratio - that is a difference of reference white, not of the working "
                + "space, and it is worth knowing before check 2.");
        }

        if (panel.ColorSpace != 12)
        {
            log.AppendLine("- **`ColorSpace` is not PQ/Rec.2020**, so Windows is not in HDR mode for this display right "
                + "now. The PQ chain can still be created, but the panel will be showing an SDR-converted image: switch "
                + "Windows HDR on before judging anything here.");
        }

        log.AppendLine();
    }

    /// <summary>One reading of the output's colour space: the value, or the <c>HRESULT</c> that stopped it.</summary>
    internal static ColorSpaceReading ReadColorSpace(Panel panel)
    {
        if (!panel.Available || panel.Interface == IntPtr.Zero)
        {
            return ColorSpaceReading.Unavailable(
                "the output was never identified, so there is nothing to poll");
        }

        var getDesc1 = (delegate* unmanaged[Stdcall]<IntPtr, OutputDesc1*, int>)Slot(panel.Interface, SlotOutput6GetDesc1);
        OutputDesc1 probe;
        int hr = getDesc1(panel.Interface, &probe);

        return hr < 0
            ? new ColorSpaceReading(false, 0, hr, $"`IDXGIOutput6::GetDesc1` = 0x{hr:X8} ({Name(hr)})")
            : new ColorSpaceReading(true, probe.ColorSpace, 0, string.Empty);
    }

    /// <summary>
    /// Polls the output's colour space for a few seconds and prints every change with a timestamp, so the
    /// "it goes brighter about a second later" observation becomes a measurement with a time on it.
    /// </summary>
    /// <remarks>
    /// When the read fails this prints the <c>HRESULT</c> and stops, instead of watching a placeholder and calling
    /// it a watch. The earlier run printed <c>DXGI_COLOR_SPACE_TYPE -1</c> for four seconds while claiming to watch
    /// a colour space, which told the user nothing true.
    /// </remarks>
    internal static void PollColorSpace(Panel panel, StringBuilder log, string when, double seconds = 3.0)
    {
        var first = ReadColorSpace(panel);

        if (!first.Ok)
        {
            log.AppendLine($"- Colour space of the output {when}: **not read** — {first.Because}. No watch is running, "
                + "because a poll that cannot read is not a poll.");
            log.AppendLine();
            return;
        }

        int current = first.Value;

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var changes = new List<string>();
        var started = current;
        string failure = string.Empty;

        while (watch.Elapsed.TotalSeconds < seconds)
        {
            Thread.Sleep(100);

            var reading = ReadColorSpace(panel);

            if (!reading.Ok)
            {
                failure = reading.Because;
                break;
            }

            if (reading.Value != current)
            {
                changes.Add($"{watch.Elapsed.TotalMilliseconds / 1000.0:F1}s: {panel.ColorSpaceName(current)} -> "
                    + $"{panel.ColorSpaceName(reading.Value)}");
                current = reading.Value;
            }
        }

        if (failure.Length > 0)
        {
            log.AppendLine($"- Colour space of the output {when}: started at **{panel.ColorSpaceName(started)}**, then "
                + $"the read failed after {watch.Elapsed.TotalSeconds:F1} s — {failure}.");
            log.AppendLine();
            return;
        }

        log.AppendLine(changes.Count == 0
            ? $"- Colour space of the output {when}: **{panel.ColorSpaceName(started)}**, unchanged over "
                + $"{seconds:F0} s of polling ({watch.Elapsed.TotalMilliseconds / 100.0:F0} samples)."
            : $"- Colour space of the output {when} (started at {panel.ColorSpaceName(started)}): "
                + string.Join("; ", changes) + ".");

        log.AppendLine();
    }

    // ---------- windows' sdr white level ----------

    private static (double Nits, string Detail) ReadSdrWhiteLevel(ulong adapterLuid, StringBuilder log)
    {
        if (sizeof(PathInfo) != 72)
        {
            return (0, $"`sizeof(DISPLAYCONFIG_PATH_INFO)` came out {sizeof(PathInfo)}, expected 72, so the SDR white "
                + "level was not read.");
        }

        int formatResult = GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out uint pathCount, out uint modeCount);

        if (formatResult != 0)
        {
            return (0, $"`GetDisplayConfigBufferSizes` = {formatResult}, so the SDR white level was not read.");
        }

        var paths = new PathInfo[pathCount];
        IntPtr modes = Marshal.AllocHGlobal((int)(modeCount * 64));

        try
        {
            int query = QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);

            if (query != 0)
            {
                return (0, $"`QueryDisplayConfig` = {query}, so the SDR white level was not read.");
            }

            var found = new List<string>();
            double first = 0;

            for (var index = 0; index < pathCount; index++)
            {
                var target = paths[index].Target;

                if (((ulong)target.AdapterId.High << 32 | target.AdapterId.Low) != adapterLuid)
                {
                    continue;
                }

                var request = new SdrWhiteLevel
                {
                    Header = new DeviceInfoHeader
                    {
                        Type = DeviceInfoGetSdrWhiteLevel,
                        Size = (uint)sizeof(SdrWhiteLevel),
                        AdapterId = target.AdapterId,
                        Id = target.Id,
                    },
                };

                if (DisplayConfigGetDeviceInfo(ref request) != 0)
                {
                    continue;
                }

                double nits = (request.WhiteLevel / 1000.0) * 80.0;
                found.Add($"path {index}: {request.WhiteLevel}/1000 x 80 = {nits:F0} nits "
                    + $"(output technology {target.OutputTechnology})");

                if (first == 0)
                {
                    first = nits;
                }
            }

            return found.Count == 0
                ? (0, "no active display-config path matched this adapter, so the SDR white level was not read.")
                : (first, "Windows SDR white level (`DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL`): "
                    + string.Join("; ", found) + ".");
        }
        finally
        {
            Marshal.FreeHGlobal(modes);
        }
    }

    // ---------- structs, with sizes checked at run time ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    /// <summary><c>DXGI_OUTPUT_DESC</c>: enough of it to know which monitor an output drives.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct OutputDesc
    {
        public fixed char DeviceName[32];
        public Rect DesktopCoordinates;
        public int AttachedToDesktop;
        public int Rotation;
        public IntPtr Monitor;
    }

    /// <summary><c>DXGI_OUTPUT_DESC1</c>: 152 bytes, which is asserted before any call.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct OutputDesc1
    {
        public fixed char DeviceName[32];
        public Rect DesktopCoordinates;
        public int AttachedToDesktop;
        public int Rotation;
        public IntPtr Monitor;
        public uint BitsPerColor;
        public int ColorSpace;
        public fixed float RedPrimary[2];
        public fixed float GreenPrimary[2];
        public fixed float BluePrimary[2];
        public fixed float WhitePoint[2];
        public float MinLuminance;
        public float MaxLuminance;
        public float MaxFullFrameLuminance;
    }

    /// <summary>
    /// <c>DXGI_ADAPTER_DESC1</c>: enough to name the adapter and match its LUID. Offsets are why it is written out
    /// rather than read field-by-field through a pointer — <c>AdapterLuid</c> follows three <c>SIZE_T</c> fields, so
    /// getting the alignment wrong would misreport every LUID and make "which adapter is ours" unanswerable.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterDesc1
    {
        public fixed char Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public Luid AdapterLuid;
        public uint Flags;
    }

    /// <summary><c>DISPLAY_DEVICEW</c>: 840 bytes, which is what makes <c>cb</c> check out.</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public uint Size;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string? DeviceName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string? DeviceString;

        public uint StateFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string? DeviceId;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string? DeviceKey;
    }

    /// <summary><c>MONITORINFOEX</c>, for the window monitor's <c>\\.\DISPLAYn</c> name.</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public uint Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    /// <summary><c>LUID</c> is two 4-byte fields, so its alignment is 4 and not 8. Modelling it as a long moves
    /// every field after it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint Low;
        public int High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfoHeader
    {
        public int Type;
        public uint Size;
        public Luid AdapterId;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SdrWhiteLevel
    {
        public DeviceInfoHeader Header;
        public uint WhiteLevel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rational
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathSourceInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathTargetInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public int OutputTechnology;
        public int Rotation;
        public int Scaling;
        public Rational RefreshRate;
        public int ScanLineOrdering;
        public int TargetAvailable;
        public uint StatusFlags;
    }

    /// <summary><c>DISPLAYCONFIG_PATH_INFO</c>: 72 bytes, which is asserted before any call.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PathInfo
    {
        public PathSourceInfo Source;
        public PathTargetInfo Target;
        public uint Flags;
    }

    // ---------- p/invoke and com ----------

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    private static extern int GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);

    [DllImport("user32.dll")]
    private static extern int GetClientRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnumDisplayDevicesW")]
    private static extern bool EnumDisplayDevices(string? device, uint deviceNumber, ref DisplayDevice displayDevice, uint flags);

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint pathCount, out uint modeCount);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint pathCount,
        [Out] PathInfo[] paths,
        ref uint modeCount,
        IntPtr modes,
        IntPtr topology);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref SdrWhiteLevel request);

    private static string ReadDeviceName(OutputDesc1* description)
    {
        char* name = description->DeviceName;
        var length = 0;

        while (length < 32 && name[length] != '\0')
        {
            length++;
        }

        return length == 0 ? "(unnamed)" : new string(name, 0, length);
    }

    private static string ReadFixedString(char* value, int capacity)
    {
        var length = 0;

        while (length < capacity && value[length] != '\0')
        {
            length++;
        }

        return length == 0 ? "(unnamed)" : new string(value, 0, length).Trim();
    }

    /// <summary>Names the diagnosis codes this probe can actually provoke, so a failure reads as a sentence.</summary>
    private static string Name(int result) => (uint)result switch
    {
        0x00000000 => "S_OK",
        unchecked((uint)DxgiErrorNotFound) => "DXGI_ERROR_NOT_FOUND",
        0x887A0001 => "DXGI_ERROR_INVALID_CALL",
        0x887A0004 => "DXGI_ERROR_UNSUPPORTED",
        0x887A0005 => "DXGI_ERROR_DEVICE_REMOVED",
        0x887A0022 => "DXGI_ERROR_NOT_CURRENTLY_AVAILABLE",
        0x80070005 => "E_ACCESSDENIED",
        0x80004005 => "E_FAIL",
        0x80070057 => "E_INVALIDARG",
        _ => "unnamed",
    };

    private static IntPtr Slot(IntPtr instance, int index) => (*(IntPtr**)instance)[index];

    private static int QueryInterface(IntPtr instance, Guid interfaceId, out IntPtr result)
    {
        var query = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Slot(instance, SlotQueryInterface);
        IntPtr local = IntPtr.Zero;
        int hr = query(instance, &interfaceId, &local);
        result = hr >= 0 ? local : IntPtr.Zero;
        return hr;
    }

    private static void Release(IntPtr instance)
    {
        if (instance != IntPtr.Zero)
        {
            ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(instance, SlotRelease))(instance);
        }
    }
}
