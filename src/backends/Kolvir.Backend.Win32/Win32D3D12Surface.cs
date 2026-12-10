using SkiaSharp;
using static Kolvir.Backend.Win32.D3D12;

namespace Kolvir.Backend.Win32;

/// <summary>Creates the Direct3D 12 device stack for a window, or says why it cannot.</summary>
internal interface IWin32D3D12Probe
{
    /// <summary>Builds the device stack, or returns null with the step that failed.</summary>
    /// <param name="hwnd">The window that will present.</param>
    /// <param name="adapterKey">
    /// The hardware identity of the adapter to prefer, or null to pick the one that drives the window. A
    /// preference is honored only when that adapter drives the window's display: a flip-model swap chain
    /// cannot cross adapters, so a preferred adapter that does not is passed over rather than failing.
    /// </param>
    /// <param name="failure">The step that failed.</param>
    Win32D3D12Device? TryCreate(IntPtr hwnd, string? adapterKey, out string failure);
}

/// <summary>The production probe: the real DXGI factory, adapter, device and command queue.</summary>
internal sealed class Win32D3D12Probe : IWin32D3D12Probe
{
    private Win32D3D12Probe()
    {
    }

    internal static Win32D3D12Probe Instance { get; } = new();

    public Win32D3D12Device? TryCreate(IntPtr hwnd, string? adapterKey, out string failure) =>
        Win32D3D12Device.TryCreate(hwnd, adapterKey, out failure);
}

/// <summary>
/// The Direct3D objects that live as long as the window does: the device and the direct command queue
/// Skia submits through. The swap chain does not live here - it belongs to the surface, because it is
/// the thing that changes size - so this type stays out of the drawing path.
/// </summary>
internal sealed unsafe class Win32D3D12Device : IDisposable
{
    private Win32D3D12Device(IntPtr adapter, IntPtr device, IntPtr queue, string renderer, bool reportsMemory, string adapterKey)
    {
        _adapter = adapter;
        _device = device;
        _queue = queue;
        Renderer = renderer;
        ReportsMemory = reportsMemory;
        AdapterKey = adapterKey;
    }

    private IntPtr _adapter;
    private IntPtr _device;
    private IntPtr _queue;

    /// <summary>
    /// The <c>IDXGIAdapter1</c> the device was made on. Skia reads it for the adapter's LUID, so it
    /// has to outlive the context rather than being released once the device exists.
    /// </summary>
    internal IntPtr Adapter => _adapter;

    /// <summary>True when the adapter answered for <c>IDXGIAdapter3</c>, which carries the memory query.</summary>
    internal bool ReportsMemory { get; }

    /// <summary>The <c>ID3D12Device</c>, which Skia wraps but does not own.</summary>
    internal IntPtr Device => _device;

    /// <summary>The <c>ID3D12CommandQueue</c> Skia submits and the swap chain presents from.</summary>
    internal IntPtr Queue => _queue;

    /// <summary>The adapter's description, for the window's diagnostic line.</summary>
    internal string Renderer { get; }

    /// <summary>
    /// The adapter's hardware identity - vendor, device and subsystem ids - which is what a device
    /// suffix on an acceleration value names.
    /// </summary>
    internal string AdapterKey { get; }

    /// <summary>
    /// Picks an adapter, creates a device for it and one direct queue.
    /// </summary>
    /// <remarks>
    /// The adapter is the one that drives the display the window is on, not simply the first one
    /// enumerated. A flip-model swap chain cannot cross adapters - DXGI refuses it with
    /// <c>DXGI_ERROR_INVALID_CALL</c>, which is what a hybrid machine produces when the window is on
    /// the integrated GPU's output and the device was made on the discrete card. Software adapters are
    /// refused as well: WARP answers every call successfully and then draws on the CPU, which is
    /// slower than the DIB path this tier exists to beat.
    /// </remarks>
    internal static Win32D3D12Device? TryCreate(IntPtr hwnd, string? adapterKey, out string failure)
    {
        if (!IsAvailable)
        {
            failure = "d3d12: no d3d12/dxgi";
            return null;
        }

        IntPtr factory = CreateFactory1(out var factoryResult);

        if (factory == IntPtr.Zero)
        {
            failure = $"d3d12: no dxgi factory (0x{factoryResult:X8})";
            return null;
        }

        try
        {
            if (!TryPickAdapter(factory, hwnd, adapterKey, out var adapter, out var description, out var chosenKey, out failure))
            {
                return null;
            }

            try
            {
                IntPtr device = CreateDevice(adapter, out var deviceResult);

                if (device == IntPtr.Zero)
                {
                    failure = $"d3d12: no device (0x{deviceResult:X8})";
                    return null;
                }

                IntPtr queue = CreateCommandQueue(device, out var queueResult);

                if (queue == IntPtr.Zero)
                {
                    Release(ref device);
                    failure = $"d3d12: no command queue (0x{queueResult:X8})";
                    return null;
                }

                failure = string.Empty;

                // The memory query lives on IDXGIAdapter3, and the adapter enumeration hands out an
                // IDXGIAdapter1. They are the same object, but the interface is asked for rather than
                // assumed: called on the wrong vtable the query answers S_OK and reports nothing.
                IntPtr adapter3 = QueryInterface(adapter, Adapter3Interface);
                bool reportsMemory = adapter3 != IntPtr.Zero;

                if (reportsMemory)
                {
                    Release(ref adapter);
                    adapter = adapter3;
                }

                return new Win32D3D12Device(adapter, device, queue, Describe(description), reportsMemory, chosenKey);
            }
            catch
            {
                Release(ref adapter);
                throw;
            }
        }
        finally
        {
            Release(ref factory);
        }
    }

    private static bool TryPickAdapter(
        IntPtr factory,
        IntPtr hwnd,
        string? preferredKey,
        out IntPtr adapter,
        out DxgiAdapterDesc1 description,
        out string chosenKey,
        out string failure)
    {
        adapter = IntPtr.Zero;
        description = default;
        chosenKey = string.Empty;
        failure = "d3d12: no adapter that can draw";

        List<(IntPtr Adapter, DxgiAdapterDesc1 Description)> candidates = [];

        try
        {
            for (uint index = 0; index < 16; index++)
            {
                IntPtr candidate = EnumAdapters1(factory, index);

                if (candidate == IntPtr.Zero)
                {
                    break;
                }

                if (!GetAdapterDesc1(candidate, out var candidateDescription))
                {
                    Release(ref candidate);
                    continue;
                }

                candidates.Add((candidate, candidateDescription));
            }

            // Every adapter is enumerated before anything is decided, because whether software is a
            // fallback or a lie depends on the whole list: WARP is usually adapter 0 and a GPU is usually
            // adapter 1, so a candidate-by-candidate test would answer "no hardware" before seeing any.
            bool machineHasHardware = candidates.Any(candidate =>
                !D3D12.IsSoftware(candidate.Description.Flags, Describe(candidate.Description)));

            candidates.RemoveAll(candidate =>
                D3D12.SkipAdapter(
                    D3D12.IsSoftware(candidate.Description.Flags, Describe(candidate.Description)),
                    machineHasHardware,
                    D3D12.AllowSoftwareAdapter));

            if (candidates.Count == 0)
            {
                return false;
            }

            string[] keys = candidates.Select(candidate => AdapterKey(candidate.Description)).ToArray();
            var chosen = ChooseAdapterIndex(candidates.Select(candidate => DrivesWindow(candidate.Adapter, hwnd)).ToArray(), keys, preferredKey);
            (adapter, description) = candidates[chosen];
            chosenKey = keys[chosen];

            if (Win32GlTrace.IsEnabled)
            {
                for (var index = 0; index < candidates.Count; index++)
                {
                    Win32GlTrace.Write($"kolvir-d3d12: adapter {index}: {keys[index]}: {Describe(candidates[index].Description)}"
                        + (index == chosen ? " (chosen)" : string.Empty));
                }
            }

            candidates.RemoveAt(chosen);
            return true;
        }
        finally
        {
            // Everything not handed back is released here: the chosen adapter is in `adapter` by now.
            foreach (var (candidate, _) in candidates)
            {
                IntPtr released = candidate;
                Release(ref released);
            }
        }
    }

    /// <summary>
    /// Which candidate to use: the one with the preferred identity when it drives the display the window
    /// is on, otherwise the first candidate that does, and otherwise the preferred identity or the first
    /// at all - a window on a display no enumerated adapter claims is a machine whose adapter list this
    /// code cannot reason about, and trying something is what it did before.
    /// </summary>
    /// <param name="drivesWindow">One flag per hardware adapter, in enumeration order.</param>
    /// <param name="keys">One hardware identity per adapter, in the same order.</param>
    /// <param name="preferredKey">
    /// The adapter identity the application asked for, or null for no preference. A flip-model swap chain
    /// cannot cross adapters, so a preferred adapter that does not drive the window is passed over: the
    /// window would otherwise lose the tier entirely rather than use the GPU in front of it.
    /// </param>
    /// <remarks>
    /// The choice is a pure function of the flags and identities so that a machine with the window on a
    /// different adapter than the first one can be tested without such a machine.
    /// </remarks>
    internal static int ChooseAdapterIndex(
        IReadOnlyList<bool> drivesWindow,
        IReadOnlyList<string> keys,
        string? preferredKey = null)
    {
        var wanted = -1;

        if (preferredKey is not null)
        {
            for (var index = 0; index < keys.Count; index++)
            {
                if (string.Equals(keys[index], preferredKey, StringComparison.OrdinalIgnoreCase))
                {
                    wanted = index;
                    break;
                }
            }
        }

        if (wanted >= 0 && wanted < drivesWindow.Count && drivesWindow[wanted])
        {
            return wanted;
        }

        for (var index = 0; index < drivesWindow.Count; index++)
        {
            if (drivesWindow[index])
            {
                return index;
            }
        }

        return wanted >= 0 ? wanted : 0;
    }

    private static bool DrivesWindow(IntPtr adapter, IntPtr hwnd)
    {
        if (!WindowCentre(hwnd, out var centre))
        {
            return false;
        }

        return AdapterDrivesPoint(adapter, centre.X, centre.Y);
    }

