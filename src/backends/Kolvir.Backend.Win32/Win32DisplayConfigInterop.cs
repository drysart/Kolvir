using System.Runtime.InteropServices;

namespace Kolvir.Backend.Win32;

/// <summary>
/// The slice of the display configuration API the capability query needs: active display paths,
/// their GDI device names, and the SDR white level Windows puts on a path.
/// </summary>
/// <remarks>
/// <para>
/// This is a second, independent view of the displays. DXGI enumerates outputs on adapters and calls
/// them <c>\\.\DISPLAY1</c>; the display configuration API enumerates sources and targets and calls the
/// same display by the same GDI name. The two are joined by that name, because the display path's SDR
/// white level is only reachable through the display configuration API and the luminance descriptor
/// is only reachable through DXGI.
/// </para>
/// <para>
/// The structures are declared field for field from <c>wingdi.h</c>. The types matter:
/// <c>LUID</c> is two four-byte halves, a <c>BOOL</c> is four bytes, and <c>DISPLAYCONFIG_MODE_INFO</c>
/// is 64 bytes because its union's largest member is a 48-byte <c>DISPLAYCONFIG_TARGET_MODE</c>; the
/// array is filled by <c>QueryDisplayConfig</c> and a struct that is even four bytes short makes that
/// call write past the end of it. The query only reads the path array, but that array's neighbours are
/// this one.
/// </para>
/// </remarks>
internal static unsafe class DisplayConfig
{
    /// <summary><c>QDC_ONLY_ACTIVE_PATHS</c>: the paths that are driving a display now.</summary>
    internal const uint QdcOnlyActivePaths = 0x2;

    /// <summary><c>DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME</c>.</summary>
    internal const uint DeviceInfoTypeGetSourceName = 1;

    /// <summary><c>DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL</c>.</summary>
    internal const uint DeviceInfoTypeGetSdrWhiteLevel = 11;

    /// <summary>
    /// The SDR white level the display configuration API reports is in units of 1/1000 of 80 nits, so
    /// 1000 means 80 nits and 2550 means 204 nits. The scale is applied in
    /// <see cref="TryGetSdrWhiteLevelNits"/>.
    /// </summary>
    internal const double SdrWhiteLevelNitPerUnit = 80.0 / 1000.0;

    /// <summary><c>LUID</c>: two four-byte halves. The low half is a <c>DWORD</c>, not eight bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    /// <summary><c>DISPLAYCONFIG_DEVICE_INFO_HEADER</c>: the request every device-info call begins with.</summary>
    /// <remarks>
    /// <c>Size</c> is the size of the whole request structure, not of this header, and must be set on
    /// every call; the API rejects a request whose declared size is wrong.
    /// </remarks>
    [StructLayout(LayoutKind.Sequential)]
    internal struct DeviceInfoHeader
    {
        public uint Type;
        public uint Size;
        public Luid AdapterId;
        public uint Id;
    }

