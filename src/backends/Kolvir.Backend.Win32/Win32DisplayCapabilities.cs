using System.Runtime.InteropServices;

namespace Kolvir.Backend.Win32;

/// <summary>
/// Answers what the display a window is on reports about itself, by enumerating every adapter and
/// every output and reading the capability from the adapter that owns that output.
/// </summary>
/// <remarks>
/// <para>
/// <b>The device's adapter is not the one to ask.</b> A D3D12 device may be created on an adapter
/// instance that enumerates no outputs at all while every display lives on a different instance of the
/// same GPU. This was measured: the device adapter reported no outputs while the displays were on a
/// sibling LUID. The query therefore starts from a fresh DXGI factory, walks every adapter, and takes
/// the output whose device name and desktop rectangle match the window's monitor. Nothing here
/// consults the surface's adapter.
/// </para>
/// <para>
/// <b>Everything acquired is released, including on failure paths.</b> The factory, each adapter,
/// each output, the <c>IDXGIOutput6</c> and the <c>IDXGISwapChain4</c> are all released in
/// <c>finally</c> blocks. The one pointer that is not released is the swap chain the caller passes:
/// it belongs to the surface and is borrowed for the question.
/// </para>
/// <para>
/// <b>Unknown, not a guess.</b> A missing display, a missing DXGI, an output that does not answer and
/// an SDR white level Windows will not report all become unknown sections. No constant peak, no
/// default white and no "SDR only" inference is substituted.
/// </para>
/// <para>
/// <b>Not EDID.</b> The peak is never read from EDID. On the measured machines Windows stored only the
/// 128-byte base block where a CTA-861 HDR extension would be needed, and the monitors that did parse
/// advertised figures that contradict <c>GetDesc1</c>. EDID is deliberately absent from this file.
/// </para>
/// </remarks>
internal static unsafe class Win32DisplayCapabilities
{
    /// <summary>How many adapters are walked before the enumeration is called exhausted.</summary>
    private const uint MaxAdapters = 16;

    /// <summary>How many outputs per adapter are walked. Every machine measured had one or two.</summary>
    private const uint MaxOutputs = 16;

    /// <summary>
    /// The colour spaces the present query asks about, in the order the record names them: 0
    /// (<c>RGB_FULL_G22_NONE_P709</c>, sRGB), 1 (<c>RGB_FULL_G10_NONE_P709</c>, scRGB) and 12
    /// (<c>RGB_FULL_G2084_NONE_P2020</c>, HDR10 PQ).
    /// </summary>
    /// <remarks>
    /// One list, so the query cannot drift from the numbers and a test can pin them by name. Note
    /// that scRGB is 1; 10 is <c>YCBCR_STUDIO_G22_LEFT_P2020</c>, a video format an RGB desktop
    /// chain does not present. The spike asked 10 in place of scRGB, read its refusal as "scRGB is
    /// unsupported", and never made the real scRGB query.
    /// </remarks>
    internal static ReadOnlySpan<int> PresentColorSpaces =>
    [
        D3D12.ColorSpaceRgbFullG22NoneP709,
        D3D12.ColorSpaceRgbFullG10NoneP709,
        D3D12.ColorSpaceRgbFullG2084NoneP2020,
    ];

    /// <summary>
    /// The GDI name of the display a window is on, so a report can say which one a move came from and
    /// which one it arrived on.
    /// </summary>
    /// <param name="hwnd">The window whose monitor to name, or zero.</param>
    /// <returns>A name such as <c>\\.\DISPLAY1</c>, or <c>unknown</c> when it cannot be read.</returns>
    internal static string MonitorName(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return "unknown";
        }