    private static bool AdapterDrivesPoint(IntPtr adapter, int x, int y)
    {
        for (uint index = 0; index < 8; index++)
        {
            IntPtr output = EnumOutputs(adapter, index);

            if (output == IntPtr.Zero)
            {
                return false;
            }

            bool drives = GetOutputDesc(output, out var description) && Contains(description, x, y);
            IntPtr released = output;
            Release(ref released);

            if (drives)
            {
                return true;
            }
        }

        return false;
    }

    private static bool WindowCentre(IntPtr hwnd, out (int X, int Y) centre)
    {
        centre = default;

        if (!TryGetWindowRect(hwnd, out var rect) || rect.Right <= rect.Left || rect.Bottom <= rect.Top)
        {
            return false;
        }

        centre = ((rect.Left + rect.Right) / 2, (rect.Top + rect.Bottom) / 2);
        return true;
    }

    public void Dispose()
    {
        // The queue goes first: it holds the device alive while any of its work is outstanding.
        Release(ref _queue);
        Release(ref _device);
        Release(ref _adapter);
    }
}

/// <summary>
/// The Direct3D 12 tier: a flip-model swap chain per window and a Skia context built on the device and
/// queue that outlive it.
/// </summary>
/// <remarks>
/// <para>
/// It answers the interface the way the Vulkan tier does, and for the same reason: Direct3D 12 has no
/// default framebuffer to wrap either, so the window paints into a retained GPU texture that this tier
/// draws into whichever swap chain buffer DXGI hands out. The host cannot tell which of the two it is
/// in front of.
/// </para>
/// <para>
/// Resizing is <c>ResizeBuffers</c> on the same swap chain, which is why this tier leads with the
/// Vulkan one over GL: the buffers are released and reallocated rather than a drawable being kept per
/// size the window has ever had.
/// </para>
/// <para>
/// The chain is one frame behind the window while a resize is being applied - the client area changes
/// with <c>WM_SIZE</c>, and the buffer at the new size only exists once this tier has rebuilt it and
/// presented. <see cref="D3D12.ScalingNone"/> is what makes that frame read as an unfinished edge
/// rather than a rescaled picture; the reasoning is on the constant.
/// </para>
/// </remarks>
internal sealed unsafe class Win32D3D12Surface : IWin32GpuSurface
{
    private Win32D3D12Surface(Win32D3D12Device device, IntPtr hwnd, IntPtr factory, IntPtr swapChain, uint bufferCount, IntPtr frameLatency, int width, int height, WorkingSpace working, HdrPreference preference, bool displayCanPresentHdr)
    {
        _device = device;
        _working = working;
        HdrPreference = preference;
        DisplayCanPresentHdr = displayCanPresentHdr;
        _outputName = Win32DisplayCapabilities.MonitorName(hwnd);
        _hwnd = hwnd;
        _factory = factory;
        _swapChain = swapChain;
        _bufferCount = bufferCount;
        _frameLatency = frameLatency;

        // A chain that handed out a frame-latency handle was created with the waitable flag and nothing
        // else, and every resize has to name those flags again or DXGI refuses it with E_INVALIDARG.
        _chainFlags = frameLatency != IntPtr.Zero ? SwapChainFlagFrameLatencyWaitable : 0;
        _width = width;
        _height = height;
    }

    /// <summary><c>DXGI_MEMORY_SEGMENT_GROUP_LOCAL</c>: the memory the adapter owns.</summary>
    private const int MemorySegmentLocal = 0;

    /// <summary>
    /// The back-buffer count the flip chain asks for, from <c>KOLVIR_FLIP_BUFFERS</c>: three, or two.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every buffer in a flip chain is a full-size surface, so the count is the difference between
    /// three and two window-sized allocations — at 4K that is 33 MiB of an 8-bit chain. It is not
    /// free to reduce: with two buffers the CPU cannot record the next frame while the compositor
    /// holds the last one, so a repaint can wait a whole refresh behind the display.
    /// </para>
    /// <para>
    /// The switch exists so the two can be measured rather than assumed, and it defaults to the
    /// measured three: a 3-buffer chain is what makes a drag feel attached to the pointer. Set the
    /// variable to <c>2</c> to ask for the smaller chain.
    /// </para>
    /// </remarks>
    private static readonly uint FlipBufferCount = ResolveFlipBufferCount();

    /// <summary>
    /// What this tier paints into. Resolved from the window's preference against this tier's ability
    /// to present an HDR path, which is what makes Direct3D 12 the only tier where
    /// <see cref="HdrPreference.Auto"/> pays for a half-float surface.
    /// </summary>
    private WorkingSpace _working;

    /// <summary>
    /// The chain format a measurement switch asks for, from <c>KOLVIR_PRESENT_CHAIN</c>: none unless
    /// the variable names one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It exists so the memory table's rows are measured rather than derived: a machine with no HDR
    /// output - WARP, a CI runner, this development machine - never answers the scRGB or PQ questions
    /// with a yes, so the only way to weigh a float or 10-bit chain there is to ask for one directly.
    /// </para>
    /// <para>
    /// It forces the chain, not the decision. The ladder still runs and still records the rung it would
    /// have chosen; the trace and the diagnostic both label the result forced. Set
    /// <c>KOLVIR_PRESENT_CHAIN=16</c> for a half-float chain, <c>10</c> for 10-bit, <c>8</c> for the
    /// SDR one.
    /// </para>
    /// <para>
    /// Settable so the Windows-only test assembly can drive a float or 10-bit chain on a machine that
    /// answers only the SDR rung, which is the same reason the GL seam's probe is an interface. The
    /// diagnostic reads it too, so it reports the chain the tier would build.
    /// </para>
    /// </remarks>
    internal static PresentChainFormat? ForcedPresentChain { get; set; } = ResolveForcedChainFormat();

    /// <summary>
    /// Forces the working surface to the extended one whatever the display reports, for measurement only.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>KOLVIR_FORCE_SURFACE=extended</c>. With <see cref="ForcedRung"/> it separates the two halves of
    /// the HDR path: the extended surface presented through the SDR chain is the container change on its
    /// own, with no scRGB or PQ chain involved, so a difference there is the container's and a difference
    /// that appears only once a rung is in use belongs to the rung. That is the A/B the catalogue test
    /// drives on every page.
    /// </para>
    /// <para>
    /// It is a measurement switch in the same spirit as <c>KOLVIR_NO_PACING</c>: it never changes a
    /// preference, it is read once at startup, and the trace says it is in force so a report cannot be
    /// mistaken for one taken without it.
    /// </para>
    /// </remarks>
    internal static bool ForceExtendedSurface { get; } = IsForceExtendedSurface();

    /// <summary>
    /// Forces the present rung whatever the display answers, for measurement only.
    /// </summary>
    /// <remarks>
    /// <c>KOLVIR_FORCE_RUNG=3</c> (or <c>1</c> or <c>2</c>). It forces the rung's chain and colour space
    /// together, which is the level the colour question is asked at - unlike
    /// <see cref="ForcedPresentChain"/>, which forces only the buffer format and leaves the rung's colour
    /// space to the ladder.
    /// </remarks>
    internal static PresentRung? ForcedRung { get; } = ResolveForcedRung();

    /// <summary>
    /// How many swap chains this process has created, which the resize tests read.
    /// </summary>
    /// <remarks>
    /// A size change must not create a chain: the format is already negotiated and a chain per
    /// <c>WM_SIZE</c> is the regression that once made a resize drag unusable. Counting is how the
    /// separation is a measurement rather than a claim about the call graph, and it is the only reason
    /// this counter exists.
    /// </remarks>
    internal static int SwapChainsCreated { get; private set; }

    private readonly Win32D3D12Device _device;
    private readonly uint _bufferCount;
    private IntPtr _frameLatency;

    /// <summary>Whether a frame has been presented since the chain's buffers were last waited on.</summary>
    private bool _presentedSinceWait;

    /// <summary>
    /// The flags the chain was created with, which every resize has to name again.
    /// </summary>
    /// <remarks>
    /// DXGI refuses <c>ResizeBuffers</c> with <c>E_INVALIDARG</c> when a chain created with flags is
    /// resized with none, so a paced chain could not be resized at all until the flags were passed back.
    /// </remarks>
    private readonly uint _chainFlags;
    private readonly IntPtr _hwnd;
    private IntPtr _factory;
    private IntPtr _swapChain;
    private int _width;
    private int _height;
    private GRContext? _skia;
    private SKSurface? _retained;
    private ToneMap _toneMap = ToneMap.Identity;
    private Win32PresentProbe? _probe;
    private PresentNegotiation _present = PresentNegotiation.Default;
    private PresentChainFormat _chainFormat = PresentChainFormat.Bgra8Unorm;
    private DisplayCapabilities _capabilities = DisplayCapabilities.Unknown;
    private SKColorFilter? _presentFilter;
    private int _colorSpaceSet = -1;
    private PresentSettle? _settle;
    private long _settleStarted;

    /// <summary>Stopwatch tick before which presents and reallocations do not wait on pacing.</summary>

    /// <summary>Milliseconds the last reallocation spent waiting for a paced frame.</summary>
    private double _lastResizeWaitMilliseconds;

    /// <summary>Milliseconds the last chain reallocation took.</summary>
    private double _lastResizeMilliseconds;

    /// <summary>How many frames had been presented when the current rung change was asked for.</summary>
    private int _upgradeAskedAt;

    /// <summary>The report a page or a diagnostic reads. Rebuilt only when the state changes.</summary>
    private PresentState _presentState = PresentState.Unknown;

    /// <summary>The trigger the next negotiation was posted for, so the snapshot can name it.</summary>
    private string? _pendingChange;

    /// <summary>Why that trigger fired, when it knew.</summary>
    private string? _pendingChangeReason;

    /// <summary>Whether a decided change is still waiting to be adopted.</summary>
    private bool _upgradeRequested;
    private bool _needsFull = true;
    private bool _memoryTraced;
    private bool _targetTraced;
    private int _frames;

    private long _statsStarted = -1;
    private int _statsPresents;
    private long _statsDraw;
    private long _statsPresent;
    private long _statsWorstDraw;
    private long _statsWorstPresent;

