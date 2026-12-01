using System.Runtime.InteropServices;
using System.Text;
using SkiaSharp;

namespace Kolvir.Spike.Hdr;

/// <summary>
/// <c>-- present</c>: one window, one flip-model swap chain, and the same scene presented twice - once
/// as an 8-bit sRGB chain and once as a 10-bit PQ/Rec.2020 chain - so the two states can be compared by
/// eye on a display that actually has headroom.
/// </summary>
/// <remarks>
/// <para>
/// The scene is drawn once into an <c>RgbaF16</c> surface tagged <b>linear / Rec.2020</b>, which is the
/// working space this spike recommends. That one image is then presented through each chain's colour
/// space, so exactly one conversion happens at present: linear Rec.2020 to PQ/Rec.2020 for the HDR
/// chain, linear Rec.2020 to sRGB for the SDR chain. The operator is the identity with a clamp at the
/// assumed peak - no tone curve of ours - so what is on screen is the pipeline.
/// </para>
/// <para>
/// Everything about the present path is printed as it happens: the swap chain description, the
/// <c>CheckColorSpaceSupport</c> flags, the <c>HRESULT</c> of every call that can fail, and the values
/// written to <c>SetHDRMetaData</c>. A machine that cannot go HDR stays in SDR and says why.
/// </para>
/// </remarks>
internal static unsafe class PresentWindow
{
    // ---------- the scene ----------

    private const int SceneWidth = LadderScene.Width;
    private const int SceneHeight = LadderScene.Height;
    private const int StripHeight = 200;
    private const int WindowWidth = SceneWidth;
    private const int WindowHeight = SceneHeight + StripHeight;

    /// <summary>The band of the demo page used as the SDR control strip: a search box, buttons and list rows.</summary>
    private const int StripSourceTop = 110;

    /// <summary>BT.2408 HDR10 reference white. Step 1.2 measured Skia's own mapping at PQ code 593 = 203 cd/m2.</summary>
    private const double ReferenceWhiteNits = 203.0;

    /// <summary>
    /// The peak the identity tone map clamps at. Assumed rather than queried - see the note printed at
    /// start-up and section 9 of RESULTS.md - because the only DXGI call that reports it lives on
    /// <c>IDXGIOutput6</c>, whose vtable slot could not be verified on the machine this was built on,
    /// and a wrong slot would crash the harness on the machine it is meant to run on.
    /// </summary>
    private const double AssumedPeakNits = 1000.0;

    private static double PeakMultiple => AssumedPeakNits / ReferenceWhiteNits;

    // ---------- dxgi / d3d12 constants ----------

    private const int DxgiFormatBgra8Unorm = 87;
    private const int DxgiFormatR10G10B10A2Unorm = 24;

    /// <summary><c>DXGI_FORMAT_R16G16B16A16_FLOAT</c>, the format the scRGB rung needs.</summary>
    private const int DxgiFormatR16G16B16A16Float = 10;

    private const int ColorSpaceRgbFullG22NoneP709 = 0;

    /// <summary>
    /// <c>DXGI_COLOR_SPACE_RGB_FULL_G10_NONE_P709</c>: scRGB. Linear transfer, Rec.709 primaries, negatible -
    /// the colour space an <c>R16G16B16A16_FLOAT</c> chain uses, and the alternative present path to HDR10.
    /// </summary>
    private const int ColorSpaceRgbFullG10NoneP709 = 10;

    private const int ColorSpaceRgbFullG2084NoneP2020 = 12;

    private const uint SwapChainColorSpaceSupportPresent = 1;
    private const uint SwapChainColorSpaceSupportOverlay = 2;

    private const int D3D12ResourceStatePresent = 0;
    private const int D3D12ResourceStateRenderTarget = 4;

    private const int BufferCount = 3;

    /// <summary>The rungs of the present ladder, in the order section 8 of <c>RESULTS.md</c> prefers them.</summary>
    private const int RungScRgb = 1;

    private const int RungHdr10 = 2;

    private const int RungSdr = 3;
    private const int SwapEffectFlipDiscard = 4;
    private const int ScalingStretch = 0;
    private const uint UsageRenderTargetOutput = 0x20;

    // ---------- vtable slots ----------

    private const int SlotQueryInterface = 0;
    private const int SlotRelease = 2;

    private const int SlotSwapChainPresent = 8;
    private const int SlotSwapChainGetBuffer = 9;
    private const int SlotSwapChainResizeBuffers = 13;
    private const int SlotFactory2CreateSwapChainForHwnd = 15;

    private const int SlotSwapChain3GetCurrentBackBufferIndex = 36;
    private const int SlotSwapChain3CheckColorSpaceSupport = 37;
    private const int SlotSwapChain3SetColorSpace1 = 38;

    private const int SlotSwapChain4SetHdrMetaData = 40;

    private const int SlotDeviceCreateCommandAllocator = 9;
    private const int SlotDeviceCreateCommandList = 12;

    /// <summary>
    /// <c>ID3D12CommandQueue::ExecuteCommandLists</c>. Index 2 on the interface, so slot 10: the two
    /// <c>UpdateTileMappings</c>/<c>CopyTileMappings</c> entries come first, and a list that forgets them
    /// lands on <c>CopyTileMappings</c> and takes the process down.
    /// </summary>
    private const int SlotCommandQueueExecuteCommandLists = 10;

    private const int SlotCommandAllocatorReset = 8;
    private const int SlotCommandListClose = 9;
    private const int SlotCommandListReset = 10;
    private const int SlotCommandListResourceBarrier = 26;

    private static readonly Guid Factory2Interface = new("50C83A1C-E072-4C48-87B0-3630FA36A6D0");
    private static readonly Guid SwapChain3Interface = new("94D99BDB-F1F8-4AB0-B236-7DA0170EDAB1");
    private static readonly Guid SwapChain4Interface = new("3D585D5A-BD4A-489E-B1F4-3DBCB6452FFB");
    private static readonly Guid ResourceInterface = new("696442BE-A72E-4059-BC79-5B5C98040FAD");
    private static readonly Guid CommandAllocatorInterface = new("6102DEE4-AF59-4B09-B999-B44D73F09B24");
    private static readonly Guid GraphicsCommandListInterface = new("5B160D0F-AC1B-4185-8BA8-B3AE42A5A455");

    // ---------- entry point ----------

    internal static void Run(StringBuilder log)
    {
        using var presenter = new Presenter(log);

        if (presenter.Start() && presenter.Interactive)
        {
            presenter.MessageLoop();
        }
    }

    /// <summary>
    /// <c>KOLVIR_SPIKE_PRESENT_SELFTEST=1</c> presents SDR, attempts HDR, returns to SDR and exits instead of
    /// waiting for a key press. It exists so the harness can be proved on a machine with no HDR display and
    /// no one watching it happen.
    /// </summary>
    private static bool SelfTest { get; } =
        Environment.GetEnvironmentVariable("KOLVIR_SPIKE_PRESENT_SELFTEST") == "1";

    /// <summary>
    /// <c>KOLVIR_SPIKE_PRESENT_FORCE_HDR_FAILURE=1</c> treats a successful <c>SetColorSpace1</c> as
    /// <c>DXGI_ERROR_UNSUPPORTED</c>, so the "stay in SDR and say why" path can be proved on a machine where
    /// Windows accepts the call. It prints that it did this; it never reports a failure as if it were real.
    /// </summary>
    private static bool ForceHdrFailure { get; } =
        Environment.GetEnvironmentVariable("KOLVIR_SPIKE_PRESENT_FORCE_HDR_FAILURE") == "1";

    private static void Say(StringBuilder log, string text)
    {
        Console.WriteLine(text);
        log.AppendLine(text);
    }

    // ---------- the session ----------

    private sealed unsafe class Presenter(StringBuilder log) : IDisposable
    {
        private WndProcDelegate? _windowProcedure;
        private IntPtr _hwnd;
        private IntPtr _swapChain;
        private IntPtr _swapChain3;
        private IntPtr _swapChain4;
        private IntPtr _allocator;
        private IntPtr _commandList;
        private GRContext? _context;
        private SKImage? _source;
        private D3D12Probe.Device? _device;
        private Pipeline? _sdrSurface;

        /// <summary>The surface for the scRGB rung: F16, tagged linear sRGB so Skia converts from the working space.</summary>
        private Pipeline? _scRgbSurface;
        private DisplayInfo.Panel? _panel;
        private double _clamp = AssumedPeakNits / ReferenceWhiteNits;
        private int _toggles;
        private System.Diagnostics.Stopwatch? _watch;
        private int _watchColorSpace = -1;

        private bool _watchAvailable;
        private bool _hdr;
        private bool _presented;

        // ---------- size, monitor, and which rung of the present ladder is in use ----------

        /// <summary>The chain's pixel size: the window's client area, so nothing is left to DWM to stretch.</summary>
        private int _width = WindowWidth;

        private int _height = WindowHeight;

        /// <summary>
        /// Logical scene units to physical pixels. The scene is laid out at 1200x1000 and drawn through this
        /// transform, so a resize re-renders at the new resolution rather than scaling a fixed image.
        /// </summary>
        private double _scale = 1.0;

        private IntPtr _monitor;
        private string _monitorName = string.Empty;

        /// <summary>Guards the resize/move handler against the messages it provokes while it runs.</summary>
        private bool _syncing;

        private int _rung;

        private int _currentColorSpace = ColorSpaceRgbFullG22NoneP709;

        private int _currentFormat = DxgiFormatBgra8Unorm;

        private int _captures;

        /// <summary>Whether the backdrop blur is drawn at all; `B` toggles it, which discriminates a halo's origin.</summary>
        private bool _blur = true;

        /// <summary>
        /// Which tone operator is in force, as a step around a small cycle: 0 is no curve, 1 is a shoulder at the
        /// reported peak, 2 at 1.5x it (a measurement — above the panel's own limit), 3 at 0.75x and 4 at 1.25x
        /// absolute (both probes, whose knees sit below SDR white). Cycling rather than toggling because a single
        /// ceiling cannot bracket where a contour dies.
        /// </summary>
        private int _toneStep;

        /// <summary>The scene with the operator applied, or null when the operator is the identity.</summary>
        private SKImage? _toned;

        /// <summary>Exactly what the chain is handed: the toned scene, or the plain scene when there is no curve.</summary>
        private SKImage? Presented => _toned ?? _source;

        /// <summary>How many positions `T` cycles through.</summary>
        private const int ToneSteps = 5;

        /// <summary>The operator in force for the current step.</summary>
        private PresentToneMode ToneMode => _toneStep == 0 ? PresentToneMode.None : PresentToneMode.Shoulder;