        IntPtr monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MonitorDefaultToNearest);

        if (monitor == IntPtr.Zero)
        {
            return "unknown";
        }

        var info = new NativeMethods.MONITORINFOEX
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFOEX>(),
        };

        return NativeMethods.GetMonitorInfoExW(monitor, ref info) && !string.IsNullOrEmpty(info.szDevice)
            ? info.szDevice
            : "unknown";
    }

    /// <summary>
    /// Reads the capabilities of the display <paramref name="hwnd"/> is on.
    /// </summary>
    /// <param name="hwnd">The window whose monitor to describe. Zero reports unknown.</param>
    /// <param name="swapChain">
    /// The window's DXGI swap chain, or zero when it has none. Borrowed, not owned: only a swap chain
    /// can answer present colour-space support, so a window on the GL or Vulkan tier reports those
    /// three answers as unknown while still describing its luminance.
    /// </param>
    /// <returns>The report, or <see cref="DisplayCapabilities.Unknown"/>.</returns>
    internal static DisplayCapabilities Query(IntPtr hwnd, IntPtr swapChain)
    {
        if (hwnd == IntPtr.Zero)
        {
            return DisplayCapabilities.Unknown;
        }

        IntPtr monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MonitorDefaultToNearest);

        if (monitor == IntPtr.Zero)
        {
            return DisplayCapabilities.Unknown;
        }

        var info = new NativeMethods.MONITORINFOEX
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFOEX>(),
        };

        if (!NativeMethods.GetMonitorInfoExW(monitor, ref info) || string.IsNullOrEmpty(info.szDevice))
        {
            return DisplayCapabilities.Unknown;
        }

        return Query(info.szDevice, info.rcMonitor, swapChain);
    }

    /// <summary>
    /// Reads the capabilities of the output named <paramref name="displayName"/> and holding the
    /// centre of <paramref name="displayRect"/>.
    /// </summary>
    /// <param name="displayName">A GDI display name such as <c>\\.\DISPLAY1</c>.</param>
    /// <param name="displayRect">The monitor's rectangle in desktop coordinates.</param>
    /// <param name="swapChain">The window's DXGI swap chain, or zero.</param>
    /// <returns>The report, or <see cref="DisplayCapabilities.Unknown"/>.</returns>
    internal static DisplayCapabilities Query(
        string displayName,
        NativeMethods.RECT displayRect,
        IntPtr swapChain)
    {
        if (string.IsNullOrEmpty(displayName) || !D3D12.IsAvailable)
        {
            return DisplayCapabilities.Unknown;
        }

        IntPtr factory = D3D12.CreateFactory1(out _);

        if (factory == IntPtr.Zero)
        {
            return DisplayCapabilities.Unknown;
        }

        try
        {
            for (uint adapterIndex = 0; adapterIndex < MaxAdapters; adapterIndex++)
            {
                IntPtr adapter = D3D12.EnumAdapters1(factory, adapterIndex);

                if (adapter == IntPtr.Zero)
                {
                    break;
                }

                try
                {
                    for (uint outputIndex = 0; outputIndex < MaxOutputs; outputIndex++)
                    {
                        IntPtr output = D3D12.EnumOutputs(adapter, outputIndex);

                        if (output == IntPtr.Zero)
                        {
                            break;
                        }

                        try
                        {
                            if (!D3D12.GetOutputDesc(output, out var description))
                            {
                                continue;
                            }

                            string outputName = DisplayConfig.ReadFixedString(description.DeviceName, 32);
                            var outputRect = new D3D12.RECT
                            {
                                Left = description.Left,
                                Top = description.Top,
                                Right = description.Right,
                                Bottom = description.Bottom,
                            };

                            if (!MatchesOutput(
                                    outputName,
                                    description.AttachedToDesktop != 0,
                                    outputRect,
                                    displayName,
                                    displayRect))
                            {
                                continue;
                            }

                            var (luminance, color) = ReadDescription(output);

                            return new DisplayCapabilities(
                                ReadPresentSupport(swapChain),
                                luminance,
                                color,
                                DisplayConfig.TryGetSdrWhiteLevelNits(displayName));
                        }
                        finally
                        {
                            D3D12.Release(ref output);
                        }
                    }
                }
                finally
                {
                    D3D12.Release(ref adapter);
                }
            }
        }
        finally
        {
            D3D12.Release(ref factory);
        }

        return DisplayCapabilities.Unknown;
    }

    /// <summary>
    /// Whether an enumerated output is the display being asked about: same device name, attached to
    /// the desktop, and holding the centre of the monitor rectangle.
    /// </summary>
    /// <param name="outputName">The output's <c>DXGI_OUTPUT_DESC.DeviceName</c>.</param>
    /// <param name="attachedToDesktop">Whether the output is attached.</param>
    /// <param name="outputRect">The output's desktop rectangle.</param>
    /// <param name="displayName">The display name being matched.</param>
    /// <param name="displayRect">The monitor's desktop rectangle.</param>
    /// <returns>True when the output is that display.</returns>
    /// <remarks>
    /// The name is the identity and the rectangle is the confirmation. Both are used because an
    /// enumeration can be stale: a name that has not caught up with a rearranged desktop would
    /// otherwise describe the wrong output, and the rectangle is what DXGI itself says the output
    /// occupies. An empty display rectangle - a caller that only has a name - falls back to the name.
    /// Pure, so it can be pinned without a display.
    /// </remarks>
    internal static bool MatchesOutput(
        string outputName,
        bool attachedToDesktop,
        in D3D12.RECT outputRect,
        string displayName,
        in NativeMethods.RECT displayRect)
    {
        if (!attachedToDesktop
            || !string.Equals(outputName, displayName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (displayRect.Right <= displayRect.Left || displayRect.Bottom <= displayRect.Top)
        {
            return true;
        }

        int x = displayRect.Left + ((displayRect.Right - displayRect.Left) / 2);
        int y = displayRect.Top + ((displayRect.Bottom - displayRect.Top) / 2);

        return x >= outputRect.Left && x < outputRect.Right
            && y >= outputRect.Top && y < outputRect.Bottom;
    }

    private static (DisplayLuminance Luminance, DisplayColorDescription Color) ReadDescription(
        IntPtr output)
    {
        IntPtr output6 = D3D12.QueryInterface(output, D3D12.Output6Interface);

        if (output6 == IntPtr.Zero)
        {
            return (DisplayLuminance.Unknown, DisplayColorDescription.Unknown);
        }

        try
        {
            return D3D12.GetOutputDesc1(output6, out var description)
                ? (ReadLuminance(description), ReadColor(description))
                : (DisplayLuminance.Unknown, DisplayColorDescription.Unknown);
        }
        finally
        {
            D3D12.Release(ref output6);
        }
    }

    private static DisplayLuminance ReadLuminance(D3D12.DxgiOutputDesc1 description)
    {
        float min = description.MinLuminance;
        float max = description.MaxLuminance;
        float maxFullFrame = description.MaxFullFrameLuminance;

        // A driver that reports NaN or a negative figure has not reported a luminance. The whole
        // section is unknown rather than partly populated, because a tone map must never combine a
        // real peak with a fabricated minimum.
        // A peak of zero is not a measurement either: the output descriptor uses it to mean that no
        // luminance was provided, and a tone map fitted to it would advertise a ceiling of nothing. A
        // min of zero is real - black is zero nits - so only the peak is checked this way.
        if (!float.IsFinite(min) || min < 0
            || !float.IsFinite(max) || max <= 0
            || !float.IsFinite(maxFullFrame) || maxFullFrame < 0)
        {
            return DisplayLuminance.Unknown;
        }

        return new DisplayLuminance(min, max, maxFullFrame);
    }

    private static DisplayColorDescription ReadColor(D3D12.DxgiOutputDesc1 description) =>
        new(
            description.BitsPerColor == 0 ? null : (int)description.BitsPerColor,
            (DisplayColorSpace)description.ColorSpace,
            new DisplayChromaticity(description.RedPrimary[0], description.RedPrimary[1]),
            new DisplayChromaticity(description.GreenPrimary[0], description.GreenPrimary[1]),
            new DisplayChromaticity(description.BluePrimary[0], description.BluePrimary[1]),
            new DisplayChromaticity(description.WhitePoint[0], description.WhitePoint[1]));

    private static PresentColorSpaceSupport ReadPresentSupport(IntPtr swapChain)
    {
        if (swapChain == IntPtr.Zero)
        {
            return PresentColorSpaceSupport.Unknown;
        }

        // The chain this toolkit creates is an IDXGISwapChain3; CheckColorSpaceSupport is inherited
        // by IDXGISwapChain4, so the newer interface is asked for rather than the call being made
        // through an interface that might be an older object.
        IntPtr chain4 = D3D12.QueryInterface(swapChain, D3D12.SwapChain4Interface);

        if (chain4 == IntPtr.Zero)
        {
            return PresentColorSpaceSupport.Unknown;
        }

        try
        {
            var spaces = PresentColorSpaces;

            return new PresentColorSpaceSupport(
                ReadSupport(chain4, spaces[0]),
                ReadSupport(chain4, spaces[1]),
                ReadSupport(chain4, spaces[2]));
        }
        finally
        {
            D3D12.Release(ref chain4);
        }
    }

    private static ColorSpaceSupport ReadSupport(IntPtr swapChain, int colorSpace)
    {
        if (D3D12.CheckColorSpaceSupport(swapChain, colorSpace, out uint support) != 0)
        {
            return ColorSpaceSupport.Unknown;
        }

        return (support & D3D12.SwapChainColorSpaceSupportPresent) != 0
            ? ColorSpaceSupport.Supported
            : ColorSpaceSupport.Unsupported;
    }
}