    /// <summary>How often the trace repeats the memory figures, in frames.</summary>
    private const int TraceFrameInterval = 60;

    public SKSurface? Surface => _retained;

    public bool HasRetainedBuffer => _retained is not null;

    public bool NeedsFullRepaint => _needsFull;

    public string Tier => "d3d12";

    public string Renderer => _device.Renderer;

    public string DeviceKey => _device.AdapterKey;

    /// <summary>
    /// The swap chain the capability query asks about present colour spaces. The chain belongs to this
    /// surface; the query borrows it and does not release it.
    /// </summary>
    public IntPtr PresentChain => _swapChain;

    /// <summary>What the chain currently holds: the buffer size it is presenting at, and its scaling.</summary>
    /// <remarks>
    /// The tier tracks the size it asked for in <c>_width</c>/<c>_height</c>; this asks DXGI instead, so
    /// a test can tell "the resize was accepted" from "the tier believes the resize was accepted".
    /// </remarks>
    internal (int Width, int Height, int Scaling) Chain => D3D12.Describe(_swapChain);

    /// <summary>
    /// The rung in force, for a diagnostic that wants the decision rather than the chain.
    /// </summary>
    internal PresentNegotiation Negotiation => _present;

    /// <summary>
    /// The chain's format as DXGI describes it, which a test can compare with the ladder's choice.
    /// </summary>
    internal int ChainFormat => DescribeChain(_swapChain).Format;

    /// <summary>
    /// What the present path is doing, as a page or a diagnostic reads it.
    /// </summary>
    /// <remarks>
    /// A cached snapshot, refreshed when the state changes and never by answering this getter: a caller
    /// may read it as often as it likes, and nothing here enumerates an adapter, queries an output or
    /// touches the chain. The figures are the ones this surface negotiated with, so a page cannot
    /// disagree with what is on screen by deriving them again.
    /// </remarks>
    internal PresentState PresentState => _presentState;

    /// <summary>
    /// Which present path the application asked for. Kept here rather than read at each decision, so a
    /// monitor move or a display change re-runs the ladder with the same answer.
    /// </summary>
    internal HdrPreference HdrPreference { get; set; } = HdrPreference.SdrOnly;

    /// <summary>
    /// Records that a change has been asked for but not yet adopted, so the snapshot can say so.
    /// </summary>
    /// <param name="what">What happened: <c>monitor move</c>, <c>display change</c>, <c>dpi change</c>.</param>
    /// <param name="reason">Why it happened, when the trigger knows.</param>
    /// <remarks>
    /// The frames between this call and the negotiation that follows it are presented on the chain that
    /// already works. That state is worth reporting rather than leaving to be inferred from a log,
    /// because it is the state the frame-priority rule creates by design.
    /// </remarks>
    internal void NoteUpgradeRequested(string what, string? reason)
    {
        if (!KolvirHdrFeature.IsEnabled)
        {
            // Nothing to negotiate and no snapshot to refresh: a window without the HDR path has no
            // state that a monitor move or a display change could alter.
            return;
        }

        _pendingChange = what;
        _pendingChangeReason = reason;
        _upgradeRequested = true;
        RebuildPresentState();
    }

    /// <summary>Rebuilds the snapshot from the state the surface is presenting with.</summary>
    private void RebuildPresentState()
    {
        if (!KolvirHdrFeature.IsEnabled || _swapChain == IntPtr.Zero || _probe is null)
        {
            _presentState = PresentState.Unknown;
            return;
        }

        var capabilities = _capabilities;
        var spec = PresentRungSpecs.For(_present.Rung);

        // A rung is a fallback when something better was dropped to reach it. The rejections carry the
        // rungs and their order, so this is the ladder's own answer rather than a second guess.
        bool fallback = _present.Rejections.Any(rejection => rejection.Rung < _present.Rung);

        double? scale = _present.Rung == PresentRung.ScRgb && capabilities.SdrWhiteLevelNits is { } white && white > 0
            ? Win32PresentConversion.ScRgbScale(white)
            : null;

        _presentState = new PresentState
        {
            IsKnown = true,
            Rung = $"{(int)_present.Rung} {spec.Name}",
            IsFallback = fallback,
            Preference = HdrPreference,
            WorkingSurface = _working.Name,
            ChainFormat = PresentNegotiation.FormatName(_chainFormat),
            ColourSpaceSet = _colorSpaceSet >= 0 ? (DisplayColorSpace)_colorSpaceSet : DisplayColorSpace.Unknown,
            ColourSpaceReported = capabilities.Color.IsKnown ? capabilities.Color.ColorSpace : DisplayColorSpace.Unknown,
            Luminance = capabilities.Luminance,
            SdrWhiteLevelNits = capabilities.SdrWhiteLevelNits,
            ToneMapIsIdentity = _toneMap.IsIdentity,
            ToneMapCeiling = _toneMap.IsIdentity ? null : _toneMap.Ceiling,
            ToneMapKnee = _toneMap.IsIdentity ? null : _toneMap.Knee,
            ToneMapReason = _toneMap.IsIdentity
                ? capabilities.Luminance.IsKnown
                    ? "the peak is at or below SDR white, so nothing needs compressing"
                    : "the ceiling is unknown: the display reported no peak, and none was invented"
                : null,
            ScRgbScale = scale,
            ScRgbScaleWhiteNits = scale is null ? null : capabilities.SdrWhiteLevelNits,
            Settle = SettleStateOf(_settle),
            SettleElapsedMilliseconds = _settle?.ElapsedMilliseconds ?? 0,
            UpgradePending = _upgradeRequested,
            LastChange = _pendingChange ?? "first negotiation",
            LastChangeReason = _pendingChangeReason,
        };
    }

    /// <summary>How far the settle window has got, in the public vocabulary.</summary>
    private static PresentSettleState SettleStateOf(PresentSettle? settle) => settle?.Outcome switch
    {
        null => PresentSettleState.Unknown,
        PresentSettleOutcome.Pending => PresentSettleState.Pending,
        PresentSettleOutcome.Settled when !settle.ExpectsHdrPath => PresentSettleState.NotApplicable,
        PresentSettleOutcome.Settled => PresentSettleState.Settled,
        _ => PresentSettleState.Diverged,
    };

    public bool MakeCurrent() => true;

    public bool TakeNeedsFull()
    {
        bool needed = _needsFull;
        _needsFull = false;
        return needed;
    }

    public void DropRetainedBuffer()
    {
        _retained?.Dispose();
        _retained = null;
        _needsFull = true;
    }

    /// <summary>What the context's resource cache holds, and its budget, in bytes.</summary>
    public bool TryGetSkiaCacheUsage(out long bytes, out long limit)
    {
        if (_skia is null || _skia.IsAbandoned)
        {
            bytes = 0;
            limit = 0;
            return false;
        }

        _skia.GetResourceCacheUsage(out _, out bytes);
        limit = _skia.GetResourceCacheLimit();
        return true;
    }

    /// <summary>
    /// Empties the resource cache on demand, the same drain and purge a reallocation does: the queue
    /// is submitted synchronously first so the purge is not racing work still in flight.
    /// </summary>
    public bool PurgeSkiaCache()
    {
        if (_skia is null)
        {
            return false;
        }

        _skia.Flush();
        _skia.Submit(synchronous: true);
        _skia.PurgeResources();
        _needsFull = true;
        TraceCache("purged on demand");
        return true;
    }

    /// <summary>Builds the whole stack or nothing, with the SDR working surface.</summary>
    internal static Win32D3D12Surface? TryCreate(
        IntPtr hwnd,
        IWin32D3D12Probe probe,
        int width,
        int height,
        out string failure) =>
        TryCreate(hwnd, probe, adapterKey: null, width, height, HdrPreference.SdrOnly, displayCanPresentHdr: true, out failure);

    /// <summary>Builds the whole stack or nothing: swap chain, Skia context and retained surface.</summary>
    internal static Win32D3D12Surface? TryCreate(
        IntPtr hwnd,
        IWin32D3D12Probe probe,
        int width,
        int height,
        HdrPreference hdrPreference,
        out string failure) =>
        TryCreate(hwnd, probe, adapterKey: null, width, height, hdrPreference, displayCanPresentHdr: true, out failure);

    /// <summary>Builds the whole stack or nothing, on a preferred adapter when one is named.</summary>
    /// <param name="hwnd">The window that will present.</param>
    /// <param name="probe">The device stack's source.</param>
    /// <param name="adapterKey">The adapter identity to prefer, or null for the one that drives the window.</param>
    /// <param name="width">The framebuffer width in physical pixels.</param>
    /// <param name="height">The framebuffer height in physical pixels.</param>
    /// <param name="hdrPreference">
    /// What the window asked for. This is the one Win32 tier that can present an HDR path, so it is
    /// the one where <see cref="HdrPreference.Auto"/> can buy the half-float linear surface.
    /// </param>
    /// <param name="displayCanPresentHdr">
    /// Whether the display this window is on reports a path that could present HDR. The tier can, so this
    /// is what decides whether <see cref="HdrPreference.Auto"/> actually spends the memory.
    /// </param>
    /// <param name="failure">The step that failed.</param>
    internal static Win32D3D12Surface? TryCreate(
        IntPtr hwnd,
        IWin32D3D12Probe probe,
        string? adapterKey,
        int width,
        int height,
        HdrPreference hdrPreference,
        bool displayCanPresentHdr,
        out string failure)
    {
        var device = probe.TryCreate(hwnd, adapterKey, out failure);

        if (device is null)
        {
            return null;
        }

        if (!CreateSwapChain(device, hwnd, width, height, out var factory, out var swapChain, out var bufferCount, out var frameLatency, out failure))
        {
            device.Dispose();
            return null;
        }

        var surface = new Win32D3D12Surface(device, hwnd, factory, swapChain, bufferCount, frameLatency, width, height,
            DisplayPath.WorkingSurface(hdrPreference, backendCanPresentHdr: true, displayHasHdrPath: displayCanPresentHdr), hdrPreference, displayCanPresentHdr);

        if (KolvirHdrFeature.IsEnabled)
        {
            // The probe is the ladder's whole question about the chain, so it is what the switch removes
            // first: an image without the HDR path constructs no probe, and every method below that would
            // ask it takes the branch that leaves the chain in the 8-bit format it was created in.
            surface._probe = new Win32PresentProbe(hwnd, swapChain, bufferCount, ForcedPresentChain, surface._chainFlags);
        }

        surface._skia = GRContext.CreateDirect3D(new GRD3DBackendContext
        {
            Adapter = device.Adapter,
            Device = device.Device,
            Queue = device.Queue,
        });

        if (surface._skia is null)
        {
            failure = "d3d12: no skia context";
            surface.Dispose();
            return null;
        }

        // Skia gives a Direct3D context a 256 MiB resource cache and the tier leaves it there. Capping
        // it looked like a memory saving and was not: four full-size surfaces are live before a single
        // glyph atlas, so a tight limit evicts what the next frame needs and pays a re-upload per
        // frame. The Vulkan tier keeps the default, which is also what makes the two comparable.

        // The ladder runs before the retained surface exists, because a rung can change the chain's
        // format, and the retained surface is sized to the window rather than to the chain.
        if (!surface.NegotiateRung(width, height))
        {
            failure = "d3d12: no presentable chain format";
            surface.Dispose();
            return null;
        }

        // NegotiateRung already settled a retained surface through SettleWorkingSurface (including
        // the fresh-window case where _retained was null), so a second CreateRetained here would
        // allocate a throwaway full-size surface on every window creation.
        if (!surface.EnsureRetained())
        {
            failure = "d3d12: no retained surface";
            surface.Dispose();
            return null;
        }

        if (Win32GlTrace.IsEnabled)
        {
            surface.TraceCache("with the surface built");
            surface.TraceVideoMemory("with the surface built");
        }

        failure = string.Empty;
        return surface;
    }