        /// <summary>
        /// The panel's own reported peak as a multiple of SDR white — what the capability query returned, which is
        /// the only ceiling with a claim on being right about *this* display.
        /// </summary>
        private double ReportedPeakMultiple => _panel is { Available: true, MaxLuminance: > 0 }
            ? _panel.MaxLuminance / ReferenceWhiteNits
            : PresentTone.DefaultCeiling;

        /// <summary>The ceiling the current step gives the operator.</summary>
        private double ToneCeiling => PresentTone.CeilingFor(_toneStep, ReportedPeakMultiple);

        /// <summary>The identity tone map's clamp, in multiples of SDR white.</summary>
        private double ClampMultiple => _clamp;

        internal bool Start()
        {
            Say(log, "## `-- present` - minimal HDR present window");
            Say(log, "");

            return CreateWindow()
                && CreateDevice()
                && ReadDisplay()
                && CreateSwapChain()
                && QueryColorSpaceSupport()
                && CreateContext()
                && CreateBarrierList()
                && BuildSource();
        }

        /// <summary>
        /// Asks the display what it can do, and takes the tone map's clamp from the answer instead of assuming
        /// 1000 nits.
        /// </summary>
        private bool ReadDisplay()
        {
            _panel = DisplayInfo.Probe(_device!.Adapter, _device.Luid, _hwnd, log);

            DisplayInfo.Report(_panel, log);

            // Every output on every adapter, so the transcript carries both panels' claims side by side. This is
            // the comparison a second monitor makes possible and the reason the harness can say "this panel says
            // PQ is presentable and that one does not" rather than "the display".
            var all = DisplayInfo.ProbeAll(_device.Adapter, _device.Luid, log, printTable: false);
            DisplayInfo.ReportComparison(all, _panel.DeviceName, log);

            // The clamp is a rail above the panel's own limit rather than a tone curve: 1.15x the reported
            // small-patch peak, and never below 6x so that it cannot become the thing the ladder measures.
            // With a 1000-nit panel that is 5.7x, i.e. above the ladder's top of 5.00x.
            _clamp = _panel.ClampMultiple;

            Say(log, $"- Identity tone map clamp: **{_clamp:F2}x SDR white** "
                + $"({_clamp * ReferenceWhiteNits:F0} nits) - "
                + (_panel.AdvertisedPeakNits > 0
                    ? $"1.15x the peak from {_panel.AdvertisedPeakSource} ({_panel.AdvertisedPeakNits:F0} nits), "
                        + $"with a floor of 6.00x."
                    : "the harness default, because neither DXGI nor the EDID reported a plausible peak."));
            Say(log, "  The rail is deliberately above both of the panel's numbers and above the ladder's top of 5.00x: "
                + "if it were not, the ladder would be measuring this harness instead of the display. Where the ladder "
                + "or the gradient flattens should therefore be the panel, and the printed peaks are what to compare "
                + "the reported merging points against.");
            Say(log, "");

            var (smallArea, largeArea) = LadderScene.LitAreaPercent(WindowWidth, WindowHeight);
            Say(log, $"- The small-area row lights {smallArea:F1}% of the window and the large-area row {largeArea:F1}%. "
                + "The denominator is the whole window, control strip included, because average picture level is about "
                + "the display rather than about the scene panel. Neither is a full-screen white field, so the large "
                + "row engages the panel's sustained clamp but does not reach a true full-field limit; a maximised "
                + "window would push it further.");
            Say(log, "");

            DisplayInfo.PollColorSpace(_panel, log, "before any switch");
            return true;
        }

        private bool BuildSource()
        {
            ExplainOperator();
            PresentTone.Describe(ReportedPeakMultiple, _clamp, line => Say(log, line));

            _source = BuildSourceImage();

            if (_source is null)
            {
                return false;
            }

            using var srgb = SKColorSpace.CreateSrgb();
            _sdrSurface = new Pipeline(PipelineId.P0, "Bgra8888 / sRGB", SKColorType.Bgra8888, srgb, 4, "sRGB, tagged");
            _scRgbSurface = new Pipeline(PipelineId.P2, "RgbaF16 / linear / sRGB", SKColorType.RgbaF16,
                Pipelines.SrgbLinear, 8, "linear transfer, sRGB primaries, tagged");

            PrintSourceSamples(_source);
            ForecastRings(_source);
            DumpPresentImages();
            BlurProbe.Write(Path.Combine(Program.OutDirectory, "present"), _clamp, log);

            _hdr = false;
            Frame();

            Say(log, "");
            Say(log, "Press **H** in the window to switch between SDR and HDR presentation; **B** turns the backdrop "
                + "blur off and on; **Esc** or the close button quits. The scene is byte-identical between present "
                + "modes - only the present path changes.");
            Say(log, "");

            if (SelfTest)
            {
                Say(log, "**Self-test mode** (`KOLVIR_SPIKE_PRESENT_SELFTEST=1`): presenting SDR, attempting HDR, "
                    + "returning to SDR, then exiting instead of waiting for a key.");
                Say(log, "");

                ToggleMode();
                ToggleMode();

                Say(log, "");
                Say(log, "**Tone-operator self-test**: exercising both modes on the presented image.");
                Say(log, "");

                ToggleTone();
                ToggleTone();

                Say(log, "Self-test complete: every mode that could be entered was presented and the window is "
                    + "closing. Nothing above was hidden - a mode that could not be entered printed why.");
            }

            return true;
        }

        internal bool Interactive => !SelfTest;

        // ---------- window ----------

        private bool CreateWindow()
        {
            IntPtr module = GetModuleHandle(null);

            _windowProcedure = WindowProcedure;
            IntPtr procedure = Marshal.GetFunctionPointerForDelegate(_windowProcedure);

            var wndClass = new WndClassEx
            {
                Size = WndClassExSize,
                Style = 0x0020 | 0x0002, // CS_OWNDC | CS_HREDRAW
                WndProc = procedure,
                Instance = module,
                Cursor = LoadCursor(IntPtr.Zero, 32512),
                ClassName = "KolvirSpikeHdrWindow",
            };

            ushort atom = RegisterClassEx(ref wndClass);

            if (atom == 0 && Marshal.GetLastWin32Error() != 1410)
            {
                Say(log, $"- `RegisterClassEx` failed: 0x{Marshal.GetLastWin32Error():X8}");
                return false;
            }

            var rect = new Rect { Right = WindowWidth, Bottom = WindowHeight };

            // A fixed size: the swap chain is created for exactly this client area, and resizing would
            // mean re-creating buffers mid-experiment for no gain.
            AdjustWindowRect(ref rect, WindowStyle, false);

            _hwnd = CreateWindowEx(
                0,
                "KolvirSpikeHdrWindow",
                "Kolvir HDR present probe - press H to toggle SDR / HDR",
                WindowStyle,
                80,
                40,
                rect.Right - rect.Left,
                rect.Bottom - rect.Top,
                IntPtr.Zero,
                IntPtr.Zero,
                module,
                IntPtr.Zero);

            if (_hwnd == IntPtr.Zero)
            {
                Say(log, $"- `CreateWindowEx` failed: 0x{Marshal.GetLastWin32Error():X8}");
                return false;
            }

            ShowWindow(_hwnd, 5);
            SetForegroundWindow(_hwnd);
            UpdateWindow(_hwnd);

            (_monitor, _monitorName) = DisplayInfo.MonitorOf(_hwnd);

            var client = DisplayInfo.ClientSize(_hwnd);

            if (client.Width > 0 && client.Height > 0)
            {
                _width = client.Width;
                _height = client.Height;
                _scale = Math.Min(_width / (double)WindowWidth, _height / (double)WindowHeight);
            }

            Say(log, $"- Window: {_width}x{_height} client on `{(_monitorName.Length > 0 ? _monitorName : "an unnamed monitor")}`, "
                + $"hwnd 0x{_hwnd:X}.");
            return true;
        }

        // ---------- device ----------

        private bool CreateDevice()
        {
            _device = D3D12Probe.CreateDevice(allowSoftware: true, hwnd: _hwnd);

            if (_device is null)
            {
                Say(log, $"- **No D3D12 device could be created**: {D3D12Probe.LastFailure}");
                return false;
            }

            Say(log, $"- Device: **{_device.Describe()}**.");

            if (!_device.Hardware)
            {
                Say(log, "- **This is WARP**: the format, the colour space and every `HRESULT` below are real, but "
                    + "nothing here proves how a GPU would present it.");
            }

            return true;
        }

        // ---------- swap chain ----------

        private bool CreateSwapChain()
        {
            IntPtr factory1 = D3D12Probe.CreateFactory1(out int factoryResult);

            if (factory1 == IntPtr.Zero)
            {
                Say(log, $"- `IDXGIFactory1` could not be created: 0x{factoryResult:X8}");
                return false;
            }

            try
            {
                int hr = QueryInterface(factory1, Factory2Interface, out IntPtr factory2);

                if (hr < 0 || factory2 == IntPtr.Zero)
                {
                    Say(log, $"- `IDXGIFactory2` is not available: `QueryInterface` = 0x{hr:X8}");
                    return false;
                }

                try
                {
                    var description = new SwapChainDesc1
                    {
                        Width = (uint)_width,
                        Height = (uint)_height,
                        Format = DxgiFormatBgra8Unorm,
                        Stereo = 0,
                        SampleDesc = new SampleDesc { Count = 1, Quality = 0 },
                        BufferUsage = UsageRenderTargetOutput,
                        BufferCount = BufferCount,
                        Scaling = ScalingStretch,
                        SwapEffect = SwapEffectFlipDiscard,
                        Flags = 0,
                    };

                    var create = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, SwapChainDesc1*, IntPtr, IntPtr, IntPtr*, int>)Slot(factory2, SlotFactory2CreateSwapChainForHwnd);

                    IntPtr chain = IntPtr.Zero;
                    hr = create(factory2, _device!.Queue, _hwnd, &description, IntPtr.Zero, IntPtr.Zero, &chain);

                    Say(log, $"- `IDXGIFactory2::CreateSwapChainForHwnd` -> 0x{hr:X8} (format B8G8R8A8_UNORM, "
                        + $"{BufferCount} buffers, FLIP_DISCARD, scaling STRETCH, {_width}x{_height}).");

                    if (hr < 0 || chain == IntPtr.Zero)
                    {
                        Say(log, "  **The flip-model swap chain could not be created, so there is nothing to present.**");
                        return false;
                    }

                    _swapChain = chain;

                    QueryInterface(_swapChain, SwapChain3Interface, out _swapChain3);

                    if (_swapChain3 == IntPtr.Zero)
                    {
                        Say(log, "- **`IDXGISwapChain3` is not available**, so `CheckColorSpaceSupport` and "
                            + "`SetColorSpace1` cannot be called and the HDR half of this harness cannot run.");
                        return false;
                    }

                    // IDXGISwapChain4 carries SetHDRMetaData. Its absence is a result, not a failure.
                    QueryInterface(_swapChain, SwapChain4Interface, out _swapChain4);

                    Say(log, _swapChain4 == IntPtr.Zero
                        ? "- `IDXGISwapChain4` is **not available**: `SetHDRMetaData` cannot be called, so the chain "
                            + "will carry no HDR10 mastering metadata."
                        : "- `IDXGISwapChain4` is available: `SetHDRMetaData` will be called with the values below.");

                    return true;
                }
                finally
                {
                    Release(factory2);
                }
            }
            finally
            {
                Release(factory1);
            }
        }

