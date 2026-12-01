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
        private DisplayInfo.Panel? _panel;
        private double _clamp = AssumedPeakNits / ReferenceWhiteNits;
        private int _toggles;
        private System.Diagnostics.Stopwatch? _watch;
        private int _watchColorSpace = -1;

        private bool _watchAvailable;
        private bool _hdr;
        private bool _presented;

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

            _source = BuildSourceImage();

            if (_source is null)
            {
                return false;
            }

            using var srgb = SKColorSpace.CreateSrgb();
            _sdrSurface = new Pipeline(PipelineId.P0, "Bgra8888 / sRGB", SKColorType.Bgra8888, srgb, 4, "sRGB, tagged");

            PrintSourceSamples(_source);
            DumpPresentImages();

            _hdr = false;
            Frame();

            Say(log, "");
            Say(log, "Press **H** in the window to switch between SDR and HDR presentation; **Esc** or the close "
                + "button quits. The scene is byte-identical in both states - only the present path changes.");
            Say(log, "");

            if (SelfTest)
            {
                Say(log, "**Self-test mode** (`KOLVIR_SPIKE_PRESENT_SELFTEST=1`): presenting SDR, attempting HDR, "
                    + "returning to SDR, then exiting instead of waiting for a key.");
                Say(log, "");

                ToggleMode();
                ToggleMode();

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

            Say(log, $"- Window: {WindowWidth}x{WindowHeight} client, hwnd 0x{_hwnd:X}.");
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
                        Width = WindowWidth,
                        Height = WindowHeight,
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
                        + $"{BufferCount} buffers, FLIP_DISCARD, scaling STRETCH, {WindowWidth}x{WindowHeight}).");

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

        private int ResizeBuffers(int format)
        {
            var resize = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, int, uint, int>)Slot(_swapChain, SlotSwapChainResizeBuffers);
            return resize(_swapChain, BufferCount, WindowWidth, WindowHeight, format, 0);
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
                + "(1x = 203 nits, 10x = 2030 nits).");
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

            using var surface = SKSurface.Create(linear.Info(WindowWidth, WindowHeight));

            if (surface is null)
            {
                Say(log, "- **`SKSurface.Create` refused an `RgbaF16` linear/Rec.2020 surface**, so there is nothing "
                    + "to present.");
                return null;
            }

            var canvas = surface.Canvas;
            canvas.Clear(new SKColor(0, 0, 0));

            LadderScene.Paint(linear, canvas, _clamp);

            using (var strip = BuildControlStrip())
            {
                if (strip is null)
                {
                    Say(log, "- **The SDR control strip could not be rendered**, so the window would not check criterion 2.");
                    return null;
                }

                var sampling = new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None);
                canvas.DrawImage(strip, new SKRect(0, SceneHeight, WindowWidth, WindowHeight), sampling, null);
            }

            canvas.Flush();

            using var snapshot = surface.Snapshot();
            using var bitmap = new SKBitmap(linear.Info(WindowWidth, WindowHeight));

            if (!snapshot.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0))
            {
                Say(log, "- **The linear source surface could not be read back.**");
                return null;
            }

            ClampToPeak(bitmap);

            Say(log, $"- Source image built: {WindowWidth}x{WindowHeight} `RgbaF16` linear/Rec.2020, clamped at "
                + $"{ClampMultiple:F2}x SDR white.");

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

            for (int index = 0; index < WindowWidth * WindowHeight * 4; index += 4)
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

        private void PrintSourceSamples(SKImage image)
        {
            var linear = Pipelines.Get(PipelineId.P2);

            using var bitmap = new SKBitmap(linear.Info(WindowWidth, WindowHeight));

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
                var (r, g, b) = PixelReader.Linear(linear, bitmap, x, y);
                Say(log, $"| {name} | ({r:F4}, {g:F4}, {b:F4}) | {PixelReader.DescribeRaw(linear, bitmap, x, y)} |");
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
            if (_source is null)
            {
                return null;
            }

            Directory.CreateDirectory(directory);

            Pipeline target = hdr ? Pipelines.Get(PipelineId.P1) : _sdrSurface!;
            var sampling = new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None);

            using var surface = SKSurface.Create(target.Info(WindowWidth, WindowHeight));

            if (surface is null)
            {
                return null;
            }

            surface.Canvas.DrawImage(_source, 0, 0, sampling, null);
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

            Pipeline surface = _hdr ? Pipelines.Get(PipelineId.P1) : _sdrSurface!;

            try
            {
                using var info = new GRD3DTextureResourceInfo
                {
                    Resource = buffer,

                    // D3D12_RESOURCE_STATE_PRESENT is 0, which is also COMMON: the state a swap-chain buffer
                    // is handed to the application in.
                    ResourceState = D3D12ResourceStatePresent,
                    Format = (uint)(_hdr ? DxgiFormatR10G10B10A2Unorm : DxgiFormatBgra8Unorm),
                    SampleCount = 1,
                    LevelCount = 1,
                };

                using var target = new GRBackendRenderTarget(WindowWidth, WindowHeight, info);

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
                canvas.DrawImage(_source, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None), null);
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
                Say(log, "- Switching to **SDR**: `B8G8R8A8_UNORM` + `DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709`.");
                RestoreSdr();
            }
            else
            {
                EnterHdr();
            }

            Frame();

            _toggles++;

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
            Say(log, "- Switching to **HDR**: `R10G10B10A2_UNORM` + `DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020`.");

            int hr = ResizeBuffers(DxgiFormatR10G10B10A2Unorm);
            Say(log, $"  - `IDXGISwapChain::ResizeBuffers({BufferCount}, {WindowWidth}, {WindowHeight}, R10G10B10A2_UNORM, 0)` -> 0x{hr:X8}");

            if (hr < 0)
            {
                Say(log, "  - **Staying in SDR**: the chain cannot be re-created in a 10-bit format.");
                RestoreSdr();
                return;
            }

            hr = SetColorSpace(ColorSpaceRgbFullG2084NoneP2020);
            Say(log, $"  - `IDXGISwapChain3::SetColorSpace1(RGB_FULL_G2084_NONE_P2020)` -> 0x{hr:X8}");

            if (ForceHdrFailure && hr >= 0)
            {
                Say(log, "  - `[forced]` that call succeeded; it is being treated as `0x887A0004` "
                    + "(`DXGI_ERROR_UNSUPPORTED`) because `KOLVIR_SPIKE_PRESENT_FORCE_HDR_FAILURE=1` is set, so the "
                    + "stay-in-SDR path can be seen.");
                hr = unchecked((int)0x887A0004);
            }

            if (hr < 0)
            {
                Say(log, "  - **Staying in SDR**: `SetColorSpace1` refused the PQ/Rec.2020 colour space."
                    + (hr == unchecked((int)0x887A0004)
                        ? " `DXGI_ERROR_UNSUPPORTED` means this display mode cannot present it: switch Windows HDR on "
                            + "for this monitor and press H again."
                        : " The window has not changed colour space."));
                RestoreSdr();
                return;
            }

            SetHdrMetaData(maxFall: 400);

            _hdr = true;
            Say(log, "  - **HDR mode active**: the chain is 10-bit and tagged PQ/Rec.2020.");
        }

        private void RestoreSdr()
        {
            int hr = ResizeBuffers(DxgiFormatBgra8Unorm);
            Say(log, $"  - `IDXGISwapChain::ResizeBuffers({BufferCount}, {WindowWidth}, {WindowHeight}, B8G8R8A8_UNORM, 0)` -> 0x{hr:X8}");

            hr = SetColorSpace(ColorSpaceRgbFullG22NoneP709);
            Say(log, $"  - `IDXGISwapChain3::SetColorSpace1(RGB_FULL_G22_NONE_P709)` -> 0x{hr:X8}");

            _hdr = false;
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