    /// <summary>
    /// Reads <c>KOLVIR_FLIP_BUFFERS</c>: <c>2</c> asks for a two-buffer chain, anything else - and an
    /// unset variable - keeps the three-buffer default.
    /// </summary>
    private static unsafe uint ResolveFlipBufferCount()
    {
        char* buffer = stackalloc char[8];
        uint length = NativeMethods.GetEnvironmentVariableW("KOLVIR_FLIP_BUFFERS", buffer, 8);

        if (length is 0 or > 8)
        {
            return 3;
        }

        return buffer[0] == '2' ? 2u : 3u;
    }

    /// <summary>Reads <c>KOLVIR_PRESENT_CHAIN</c>: <c>16</c>, <c>10</c> or <c>8</c>, or nothing.</summary>
    private static unsafe PresentChainFormat? ResolveForcedChainFormat()
    {
        char* buffer = stackalloc char[8];
        uint length = NativeMethods.GetEnvironmentVariableW("KOLVIR_PRESENT_CHAIN", buffer, 8);

        if (length is 0 or > 8)
        {
            return null;
        }

        return PresentChainFormats.Parse(new string(buffer, 0, Math.Min((int)length, 8)));
    }

    /// <summary>Reads <c>KOLVIR_FORCE_SURFACE=extended</c>, which a colour measurement sets.</summary>
    private static unsafe bool IsForceExtendedSurface()
    {
        char* buffer = stackalloc char[16];
        uint length = NativeMethods.GetEnvironmentVariableW("KOLVIR_FORCE_SURFACE", buffer, 16);

        return length is > 0 and <= 16
            && new string(buffer, 0, (int)Math.Min(length, 16)).Equals("extended", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Reads <c>KOLVIR_FORCE_RUNG</c>: <c>1</c>, <c>2</c> or <c>3</c>, or nothing.</summary>
    private static unsafe PresentRung? ResolveForcedRung()
    {
        char* buffer = stackalloc char[4];
        uint length = NativeMethods.GetEnvironmentVariableW("KOLVIR_FORCE_RUNG", buffer, 4);

        if (length is 0 or > 4)
        {
            return null;
        }

        return buffer[0] switch
        {
            '1' => PresentRung.ScRgb,
            '2' => PresentRung.Hdr10Pq,
            '3' => PresentRung.Sdr,
            _ => null,
        };
    }

    private static bool CreateSwapChain(
        Win32D3D12Device device,
        IntPtr hwnd,
        int width,
        int height,
        out IntPtr factory,
        out IntPtr swapChain,
        out uint bufferCount,
        out IntPtr frameLatency,
        out string failure)
    {
        swapChain = IntPtr.Zero;
        bufferCount = 0;
        frameLatency = IntPtr.Zero;
        factory = CreateFactory1(out var factoryResult);

        if (factory == IntPtr.Zero)
        {
            failure = $"d3d12: no dxgi factory (0x{factoryResult:X8})";
            return false;
        }

        if (width <= 0 || height <= 0)
        {
            failure = "d3d12: window has no client area";
            Release(ref factory);
            return false;
        }

        // Three back buffers, which is what the Vulkan tier gets from the driver's own minimum and what
        // makes a drag feel attached to the pointer: with two, the CPU cannot record the next frame
        // while the compositor holds the last one, so a repaint waits a whole refresh behind input.
        // Both rungs are flip models - Direct3D 12 will not present through a bitblt swap chain - and
        // the last rung asks for two buffers for a driver that will not give three. The rungs are
        // built from FlipBufferCount, so KOLVIR_FLIP_BUFFERS=2 measures the smaller chain rather than
        // being reached only when a driver refuses the larger one.
        (int Effect, uint Buffers, string Name)[] ladder = FlipBufferCount <= 2
            ? [
                (SwapEffectFlipDiscard, 2, "flip-discard, two buffers"),
                (SwapEffectFlipSequential, 2, "flip-sequential, two buffers"),
              ]
            : [
                (SwapEffectFlipDiscard, 3, "flip-discard"),
                (SwapEffectFlipSequential, 3, "flip-sequential"),
                (SwapEffectFlipDiscard, 2, "flip-discard, two buffers"),
              ];

        List<string> refusals = [];

        // The waitable object is asked for first because it is what lets the window pace itself to the
        // display, and a chain that cannot be made with it is still a usable chain, just a laggier one.
        foreach (uint flags in (ReadOnlySpan<uint>)[SwapChainFlagFrameLatencyWaitable, 0])
        {
            foreach (var (effect, buffers, name) in ladder)
            {
                int result = 0;
                swapChain = CreateSwapChainForHwnd(factory, device.Queue, hwnd, width, height, effect, buffers, flags, out result);

                if (swapChain != IntPtr.Zero)
                {
                    bufferCount = buffers;
                    bool paced = flags != 0;

                    if (paced)
                    {
                        // The chain's pacing is configured in one place, which every path that makes or
                        // reallocates a chain calls. A handle cached here and left in a field across a
                        // reallocation would be a wait on something that never signals, which presents
                        // as repaints arriving frames apart rather than as a broken chain.
                        Win32ChainConfig.Result configuration = Win32ChainConfig.Apply(swapChain, buffers);
                        frameLatency = configuration.Waitable;
                        paced = frameLatency != IntPtr.Zero;

                        Win32PresentObservers.Current?.Configured(frameLatency, configuration.MaximumFrameLatency, buffers, "created");

                        if (Win32GlTrace.IsEnabled)
                        {
                            Win32GlTrace.Write($"kolvir-d3d12: chain configured: latency {configuration.MaximumFrameLatency}, waitable 0x{frameLatency:X}, buffers {buffers}");
                        }
                    }

                    if (refusals.Count > 0 && Win32GlTrace.IsEnabled)
                    {
                        Win32GlTrace.Write($"kolvir-d3d12: swap chain: {name} (after {string.Join(", ", refusals)})");
                    }

                    SwapChainsCreated++;
                    failure = string.Empty;
                    return true;
                }

                refusals.Add($"{name}{(flags == 0 ? ", unflagged" : string.Empty)} 0x{result:X8}");
            }
        }

        // Naming the adapter matters: a flip-model swap chain cannot cross adapters, and the name says
        // which one the device was made on when every effect was refused on it.
        failure = $"d3d12: no swap chain on {device.Renderer} ({string.Join(", ", refusals)})";
        Release(ref factory);
        return false;
    }

    /// <summary>Reports what a second of presents cost, in the same shape the Vulkan tier uses.</summary>
    /// <param name="drawTicks">Time spent drawing, flushing and submitting the frame.</param>
    /// <param name="presentTicks">Time spent inside the present call.</param>
    private void ReportTimings(long drawTicks, long presentTicks)
    {
        if (!Win32GlTrace.IsEnabled)
        {
            return;
        }

        _statsPresents++;
        _statsDraw += drawTicks;
        _statsPresent += presentTicks;
        _statsWorstDraw = Math.Max(_statsWorstDraw, drawTicks);
        _statsWorstPresent = Math.Max(_statsWorstPresent, presentTicks);

        long now = System.Diagnostics.Stopwatch.GetTimestamp();

        if (_statsStarted < 0)
        {
            _statsStarted = now;
            return;
        }

        double window = Milliseconds(now - _statsStarted);

        if (window < 1000.0)
        {
            return;
        }

        double presents = _statsPresents * 1000.0 / window;
        double count = Math.Max(1, _statsPresents);

        // Waited for on the GPU once a second, because every other figure here is the CPU's side of
        // the frame: Skia submits asynchronously, so a window whose GPU work takes longer than the
        // display's refresh looks free from the CPU while its frames arrive late. This is the number
        // that says whether the tier is waiting for the display or for the card.
        long gpuStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        _skia?.Submit(synchronous: true);
        double gpu = Milliseconds(System.Diagnostics.Stopwatch.GetTimestamp() - gpuStarted);

        Win32GlTrace.Write(
            string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"d3d12 {presents:F1} presents/s  draw {Milliseconds(_statsDraw) / count:F2}/{Milliseconds(_statsWorstDraw):F2}ms  present {Milliseconds(_statsPresent) / count:F2}/{Milliseconds(_statsWorstPresent):F2}ms  gpu {gpu:F2}ms  buffers {_bufferCount}{(_frameLatency == IntPtr.Zero ? ", unpaced" : string.Empty)}"));

        _statsStarted = now;
        _statsPresents = 0;
        _statsDraw = 0;
        _statsPresent = 0;
        _statsWorstDraw = 0;
        _statsWorstPresent = 0;
    }

    private static double Milliseconds(long ticks) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    /// <summary>
    /// Reports this process's own use of the adapter's local memory. It is printed once the surface
    /// exists and again after the first frame, because the difference between the two is what Skia's
    /// first submission costs, and because the figure task manager shows has the driver's and the
    /// compositor's overhead added to it.
    /// </summary>
    /// <param name="where">The moment the figure was taken.</param>
    private void TraceVideoMemory(string where)
    {
        if (!Win32GlTrace.IsEnabled)
        {
            return;
        }

        // Printed even when the query cannot answer: a diagnostic that goes quiet when it has nothing
        // to say leaves the reader unable to tell a missing line from a missing feature.
        if (!_device.ReportsMemory)
        {
            Win32GlTrace.Write($"kolvir-d3d12: video memory not reported (no IDXGIAdapter3), {where}");
            return;
        }

        int result = D3D12.GetVideoMemoryInfo(_device.Adapter, MemorySegmentLocal, out var info);

        if (result < 0 || info.Budget == 0)
        {
            Win32GlTrace.Write($"kolvir-d3d12: video memory not reported (0x{result:X8}), {where}");
            return;
        }

        Win32GlTrace.Write($"kolvir-d3d12: video memory {info.CurrentUsage / (1024 * 1024)} MiB local in use of {info.Budget / (1024 * 1024)} MiB, {where}");
    }

    /// <summary>Reports what Skia is holding and what it may hold.</summary>
    /// <param name="where">The moment the figure was taken.</param>
    private void TraceCache(string where)
    {
        if (!Win32GlTrace.IsEnabled || _skia is null)
        {
            return;
        }

        _skia.GetResourceCacheUsage(out int resources, out long cached);
        Win32GlTrace.Write($"kolvir-d3d12: skia cache {resources} resources, {cached / (1024 * 1024)} MiB of {_skia.GetResourceCacheLimit() / (1024 * 1024)} MiB, {where}");
    }

    private bool CreateRetained()
    {
        SKSurface? created = CreateWorkingSurface(_working);

        _retained?.Dispose();
        _retained = created;
        return _retained is not null;
    }

    /// <summary>Creates a retained surface in a working space, without touching the one in force.</summary>
    /// <param name="space">The working space to create it in.</param>
    /// <returns>The surface, or null when it could not be made.</returns>
    /// <remarks>
    /// Built beside the surface in use and swapped in only once it exists, so a surface that cannot be
    /// allocated leaves the window presenting what it had rather than with nothing - the same rule the
    /// chain reallocation follows, for the same reason.
    /// </remarks>
    private SKSurface? CreateWorkingSurface(WorkingSpace space)
    {
        if (_skia is null || _width <= 0 || _height <= 0)
        {
            return null;
        }

        // Unbudgeted on purpose, for the same reason the Vulkan tier keeps its retained texture that
        // way: this texture is the frame, so it must not be discarded under memory pressure.
        //
        // Half-float linear Rec.2020, which is the working space: eight bytes a pixel and a colour
        // management conversion on every ordinary 8-bit draw, in exchange for a blend operator that
        // mixes light rather than codes and a surface that can carry the extended range at all.
        var surface = SKSurface.Create(_skia, false, space.CreateImageInfo(_width, _height), 1, GRSurfaceOrigin.TopLeft);

        // A surface Skia allocates holds whatever was in that memory, and it is not cleared for us. The
        // flag says a full paint is owed, but a paint can be skipped, deferred or interrupted, so the
        // contents are also cleared: a retained buffer is never presented with memory in it. The colour
        // is the one the surface has always started with, which is what makes a rebuilt surface
        // indistinguishable from the one it replaced.
        surface?.Canvas.Clear(SKColors.Transparent);
        _needsFull = true;
        return surface;
    }

    /// <summary>
    /// The colour space the swap chain's buffers are in: the rung's own, never null. The surface being
    /// presented is stage 2's working space on every rung - half-float, linear, Rec.2020 - so even the
    /// 8-bit chain's target is tagged, and Skia converts linear light to sRGB on the way in.
    /// </summary>
    /// <remarks>
    /// Choosing what the chain presents in - scRGB, HDR10 PQ or sRGB, negotiated per display - is the
    /// present ladder's job, and <see cref="_present"/> is the decision. The tone map is applied to a
    /// target only when that target is linear, so it engages on scRGB, is folded into the PQ encode on
    /// the HDR10 rung, and stays out of the way of the 8-bit one, which has already clipped at white.
    /// </remarks>
    private SKColorSpace? PresentColorSpace =>
        KolvirHdrFeature.IsEnabled ? Win32PresentConversion.DestinationSpace(_present.Rung) : null;

    /// <summary>
    /// Runs the present ladder for the output the window is on and puts the result into force.
    /// </summary>
    /// <param name="width">The framebuffer width the chain should be at.</param>
    /// <param name="height">The framebuffer height the chain should be at.</param>
    /// <returns>False when no chain could be left in a presentable format, which drops the tier.</returns>
    /// <remarks>
    /// <para>
    /// <b>Renegotiation is the same operation as negotiation.</b> A window that moves to another
    /// monitor has to be asked again from scratch: the two HDR panels this was measured against report
    /// different peaks (390 and 430 nits) and disagree about where they clip, so a chain negotiated on
    /// one must not be carried silently to the other. The tone map is refitted here for the same
    /// reason, and its ceiling moves with the output.
    /// </para>
    /// <para>
    /// The ladder itself, including the format probe and the chain rebuild, lives in
    /// <see cref="Win32PresentProbe"/> because the diagnostic command asks the same question of the
    /// same objects.
    /// </para>
    /// </remarks>
    /// <summary>Applies an injected answer about the display under a negotiation, in tests only.</summary>
    private bool NegotiateRung(int width, int height) => NegotiateRung(width, height, displayCanPresentHdr: null);

    /// <summary>Runs the ladder, optionally against a stated answer about the destination display.</summary>
    /// <param name="width">The framebuffer width.</param>
    /// <param name="height">The framebuffer height.</param>
    /// <param name="displayCanPresentHdr">
    /// Whether the display has a path above white, or null to use the answer sampled with the ladder. A
    /// monitor move is the case this distinguishes: the destination's answer is a fact about the display
    /// the window arrived on, and standing in for it is how the move path is tested where there is only
    /// one display to move on.
    /// </param>
    private bool NegotiateRung(int width, int height, bool? displayCanPresentHdr)
    {
        if (!KolvirHdrFeature.IsEnabled)
        {
            // No ladder in this image. The fields this method would set are already at their SDR values -
            // B8G8R8A8_UNORM, colour space 0 never set, the identity tone map, no filter, no settle
            // window - so there is nothing to do and nothing to undo. This is the branch that makes an
            // application that never opted in present exactly as it did before the ladder existed.
            return true;
        }

        if (_probe is null)
        {
            return false;
        }

        // Reset here, not at the end: the move line reads it, and a stale true from an earlier move would
        // report a reallocation that this one did not do.
        _lastReallocationHappened = false;

        // The output is asked on a throwaway 64x64 chain, so this one is only touched when the answer
        // changes its format or its size. Probing by resizing the live chain is what made a monitor
        // change cost a second on the UI thread: three full release-and-reallocate cycles of the
        // window's own buffers, in formats the running window then threw away again.
        var previousRung = _present.Rung;
        var answers = Win32PresentProbe.SampleOutput(_device, _factory, _hwnd);
        var chosen = _probe.Decide(answers, HdrPreference, out var capabilities, out int status);

        if (chosen is null)
        {
            Win32GlTrace.Write($"kolvir-d3d12: present ladder found no presentable chain format (0x{status:X8})");

            // Nothing is decided, so nothing may be lost either: the chain that is presenting stays, and
            // a surface that a previous step released is put back so the next frame still goes out.
            EnsureRetained();
            return false;
        }

        // The output's own answer about whether it has an HDR path, taken fresh: on a monitor move this is
        // the fact that changed, and it is what the working surface is resolved against.
        DisplayCanPresentHdr = displayCanPresentHdr
            ?? DisplayPath.MayPresentHdr(capabilities.Color.IsKnown, capabilities.Color.ColorSpace);

        if (ForcedRung is { } forced && forced != chosen.Rung)
        {
            // A measurement switch, not a preference: the rung's chain format and its colour space are
            // forced together, because the colour question is asked at the level of the pair.
            chosen = PresentNegotiation.Of(forced, chosen.Support, chosen.Rejections, forced: true);

            if (Win32GlTrace.IsEnabled)
            {
                Win32GlTrace.Write($"kolvir-d3d12: rung forced to {(int)forced} by KOLVIR_FORCE_RUNG");
            }
        }

        if (!_probe.Holds(chosen.Format, width, height))
        {
            // Recorded for the move line: whether the chain's buffers were released and rebuilt is the
            // difference between a move that costs a reallocation and one that costs a comparison.
            _lastReallocationHappened = true;

            if (!Reallocate(chosen.Format, width, height, out status))
            {
                return false;
            }
        }

        _chainFormat = _probe.Format;
        _capabilities = capabilities;
        _present = chosen;
        _toneMap = ToneMap.For(capabilities);
        _presentFilter = Win32PresentConversion.Filter(chosen, _toneMap, capabilities.SdrWhiteLevelNits);
        ApplyColorSpace();
        // The read the ladder already took to gate the rung is the settle window's first sample, so a
        // path that is already in the mode it needs closes the window here and nothing is watched.
        _settle = PresentSettle.Begin(
            chosen.Rung,
            capabilities.Color.IsKnown ? capabilities.Color.ColorSpace : DisplayColorSpace.Unknown);
        _settleStarted = System.Diagnostics.Stopwatch.GetTimestamp();

        TraceLadder();

        _upgradeRequested = false;

        // The rung follows the output, and the working surface follows the preference resolved against
        // this output. Both are settled here, after the chain is in its new format and before any frame
        // can be drawn: a move onto a display with an HDR path is an upgrade, and an upgrade that only
        // changed the chain would leave a window presenting an 8-bit surface through a chain built for
        // light above white.
        bool surface = SettleWorkingSurface();

        RebuildPresentState();

        if (_present.Rung != previousRung)
        {
            // Frames are never delayed by capability negotiation, so the change lands between them and
            // the ones in between are the old rung's. Both numbers, every time: "asked, adopted n
            // frames later, presented rung X meanwhile" is information a reader can act on, and a
            // silent switch is not.
            Win32GlTrace.Write(
                $"kolvir-d3d12: rung {(int)previousRung} -> {(int)_present.Rung}, adopted {_frames - _upgradeAskedAt} frame(s) after it was asked for, presenting rung {(int)previousRung} in between");
        }

        return surface;
    }

    /// <summary>
    /// The working surface the preference resolves to for <b>this</b> output, rebuilt only when it differs
    /// from the one the window has.
    /// </summary>
    /// <returns>True when the window has a surface to draw into afterwards.</returns>
    /// <remarks>
    /// <para>
    /// <b>The rung follows the output; the working surface follows the preference for that output.</b>
    /// A resize decides neither. A monitor move decides the rung, and it decides the surface too, because
    /// the fact that changed is whether this display has a path above white - which is the whole meaning
    /// of <see cref="HdrPreference.Auto"/>. The two are one decision, taken in one place, so creation, a
    /// preference change and a monitor move cannot answer it three different ways.
    /// </para>
    /// <para>
    /// On the shipped default this is free and changes nothing: <see cref="HdrPreference.SdrOnly"/>
    /// resolves to the SDR surface on every display, so the comparison finds them equal and no surface is
    /// built. That is what keeps dragging a window that never opted in exactly as cheap as it was.
    /// </para>
    /// </remarks>
    private bool SettleWorkingSurface()
    {
        WorkingSpace resolved = DisplayPath.WorkingSurface(
            HdrPreference,
            backendCanPresentHdr: true,
            displayHasHdrPath: DisplayCanPresentHdr || ForceExtendedSurface);

        // A reallocation releases the surface, so "different" is not the only reason to build one: the
        // window owes itself a surface whenever it has none, whatever the answer says.
        // The two working spaces are the 8-bit one and the extended one, and the extended one holds the
        // same colour space as the 8-bit one, so what tells them apart now is the range, not the space.
        if (_retained is not null && resolved.CarriesExtendedRange == _working.CarriesExtendedRange)
        {
            return true;
        }

        // Built beside the surface in use and swapped in only once it exists: an upgrade that cannot
        // allocate its new surface leaves the window presenting on the old one, which is the same rule
        // the chain follows and the difference between a late upgrade and a dark window.
        SKSurface? replacement = CreateWorkingSurface(resolved);

        if (replacement is null)
        {
            Win32GlTrace.Write(
                $"kolvir-d3d12: could not build a {resolved.Name} working surface at {_width}x{_height}; keeping {_working.Name}");
            return _retained is not null;
        }

        _retained?.Dispose();
        _retained = replacement;
        _working = resolved;
        return true;
    }

    /// <summary>
    /// Tells the chain which colour space to present in, and applies the HDR10 metadata on the rung
    /// that carries it.
    /// </summary>
    /// <remarks>
    /// The SDR rung is left alone when the chain has never been set: <c>RGB_FULL_G22_NONE_P709</c> is
    /// what an HWND flip chain is in by construction, so a window that only ever lands on the SDR rung
    /// makes no colour-space call at all and presents exactly as it did before the ladder existed. A
    /// window that comes down from a higher rung is a different case and is set back explicitly.
    /// </remarks>
    private void ApplyColorSpace()
    {
        if (!KolvirHdrFeature.IsEnabled)
        {
            // No colour-space call at all in this image: an HWND flip chain is RGB_FULL_G22_NONE_P709 by
            // construction, which is precisely what develop presented with and what this branch keeps.
            return;
        }

        if (_present.Rung == PresentRung.Sdr && _colorSpaceSet < 0)
        {
            return;
        }

        var applied = Win32PresentProbe.Apply(_swapChain, _present, _capabilities);

        if (applied.ColorSpaceResult < 0)
        {
            Win32GlTrace.Write(
                $"kolvir-d3d12: colour space {(int)_present.ColorSpace} refused (0x{applied.ColorSpaceResult:X8}){(_present.IsForced ? " (forced)" : string.Empty)}");
            return;
        }

        _colorSpaceSet = (int)_present.ColorSpace;

        if (_present.Rung == PresentRung.Hdr10Pq && !applied.MetadataSet && Win32GlTrace.IsEnabled)
        {
            // A PQ chain with no block is not invented: the ladder drops the rung when the display
            // reported no luminance, so the only way here is a forced measurement chain.
            Win32GlTrace.Write("kolvir-d3d12: HDR metadata not set (no luminances reported)");
        }
    }

    /// <summary>Reports the rung in force, and what the decision was made from.</summary>
    private void TraceLadder()
    {
        if (!KolvirHdrFeature.IsEnabled || !Win32GlTrace.IsEnabled)
        {
            return;
        }

        Win32GlTrace.Write($"kolvir-d3d12: present {_present.Describe()}");

        if (_capabilities.SdrWhiteLevelNits is { } white)
        {
            Win32GlTrace.Write(
                _capabilities.MaxLuminanceInSdrWhite is { } peak
                    ? $"kolvir-d3d12: display path SDR white {white:F0} nits, peak {peak:F2}x white"
                    : $"kolvir-d3d12: display path SDR white {white:F0} nits, peak not reported");
        }

        Win32GlTrace.Write(
            _toneMap.IsIdentity
                ? "kolvir-d3d12: tone map identity (ceiling unknown)"
                : $"kolvir-d3d12: tone map ceiling {_toneMap.Ceiling:F2}x SDR white, knee {_toneMap.Knee:F2}x");
    }

    /// <summary>
    /// Re-reads the output's reported colour space once the settle window has waited long enough for a
    /// sample, and closes the window when it agrees or its limits pass.
    /// </summary>
    /// <remarks>
    /// The re-read is the capability query again, which walks adapters and outputs, so it is taken on
    /// the settle window's own cadence rather than every frame: thirty samples across four seconds is
    /// what the spike watched, and the window is only open until it can answer.
    /// </remarks>
    private void SampleSettle()
    {
        if (!KolvirHdrFeature.IsEnabled)
        {
            return;
        }

        if (_settle is not { IsPending: true } settle)
        {
            return;
        }

        double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - _settleStarted) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        if (!settle.IsSampleDue(elapsed))
        {
            return;
        }

        var reported = Win32DisplayCapabilities.Query(_hwnd, _swapChain).Color;
        var colorSpace = reported.IsKnown ? reported.ColorSpace : DisplayColorSpace.Unknown;

        var outcome = settle.Sample(colorSpace, elapsed);

        if (outcome != PresentSettleOutcome.Pending)
        {
            // The settle window closing is a state change like any other, so the snapshot moves with it.
            RebuildPresentState();

            if (Win32GlTrace.IsEnabled)
            {
                Win32GlTrace.Write($"kolvir-d3d12: present settle {settle.Describe()}");
            }
        }
        else
        {
            RebuildPresentState();
        }
    }