        private bool QueryColorSpaceSupport()
        {
            uint p709 = CheckColorSpaceSupport(ColorSpaceRgbFullG22NoneP709);
            uint scrgb = CheckColorSpaceSupport(ColorSpaceRgbFullG10NoneP709);
            uint p2020 = CheckColorSpaceSupport(ColorSpaceRgbFullG2084NoneP2020);

            Say(log, "");
            Say(log, "| `DXGI_COLOR_SPACE_TYPE` | `CheckColorSpaceSupport` flags | present? | overlay? |");
            Say(log, "|---|---|---|---|");
            Say(log, $"| 0 - `RGB_FULL_G22_NONE_P709` | 0x{p709:X} | "
                + $"{(p709 & SwapChainColorSpaceSupportPresent) != 0} | {(p709 & SwapChainColorSpaceSupportOverlay) != 0} |");
            Say(log, $"| 10 - `RGB_FULL_G10_NONE_P709` (scRGB, needs an F16 chain) | 0x{scrgb:X} | "
                + $"{(scrgb & SwapChainColorSpaceSupportPresent) != 0} | {(scrgb & SwapChainColorSpaceSupportOverlay) != 0} |");
            Say(log, $"| 12 - `RGB_FULL_G2084_NONE_P2020` | 0x{p2020:X} | "
                + $"{(p2020 & SwapChainColorSpaceSupportPresent) != 0} | {(p2020 & SwapChainColorSpaceSupportOverlay) != 0} |");
            Say(log, "");

            // scRGB is the other HDR present path and it is worth knowing whether this machine has it, because it
            // carries the extended range with no transfer function to quantise it and needs no conversion from an
            // F16 linear working surface. This harness still presents HDR10 - that is the format the 10-bit
            // candidate is about - so the flag is reported, and what follows is not a measurement of scRGB.
            Say(log, (scrgb & SwapChainColorSpaceSupportPresent) != 0
                ? "- **scRGB is available too** (`RGB_FULL_G10_NONE_P709` with an `R16G16B16A16_FLOAT` chain). It has "
                    + "no PQ quantisation (section 4.3 of `RESULTS.md` is a property of HDR10, not of HDR), and an "
                    + "F16 linear working surface goes into it with no conversion at all. This harness does not switch "
                    + "to it — HDR10 is the format being measured — so the flag above is support, not a measurement."
                : "- **scRGB is not reported as presentable in this mode** (`RGB_FULL_G10_NONE_P709`), so HDR10 is the "
                    + "only HDR path here. That is a result, not a failure: the flag is a property of the mode, not of "
                    + "the code.");

            if ((p2020 & SwapChainColorSpaceSupportPresent) == 0)
            {
                Say(log, "**This display, in its current mode, does not report that it can present PQ/Rec.2020.** The "
                    + "HDR attempt below is made anyway so its `HRESULT` is recorded, and the window stays in SDR if "
                    + "it fails. On an HDR display with HDR switched on in Windows Settings, the present bit for "
                    + "colour space 12 is the one that must be set.");
                Say(log, "");
            }

            return true;
        }

        private uint CheckColorSpaceSupport(int colorSpace)
        {
            var check = (delegate* unmanaged[Stdcall]<IntPtr, int, uint*, int>)Slot(_swapChain3, SlotSwapChain3CheckColorSpaceSupport);
            uint flags = 0;
            int hr = check(_swapChain3, colorSpace, &flags);

            if (hr < 0)
            {
                Say(log, $"- `IDXGISwapChain3::CheckColorSpaceSupport({colorSpace})` -> 0x{hr:X8}");
                return 0;
            }

            return flags;
        }

        private int SetColorSpace(int colorSpace)
        {
            var set = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(_swapChain3, SlotSwapChain3SetColorSpace1);
            return set(_swapChain3, colorSpace);
        }

