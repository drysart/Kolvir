using static Kolvir.Backend.Win32.D3D12;

namespace Kolvir.Backend.Win32;

/// <summary>What one pass of the present ladder over a real chain did.</summary>
/// <param name="ColorSpace">The <c>DXGI_COLOR_SPACE_TYPE</c> the chain was set to.</param>
/// <param name="ColorSpaceResult">The <c>HRESULT</c> of <c>SetColorSpace1</c>, or 0 when it was not called.</param>
/// <param name="MetadataResult">The <c>HRESULT</c> of <c>SetHDRMetaData</c>, or 0 when it was not called.</param>
/// <param name="MetadataSet">Whether a metadata block was actually handed to the chain.</param>
internal readonly record struct PresentApplied(
    DisplayColorSpace ColorSpace,
    int ColorSpaceResult,
    int MetadataResult,
    bool MetadataSet);

/// <summary>
/// What one colour space answered on one chain, exactly as <c>CheckColorSpaceSupport</c> answered it.
/// </summary>
/// <param name="ColorSpace">The <c>DXGI_COLOR_SPACE_TYPE</c> asked about.</param>
/// <param name="Result">The <c>HRESULT</c>.</param>
/// <param name="Flags">The support bits, whose bit 0 is <c>PRESENT</c>.</param>
internal readonly record struct PresentSpaceAnswer(int ColorSpace, int Result, uint Flags);

/// <summary>One rung's colour-space answers, asked on that rung's own chain format.</summary>
/// <param name="Rung">The rung the questions belong to.</param>
/// <param name="Format">The chain format they were asked on.</param>
/// <param name="ResizeResult">The <c>HRESULT</c> of the resize that put the chain in that format.</param>
/// <param name="Answers">The raw answer for colour spaces 0, 1 and 12, or empty when the format was refused.</param>
internal readonly record struct PresentRungAnswer(
    PresentRung Rung,
    PresentChainFormat Format,
    int ResizeResult,
    IReadOnlyList<PresentSpaceAnswer> Answers);

/// <summary>
/// Runs the present ladder against one swap chain and puts the result into force on it.
/// </summary>
/// <remarks>
/// <para>
/// <b>One implementation, two callers.</b> The Direct3D 12 surface and the diagnostic command ask the
/// same question of the same objects, so they share this: the surface keeps an instance for the
/// lifetime of its chain, and a report builds one per monitor. A second copy of the loop is where the
/// two would quietly stop agreeing about what the ladder does.
/// </para>
/// <para>
/// <b>The format is probed by asking for it.</b> A rung cannot be chosen on the strength of a
/// colour-space answer alone, because a flip chain's accepted formats are the driver's decision:
/// <c>ResizeBuffers</c> carries the format, so a refusal is an answer the ladder records rather than
/// a failure the tier dies of. After the chain is rebuilt in a rung's format the colour-space question
/// is asked again, because it is a different chain that answers.
/// </para>
/// </remarks>
internal sealed class Win32PresentProbe
{
    /// <summary>How many times a throwaway chain has been built to ask the output a question.</summary>
    /// <remarks>
    /// A size change must create none: it reallocates the chain in the format that is already
    /// negotiated. This counter is what lets a test hold that separation down instead of trusting the
    /// call graph, because the two paths shared one entry point once and the resize path silently grew
    /// three chain creations per <c>WM_SIZE</c>.
    /// </remarks>
    internal static int ChainProbes { get; private set; }

    /// <summary>How many times the ladder has been evaluated.</summary>
    internal static int LadderEvaluations { get; private set; }

    /// <summary>How many swap chains the probe has created, one per sampling.</summary>
    internal static int ChainsCreated { get; private set; }

    /// <summary>Forgets the counts, for a test that measures its own window of work.</summary>
    internal static void ResetCounters()
    {
        ChainProbes = 0;
        LadderEvaluations = 0;
        ChainsCreated = 0;
    }

    private readonly IntPtr _hwnd;
    private readonly IntPtr _swapChain;
    private readonly uint _bufferCount;
    private readonly uint _chainFlags;
    private readonly PresentChainFormat? _forced;

    /// <summary>Builds a probe over the chain a window is presenting through.</summary>
    /// <param name="hwnd">The window, borrowed.</param>
    /// <param name="swapChain">The chain, borrowed: the probe never releases it.</param>
    /// <param name="bufferCount">The chain's buffer count, which a flip chain insists on keeping.</param>
    /// <param name="forced">A chain format a measurement switch asks for, or null.</param>
    /// <param name="chainFlags">The flags the chain was created with, which a resize has to name again.</param>
    internal Win32PresentProbe(IntPtr hwnd, IntPtr swapChain, uint bufferCount, PresentChainFormat? forced = null, uint chainFlags = 0)
    {
        _hwnd = hwnd;
        _swapChain = swapChain;
        _bufferCount = bufferCount;
        _forced = forced;
        _chainFlags = chainFlags;
    }