    /// <summary>
    /// Waits for the chain to hand its buffers back, so they can be resized or released.
    /// </summary>
    /// <remarks>
    /// A paced flip chain keeps the buffer it last presented until it signals that it can take another
    /// frame, and <c>ResizeBuffers</c> fails with <c>DXGI_ERROR_INVALID_CALL</c> while any buffer is
    /// still referenced. Draining the queue does not release that one - the reference is the
    /// compositor's - so the wait is part of releasing rather than part of presenting. It went unnoticed
    /// for as long as the waitable flag was written with the wrong value, because no chain was ever
    /// created with pacing on.
    /// </remarks>
    /// <summary>
    /// Waits for the frame a paced chain has in flight, if there is one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A flip chain with a frame-latency object signals it when a presented frame retires, and DXGI
    /// refuses <c>ResizeBuffers</c> while the app still holds one. Waiting is therefore a courtesy to
    /// the resize, not a requirement of it: the authoritative answer is the <c>HRESULT</c>.
    /// </para>
    /// <para>
    /// <b>It is skipped when nothing has been presented since the last wait, and it is bounded at
    /// 100 ms.</b> Unconditional, it cost a full second per resize on this machine - a window that has
    /// not presented since its last resize never signals the object, so the wait ran its whole timeout
    /// on every <c>WM_SIZE</c>, which is a second of frozen window at any size.
    /// </para>
    /// </remarks>
    private void WaitForPresentBuffers()
    {
        if (_frameLatency == IntPtr.Zero || !_presentedSinceWait)
        {
            return;
        }

        _presentedSinceWait = false;
        NativeMethods.WaitForSingleObject(_frameLatency, FrameLatencyWaitMilliseconds);
    }

