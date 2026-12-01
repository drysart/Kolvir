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

    /// <summary><c>IDXGIOutput6::GetDesc1</c>: 3 + 4 + 12 + 4 + 1 + 1 + 1 + 1.</summary>
    private const int SlotOutput6GetDesc1 = 27;

    private const uint QdcOnlyActivePaths = 2;
    private const int DeviceInfoGetSdrWhiteLevel = 11;
    private const int MonitorDefaultToNearest = 2;

    private static readonly Guid Output6Interface = new("068346E8-AAEC-4B84-ADD7-137F513F77A1");

    /// <summary>BT.2408 HDR10 reference white, the same 203 nits the rest of the spike uses.</summary>
    internal const double ReferenceWhiteNits = 203.0;

    // ---------- results ----------

    /// <summary>What the panel answered, or why it could not be asked.</summary>
    internal sealed class Panel
    {
        internal bool Available { get; init; }

        internal string Detail { get; init; } = string.Empty;

        internal string DeviceName { get; init; } = string.Empty;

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

        /// <summary>
        /// The rail for the identity tone map: 1.15x the larger of the panel's two reported peaks, never below 6x.
        /// </summary>
        /// <remarks>
        /// The rail is built from the <b>larger</b> of <c>MaxLuminance</c> and <c>MaxFullFrameLuminance</c>, and it
        /// is deliberately above both. Clamping at the small-patch peak would put the rail below what a small
        /// patch can actually do, and then the small ladder would be measuring this harness rather than the
        /// display; clamping at the full-frame peak would do the same to the large ladder. Above both, every
        /// flattening in the scene is the panel's, and the two peaks are printed so the two clamps can be told
        /// apart afterwards.
        /// </remarks>
        internal double ClampMultiple
        {
            get
            {
                double peak = Math.Max(MaxLuminance, MaxFullFrameLuminance);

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

    // ---------- the probe ----------

    /// <summary>
    /// Finds the output driving <paramref name="hwnd"/> and reads everything it will say.
    /// </summary>
    /// <param name="adapter">The <c>IDXGIAdapter1</c> the device was created on.</param>
    /// <param name="adapterLuid">The adapter's LUID, for matching Windows' display configuration.</param>
    /// <param name="hwnd">The window, used to pick the monitor the window is on.</param>
    /// <param name="log">Where to report.</param>
    internal static Panel Probe(IntPtr adapter, ulong adapterLuid, IntPtr hwnd, StringBuilder log)
    {
        if (sizeof(OutputDesc1) != 152)
        {
            return Unavailable(log, $"`sizeof(DXGI_OUTPUT_DESC1)` came out {sizeof(OutputDesc1)}, expected 152");
        }

        IntPtr nearest = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        IntPtr fallback = IntPtr.Zero;
        IntPtr chosen = IntPtr.Zero;

        for (uint index = 0; index < 8; index++)
        {
            var enumerate = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(adapter, SlotAdapterEnumOutputs);
            IntPtr output = IntPtr.Zero;
            int hr = enumerate(adapter, index, &output);

            if (hr < 0 || output == IntPtr.Zero)
            {
                break;
            }

            var getDesc = (delegate* unmanaged[Stdcall]<IntPtr, OutputDesc*, int>)Slot(output, SlotOutputGetDesc);
            OutputDesc description;
            hr = getDesc(output, &description);

            if (hr < 0)
            {
                Release(output);
                continue;
            }

            bool isNearest = description.Monitor == nearest;

            if (isNearest && chosen == IntPtr.Zero)
            {
                chosen = output;
                continue;
            }

            if (fallback == IntPtr.Zero)
            {
                fallback = output;
            }
            else
            {
                Release(output);
            }
        }

        if (chosen == IntPtr.Zero)
        {
            chosen = fallback;
        }
        else if (fallback != IntPtr.Zero)
        {
            Release(fallback);
        }

        if (chosen == IntPtr.Zero)
        {
            return Unavailable(log, "`IDXGIAdapter1::EnumOutputs` returned no outputs");
        }

        IntPtr output6 = IntPtr.Zero;
        int qi = QueryInterface(chosen, Output6Interface, out output6);

        if (qi < 0 || output6 == IntPtr.Zero)
        {
            Release(chosen);
            return Unavailable(log, $"`IDXGIOutput6` not available: `QueryInterface` = 0x{qi:X8}");
        }

        try
        {
            var getDesc1 = (delegate* unmanaged[Stdcall]<IntPtr, OutputDesc1*, int>)Slot(output6, SlotOutput6GetDesc1);
            OutputDesc1 description;
            int hr = getDesc1(output6, &description);

            if (hr < 0)
            {
                return Unavailable(log, $"`IDXGIOutput6::GetDesc1` = 0x{hr:X8}");
            }

            (double sdrWhite, string sdrDetail) = ReadSdrWhiteLevel(adapterLuid, log);

            return new Panel
            {
                Available = true,
                DeviceName = ReadDeviceName(&description),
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

                // The caller keeps this alive for the life of the process; the panel object owns it.
                Interface = output6,
            };
        }
        catch
        {
            Release(output6);
            throw;
        }
        finally
        {
            Release(chosen);
        }
    }

    private static Panel Unavailable(StringBuilder log, string detail)
    {
        log.AppendLine($"- **The display could not be asked: {detail}.** The clamp stays at the harness default and "
            + "the ladder therefore measures the display without a rail above it, but nothing below is from the panel.");
        return new Panel { Available = false, Detail = detail };
    }

    /// <summary>Prints the whole reading, so it can be quoted rather than summarised.</summary>
    internal static void Report(Panel panel, StringBuilder log)
    {
        if (!panel.Available)
        {
            log.AppendLine($"- Display: **not readable** ({panel.Detail}).");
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

    /// <summary>One reading of the output's colour space, or -1 when the panel cannot be asked.</summary>
    internal static int ReadColorSpace(Panel panel)
    {
        if (!panel.Available || panel.Interface == IntPtr.Zero)
        {
            return -1;
        }

        var getDesc1 = (delegate* unmanaged[Stdcall]<IntPtr, OutputDesc1*, int>)Slot(panel.Interface, SlotOutput6GetDesc1);
        OutputDesc1 probe;

        return getDesc1(panel.Interface, &probe) < 0 ? -1 : probe.ColorSpace;
    }

    /// <summary>
    /// Polls the output's colour space for a few seconds and prints every change with a timestamp, so the
    /// "it goes brighter about a second later" observation becomes a measurement with a time on it.
    /// </summary>
    internal static void PollColorSpace(Panel panel, StringBuilder log, string when, double seconds = 3.0)
    {
        if (!panel.Available || panel.Interface == IntPtr.Zero)
        {
            return;
        }

        var getDesc1 = (delegate* unmanaged[Stdcall]<IntPtr, OutputDesc1*, int>)Slot(panel.Interface, SlotOutput6GetDesc1);

        int current;
        OutputDesc1 probe;
        getDesc1(panel.Interface, &probe);
        current = probe.ColorSpace;

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var changes = new List<string>();
        var started = current;

        while (watch.Elapsed.TotalSeconds < seconds)
        {
            Thread.Sleep(100);

            if (getDesc1(panel.Interface, &probe) < 0)
            {
                break;
            }

            if (probe.ColorSpace != current)
            {
                changes.Add($"{watch.Elapsed.TotalMilliseconds / 1000.0:F1}s: {current} -> {probe.ColorSpace}");
                current = probe.ColorSpace;
            }
        }

        log.AppendLine(changes.Count == 0
            ? $"- Colour space of the output {when}: **{panel.ColorSpaceName(started)}**, unchanged over "
                + $"{seconds:F0} s of polling."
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