    /// <summary><c>DISPLAYCONFIG_PATH_SOURCE_INFO</c>.</summary>
    /// <remarks>
    /// The third field is a union of <c>modeInfoIdx</c> and a bitfield pair; it is four bytes either
    /// way, so the numeric member represents it.
    /// </remarks>
    [StructLayout(LayoutKind.Sequential)]
    internal struct PathSourceInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint StatusFlags;
    }

    /// <summary><c>DISPLAYCONFIG_RATIONAL</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Rational
    {
        public uint Numerator;
        public uint Denominator;
    }

    /// <summary><c>DISPLAYCONFIG_PATH_TARGET_INFO</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct PathTargetInfo
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeInfoIdx;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public Rational RefreshRate;
        public uint ScanLineOrdering;
        public int TargetAvailable;
        public uint StatusFlags;
    }

    /// <summary><c>DISPLAYCONFIG_PATH_INFO</c>: one source driving one target.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct PathInfo
    {
        public PathSourceInfo SourceInfo;
        public PathTargetInfo TargetInfo;
        public uint Flags;
    }

    /// <summary><c>DISPLAYCONFIG_2DREGION</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct TwoDimensionalRegion
    {
        public uint Cx;
        public uint Cy;
    }

    /// <summary><c>DISPLAYCONFIG_VIDEO_SIGNAL_INFO</c>: the timing part of a target mode.</summary>
    /// <remarks>
    /// <c>VideoStandard</c> is a union of a plain <c>UINT</c> and a bitfield; four bytes either way.
    /// </remarks>
    [StructLayout(LayoutKind.Sequential)]
    internal struct VideoSignalInfo
    {
        public ulong PixelRate;
        public Rational HSyncFreq;
        public Rational VSyncFreq;
        public TwoDimensionalRegion ActiveSize;
        public TwoDimensionalRegion TotalSize;
        public uint VideoStandard;
        public uint ScanLineOrdering;
    }

    /// <summary><c>DISPLAYCONFIG_TARGET_MODE</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct TargetMode
    {
        public VideoSignalInfo SignalInfo;
    }

    /// <summary>
    /// <c>DISPLAYCONFIG_MODE_INFO</c>: a source mode, target mode or desktop image.
    /// </summary>
    /// <remarks>
    /// The header is named; the union is represented by its largest member
    /// (<see cref="TargetMode"/>, 48 bytes), which gives the structure its 64-byte size and correct
    /// alignment. Nothing here reads the union - it is storage <c>QueryDisplayConfig</c> fills.
    /// </remarks>
    [StructLayout(LayoutKind.Sequential)]
    internal struct ModeInfo
    {
        public uint InfoType;
        public uint Id;
        public Luid AdapterId;
        public TargetMode TargetMode;
    }

    /// <summary>
    /// <c>DISPLAYCONFIG_SOURCE_DEVICE_NAME</c>: the GDI name (<c>\\.\DISPLAY1</c>) of a path's source.
    /// </summary>
    /// <remarks>
    /// <c>ViewGdiDeviceName</c> is <c>WCHAR[CCHDEVICENAME]</c>, 32 characters, and C#'s <c>char</c> is
    /// two bytes, so the fixed buffer is 64 bytes and the structure is 84.
    /// </remarks>
    [StructLayout(LayoutKind.Sequential)]
    internal struct SourceDeviceName
    {
        public DeviceInfoHeader Header;
        public fixed char ViewGdiDeviceName[32];
    }

    /// <summary><c>DISPLAYCONFIG_SDR_WHITE_LEVEL</c>: where Windows puts SDR white on this path.</summary>
    /// <remarks>
    /// <c>SDRWhiteLevel</c> is in units of 1/1000 of 80 nits; see
    /// <see cref="SdrWhiteLevelNitPerUnit"/>.
    /// </remarks>
    [StructLayout(LayoutKind.Sequential)]
    internal struct SdrWhiteLevelInfo
    {
        public DeviceInfoHeader Header;
        public uint SdrWhiteLevel;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(
        uint flags,
        out uint numPathArrayElements,
        out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] PathInfo[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] ModeInfo[] modeInfoArray,
        IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(DeviceInfoHeader* requestPacket);

    /// <summary>
    /// Reads the SDR white level Windows reports for the display path whose GDI name is
    /// <paramref name="gdiDeviceName"/>.
    /// </summary>
    /// <param name="gdiDeviceName">A name such as <c>\\.\DISPLAY1</c>.</param>
    /// <returns>
    /// The white level in nits, or null when the path is absent, the call fails, or the API reports no
    /// level.
    /// </returns>
    /// <remarks>
    /// Failure is null on purpose: there is no defensible default, and a fallback such as 80 or 203
    /// would be indistinguishable downstream from a measurement.
    /// </remarks>
    internal static double? TryGetSdrWhiteLevelNits(string gdiDeviceName)
    {
        if (string.IsNullOrEmpty(gdiDeviceName) || !TryGetActivePaths(out var paths))
        {
            return null;
        }

        for (var index = 0; index < paths.Length; index++)
        {
            ref var path = ref paths[index];

            SourceDeviceName source = default;
            source.Header.Type = DeviceInfoTypeGetSourceName;
            source.Header.Size = (uint)sizeof(SourceDeviceName);
            source.Header.AdapterId = path.SourceInfo.AdapterId;
            source.Header.Id = path.SourceInfo.Id;

            if (DisplayConfigGetDeviceInfo(&source.Header) != 0
                || !NameMatches(source.ViewGdiDeviceName, 32, gdiDeviceName))
            {
                continue;
            }

            SdrWhiteLevelInfo white = default;
            white.Header.Type = DeviceInfoTypeGetSdrWhiteLevel;
            white.Header.Size = (uint)sizeof(SdrWhiteLevelInfo);
            white.Header.AdapterId = path.TargetInfo.AdapterId;
            white.Header.Id = path.TargetInfo.Id;

            if (DisplayConfigGetDeviceInfo(&white.Header) != 0)
            {
                return null;
            }

            // Zero is the API's "no level to report" rather than a measurement; returning it as a
            // white level would make every multiple downstream divide by zero.
            return white.SdrWhiteLevel == 0
                ? null
                : white.SdrWhiteLevel * SdrWhiteLevelNitPerUnit;
        }

        return null;
    }

    /// <summary>
    /// Reads the active display paths, retrying once because the list may grow between the sizing
    /// call and the filling call.
    /// </summary>
    private static bool TryGetActivePaths(out PathInfo[] paths)
    {
        paths = [];

        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount) != 0
                || pathCount == 0)
            {
                return false;
            }

            var buffer = new PathInfo[pathCount];
            var modes = new ModeInfo[modeCount];

            if (QueryDisplayConfig(
                    QdcOnlyActivePaths,
                    ref pathCount,
                    buffer,
                    ref modeCount,
                    modes,
                    IntPtr.Zero) != 0)
            {
                continue;
            }

            if (pathCount < buffer.Length)
            {
                Array.Resize(ref buffer, (int)pathCount);
            }

            paths = buffer;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Reads a null-terminated fixed character buffer into a managed string.
    /// </summary>
    /// <param name="text">The buffer, which the caller keeps alive for the call.</param>
    /// <param name="capacity">How many characters the buffer holds.</param>
    /// <returns>The text before the first null, or an empty string.</returns>
    internal static string ReadFixedString(char* text, int capacity)
    {
        var length = 0;

        while (length < capacity && text[length] != '\0')
        {
            length++;
        }

        return length == 0 ? string.Empty : new string(text, 0, length);
    }

    /// <summary>Whether a null-terminated fixed character buffer holds <paramref name="name"/>.</summary>
    /// <param name="text">The buffer.</param>
    /// <param name="capacity">How many characters the buffer holds.</param>
    /// <param name="name">The name to compare, case-insensitively.</param>
    /// <returns>True when the buffer's text is the name.</returns>
    internal static bool NameMatches(char* text, int capacity, string name)
    {
        var length = 0;

        while (length < capacity && text[length] != '\0')
        {
            length++;
        }

        if (length != name.Length)
        {
            return false;
        }

        return new ReadOnlySpan<char>(text, length).Equals(name.AsSpan(), StringComparison.OrdinalIgnoreCase);
    }
}