    /// <summary>
    /// How long a resize waits for a paced frame to retire before reallocating anyway.
    /// </summary>
    /// <remarks>
    /// A couple of milliseconds, not a hundred. The waitable object is a courtesy: DXGI answers the
    /// question authoritatively in <c>ResizeBuffers</c>, and a wait that expires is a frame that goes
    /// out a moment later rather than a window that stops moving. A hundred milliseconds per size
    /// message during a resize storm is a stall with a ceiling, which is what this was.
    /// </remarks>
    private const uint FrameLatencyWaitMilliseconds = 2;

    /// <summary>
    /// True when <c>KOLVIR_NO_PACING=1</c> took the paced wait out of the present path entirely.
    /// </summary>
    /// <remarks>
    /// A measurement switch, not a feature: the only way to answer whether the wait is the cost is to
    /// run the same burst with the wait gone and compare the two traces.
    /// </remarks>
    private static readonly bool PacingDisabled = Environment.GetEnvironmentVariable("KOLVIR_NO_PACING") is "1" or "true" or "yes";

    /// <summary>
    /// Releases the chain's buffers and reallocates them in a format, at a size.
    /// </summary>
    /// <remarks>
    /// Every reference to a back buffer has to be gone before DXGI will reallocate them, and the queue
    /// has to have finished with them, so the work is drained here rather than left running behind a
    /// resize that would fail with <c>DXGI_ERROR_INVALID_CALL</c>. The cache is emptied after the drain
    /// for the same reason: a wrapper Skia kept from a frame counts as a live reference on its buffer.
    /// </remarks>
    private bool Reallocate(PresentChainFormat format, int width, int height, out int status)
    {
        // No wait here: the drain below is what makes the buffers releasable, and develop's resize path
        // proves it - it does exactly this sequence and never waits on the chain. A wait in this path was
        // new behaviour keyed on the size message, and a size message cannot change what the chain is.
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        _lastResizeWaitMilliseconds = 0;

        DropRetainedBuffer();
        _skia?.Flush();
        _skia?.Submit(synchronous: true);
        _skia?.PurgeResources();

        long reallocating = System.Diagnostics.Stopwatch.GetTimestamp();

        // With the HDR path in the image the probe owns the reallocation, because it also has to replace
        // the chain handle the ladder negotiated against. Without it there is no probe, and this is the
        // same two calls the probe makes: ResizeBuffers, then the pacing configuration every chain is
        // configured through. Same format, same flags, same handle - which is what makes the non-opted-in
        // image present exactly as develop did.
        bool resized;
        IntPtr waitable;

        if (KolvirHdrFeature.IsEnabled)
        {
            resized = _probe!.ResizeTo(format, width, height, out status, out waitable);
        }
        else
        {
            status = D3D12.ResizeBuffers(_swapChain, _bufferCount, width, height, format.DxgiFormat(), _chainFlags);
            Win32ChainConfig.Result configuration = status >= 0 ? Win32ChainConfig.Apply(_swapChain, _bufferCount) : default;
            waitable = configuration.Waitable;
            resized = status >= 0;

            if (resized)
            {
                Win32PresentObservers.Current?.Configured(waitable, configuration.MaximumFrameLatency, _bufferCount, "resized");
            }
        }

        _lastResizeMilliseconds = Elapsed(reallocating);

        if (resized)
        {
            // The handle belongs to the chain, so the chain's answer replaces the one that was here
            // before. A stale handle names an object nothing signals: every wait then runs its bound and
            // the window's repaints arrive frames apart while the pump is idle, which is the fault this
            // exists to make impossible.
            if (waitable != _frameLatency)
            {
                if (_frameLatency != IntPtr.Zero)
                {
                    NativeMethods.CloseHandle(_frameLatency);
                }

                _frameLatency = waitable;
            }

            return true;
        }

        Win32GlTrace.Write($"kolvir-d3d12: the chain would not take {format} at {width}x{height} (0x{status:X8})");

        // The retained surface was released above so the driver would let the buffers go, and the chain
        // did not take the new format. Rebuilding it here is what lets the window keep presenting on the
        // chain it still has: without it the tier has no surface to draw into and every frame after a
        // failed reallocation is dropped, which is the shape of "the UI stopped painting".
        EnsureRetained();
        return false;
    }