    /// <summary>The format the chain is in, as the last negotiation left it.</summary>
    internal PresentChainFormat Format { get; private set; } = PresentChainFormat.Bgra8Unorm;

    /// <summary>
    /// Asks each rung's colour space on a throwaway chain of that rung's format, on the display a window
    /// is on, and releases it.
    /// </summary>
    /// <param name="device">The device stack the toolkit would present through.</param>
    /// <param name="factory">The DXGI factory the chain is created from.</param>
    /// <param name="hwnd">A window, whose display is the one asked about. Nothing is created there.</param>
    /// <returns>One answer per rung, each against the format it was asked on.</returns>
    /// <remarks>
    /// <para>
    /// <b>The live chain is not touched.</b> A rung's support is a property of the output, and asking it
    /// by resizing the chain a window is presenting through costs three release-and-reallocate cycles of
    /// three window-sized buffers - about 200 MB of churn at 3840x2160 in float - and then a fourth to
    /// land on the answer. Measured on this machine, that put a monitor change at 1009 ms of UI thread.
    /// A 64x64 hidden chain on the same display answers the same question for kilobytes, and is gone
    /// before the visible chain is touched at all.
    /// </para>
    /// <para>
    /// The window is created on the display's own origin so DXGI associates the chain with that output;
    /// a chain cannot cross displays, which is exactly why a window on another monitor is asked
    /// separately.
    /// </para>
    /// </remarks>
    internal static IReadOnlyList<PresentRungAnswer> SampleOutput(
        Win32D3D12Device device,
        IntPtr factory,
        IntPtr hwnd)
    {
        ChainProbes++;

        IntPtr monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MonitorDefaultToNearest);
        int left = 0;
        int top = 0;

        if (monitor != IntPtr.Zero)
        {
            var info = new NativeMethods.MONITORINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>() };