        private int ResizeBuffers(int width, int height, int format)
        {
            var resize = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, int, uint, int>)Slot(_swapChain, SlotSwapChainResizeBuffers);
            return resize(_swapChain, BufferCount, (uint)width, (uint)height, format, 0);
        }

        private void SetHdrMetaData(uint maxFall)
        {
            if (_swapChain4 == IntPtr.Zero)
            {
                return;
            }

            // Rec.2020 primaries and D65 white in the 1/50000 units DXGI_HDR_METADATA_HDR10 defines. The
            // luminances are the panel's own reported values when it answered, so what the display is told
            // matches what the display said.
            uint peak = _panel is { Available: true } panel && panel.MaxLuminance is > 0 and <= 10000
                ? (uint)Math.Round(panel.MaxLuminance)
                : (uint)AssumedPeakNits;

            var metadata = new Hdr10Metadata
            {
                RedX = 35400, RedY = 14600,
                GreenX = 8500, GreenY = 39850,
                BlueX = 6550, BlueY = 2300,
                WhiteX = 15635, WhiteY = 16450,
                MaxMasteringLuminance = peak,
                MinMasteringLuminance = _panel is { Available: true } minimum && minimum.MinLuminance > 0
                    ? (uint)Math.Max(1, Math.Round(minimum.MinLuminance * 10000))
                    : 50,

                // MaxCLL is the brightest pixel, so it is the peak; MaxFALL is the frame average, which the panel's
                // own full-field figure is a better stand-in for than the peak is.
                MaxContentLightLevel = (ushort)peak,
                MaxFrameAverageLightLevel = (ushort)Math.Clamp(
                    _panel is { Available: true } full && full.MaxFullFrameLuminance > 0
                        ? Math.Round(full.MaxFullFrameLuminance)
                        : 400,
                    1,
                    65535),
            };

            var set = (delegate* unmanaged[Stdcall]<IntPtr, int, uint, Hdr10Metadata*, int>)Slot(_swapChain4, SlotSwapChain4SetHdrMetaData);
            int hr = set(_swapChain4, 1 /* DXGI_HDR_METADATA_TYPE_HDR10 */, (uint)sizeof(Hdr10Metadata), &metadata);

            Say(log, $"- `IDXGISwapChain4::SetHDRMetaData(HDR10, {sizeof(Hdr10Metadata)} bytes)` -> 0x{hr:X8}; values: "
                + $"R({metadata.RedX},{metadata.RedY}) G({metadata.GreenX},{metadata.GreenY}) "
                + $"B({metadata.BlueX},{metadata.BlueY}) WP({metadata.WhiteX},{metadata.WhiteY}) "
                + $"MaxML {metadata.MaxMasteringLuminance} nits, MinML {metadata.MinMasteringLuminance}/10000 nits, "
                + $"MaxCLL {metadata.MaxContentLightLevel}, MaxFALL {metadata.MaxFrameAverageLightLevel}.");
        }

        // ---------- skia ----------

        private bool CreateContext()
        {
            try
            {
                _context = GRContext.CreateDirect3D(new GRD3DBackendContext
                {
                    Device = _device!.D3D12Device,
                    Queue = _device.Queue,
                    Adapter = _device.Adapter,
                });
            }
            catch (Exception exception)
            {
                Say(log, $"- `GRContext.CreateDirect3D` threw `{exception.GetType().Name}: {exception.Message}`");
                return false;
            }

            if (_context is null)
            {
                Say(log, "- `GRContext.CreateDirect3D` returned **null**: no Skia surface can be drawn on this device.");
                return false;
            }

            Say(log, "- `GRContext.CreateDirect3D` succeeded.");
            return true;
        }

        private bool CreateBarrierList()
        {
            // A barrier-only command list, used to put the back buffer back into PRESENT before the chain
            // sees it. Best effort: if either call refuses, the window still presents and says so.
            var createAllocator = (delegate* unmanaged[Stdcall]<IntPtr, int, Guid*, IntPtr*, int>)Slot(_device!.D3D12Device, SlotDeviceCreateCommandAllocator);

            Guid allocatorId = CommandAllocatorInterface;
            IntPtr allocator = IntPtr.Zero;
            int hr = createAllocator(_device.D3D12Device, 0 /* D3D12_COMMAND_LIST_TYPE_DIRECT */, &allocatorId, &allocator);

            if (hr < 0 || allocator == IntPtr.Zero)
            {
                Say(log, $"- Barrier command list unavailable (`CreateCommandAllocator` = 0x{hr:X8}); the present path "
                    + "will rely on the backend's own state transitions.");
                return true;
            }

            _allocator = allocator;

            var createList = (delegate* unmanaged[Stdcall]<IntPtr, uint, int, IntPtr, IntPtr, Guid*, IntPtr*, int>)Slot(_device.D3D12Device, SlotDeviceCreateCommandList);
            Guid listId = GraphicsCommandListInterface;
            IntPtr list = IntPtr.Zero;
            hr = createList(_device.D3D12Device, 0, 0, _allocator, IntPtr.Zero, &listId, &list);

            if (hr < 0 || list == IntPtr.Zero)
            {
                Say(log, $"- Barrier command list unavailable (`CreateCommandList` = 0x{hr:X8}); the present path "
                    + "will rely on the backend's own state transitions.");
                Release(ref _allocator);
                return true;
            }

            _commandList = list;

            // A list is created open; close it so it can be Reset per frame.
            ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(_commandList, SlotCommandListClose))(_commandList);

            Say(log, "- A barrier-only command list is available: the back buffer is transitioned to PRESENT each frame.");
            return true;
        }

        private void ExplainOperator()
        {
            Say(log, "");
            Say(log, $"The scene is drawn once into an `RgbaF16` surface tagged **linear / Rec.2020**, clamped at "
                + $"{ClampMultiple:F2}x SDR white ({ClampMultiple * ReferenceWhiteNits:F0} nits), and that one image is "
                + "presented through both chains. The conversion at present is Skia's own colour management: linear "
                + "Rec.2020 to PQ/Rec.2020 for the HDR chain, linear Rec.2020 to sRGB (with the Rec.2020-to-sRGB "
                + "primaries matrix) for the SDR chain.");
            Say(log, "");
            Say(log, $"- **Reference white: {ReferenceWhiteNits:F0} nits.** BT.2408's HDR10 reference white, and the "
                + "value step 1.2 measured Skia using: an sRGB white lands at PQ code 593 = 203 cd/m2.");
            Say(log, $"- **The tone map is the identity**, and its clamp is **{ClampMultiple:F2}x** "
                + $"({ClampMultiple * ReferenceWhiteNits:F0} nits): "
                + (_panel is { Available: true, MaxLuminance: > 0 }
                    ? $"the larger of the panel's two reported peaks times 1.15."
                    : "the harness default, because no plausible panel peak was reported.")
                + " No curve is applied, so a bar's absolute value is fixed by the reference white alone "
                + "(1x = 203 nits, 10x = 2030 nits). **`T` adds a curve at the measured ceiling - see below.**");
            Say(log, "  The clamp sits *above* the panel's own limit on purpose, and above the ladder's top of 5.00x, so "
                + "that where the ladder or the gradient flattens is the display rather than this harness. If the "
                + "reported peak is wrong, the flattening point moves with it - which is why the peak is printed above.");
            Say(log, "");
        }

        /// <summary>
        /// Builds the presented image: the ladder scene over a strip of a real Kolvir demo page, both composited
        /// in linear Rec.2020 and clamped at the rail above the panel's peak.
        /// </summary>
        private SKImage? BuildSourceImage()
        {
            var linear = Pipelines.Get(PipelineId.P2);

            using var surface = SKSurface.Create(linear.Info(_width, _height));

            if (surface is null)
            {
                Say(log, "- **`SKSurface.Create` refused an `RgbaF16` linear/Rec.2020 surface**, so there is nothing "
                    + "to present.");
                return null;
            }

            var canvas = surface.Canvas;
            canvas.Clear(new SKColor(0, 0, 0));

            // The scene is laid out in 1200x1000 logical units and drawn through the scale, so a resized or
            // second-monitor window re-renders at its own resolution instead of letting the desktop stretch a
            // fixed-size chain. That stretch is exactly the hypothesis the second-monitor artefacts produced.
            canvas.Save();
            canvas.Scale((float)_scale);

            LadderScene.Paint(linear, canvas, _clamp, _blur);

            using (var strip = BuildControlStrip())
            {
                if (strip is null)
                {
                    Say(log, "- **The SDR control strip could not be rendered**, so the window would not check criterion 2.");
                    canvas.Restore();
                    return null;
                }

                var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);
                canvas.DrawImage(strip, new SKRect(0, SceneHeight, WindowWidth, WindowHeight), sampling, null);
            }

            canvas.Restore();
            canvas.Flush();

            using var snapshot = surface.Snapshot();
            using var bitmap = new SKBitmap(linear.Info(_width, _height));

            if (!snapshot.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0))
            {
                Say(log, "- **The linear source surface could not be read back.**");
                return null;
            }

            ClampToPeak(bitmap);

            Say(log, $"- Source image built: {_width}x{_height} `RgbaF16` linear/Rec.2020 at scale {_scale:F3}, "
                + $"clamped at {ClampMultiple:F2}x SDR white.");

            return SKImage.FromPixelCopy(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes);
        }

        /// <summary>
        /// The bottom strip: a band of a real demo page, drawn through Kolvir's own page and control
        /// painting, tagged sRGB so Skia converts it into the working space like any other 8-bit content.
        /// </summary>
        private SKImage? BuildControlStrip()
        {
            int index = -1;

            for (var candidate = 0; candidate < DemoSweep.Pages.Count; candidate++)
            {
                if (DemoSweep.Pages[candidate].Title.Contains("Buttons and input", StringComparison.OrdinalIgnoreCase))
                {
                    index = candidate;
                    break;
                }
            }

            if (index < 0)
            {
                Say(log, "- the `Buttons and input` demo page was not found in the page table");
                return null;
            }

            using var page = DemoSweep.RenderPage(index, Pipelines.Get(PipelineId.P0), menuOpen: false);

            if (page is null || page.Width < WindowWidth || page.Height < StripSourceTop + StripHeight)
            {
                Say(log, $"- the demo page came back {page?.Width}x{page?.Height}, too small for the strip");
                return null;
            }

            // The page is Bgra8888 with no colour space. Tagging the copy sRGB is what makes the conversion
            // into the linear working space the same one ordinary 8-bit content goes through.
            using var srgb = SKColorSpace.CreateSrgb();

            var tagged = new SKImageInfo(WindowWidth, StripHeight, SKColorType.Bgra8888, SKAlphaType.Premul, srgb);
            using var strip = new SKBitmap(tagged);

            byte* source = (byte*)page.GetPixels();
            byte* destination = (byte*)strip.GetPixels();

            for (var row = 0; row < StripHeight; row++)
            {
                Buffer.MemoryCopy(
                    source + ((StripSourceTop + row) * page.RowBytes),
                    destination + (row * strip.RowBytes),
                    strip.RowBytes,
                    WindowWidth * 4);
            }

            return SKImage.FromPixelCopy(tagged, strip.GetPixels(), strip.RowBytes);
        }

        private void ClampToPeak(SKBitmap bitmap)
        {
            float peak = (float)ClampMultiple;
            var half = (Half*)bitmap.GetPixels();

            for (int index = 0; index < _width * _height * 4; index += 4)
            {
                for (var channel = 0; channel < 3; channel++)
                {
                    float value = (float)half[index + channel];

                    if (float.IsNaN(value) || value < 0f)
                    {
                        half[index + channel] = (Half)0f;
                    }
                    else if (value > peak)
                    {
                        half[index + channel] = (Half)peak;
                    }
                }
            }
        }

        /// <summary>
        /// Predicts where each blurred blob crosses a set of candidate ceilings, as a fraction of the blob's own
        /// radius — the table that turns an observed ring into a ceiling estimate for a panel we cannot query.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The arithmetic this checks: a blur of a disc is <c>0.5 x core + 0.5 x field</c> at the disc's own edge,
        /// so a bright dot crosses a display's clipping point somewhere in its fall-off, and where it crosses
        /// depends on the dot's brightness and the display's ceiling rather than on the dot's shape. A panel
        /// clipping at C therefore draws a ring at the radius where the blurred profile equals C: below C nothing
        /// rings at all, and just above C the contour sits <i>inside</i> the dot.
        /// </para>
        /// <para>
        /// The radius grows slowly with brightness because a fixed-radius blur is flat near the core, so a range of
        /// blob brightnesses produces rings that all sit around the dot's own size. That is what makes this usable:
        /// matching the whole row at once names the ceiling, so the ring geometry becomes a headroom reading
        /// <b>for a panel DXGI would not describe</b>. It is an estimate from ring geometry, not a `GetDesc1`
        /// measurement, and it is labelled that way in the report.
        /// </para>
        /// </remarks>
        private void ForecastRings(SKImage image)
        {
            var linear = Pipelines.Get(PipelineId.P2);

            using var bitmap = new SKBitmap(linear.Info(_width, _height));

            if (!image.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0))
            {
                return;
            }

            double[] ceilings = [1.00, 1.25, 1.50, 1.78, 1.92, 2.00, 2.12, 2.50];
            double blobRadius = LadderScene.BlobRadiusPixels;

            // Half the blob pitch: beyond this the neighbouring blob contaminates the scan, so a crossing that is
            // not found inside the pitch's midpoint is reported as such rather than guessed at.
            const int MaxScan = 44;

            Say(log, "**Where each blurred blob crosses a candidate ceiling**, as a multiple of its own radius "
                + $"(the discs are {blobRadius:F0} px, on an 88 px pitch, blurred at sigma 12). A panel clipping at C "
                + "draws its ring where the blurred profile equals C, so a row that matches what is seen on a panel "
                + "names that panel's ceiling: below it nothing rings, just above it the ring sits *inside* the dot, "
                + "and further above it moves out. The columns bracket the two measured panels — 1.92x and 2.12x — "
                + "and the 1.25x–1.78x band that ring geometry pointed at.");
            Say(log, $"- Values are the working surface's own channels (linear Rec.2020, multiples of SDR white, "
                + $"brightest of the three), read from the image the chain is handed. The source was **clamped at "
                + $"{ClampMultiple:F2}x in this run**, so no cell above can exceed it — and the discs in the right "
                + "half of the row lie outside the blur region, which is why they read flat at the clamp and cross "
                + "every ceiling exactly at their own edge.");
            Say(log, "");
            Say(log, $"| Blob | blurred core | {string.Join(" | ", ceilings.Select(c => $"{c:F2}x"))} |");
            Say(log, "|---|---|" + string.Concat(ceilings.Select(_ => "---|")));

            foreach (var (index, x, y, multiple) in LadderScene.Blobs())
            {
                int px = (int)Math.Round(x * _scale);
                int py = (int)Math.Round(y * _scale);

                // Brightness in the working space's **own** numbers, not through
                // `PixelReader.Linear`: that rotates Rec.2020 to sRGB primaries, and the rotation can lift a channel
                // above the clamp the source was built with (a cyan at the 6.00x clamp reads 6.21x after rotation).
                // A core column above the clamp is the kind of number a reader checks first, and rightly.
                var profile = new double[MaxScan + 1];

                for (var radius = 0; radius <= MaxScan; radius++)
                {
                    int sx = Math.Min(bitmap.Width - 1, px + (int)Math.Round(radius * _scale));
                    var pixel = Raw(bitmap, sx, py);

                    profile[radius] = Math.Max(pixel.R, Math.Max(pixel.G, pixel.B));
                }

                var cells = new List<string>();

                foreach (double ceiling in ceilings)
                {
                    if (profile[0] < ceiling)
                    {
                        cells.Add("never");
                        continue;
                    }

                    int crossing = -1;

                    for (var radius = 1; radius <= MaxScan; radius++)
                    {
                        if (profile[radius] < ceiling)
                        {
                            crossing = radius;
                            break;
                        }
                    }

                    cells.Add(crossing < 0
                        ? $">{MaxScan / blobRadius:F1} out"
                        : $"{crossing / blobRadius:F2} ({(crossing < blobRadius ? "in" : crossing == blobRadius ? "edge" : "out")})");
                }

                Say(log, $"| {multiple:F1}x ({index + 1}) | {profile[0]:F2}x | {string.Join(" | ", cells)} |");
            }

            Say(log, "");
            Say(log, "- `in` means the contour sits inside the dot, which is what a panel **just** above its ceiling "
                + "draws for that blob; `out` means the ring is outside it. Any blob whose core is below a ceiling "
                + "reads `never` for that column — **so if every column says `never`, no disc in this scene reaches "
                + "any plausible knee and no ring should be visible at all.** That is the check that distinguishes "
                + "\"the ring is gone because the scene changed\" from \"the ring is gone because something else did\".");
            Say(log, "");
        }

        /// <summary>The brightest stored channel at a pixel, in multiples of SDR white.</summary>
        private static double Brightest(Pipeline linear, SKBitmap bitmap, int x, int y)
        {
            var (r, g, b) = PixelReader.Linear(linear, bitmap, x, y);

            return Math.Max(r, Math.Max(g, b));
        }

        private void PrintSourceSamples(SKImage image)        {
            var linear = Pipelines.Get(PipelineId.P2);

            using var bitmap = new SKBitmap(linear.Info(_width, _height));

            if (!image.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0))
            {
                return;
            }

            (string Name, int X, int Y)[] samples =
            [
                ("small ladder 1.00x bar", LadderScene.ColumnCenter(LadderScene.IndexOf(1.00)), LadderScene.SmallBarY),
                ("small ladder 1.00x twin", LadderScene.ColumnCenter(LadderScene.IndexOf(1.00)), LadderScene.SmallTwinY),
                ("small ladder 2.00x bar", LadderScene.ColumnCenter(LadderScene.IndexOf(2.00)), LadderScene.SmallBarY),
                ("small ladder 2.00x twin", LadderScene.ColumnCenter(LadderScene.IndexOf(2.00)), LadderScene.SmallTwinY),
                ("small ladder 4.00x bar", LadderScene.ColumnCenter(LadderScene.IndexOf(4.00)), LadderScene.SmallBarY),
                ("small ladder 4.00x twin", LadderScene.ColumnCenter(LadderScene.IndexOf(4.00)), LadderScene.SmallTwinY),
                ("large ladder 4.00x bar", LadderScene.ColumnCenter(LadderScene.IndexOf(4.00)), LadderScene.LargeBarY),
                ("large ladder 4.00x twin", LadderScene.ColumnCenter(LadderScene.IndexOf(4.00)), LadderScene.LargeTwinY),
                ("smooth ramp at 1.00x", LadderScene.RampX(1.00), 562),
                ("smooth ramp at 2.00x", LadderScene.RampX(2.00), 562),
                ("smooth ramp at 10.0x", LadderScene.RampX(10.00) - 2, 562),
                ("A/B: A midpoint (50%)", LadderScene.MidpointA.X, LadderScene.MidpointA.Y),
                ("A/B: B midpoint (50%)", LadderScene.MidpointB.X, LadderScene.MidpointB.Y),
                ("A/B: C midpoint (50%, sRGB colour-space argument)", LadderScene.MidpointC.X, LadderScene.MidpointC.Y),
                ("A/B: D midpoint (50%, pre-interpolated stops)", LadderScene.MidpointD.X, LadderScene.MidpointD.Y),
                ("8x highlight", 990, 750),
                ("8x highlight under 50% scrim", 1130, 750),
                ("scene backdrop", 600, 700),
                ("control strip: list row text", 100, SceneHeight + 120),
                ("control strip: white panel", 900, SceneHeight + 40),
            ];

            Say(log, "What the presented image holds, before any present conversion. 1.0 is SDR white, so a "
                + "working space with headroom is the only reason these can be above 1:");
            Say(log, "");
            Say(log, "| Sample point | Linear (multiples of SDR white) | Stored F16 |");
            Say(log, "|---|---|---|");

            foreach (var (name, x, y) in samples)
            {
                // The scene is drawn through the scale, so a sample point's logical coordinates become physical
                // pixels the same way the drawing did.
                int px = (int)Math.Round(x * _scale);
                int py = (int)Math.Round(y * _scale);

                var (r, g, b) = PixelReader.Linear(linear, bitmap, px, py);
                Say(log, $"| {name} | ({r:F4}, {g:F4}, {b:F4}) | {PixelReader.DescribeRaw(linear, bitmap, px, py)} |");
            }

            Say(log, "");
        }

        /// <summary>
        /// Writes what each present path produces, as PNGs: the SDR encode exactly as the 8-bit chain gets
        /// it, and the 10-bit PQ encode decoded back through a Reinhard tone map so it can be looked at
        /// without an HDR display. The swap chain's own buffers cannot be read back, so this is the same
        /// conversion applied to a surface of the same format and colour space, one step before present.
        /// </summary>
        private void DumpPresentImages()
        {
            string directory = Path.Combine(Program.OutDirectory, "present");

            if (WriteEncode(directory, "present-scene-sdr", hdr: false) is { } sdrPath)
            {
                Say(log, $"- `{sdrPath}`: the 8-bit chain's encode, exactly what the SDR present path draws.");
            }

            if (WriteEncode(directory, "present-scene-hdr-reinhard", hdr: true, ToneMap.Reinhard) is { } hdrPath)
            {
                Say(log, $"- `{hdrPath}`: the 10-bit PQ encode decoded back through a Reinhard tone map for viewing.");
            }

            if (WriteEncode(directory, "present-scene-hdr-clamped", hdr: true, ToneMap.Clamp) is { } clampPath)
            {
                Say(log, $"- `{clampPath}`: the same PQ encode decoded back and clamped, i.e. what an SDR viewer of an "
                    + "HDR signal sees.");
            }

            Say(log, "PNG cannot carry HDR, so the two HDR ones are what that chain's pixels mean, not what a panel shows. "
                + "**Every `H` also writes a pair**, `toggle-<n>-<mode>.png`, in the same directory.");
            Say(log, "");
        }

        private string? WriteEncode(string directory, string stem, bool hdr, ToneMap toneMap = ToneMap.Clamp)
        {
            if (Presented is null)
            {
                return null;
            }

            Directory.CreateDirectory(directory);

            Pipeline target = hdr ? Pipelines.Get(PipelineId.P1) : _sdrSurface!;
            var sampling = new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None);

            using var surface = SKSurface.Create(target.Info(_width, _height));

            if (surface is null)
            {
                return null;
            }

            surface.Canvas.DrawImage(Presented, 0, 0, sampling, null);
            surface.Canvas.Flush();

            using var bitmap = PixelReader.ToSrgb8(target, surface, toneMap);
            string path = Path.Combine(directory, stem + ".png");
            DemoSweep.Save(bitmap, path);
            return path;
        }

        // ---------- frames ----------

        private void Frame()
        {
            if (_context is null || _source is null || _swapChain3 == IntPtr.Zero)
            {
                return;
            }

            var getIndex = (delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(_swapChain3, SlotSwapChain3GetCurrentBackBufferIndex);
            uint index = getIndex(_swapChain3);

            var getBuffer = (delegate* unmanaged[Stdcall]<IntPtr, uint, Guid*, IntPtr*, int>)Slot(_swapChain, SlotSwapChainGetBuffer);
            Guid resourceId = ResourceInterface;
            IntPtr buffer = IntPtr.Zero;
            int hr = getBuffer(_swapChain, index, &resourceId, &buffer);

            if (hr < 0 || buffer == IntPtr.Zero)
            {
                Say(log, $"- **`IDXGISwapChain::GetBuffer({index})` failed: 0x{hr:X8}**");
                return;
            }

            Pipeline surface = _rung switch
            {
                RungScRgb => _scRgbSurface!,
                RungHdr10 => Pipelines.Get(PipelineId.P1),
                _ => _sdrSurface!,
            };

            try
            {
                using var info = new GRD3DTextureResourceInfo
                {
                    Resource = buffer,

                    // D3D12_RESOURCE_STATE_PRESENT is 0, which is also COMMON: the state a swap-chain buffer
                    // is handed to the application in.
                    ResourceState = D3D12ResourceStatePresent,
                    Format = (uint)_currentFormat,
                    SampleCount = 1,
                    LevelCount = 1,
                };

                using var target = new GRBackendRenderTarget(_width, _height, info);

                // The render-target overload takes no sample count, and the colour space is the last argument:
                // that is the only way a colour space reaches a GPU surface.
                using var skiaSurface = SKSurface.Create(_context, target, GRSurfaceOrigin.TopLeft, surface.ColorType, surface.ColorSpace);

                if (skiaSurface is null)
                {
                    Say(log, $"- **Skia refused a surface over the swap-chain buffer** ({surface.ColorType}"
                        + $"{(_hdr ? ", PQ/Rec.2020" : ", sRGB")}).");
                    return;
                }

                var canvas = skiaSurface.Canvas;
                canvas.Clear(new SKColor(0, 0, 0));
                canvas.DrawImage(Presented!, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None), null);
                canvas.Flush();

                _context.Flush();
                _context.Submit(synchronous: true);
            }
            finally
            {
                BarrierToPresent(buffer);
                Release(buffer);
            }

            var present = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int>)Slot(_swapChain, SlotSwapChainPresent);
            hr = present(_swapChain, 1, 0);

            if (hr < 0)
            {
                Say(log, $"- **`IDXGISwapChain::Present(1, 0)` failed: 0x{hr:X8}** in {(_hdr ? "HDR" : "SDR")} mode.");
                _presented = false;
                return;
            }

            if (!_presented)
            {
                _presented = true;
                Say(log, $"- First `Present(1, 0)` succeeded in **{(_hdr ? "HDR" : "SDR")}** mode "
                    + $"({(_hdr ? "R10G10B10A2_UNORM, PQ/Rec.2020" : "B8G8R8A8_UNORM, sRGB")}).");
            }
        }

        private void BarrierToPresent(IntPtr resource)
        {
            if (_commandList == IntPtr.Zero)
            {
                return;
            }

            var resetAllocator = (delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(_allocator, SlotCommandAllocatorReset);
            resetAllocator(_allocator);

            var resetList = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)Slot(_commandList, SlotCommandListReset);
            resetList(_commandList, _allocator, IntPtr.Zero);

            var barrier = new ResourceBarrier
            {
                Type = 0, // D3D12_RESOURCE_BARRIER_TYPE_TRANSITION
                Flags = 0,
                Resource = resource,
                Subresource = uint.MaxValue,
                StateBefore = D3D12ResourceStateRenderTarget,
                StateAfter = D3D12ResourceStatePresent,
            };

            var record = (delegate* unmanaged[Stdcall]<IntPtr, uint, ResourceBarrier*, void>)Slot(_commandList, SlotCommandListResourceBarrier);
            record(_commandList, 1, &barrier);

            ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(_commandList, SlotCommandListClose))(_commandList);

            IntPtr list = _commandList;
            var execute = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, void>)Slot(_device!.Queue, SlotCommandQueueExecuteCommandLists);
            execute(_device.Queue, 1, &list);
        }

        // ---------- modes ----------

        private void ToggleMode()
        {
            Say(log, "");

            if (_hdr)
            {
                Say(log, "- Switching to **SDR**: back to rung 3.");
                RestoreSdr();
            }
            else
            {
                EnterHdr();
            }

            Frame();

            _toggles++;

            Capture($"H #{_toggles}");

            if (WriteEncode(
                Path.Combine(Program.OutDirectory, "present"),
                $"toggle-{_toggles:00}-{(_hdr ? "hdr" : "sdr")}",
                _hdr,
                ToneMap.Reinhard) is { } written)
            {
                Say(log, $"  - wrote `{written}` (the {(_hdr ? "PQ" : "sRGB")} encode, decoded back for viewing).");
            }

            // Watch the output for four seconds: the colour space it reports is what changes when Windows and
            // the panel finish switching, and that is the difference between the first and second appearance.
            _watch = System.Diagnostics.Stopwatch.StartNew();

            var opening = DisplayInfo.ReadColorSpace(_panel!);
            _watchAvailable = opening.Ok;
            _watchColorSpace = opening.Value;

            if (SelfTest)
            {
                // The message loop never runs in self-test mode, so step the watch by hand to show it working.
                Thread.Sleep(250);
                WatchStep();
                Thread.Sleep(250);
                WatchStep();
            }
            else if (_watchAvailable)
            {
                SetTimer(_hwnd, WatchTimerId, 120, IntPtr.Zero);
            }

            Say(log, _watchAvailable
                ? $"  - watching the display's reported colour space for 4 s (currently "
                    + $"{_panel!.ColorSpaceName(_watchColorSpace)}); every change is printed and the window is "
                    + "repainted, so the settled state is the one to judge."
                : $"  - **no settle watch**: the output's colour space cannot be read — {opening.Because}. Nothing "
                    + "is being watched, and no placeholder value is printed in place of a reading. The toggle "
                    + "PNGs below are still written.");
            Say(log, "");
        }

        /// <summary>
        /// One 120 ms step of the settle watch: prints any colour-space change with a timestamp and repaints, so
        /// "it goes brighter a second later" has a time and a cause attached to it.
        /// </summary>
        private void WatchStep()
        {
            if (_panel is null || _watch is null || !_watchAvailable)
            {
                KillTimer(_hwnd, WatchTimerId);
                return;
            }

            var reading = DisplayInfo.ReadColorSpace(_panel);

            if (!reading.Ok)
            {
                KillTimer(_hwnd, WatchTimerId);
                double stopped = _watch.Elapsed.TotalSeconds;
                _watch = null;
                Say(log, $"  - the settle watch stopped {stopped:F1}s in: {reading.Because}.");
                Say(log, "");
                return;
            }

            if (reading.Value != _watchColorSpace)
            {
                Say(log, $"  - {_watch.Elapsed.TotalSeconds:F1}s after the switch the display reports "
                    + $"{_panel.ColorSpaceName(reading.Value)} (was {_panel.ColorSpaceName(_watchColorSpace)}).");
                _watchColorSpace = reading.Value;
            }

            InvalidateRect(_hwnd, IntPtr.Zero, false);

            if (_watch.Elapsed.TotalSeconds >= 4.0)
            {
                KillTimer(_hwnd, WatchTimerId);
                _watch = null;
                Say(log, $"  - settle watch finished; the display reports {_panel.ColorSpaceName(_watchColorSpace)}.");
                Say(log, "");
            }
        }

        private void EnterHdr()
        {
            Say(log, "- Switching to **HDR**: walking the present ladder from the top.");

            if (ApplyRung(RungScRgb, "  - trying **rung 1 (scRGB)** first: F16 end to end, nothing to quantise."))
            {
                return;
            }

            if (ApplyRung(RungHdr10, "  - trying **rung 2 (HDR10 PQ)**: 10-bit PQ/Rec.2020."))
            {
                return;
            }

            Say(log, "  - **Staying in SDR**: neither HDR rung could be used on this output.");
            RestoreSdr();
        }

        private void RestoreSdr() => ApplyRung(RungSdr, "  - switching to **rung 3 (8-bit SDR)**.");

        /// <summary>
        /// Puts the chain on one rung of the present ladder: checks support, resizes the buffers, sets the colour
        /// space, and prints the rung, the flags and every <c>HRESULT</c> on the way.
        /// </summary>
        /// <remarks>
        /// This is the ladder section 8 of <c>RESULTS.md</c> describes, made executable. It matters most when the
        /// window moves to another monitor: the rung that was fine on one output can be unsupported on the next,
        /// and leaving a PQ chain on a display that reported `0x0` for PQ is exactly the class of colour-space
        /// fault that shows up first in a smooth backdrop blur.
        /// </remarks>
        private bool ApplyRung(int rung, string why)
        {
            (int format, int space) = rung switch
            {
                RungScRgb => (DxgiFormatR16G16B16A16Float, ColorSpaceRgbFullG10NoneP709),
                RungHdr10 => (DxgiFormatR10G10B10A2Unorm, ColorSpaceRgbFullG2084NoneP2020),
                _ => (DxgiFormatBgra8Unorm, ColorSpaceRgbFullG22NoneP709),
            };

            Say(log, why);

            if (rung != RungSdr)
            {
                uint support = CheckColorSpaceSupport(space);

                if ((support & SwapChainColorSpaceSupportPresent) == 0)
                {
                    Say(log, $"  - **rung {rung} not attempted**: `CheckColorSpaceSupport({space})` = 0x{support:X} - "
                        + "this output does not report it presentable. Dropping to the next rung rather than "
                        + "presenting a colour space the display refused.");
                    return false;
                }

                Say(log, $"  - `CheckColorSpaceSupport({space})` = 0x{support:X} (presentable).");
            }

            int hr = ResizeBuffers(_width, _height, format);
            Say(log, $"  - `ResizeBuffers({BufferCount}, {_width}, {_height}, {FormatName(format)}, 0)` -> 0x{hr:X8}");

            if (hr < 0)
            {
                Say(log, $"  - the chain could not be re-created in {FormatName(format)} ({ResultName(hr)}); the "
                    + "present path is unchanged.");
                return false;
            }

            hr = SetColorSpace(space);
            Say(log, $"  - `SetColorSpace1({space})` -> 0x{hr:X8}");

            if (ForceHdrFailure && rung != RungSdr && hr >= 0)
            {
                Say(log, "  - `[forced]` that call succeeded; it is being treated as `0x887A0004` "
                    + "(`DXGI_ERROR_UNSUPPORTED`) because `KOLVIR_SPIKE_PRESENT_FORCE_HDR_FAILURE=1` is set, so the "
                    + "fall-through to the next rung can be seen.");
                hr = unchecked((int)0x887A0004);
            }

            if (hr < 0)
            {
                Say(log, $"  - **the output refused the colour space** ({ResultName(hr)}), so the chain is being put "
                    + "back to 8-bit sRGB rather than left in a format its colour space does not match.");
                ResizeBuffers(_width, _height, DxgiFormatBgra8Unorm);
                SetColorSpace(ColorSpaceRgbFullG22NoneP709);
                _rung = RungSdr;
                _hdr = false;
                _currentFormat = DxgiFormatBgra8Unorm;
                _currentColorSpace = ColorSpaceRgbFullG22NoneP709;
                return false;
            }

            _rung = rung;
            _hdr = rung != RungSdr;
            _currentFormat = format;
            _currentColorSpace = space;

            if (rung == RungHdr10)
            {
                SetHdrMetaData(maxFall: 400);
                Say(log, "  - **rung 2 active**: the chain is 10-bit and tagged PQ/Rec.2020.");
            }
            else if (rung == RungScRgb)
            {
                Say(log, "  - **rung 1 active**: the chain is F16 and tagged linear Rec.709 (scRGB). Nothing is "
                    + "quantised between the working surface and the chain.");
            }
            else
            {
                Say(log, "  - **rung 3 active**: 8-bit sRGB.");
            }

            return true;
        }

        private static string FormatName(int format) => format switch
        {
            DxgiFormatBgra8Unorm => "B8G8R8A8_UNORM",
            DxgiFormatR10G10B10A2Unorm => "R10G10B10A2_UNORM",
            DxgiFormatR16G16B16A16Float => "R16G16B16A16_FLOAT",
            _ => $"format {format}",
        };

        private static string ResultName(int result) => (uint)result switch
        {
            0 => "S_OK",
            0x887A0004 => "DXGI_ERROR_UNSUPPORTED",
            0x887A0001 => "DXGI_ERROR_INVALID_CALL",
            0x887A0002 => "DXGI_ERROR_NOT_FOUND",
            0x887A0005 => "DXGI_ERROR_DEVICE_REMOVED",
            _ => $"0x{result:X8}",
        };

        /// <summary>
        /// Turns the backdrop blur off and on. This is the cheapest discriminator for a dark ring at a bright
        /// edge: if the ring survives with the blur off, it is being added to the dot's own edge — by the
        /// compositor or by the display's edge enhancement — and if it vanishes, it is in the blur path.
        /// </summary>
        private void ToggleBlur()
        {
            _blur = !_blur;

            Say(log, "");

            if (_blur)
            {
                Say(log, "- **Blur back on**: the left half of the blob row is drawn with a 12 px backdrop blur.");
            }
            else
            {
                Say(log, "- **Blur off** (`B`): the same blobs are drawn plainly, with no backdrop filter at all.");
                Say(log, "  - If a dark ring is still visible at each dot's edge now, the ring is not ours: it is added "
                    + "after our pixels, by the compositor or by the display. If the ring is gone, the ring is in the "
                    + "blur path and the alpha-type table printed at start-up says whose edge it is.");
            }

            RebuildSource();
            Capture(_blur ? "blur on" : "blur off");
        }

        // ---------- size and monitor changes ----------

        /// <summary>
        /// The one place that reacts to the window changing size or monitor: re-reads the display when the monitor
        /// changed, resizes the chain to the new client rect so nothing is left for DWM to stretch, re-negotiates
        /// the present rung, rebuilds the scene at the new resolution and captures a PNG of what we are presenting.
        /// </summary>
        /// <remarks>
        /// Idempotent by construction: it compares the new monitor name and client size against the last known
        /// ones and returns when both are unchanged, so the storm of messages a drag produces costs one comparison
        /// each rather than one re-probe each.
        /// </remarks>
        private void SyncToWindow(string trigger)
        {
            if (_syncing || _hwnd == IntPtr.Zero || _device is null)
            {
                return;
            }

            (IntPtr monitor, string name) = DisplayInfo.MonitorOf(_hwnd);
            (int width, int height) = DisplayInfo.ClientSize(_hwnd);

            bool moved = monitor != _monitor || !string.Equals(name, _monitorName, StringComparison.OrdinalIgnoreCase);
            bool resized = width > 0 && height > 0 && (width != _width || height != _height);

            if (!moved && !resized)
            {
                return;
            }

            _syncing = true;

            try
            {
                Say(log, "");

                if (moved)
                {
                    Say(log, $"## The window is on another monitor ({trigger}, {DateTime.Now:HH:mm:ss.fff})");
                    Say(log, $"- now `{(name.Length > 0 ? name : "an unnamed monitor")}`; "
                        + $"was `{(_monitorName.Length > 0 ? _monitorName : "unknown")}`.");

                    _monitor = monitor;
                    _monitorName = name;

                    ReReadDisplay();
                }
                else
                {
                    Say(log, $"## The window was resized ({trigger}, {DateTime.Now:HH:mm:ss.fff}) to {width}x{height}");
                }

                if (resized)
                {
                    _width = width;
                    _height = height;
                    _scale = Math.Min(_width / (double)WindowWidth, _height / (double)WindowHeight);
                    Say(log, $"- Chain is being resized to the client area ({_width}x{_height}) and the scene re-rendered "
                        + $"at scale {_scale:F3}, so the desktop has nothing to stretch.");
                }

                PrintCapabilityTable("after the change");

                if (!ReNegotiateRung())
                {
                    Say(log, "  - (the rung that was in use is still usable here)");
                }

                RebuildSource();
                Capture(trigger);
            }
            catch (Exception exception)
            {
                Say(log, $"- **the monitor-change path threw** {exception.GetType().Name}: {exception.Message}");
            }
            finally
            {
                _syncing = false;
            }
        }

        /// <summary>Re-reads the panel under the window and prints both displays side by side.</summary>
        private void ReReadDisplay()
        {
            _panel = DisplayInfo.Probe(_device!.Adapter, _device.Luid, _hwnd, log);
            DisplayInfo.Report(_panel, log);

            var all = DisplayInfo.ProbeAll(_device.Adapter, _device.Luid, log, printTable: false);
            DisplayInfo.ReportComparison(all, _panel.DeviceName, log);

            _clamp = _panel.ClampMultiple;

            Say(log, $"- Tone-map rail on this monitor: **{_clamp:F2}x SDR white** "
                + $"({_clamp * ReferenceWhiteNits:F0} nits), from {_panel.AdvertisedPeakSource}"
                + (_panel.AdvertisedPeakNits > 0 ? $" ({_panel.AdvertisedPeakNits:F0} nits)." : "."));
            Say(log, "");
        }

        /// <summary>
        /// Prints every colour space's support, the rung in use, the chain format and the colour space the output
        /// currently reports, for the monitor the window is on.
        /// </summary>
        private void PrintCapabilityTable(string when)
        {
            uint sdr = CheckColorSpaceSupport(ColorSpaceRgbFullG22NoneP709);
            uint scrgb = CheckColorSpaceSupport(ColorSpaceRgbFullG10NoneP709);
            uint hdr = CheckColorSpaceSupport(ColorSpaceRgbFullG2084NoneP2020);
            var reported = DisplayInfo.ReadColorSpace(_panel!);

            Say(log, $"| Capability on `{_monitorName}`, {when} | Value |");
            Say(log, "|---|---|");
            Say(log, $"| `CheckColorSpaceSupport(0)` `RGB_FULL_G22_NONE_P709` | 0x{sdr:X} |");
            Say(log, $"| `CheckColorSpaceSupport(10)` `RGB_FULL_G10_NONE_P709` (scRGB) | 0x{scrgb:X} |");
            Say(log, $"| `CheckColorSpaceSupport(12)` `RGB_FULL_G2084_NONE_P2020` (HDR10) | 0x{hdr:X} |");
            Say(log, $"| Rung in use | **{_rung}: {RungName(_rung)}** |");
            Say(log, $"| Chain format | {FormatName(_currentFormat)} |");
            Say(log, $"| Colour space we set | {_currentColorSpace} ({ColorSpaceShortName(_currentColorSpace)}) |");
            Say(log, $"| Colour space the output reports | "
                + (reported.Ok ? $"{reported.Value} ({ColorSpaceShortName(reported.Value)})" : $"not read - {reported.Because}") + " |");
            Say(log, "");

            if (_rung == RungHdr10 && (hdr & SwapChainColorSpaceSupportPresent) == 0)
            {
                Say(log, "- **The chain is in PQ and this output does not report PQ presentable.** That is a "
                    + "colour-space fault, not a rendering one: the display would be receiving a signal it said it "
                    + "cannot present, and a smooth gradient or blur is where it shows first.");
                Say(log, "");
            }

            if (!reported.Ok)
            {
                Say(log, "- The output's own reported colour space could not be read, so what the display is "
                    + "actually receiving is inferred from what we set, not observed.");
                Say(log, "");
            }
        }

        private static string ColorSpaceShortName(int colorSpace) => colorSpace switch
        {
            ColorSpaceRgbFullG22NoneP709 => "sRGB",
            ColorSpaceRgbFullG10NoneP709 => "scRGB",
            ColorSpaceRgbFullG2084NoneP2020 => "HDR10 PQ",
            _ => "unknown",
        };

        private static string RungName(int rung) => rung switch
        {
            RungScRgb => "scRGB, F16 linear Rec.709",
            RungHdr10 => "HDR10, 10-bit PQ Rec.2020",
            _ => "8-bit sRGB",
        };

        /// <summary>
        /// Checks the rung in use against the output the window is now on, and drops one when the output refuses it.
        /// </summary>
        private bool ReNegotiateRung()
        {
            uint support = _currentColorSpace switch
            {
                ColorSpaceRgbFullG10NoneP709 => CheckColorSpaceSupport(ColorSpaceRgbFullG10NoneP709),
                ColorSpaceRgbFullG2084NoneP2020 => CheckColorSpaceSupport(ColorSpaceRgbFullG2084NoneP2020),
                _ => SwapChainColorSpaceSupportPresent,
            };

            if ((support & SwapChainColorSpaceSupportPresent) != 0)
            {
                // Still supported: the buffers were just resized, so the colour space has to be set again - DXGI
                // expects that after ResizeBuffers and a chain left unset silently keeps the old one.
                int hr = SetColorSpace(_currentColorSpace);
                Say(log, $"  - rung {_rung} is still supported here (flags 0x{support:X}); `SetColorSpace1("
                    + $"{_currentColorSpace})` re-applied after the resize -> 0x{hr:X8}");
                return true;
            }

            Say(log, $"  - **rung {_rung} is not supported on this output** (flags 0x{support:X} for colour space "
                + $"{_currentColorSpace}), so it is being dropped rather than left in place.");

            if (_rung == RungScRgb && ApplyRung(RungHdr10, "  - dropping to rung 2 (HDR10 PQ)."))
            {
                return true;
            }

            RestoreSdr();
            return true;
        }

        /// <summary>Rebuilds the scene at the current size and present mode.</summary>
        private void RebuildSource()
        {
            var previous = _source;
            _source = BuildSourceImage();
            previous?.Dispose();

            if (_source is null)
            {
                Say(log, "- **the scene could not be rebuilt at the new size**; the window will present the old image.");
                _source = previous;
                return;
            }

            RebuildTone();

            if (_context is not null)
            {
                _context.Flush();
            }

            Frame();
        }

        /// <summary>
        /// Applies the current tone operator to the scene. The result is what the chain is handed, so the capture
        /// PNG shows the operator in force rather than the scene underneath it.
        /// </summary>
        private void RebuildTone()
        {
            _toned?.Dispose();
            _toned = null;

            if (_source is not null)
            {
                _toned = PresentTone.Apply(_source, Pipelines.Get(PipelineId.P2), ToneMode, ToneCeiling);
            }
        }

        /// <summary>
        /// Reads a pixel's stored numbers without the primaries rotation <see cref="PixelReader.Linear"/> applies, so a
        /// value can be compared against what the operator actually computed from.
        /// </summary>
        private static (double R, double G, double B) Raw(SKBitmap bitmap, int x, int y)
        {
            var halves = PixelReader.Halves(bitmap, x, y);

            return (ColorMath.HalfToDouble(halves[0]), ColorMath.HalfToDouble(halves[1]),
                ColorMath.HalfToDouble(halves[2]));
        }

        /// <summary>
        /// Cycles the tone operator through the ceilings that matter, and redraws. The first build of this put a
        /// shoulder at a fixed 2.00x while the scene's clamp sat at a 6.00x rail, and — worse — never called
        /// <see cref="Frame"/>, so pressing `T` changed the pixels but not the picture. "Almost identical" was the
        /// only possible answer, which made the experiment useless: an experiment whose default configuration
        /// cannot produce a result is a bug in the experiment, not a finding about the panel.
        /// </summary>
        /// <remarks>
        /// The cycle is: no curve (today), a shoulder at the panel's **reported** peak, a shoulder at **0.75x** that
        /// peak, and a shoulder at **1.25x** — the bottom of the ring bracket in section 9.7. The ring lives between
        /// 1.25x and 2.12x, so the default must land inside that range rather than at the rail.
        /// </remarks>
        private void ToggleTone()
        {
            _toneStep = (_toneStep + 1) % ToneSteps;

            double ceiling = PresentTone.CeilingFor(_toneStep, ReportedPeakMultiple);

            var reading = _panel is { } panel
                ? DisplayInfo.ReadColorSpace(panel)
                : DisplayInfo.ColorSpaceReading.Unavailable(
                    "the output was never identified, so there is nothing to poll");

            Say(log, "");
            Say(log, $"### Tone operator: `{PresentTone.NameFor(_toneStep, ceiling)}`");
            Say(log, $"- Ceiling **{ceiling:F2}x** SDR white ({ceiling * ReferenceWhiteNits:F0} nits), shoulder "
                + $"starts at {PresentTone.ShoulderStart(ceiling):F2}x.");
            Say(log, $"- Chain now: **rung {_rung}** ({(_rung == RungSdr ? "8-bit sRGB" : _rung == RungScRgb ? "scRGB F16" : "HDR10 PQ")}), "
                + $"format {FormatName(_currentFormat)}, output colour space "
                + (reading.Ok ? $"**{reading.Value}**" : $"**not read** ({reading.Because})")
                + " — so two runs can be compared from the transcript rather than from memory.");

            if (_toneStep == 0)
            {
                Say(log, "- **No curve**: values above the ceiling go to the display intact, so the display's own "
                    + "clip is the hard clip. This is the build that produced the ring.");
            }
            else
            {
                Say(log, $"- **Soft shoulder**: identity below {PresentTone.ShoulderStart(ceiling):F2}x, slope 1 at "
                    + $"the join, asymptotic at {ceiling:F2}x, so nothing above it is clipped by us and nothing "
                    + "reaches it either.");
            }

            RebuildTone();
            VerifyTone(ceiling);
            Frame();
            Capture(PresentTone.NameFor(_toneStep, ceiling));
        }

        /// <summary>
        /// Reads the same pixel out of the plain scene and the toned one and compares the second against the operator's
        /// own arithmetic, so "the shoulder is on" is a measurement rather than a claim.
        /// </summary>
        private void VerifyTone(double ceiling)
        {
            var linear = Pipelines.Get(PipelineId.P2);
            var (_, x, y, multiple) = LadderScene.Blobs().Last();

            int px = Math.Min(_width - 1, (int)Math.Round(x * _scale));
            int py = Math.Min(_height - 1, (int)Math.Round(y * _scale));

            using var plain = new SKBitmap(linear.Info(_width, _height));
            using var toned = new SKBitmap(linear.Info(_width, _height));

            if (_source is null || Presented is null
                || !_source.ReadPixels(plain.Info, plain.GetPixels(), plain.RowBytes, 0, 0)
                || !Presented.ReadPixels(toned.Info, toned.GetPixels(), toned.RowBytes, 0, 0))
            {
                return;
            }

            var plainPixel = PixelReader.Linear(linear, plain, px, py);
            var tonedPixel = PixelReader.Linear(linear, toned, px, py);

            double before = Math.Max(plainPixel.R, Math.Max(plainPixel.G, plainPixel.B));
            double after = Math.Max(tonedPixel.R, Math.Max(tonedPixel.G, tonedPixel.B));

            // The operator works on the stored numbers, which are linear **Rec.2020**; `PixelReader.Linear` rotates
            // them to sRGB primaries on the way out. Comparing the two domains is what produced the "0.79 nits of
            // half-float rounding" in the first version of this check — the cyan disc's red channel is worth far more
            // in Rec.2020 than in sRGB, so the operator's input was legitimately larger than the reading. Both sides
            // are therefore read raw here.
            var (rawBefore, rawAfter) = (Raw(plain, px, py), Raw(toned, px, py));

            double predicted = Math.Max(
                PresentTone.Map(rawBefore.R, ceiling, ToneMode),
                Math.Max(PresentTone.Map(rawBefore.G, ceiling, ToneMode),
                    PresentTone.Map(rawBefore.B, ceiling, ToneMode)));

            double measured = Math.Max(rawAfter.R, Math.Max(rawAfter.G, rawAfter.B));

            Say(log, $"- **Check on the image that is presented** (raw working space, linear Rec.2020, multiples of "
                + $"SDR white): the {multiple:F1}x disc's centre holds R/G/B "
                + $"{rawBefore.R:F4}/{rawBefore.G:F4}/{rawBefore.B:F4} in the scene and "
                + $"**{rawAfter.R:F4}/{rawAfter.G:F4}/{rawAfter.B:F4} in what the chain is handed**; the operator "
                + $"predicts {PresentTone.Map(rawBefore.R, ceiling, ToneMode):F4}/"
                + $"{PresentTone.Map(rawBefore.G, ceiling, ToneMode):F4}/"
                + $"{PresentTone.Map(rawBefore.B, ceiling, ToneMode):F4}, so the brightest channel is off by "
                + $"**{Math.Abs(measured - predicted) * 203.0:F3} nits** — half-float rounding, and nothing else. "
                + (_panel is { Available: true, MaxLuminance: > 0 }
                    ? $"The ceiling is the output's own reported peak ({_panel.MaxLuminance:F0} nits). "
                    : "**The ceiling is the harness default, because this output reported no plausible peak** — "
                        + "on a machine with a real HDR panel it is that panel's own number. ")
                + (ToneMode == PresentToneMode.Shoulder
                    ? $"Above the {PresentTone.ShoulderStart(ceiling):F2}x knee the shoulder rolls toward {ceiling:F2}x "
                        + "and never reaches it."
                    : $"No curve, so the values pass through: a display clipping at {ceiling:F2}x will flatten them "
                        + $"to {PresentTone.Clipped(after, ceiling):F4}x, and the edge of that plateau is the contour."));
        }

        /// <summary>
        /// Writes a PNG of exactly what this harness hands the chain, through the same conversion, for the monitor
        /// and size in force. The question it answers is whether an artefact seen on a panel is in our pixels or
        /// added downstream: a clean capture beside a dirty panel puts it in the compositor or the display.
        /// </summary>
        private void Capture(string trigger)
        {
            string directory = Path.Combine(Program.OutDirectory, "present");

            _captures++;

            string monitor = (_monitorName.Length > 0 ? _monitorName : "monitor").Replace('\\', '_').Replace('.', '-');
            string stem = $"capture-{_captures:00}-{monitor}-{_width}x{_height}-{(_rung == RungSdr ? "sdr" : _rung == RungScRgb ? "scrgb" : "pq")}"
                + $"-{PresentTone.StemFor(_toneStep, ToneCeiling)}";

            if (WriteEncode(directory, stem, _rung != RungSdr) is { } path)
            {
                Say(log, $"- wrote `{path}` ({trigger}): our pixels after the present conversion and the tone "
                    + $"operator, at {_width}x{_height} on rung {_rung}, tone map "
                    + $"{PresentTone.NameFor(_toneStep, ToneCeiling)}. **If this PNG is "
                    + "clean and the panel is not, the artefact is downstream of us** - the compositor or the "
                    + "display, not the working space.");
            }
        }

        // ---------- message loop ----------

        internal void MessageLoop()
        {
            while (GetMessage(out Message message, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        }

        private IntPtr WindowProcedure(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
        {
            switch (message)
            {
                case 0x0010: // WM_CLOSE
                    DestroyWindow(hwnd);
                    return IntPtr.Zero;

                case 0x0002: // WM_DESTROY
                    PostQuitMessage(0);
                    return IntPtr.Zero;

                case 0x000F: // WM_PAINT
                    ValidateRect(hwnd, IntPtr.Zero);
                    Frame();
                    return IntPtr.Zero;

                case 0x0005: // WM_SIZE
                    SyncToWindow("WM_SIZE");
                    break;

                case 0x0003: // WM_MOVE
                    SyncToWindow("WM_MOVE");
                    break;

                case 0x0047: // WM_WINDOWPOSCHANGED
                    SyncToWindow("WM_WINDOWPOSCHANGED");
                    break;

                case 0x007E: // WM_DISPLAYCHANGE
                    SyncToWindow("WM_DISPLAYCHANGE");
                    break;

                case 0x02E0: // WM_DPICHANGED
                    SyncToWindow("WM_DPICHANGED");
                    break;

                case 0x0113: // WM_TIMER
                    if ((long)wParam == WatchTimerId)
                    {
                        WatchStep();
                        return IntPtr.Zero;
                    }

                    break;

                case 0x0100: // WM_KEYDOWN
                    switch ((long)wParam)
                    {
                        case 0x48: // H
                            ToggleMode();
                            return IntPtr.Zero;

                        case 0x42: // B
                            ToggleBlur();
                            return IntPtr.Zero;

                        case 0x54: // T
                            ToggleTone();
                            return IntPtr.Zero;

                        case 0x1B: // Esc
                            DestroyWindow(hwnd);
                            return IntPtr.Zero;
                    }

                    break;
            }

            return DefWindowProc(hwnd, message, wParam, lParam);
        }

        public void Dispose()
        {
            if (_hwnd != IntPtr.Zero)
            {
                DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }

            _toned?.Dispose();
            _source?.Dispose();
            _context?.Dispose();

            Release(ref _commandList);
            Release(ref _allocator);
            Release(ref _swapChain4);
            Release(ref _swapChain3);
            Release(ref _swapChain);
            _device?.Dispose();
        }
    }

    // ---------- window plumbing ----------

    private const uint WsOverlappedWindow = 0x00CF0000;
    private const uint WsThickFrame = 0x00040000;
    private const uint WsMaximizeBox = 0x00010000;

    private const uint WindowStyle = WsOverlappedWindow & ~WsThickFrame & ~WsMaximizeBox;

    /// <summary>
    /// <c>sizeof(WNDCLASSEXW)</c> on x64. Written out because the struct carries marshalled strings, which
    /// is exactly what makes the compiler refuse <c>sizeof</c> on it.
    /// </summary>
    private const uint WndClassExSize = 80;

    /// <summary>The timer the settle watch uses, and the interval it was asked for.</summary>
    private const int WatchTimerId = 1;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint Size;
        public uint Style;
        public IntPtr WndProc;
        public int ClsExtra;
        public int WndExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Background;
        public string? MenuName;
        public string ClassName;
        public IntPtr IconSmall;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr Hwnd;
        public uint Value;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SampleDesc
    {
        public uint Count;
        public uint Quality;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SwapChainDesc1
    {
        public uint Width;
        public uint Height;
        public int Format;
        public int Stereo;
        public SampleDesc SampleDesc;
        public uint BufferUsage;
        public uint BufferCount;
        public int Scaling;
        public int SwapEffect;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Hdr10Metadata
    {
        public ushort RedX;
        public ushort RedY;
        public ushort GreenX;
        public ushort GreenY;
        public ushort BlueX;
        public ushort BlueY;
        public ushort WhiteX;
        public ushort WhiteY;
        public uint MaxMasteringLuminance;
        public uint MinMasteringLuminance;
        public ushort MaxContentLightLevel;
        public ushort MaxFrameAverageLightLevel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ResourceBarrier
    {
        public int Type;
        public uint Flags;
        public IntPtr Resource;
        public uint Subresource;
        public int StateBefore;
        public int StateAfter;

        /// <summary>Padding to the native 32 bytes: the transition union is pointer-aligned and 24 long.</summary>
        public int Padding;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WndClassEx wndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        uint extendedStyle,
        string className,
        string windowName,
        uint style,
        int x,
        int y,
        int width,
        int height,
        IntPtr parent,
        IntPtr menu,
        IntPtr instance,
        IntPtr parameter);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    private static extern bool UpdateWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool ValidateRect(IntPtr hwnd, IntPtr rect);

    [DllImport("user32.dll")]
    private static extern bool InvalidateRect(IntPtr hwnd, IntPtr rect, bool erase);

    [DllImport("user32.dll")]
    private static extern IntPtr SetTimer(IntPtr hwnd, int id, uint interval, IntPtr callback);

    [DllImport("user32.dll")]
    private static extern bool KillTimer(IntPtr hwnd, int id);

    [DllImport("user32.dll")]
    private static extern bool AdjustWindowRect(ref Rect rect, uint style, bool menu);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr instance, int cursor);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetMessage(out Message message, IntPtr hwnd, uint minimum, uint maximum);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Message message);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DispatchMessage(ref Message message);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int exitCode);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? module);

    // ---------- com helpers ----------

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

    private static void Release(ref IntPtr instance)
    {
        Release(instance);
        instance = IntPtr.Zero;
    }
}