    /// <summary>
    /// Restores the retained surface if a reallocation left the window without one.
    /// </summary>
    /// <returns>True when there is a surface to draw into afterwards.</returns>
    /// <remarks>
    /// <b>A chain reallocation owes the window a surface.</b> It releases the retained buffer before the
    /// driver will let the chain's buffers go - and then it can fail, which is what a move from an HDR
    /// output to an SDR one looks like when the new rung's format will not take: the window is left with
    /// a chain it can present through and nothing to present. Every path that reallocates therefore ends
    /// here, and the surface is rebuilt in whatever working space the window already had, so the frame
    /// that follows is a full repaint of a cleared surface rather than a stale one.
    /// </remarks>
    private bool EnsureRetained() => _retained is not null || CreateRetained();

    /// <summary>
    /// Changes what this window draws with, on the window it is already drawing on.
    /// </summary>
    /// <param name="preference">What the application now wants.</param>
    /// <returns>True when the rung and the working surface are in force afterwards.</returns>
    /// <remarks>
    /// <para>
    /// <b>No new window.</b> A tier's window binds to it when the chain is created, which is why the
    /// graphics-acceleration switch rebuilds the window: the new tier's API leaves its own marks on the
    /// handle. A preference change leaves the API alone - Direct3D 12 on the same window, before and
    /// after - so the chain is reallocated in place, which is the same call the ladder already makes when
    /// it adopts a rung. A window that is thrown away and remade is a window that can stop receiving size
    /// messages, and that is exactly what the reader saw: resizing worked until the toggle was pressed.
    /// </para>
    /// <para>
    /// The working surface is the other half: the retained buffer is rebuilt in the space the preference
    /// resolves to, so the window draws into a surface that can carry light above white rather than
    /// presenting a float chain from an 8-bit surface.
    /// </para>
    /// </remarks>
    internal bool ApplyPreference(HdrPreference preference)
    {
        HdrPreference = preference;

        // One function decides the chain and the surface, for a preference change exactly as for a
        // monitor move and for creation: the rung from the output, the surface from the preference
        // resolved against that same output.
        if (!NegotiateRung(_width, _height))
        {
            return false;
        }

        _needsFull = true;
        return _retained is not null;
    }

    /// <summary>Whether the display this tier was built for reports a path an HDR rung could use.</summary>
    /// <remarks>
    /// Recorded where the ladder samples the output, because the working surface depends on it: the same
    /// preference gives a different surface on an HDR output and on an SDR one. A monitor move re-samples
    /// it, which is the one thing that can change it - and that is why a move can rebuild the surface.
    /// </remarks>
    internal bool DisplayCanPresentHdr { get; private set; }

    /// <summary>The display this window last negotiated against, by GDI name.</summary>
    private string _outputName = "unknown";

    /// <summary>Whether the last negotiation released and rebuilt the chain's buffers.</summary>
    private bool _lastReallocationHappened;

    /// <summary>The working surface this tier was built with, by name.</summary>
    internal string WorkingSurfaceName => _working.Name;

    /// <summary>
    /// The space the retained surface holds, for the painter to convert into, or null when it holds sRGB.
    /// </summary>
    internal SKColorSpace? SurfaceWorkingSpace => _working.CarriesExtendedRange ? _working.ColorSpace : null;

    /// <summary>Milliseconds since a stopwatch reading.</summary>
    private static double Elapsed(long since) =>
        (System.Diagnostics.Stopwatch.GetTimestamp() - since) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    public bool Resize(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return false;
        }

        if (_skia is not null && _retained is not null && _width == width && _height == height)
        {
            _needsFull = true;
            return true;
        }

        // A size change reallocates the chain in the format it is already in and re-decides nothing.
        // The format, the colour space, the tone map and the settle window belong to the output; a
        // window getting wider does not change any of them, and asking again used to mean three
        // throwaway chains built and released per WM_SIZE. Only RenegotiateOutput runs the ladder.
        //
        // The format the chain is already in is the probe's when there is a probe, and the tier's own
        // field when the HDR path is not in the image - which is where that field is still the 8-bit
        // format the chain was created in.
        PresentChainFormat chainFormat = KolvirHdrFeature.IsEnabled ? _probe!.Format : _chainFormat;

        if (!Reallocate(chainFormat, width, height, out int status))
        {
            Win32GlTrace.Write($"kolvir-d3d12: resize to {width}x{height} left no presentable chain (0x{status:X8})");
            return false;
        }

        _width = width;
        _height = height;
        TraceResize(width, height);

        long building = System.Diagnostics.Stopwatch.GetTimestamp();
        bool retained = CreateRetained();
        double retainedIn = Elapsed(building);

        Win32PresentObservers.Current?.Applied(
            width,
            height,
            PresentNegotiation.FormatName(chainFormat),
            _lastResizeWaitMilliseconds,
            _lastResizeMilliseconds,
            retainedIn);