            if (NativeMethods.GetMonitorInfoW(monitor, ref info))
            {
                left = info.rcMonitor.Left;
                top = info.rcMonitor.Top;
            }
        }

        IntPtr probeWindow = NativeMethods.CreateWindowExW(
            0,
            "STATIC",
            "kolvir-present-probe",
            ProbeWindowStyle,
            left,
            top,
            ProbeSize,
            ProbeSize,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);

        if (probeWindow == IntPtr.Zero)
        {
            return [];
        }

        IntPtr chain = IntPtr.Zero;

        try
        {
            chain = CreateSwapChainForHwnd(
                factory,
                device.Queue,
                probeWindow,
                ProbeSize,
                ProbeSize,
                SwapEffectFlipDiscard,
                ProbeBufferCount,
                0,
                out _);

            if (chain == IntPtr.Zero)
            {
                return [];
            }

            ChainsCreated++;

            return Sample(chain, ProbeBufferCount, ProbeSize, ProbeSize);
        }
        finally
        {
            if (chain != IntPtr.Zero)
            {
                Release(ref chain);
            }

            NativeMethods.DestroyWindow(probeWindow);
        }
    }

    /// <summary><c>WS_POPUP</c>: a window with no frame and no taskbar entry, which a chain only needs a handle from.</summary>
    private const uint ProbeWindowStyle = 0x80000000;

    /// <summary>How large the throwaway chain is. Big enough to be a legal flip chain, small enough to be free.</summary>
    private const int ProbeSize = 64;

    /// <summary>How many buffers the throwaway chain asks for, matching what the surface asks for.</summary>
    private const uint ProbeBufferCount = 3;

    /// <summary>
    /// Asks each colour-space question on the chain format that rung presents in, then puts the chain
    /// back the way it was found.
    /// </summary>
    /// <param name="swapChain">The chain, borrowed.</param>
    /// <param name="bufferCount">The chain's buffer count, which a flip chain insists on keeping.</param>
    /// <param name="width">The width to keep the chain at.</param>
    /// <param name="height">The height to keep the chain at.</param>
    /// <param name="chainFlags">The flags the chain was created with, which a resize has to name again.</param>
    /// <returns>One answer per rung, each against the format it was asked on.</returns>
    /// <remarks>
    /// <para>
    /// <b>A colour space is only presentable on a chain that can carry it.</b> scRGB is an
    /// <c>R16G16B16A16_FLOAT</c> format and HDR10 is a 10-bit one, so asking either question on the
    /// default 8-bit chain is not a legal question: scRGB is guaranteed to answer "not presentable"
    /// whatever the hardware is, and HDR10 can answer "presentable" on a format that cannot carry it.
    /// The ladder never asks it that way - it resizes the chain to a rung's format first, which is what
    /// <see cref="Decide(IReadOnlyList{PresentRungAnswer}, HdrPreference, out DisplayCapabilities, out int)"/> and <see cref="ResizeTo(PresentChainFormat, int, int, out int)"/> do - and the diagnostic asks it the same way here, or it would be
    /// reporting the answer to a question the feature does not ask.
    /// </para>
    /// <para>
    /// The chain is returned to the 8-bit format afterwards, so a probe built over it starts from the
    /// state it assumes.
    /// </para>
    /// </remarks>
    internal static IReadOnlyList<PresentRungAnswer> Sample(
        IntPtr swapChain,
        uint bufferCount,
        int width,
        int height,
        uint chainFlags = 0)
    {
        List<PresentRungAnswer> answers = [];

        foreach (var spec in PresentRungSpecs.All)
        {
            int resized = ResizeBuffers(swapChain, bufferCount, width, height, spec.Format.DxgiFormat(), chainFlags);

            answers.Add(new PresentRungAnswer(
                spec.Rung,
                spec.Format,
                resized,
                resized < 0 ? [] : AskAll(swapChain)));
        }

        ResizeBuffers(swapChain, bufferCount, width, height, PresentChainFormat.Bgra8Unorm.DxgiFormat(), chainFlags);

        return answers;
    }

    /// <summary>The raw answer for colour spaces 0, 1 and 12 on one chain.</summary>
    /// <param name="swapChain">The chain, borrowed.</param>
    /// <remarks>
    /// The chain the toolkit creates is an <c>IDXGISwapChain3</c>; the colour-space methods are
    /// inherited by <c>IDXGISwapChain4</c>, so the newer interface is asked for before either call.
    /// </remarks>
    private static List<PresentSpaceAnswer> AskAll(IntPtr swapChain)
    {
        List<PresentSpaceAnswer> answers = [];
        IntPtr chain4 = QueryInterface(swapChain, SwapChain4Interface);

        if (chain4 == IntPtr.Zero)
        {
            return answers;
        }

        try
        {
            foreach (int colorSpace in Win32DisplayCapabilities.PresentColorSpaces)
            {
                int result = CheckColorSpaceSupport(chain4, colorSpace, out uint flags);
                answers.Add(new PresentSpaceAnswer(colorSpace, result, flags));
            }
        }
        finally
        {
            Release(ref chain4);
        }

        return answers;
    }

    /// <summary>
    /// Runs the ladder over the answers taken on the throwaway chains and returns the decision.
    /// </summary>
    /// <param name="answers">What each rung's own chain format answered, from <see cref="SampleOutput"/>.</param>
    /// <param name="capabilities">The report the decision was made from.</param>
    /// <param name="status">The <c>HRESULT</c> that refused something, or 0.</param>
    /// <returns>The rung, or null when no rung is presentable.</returns>
    /// <remarks>
    /// The decision is made without touching the chain this probe belongs to, so the caller can drain
    /// the queue and reallocate once, for the rung that was actually chosen, rather than once per rung
    /// it considered. That is the difference between a monitor change costing a frame and costing a
    /// second.
    /// </remarks>
    internal PresentNegotiation? Decide(
        IReadOnlyList<PresentRungAnswer> answers,
        out DisplayCapabilities capabilities,
        out int status)
    {
        return Decide(answers, HdrPreference.Auto, out capabilities, out status);
    }

    /// <summary>Decides with the application's present-path preference as one of the gates.</summary>
    /// <param name="answers">What each rung's own chain format answered.</param>
    /// <param name="hdrPreference">What the application asked for.</param>
    /// <param name="capabilities">The display figures the decision used.</param>
    /// <param name="status">The <c>HRESULT</c> of the last format that was refused, when one was.</param>
    internal PresentNegotiation? Decide(
        IReadOnlyList<PresentRungAnswer> answers,
        HdrPreference hdrPreference,
        out DisplayCapabilities capabilities,
        out int status)
    {
        LadderEvaluations++;
        capabilities = Win32DisplayCapabilities.Query(_hwnd, _swapChain);

        List<PresentChainFormat> refused = [];

        foreach (var answer in answers)
        {
            if (answer.ResizeResult < 0)
            {
                refused.Add(answer.Format);
            }
        }

        var support = SupportFrom(answers, refused);
        status = 0;

        // The path's mode is a different question from the chain's, and it is the one that decides
        // whether an HDR rung has any headroom to present into.
        bool pathIsHdr = capabilities.Color.IsKnown && DisplayPath.IsHdr(capabilities.Color.ColorSpace);

        PresentNegotiation? chosen = Win32PresentLadder.Choose(
            support,
            pathIsHdr,
            capabilities.Luminance,
            capabilities.SdrWhiteLevelNits,
            format => !refused.Contains(format),
            forced: null,
            hdrPreference: hdrPreference);

        if (_forced is { } forced && !refused.Contains(forced))
        {
            chosen = Force(chosen, forced);
        }

        if (chosen is null || refused.Contains(chosen.Format))
        {
            return null;
        }

        return chosen;
    }

    /// <summary>
    /// Puts the chain into a rung's format at a size, which is the only time it is reallocated.
    /// </summary>
    /// <param name="format">The rung's chain format.</param>
    /// <param name="width">The width to resize to.</param>
    /// <param name="height">The height to resize to.</param>
    /// <param name="status">The <c>HRESULT</c>.</param>
    /// <returns>True when the chain is in that format at that size.</returns>
    /// <remarks>
    /// The caller drains first: this releases and reallocates every back buffer, which DXGI refuses
    /// while a frame still references one.
    /// </remarks>
    internal bool ResizeTo(PresentChainFormat format, int width, int height, out int status) =>
        ResizeTo(format, width, height, out status, out _);

    /// <summary>
    /// Reallocates the chain, and re-applies its pacing, which is what makes a resize safe to follow
    /// with a present.
    /// </summary>
    /// <param name="format">The chain format to reallocate in.</param>
    /// <param name="width">The width to resize to.</param>
    /// <param name="height">The height to resize to.</param>
    /// <param name="status">The <c>HRESULT</c>.</param>
    /// <param name="waitable">
    /// The frame-latency waitable object the reallocated chain has, or zero when it has none. The caller
    /// owns the handle it passes in, so it is handed the new one rather than left to ask the chain
    /// again - and a handle that came back different must replace the old one, because the old one may
    /// no longer signal.
    /// </param>
    /// <returns>True when the chain is in that format at that size.</returns>
    internal bool ResizeTo(PresentChainFormat format, int width, int height, out int status, out IntPtr waitable)
    {
        waitable = IntPtr.Zero;
        status = ResizeBuffers(_swapChain, _bufferCount, width, height, format.DxgiFormat(), _chainFlags);

        if (status < 0)
        {
            return false;
        }

        Format = format;

        // A reallocated chain keeps its flags but not necessarily its pacing object, and a window whose
        // handle has been replaced by a rebuild is a different chain altogether. Configure the one that
        // exists now, so no field can outlive the chain it was read from.
        Win32ChainConfig.Result configuration = Win32ChainConfig.Apply(_swapChain, _bufferCount);
        waitable = configuration.Waitable;

        Win32PresentObservers.Current?.Configured(waitable, configuration.MaximumFrameLatency, _bufferCount, "resized");
        return true;
    }

    /// <summary>Whether the chain is already in a format and at a size.</summary>
    /// <param name="format">The format to compare with.</param>
    /// <param name="width">The width to compare with.</param>
    /// <param name="height">The height to compare with.</param>
    internal bool Holds(PresentChainFormat format, int width, int height)
    {
        var (chainWidth, chainHeight, _, _) = DescribeChain(_swapChain);

        return format == Format && chainWidth == width && chainHeight == height;
    }

    /// <summary>
    /// Turns the per-rung answers into the one record the ladder decides from, keeping each answer
    /// against the rung whose format it was asked on.
    /// </summary>
    /// <param name="answers">One answer per rung, from <see cref="Sample"/>.</param>
    /// <param name="refused">The formats the chain would not allocate a buffer in.</param>
    /// <returns>
    /// The support record. A rung whose format the chain refused, or whose colour space was never
    /// asked, is unknown rather than assumeable - which is the same answer the ladder gives to a chain
    /// that answered nothing at all.
    /// </returns>
    private static PresentColorSpaceSupport SupportFrom(
        IReadOnlyList<PresentRungAnswer> answers,
        IReadOnlyList<PresentChainFormat> refused)
    {
        var support = PresentColorSpaceSupport.Unknown;

        foreach (var spec in PresentRungSpecs.All)
        {
            var answer = AnswerFor(answers, spec, refused);

            support = spec.Rung switch
            {
                PresentRung.ScRgb => new PresentColorSpaceSupport(support.Srgb, answer, support.Hdr10Pq),
                PresentRung.Hdr10Pq => new PresentColorSpaceSupport(support.Srgb, support.ScRgb, answer),
                _ => new PresentColorSpaceSupport(answer, support.ScRgb, support.Hdr10Pq),
            };
        }

        return support;
    }

    /// <summary>What one rung's colour space answered on that rung's own chain format.</summary>
    private static ColorSpaceSupport AnswerFor(
        IReadOnlyList<PresentRungAnswer> answers,
        PresentRungSpec spec,
        IReadOnlyList<PresentChainFormat> refused)
    {
        if (refused.Contains(spec.Format))
        {
            return ColorSpaceSupport.Unknown;
        }

        foreach (var answer in answers)
        {
            if (answer.Rung != spec.Rung)
            {
                continue;
            }

            foreach (var space in answer.Answers)
            {
                if (space.ColorSpace != (int)spec.ColorSpace)
                {
                    continue;
                }

                if (space.Result < 0)
                {
                    return ColorSpaceSupport.Unknown;
                }

                return (space.Flags & SwapChainColorSpaceSupportPresent) != 0
                    ? ColorSpaceSupport.Supported
                    : ColorSpaceSupport.Unsupported;
            }
        }

        return ColorSpaceSupport.Unknown;
    }

    /// <summary>
    /// Tells the chain which colour space to present in, and hands it the HDR10 metadata block when the
    /// rung is the PQ one.
    /// </summary>
    /// <param name="swapChain">The chain, which must be the one the negotiation described.</param>
    /// <param name="negotiation">The rung in force.</param>
    /// <param name="capabilities">The report the metadata is fitted from.</param>
    internal static PresentApplied Apply(
        IntPtr swapChain,
        PresentNegotiation negotiation,
        DisplayCapabilities capabilities)
    {
        int colorSpace = (int)negotiation.ColorSpace;
        int colorSpaceResult = SetColorSpace1(swapChain, colorSpace);

        if (colorSpaceResult < 0 || negotiation.Rung != PresentRung.Hdr10Pq)
        {
            return new PresentApplied(negotiation.ColorSpace, colorSpaceResult, 0, false);
        }

        IntPtr chain4 = QueryInterface(swapChain, SwapChain4Interface);

        if (chain4 == IntPtr.Zero)
        {
            return new PresentApplied(negotiation.ColorSpace, colorSpaceResult, -1, false);
        }

        try
        {
            if (Win32HdrMetadata.For(capabilities.Luminance) is not { } metadata)
            {
                return new PresentApplied(negotiation.ColorSpace, colorSpaceResult, 0, false);
            }

            int metadataResult = SetHdrMetadata(chain4, metadata);
            return new PresentApplied(negotiation.ColorSpace, colorSpaceResult, metadataResult, true);
        }
        finally
        {
            D3D12.Release(ref chain4);
        }
    }

    /// <summary>
    /// Replaces the ladder's choice with the rung a measurement switch asked for.
    /// </summary>
    /// <param name="ladder">What the ladder chose from the output's own answers.</param>
    /// <param name="format">The chain format to measure.</param>
    /// <remarks>
    /// <c>KOLVIR_PRESENT_CHAIN</c> exists so the memory table's rows are measured rather than derived:
    /// a machine with no HDR output never answers the scRGB or PQ questions with a yes, so the only way
    /// to weigh a float or 10-bit chain there is to ask for one. It forces the <em>chain</em>, not the
    /// decision: the ladder still runs and its reasons are kept, and the negotiation is labelled forced
    /// wherever it is reported.
    /// </remarks>
    internal static PresentNegotiation Force(PresentNegotiation ladder, PresentChainFormat format)
    {
        var rung = PresentRungSpecs.RungOf(format);
        List<PresentRejection> rejections = [];

        foreach (var spec in PresentRungSpecs.All)
        {
            if (spec.Rung == rung)
            {
                break;
            }

            var recorded = ladder.Rejections.FirstOrDefault(rejection => rejection.Rung == spec.Rung);
            rejections.Add(recorded.Refusal == PresentRefusal.Forced ? recorded : new PresentRejection(spec.Rung, PresentRefusal.Forced));
        }

        return PresentNegotiation.Of(rung, ladder.Support, rejections, forced: true);
    }
}