        return retained;
    }

    /// <summary>
    /// Runs the ladder again without resizing, for the moments the output can change under a window
    /// whose size does not: another monitor, a display mode change, a DPI change.
    /// </summary>
    /// <remarks>
    /// The chain's buffers are released before DXGI will reallocate them in a different format, so the
    /// work is drained first for the same reason a resize drains it. A rung that keeps the same format
    /// costs nothing here - and on the shipped <see cref="HdrPreference.SdrOnly"/> default nothing can
    /// ever change, so a drag on an ordinary application still costs one comparison.
    /// </remarks>
    public void RenegotiateOutput() => RenegotiateOutput(displayCanPresentHdr: null);

    /// <summary>
    /// Runs the ladder against a stated answer about the destination display, so the move path can be
    /// driven where there is only one display to move on.
    /// </summary>
    /// <param name="displayCanPresentHdr">
    /// Whether the destination display has a path above white, or null to ask the display the window is
    /// on. A test passes this; production passes null.
    /// </param>
    internal void RenegotiateOutput(bool? displayCanPresentHdr)
    {
        if (!KolvirHdrFeature.IsEnabled || _skia is null || _swapChain == IntPtr.Zero)
        {
            // A window whose image has no ladder has nothing to renegotiate, and must not spend a
            // capability query on a monitor move: that query is the cost this branch exists to avoid.
            return;
        }

        // Recorded so the log can say how long an upgrade took in frames rather than in adjectives: a
        // rung change that arrives late is fine, and a rung change that nobody can see arrived at all
        // is not. The frames in between go out on the chain that is already working.
        _upgradeAskedAt = _frames;
        var previous = _present.Rung;
        string from = _outputName;
        bool wasLinear = _working.CarriesExtendedRange;

        bool negotiated = NegotiateRung(_width, _height, displayCanPresentHdr);

        _outputName = Win32DisplayCapabilities.MonitorName(_hwnd);

        // One line per move, and it is the line that says whether the window can still paint: the display
        // it came from and the one it arrived on, the rung before and the ladder's answer, whether the
        // chain's buffers were rebuilt, whether a surface exists afterwards, and - once a frame follows -
        // how long the window went without painting. A move that ends with no retained surface or no chain
        // is a dead window, and it says so here instead of leaving it to be inferred from a black screen.
        Win32PresentObservers.Current?.Moved(
            from,
            _outputName,
            Rung(previous),
            negotiated ? Rung(_present.Rung) : $"none (refused, {Rung(previous)} stays)",
            reallocated: _lastReallocationHappened,
            retained: _retained is not null,
            chain: _swapChain != IntPtr.Zero);

        if (!negotiated)
        {
            Win32GlTrace.Write($"kolvir-d3d12: renegotiation left no presentable chain; rung {(int)previous} keeps presenting");
        }
        else if (wasLinear != _working.CarriesExtendedRange)
        {
            // The upgrade is the pair, not the chain: a window that moves onto a display with an HDR path
            // while the preference is Automatic gains the half-float surface and the rung together, and a
            // window that leaves it gives the memory back.
            Win32GlTrace.Write(
                $"kolvir-d3d12: working surface {_working.Name}, {(_working.CarriesExtendedRange ? "bought" : "released")} by the move to {_outputName}");
        }
    }

    /// <summary>A rung's name, for a report a person reads.</summary>
    /// <param name="rung">The rung.</param>
    private static string Rung(PresentRung rung) => rung switch
    {
        PresentRung.ScRgb => "scRGB (1)",
        PresentRung.Hdr10Pq => "HDR10 PQ (2)",
        _ => "sRGB (3)",
    };

    /// <summary>
    /// Reports where the chain and the window's client area stand after a resize.
    /// </summary>
    /// <remarks>
    /// The client area has already changed by the time <c>WM_SIZE</c> arrives, so the frame between the
    /// window resize and the next present is the one that runs at the old size. The line says both
    /// numbers, which is what tells a later reader whether a sign of the chain lagging the client area
    /// is the expected single frame or something worse.
    /// </remarks>
    private void TraceResize(int width, int height)
    {
        if (!Win32GlTrace.IsEnabled)
        {
            return;
        }

        var client = default(NativeMethods.RECT);
        NativeMethods.GetClientRect(_hwnd, out client);
        var (chainWidth, chainHeight, _, chainFormat) = DescribeChain(_swapChain);
        Win32GlTrace.Write(
            $"kolvir-d3d12: resize {width}x{height} chain {chainWidth}x{chainHeight} {PresentNegotiation.FormatName(_chainFormat)} (0x{chainFormat:X2}) client {client.Right}x{client.Bottom}");
    }

    public Win32PresentResult Present()
    {
        long presentedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        GRContext? skia = _skia;
        SKSurface? retained = _retained;

        if (skia is null || retained is null || _swapChain == IntPtr.Zero)
        {
            return Win32PresentResult.RetryDirect;
        }

        // The chain signals this handle when it can take another frame. Waiting here is what stops the
        // window running ahead of the display: without it a repaint on every mouse move queues frames
        // faster than they are shown, and the picture on screen is the oldest of them rather than the
        // newest. A timeout is not a failure - a minimised or occluded window may never signal - so the
        // frame is drawn anyway and the present decides what happens next.
        double waitedMilliseconds = 0;
        bool waitHitBound = false;

        if (_frameLatency != IntPtr.Zero && !PacingDisabled)
        {
            // Two milliseconds, whatever the window is doing. The waitable object bounds how far the
            // window can run ahead of the display, which is a nicety; the message pump being free is not,
            // and a present that blocks it stops the window being moved, hover states and clicks. A frame
            // that arrives late is the cheaper failure, so the frame goes out whether or not it signalled.
            long waitStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            uint signalled = NativeMethods.WaitForSingleObject(_frameLatency, FrameLatencyWaitMilliseconds);

            waitedMilliseconds = Elapsed(waitStarted);
            waitHitBound = signalled != NativeMethods.WaitObject0;
        }
        else
        {
            // The chain would not give up its waitable handle, so the queue is bounded the other way:
            // waiting for the work already submitted means at most one frame is in flight either side
            // of the queue, which is the property that keeps a drag attached to the pointer.
            skia.Submit(synchronous: true);
        }

        int index = GetCurrentBackBufferIndex(_swapChain);
        IntPtr resource = GetBuffer(_swapChain, index);

        if (resource == IntPtr.Zero)
        {
            return Win32PresentResult.Lost;
        }

        long drawStarted = System.Diagnostics.Stopwatch.GetTimestamp();

        try
        {
            // PRESENT, not RENDER_TARGET: DXGI hands the buffer back in the state it was presented in,
            // and Skia transitions it itself for the duration of the drawing it is asked to do. The
            // wrapper is disposed as soon as the surface has been made from it, because it holds a
            // reference on the buffer and DXGI will not reallocate a chain that still has one.
            var info = new GRD3DTextureResourceInfo
            {
                Resource = resource,
                ResourceState = ResourceStatePresent,
                Format = (uint)_chainFormat.DxgiFormat(),
                SampleCount = 1,
                LevelCount = 1,
            };

            // The colour type and the colour space are the rung's, and they are what make the last
            // conversion happen: on scRGB Skia converts the working surface's Rec.2020 light into
            // Rec.709 light and writes half floats, on the HDR10 rung the surface is tagged as the
            // working space so the filter is handed unconverted light, and on the SDR rung the target
            // is the untagged 8-bit one this tier has always presented through.
            SKColorType colorType = Win32PresentConversion.FrameColorType(_chainFormat);
            SKColorSpace? colorSpace = PresentColorSpace;

            // A render target, not a texture: it is what the buffer is, and a texture wrapper leaves
            // Skia to decide the buffer cannot be drawn into directly. The texture route is kept as a
            // fallback because a context that will not accept the render target should still present.
            using var renderTarget = new GRBackendRenderTarget(_width, _height, info);
            SKSurface? frame = SKSurface.Create(skia, renderTarget, GRSurfaceOrigin.TopLeft, colorType, colorSpace);
            using var texture = frame is null ? new GRBackendTexture(_width, _height, info) : null;

            if (frame is null)
            {
                frame = SKSurface.Create(skia, texture!, GRSurfaceOrigin.TopLeft, 1, colorType, colorSpace);
            }

            if (frame is null)
            {
                return Win32PresentResult.RetryDirect;
            }

            using (frame)
            {
                if (!_targetTraced && Win32GlTrace.IsEnabled)
                {
                    _targetTraced = true;
                    Win32GlTrace.Write($"kolvir-d3d12: presenting through a {(texture is null ? "render target" : "texture")}");
                }

                using (var snapshot = retained.Snapshot())
                {
                    if (snapshot is not null)
                    {
                        // Src, not the default SrcOver: the image covers the back buffer and is
                        // opaque, so blending would only make the card read the destination for
                        // every pixel.
                        //
                        // The tone map rides on this paint. On the scRGB rung the target is linear, so
                        // Skia hands the filter linear light and the shoulder is the shoulder in
                        // light; on the HDR10 rung the target is the working space, so the filter
                        // holds the same operator and then encodes its result as PQ; on the SDR rung
                        // there is no filter, because an 8-bit target has already clipped at white.
                        using var paint = new SKPaint
                        {
                            BlendMode = SKBlendMode.Src,
                            ColorFilter = KolvirHdrFeature.IsEnabled ? _presentFilter : null,
                        };
                        frame.Canvas.DrawImage(snapshot, 0f, 0f, new SKSamplingOptions(SKFilterMode.Nearest), paint);

                        if (KolvirHdrFeature.IsEnabled && Win32PresentObservers.WantsFrameColours && _frames < 3)
                        {
                            Win32PresentObservers.Current?.FrameColour(_frames, (int)_present.Rung, _working.Name, _width / 2, (int)(_height * 0.6f), retained, frame);
                        }
                    }
                }

                // Waited for, not merely submitted. Skia keeps everything a submission references -
                // this frame's surface, its render target, the command list's allocator - alive until
                // the GPU retires it, and DXGI's present does not wait for the command queue. A
                // repaint that arrives faster than the card retires frames therefore queues without a
                // bound: each repaint leaves its frame objects in that queue, so process memory and
                // driver handles climb at the repaint rate and the picture on screen falls further
                // behind the pointer with them. Waiting here makes one frame in flight the ceiling,
                // which is the rule the unpaced path above already follows and the property that
                // keeps a drag attached to the pointer.
                skia.Flush();
                skia.Submit(synchronous: true);
            }
        }
        finally
        {
            Release(ref resource);
        }

        long drawnAt = System.Diagnostics.Stopwatch.GetTimestamp();
        int result = D3D12.Present(_swapChain);
        long presentTicks = System.Diagnostics.Stopwatch.GetTimestamp() - drawnAt;

        // DXGI_STATUS_OCCLUDED is a success code for a hidden window, so it is checked before the
        // general success case rather than being left to the catch-all.
        if (result == StatusOccluded || result >= 0)
        {
            _frames++;
            _presentedSinceWait = true;
            Win32PresentObservers.Current?.Frame(_width, _height, Win32PresentObservers.LastPaintMilliseconds, 0, waitedMilliseconds, waitHitBound, Elapsed(drawnAt), Win32PresentObservers.SizedRecently, presented: true);
            Win32PresentObservers.Current?.Presented(Elapsed(presentedAt));
            ReportTimings(drawnAt - drawStarted, presentTicks);
            SampleSettle();

            if (!_memoryTraced)
            {
                _memoryTraced = true;
                TraceCache("after the first frame");
                TraceVideoMemory("after the first frame");
            }
            else if (_frames % TraceFrameInterval == 0)
            {
                // A figure that keeps climbing is a leak and a figure that settles is the cost of the
                // backend, so the trace is repeated slowly for as long as the window runs.
                TraceCache($"after {_frames} frames");
                TraceVideoMemory($"after {_frames} frames");
            }

            return Win32PresentResult.Presented;
        }

        return Win32PresentResult.Lost;
    }

    public void Dispose()
    {
        // Same order as a resize, and for the same reason: the buffers cannot go while a frame is
        // still referencing them, and Skia's context holds the ones it drew into.
        WaitForPresentBuffers();
        DropRetainedBuffer();

        if (KolvirHdrFeature.IsEnabled)
        {
            _presentFilter?.Dispose();
        }

        _skia?.Flush();
        _skia?.Submit(synchronous: true);
        _skia?.Dispose();
        _skia = null;
        // The handle belongs to the caller, so it is closed here rather than left to the chain.
        if (_frameLatency != IntPtr.Zero)
        {
            NativeMethods.CloseHandle(_frameLatency);
        }

        Release(ref _swapChain);
        Release(ref _factory);
        _device.Dispose();
    }
}
