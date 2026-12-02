namespace Kolvir.Backend.Win32;

/// <summary>
/// One rung of the present ladder: the pair of chain format and colour space a display is asked for,
/// in the order they are tried.
/// </summary>
/// <remarks>
/// <para>
/// The numbers are the ladder's positions, not DXGI's: rung 1 is the best answer (scRGB on a
/// half-float chain), rung 3 is what this toolkit has always presented with, and they are tried from
/// the top down. Nothing in the code compares rungs except through this order, so the enum's values
/// are also the sort order.
/// </para>
/// <para>
/// <b>The format and the colour space travel together.</b> A float chain tagged gamma 2.2 renders
/// washed out and an 8-bit chain tagged scRGB renders clipped, so a rung is never a format alone or a
/// colour space alone; <see cref="PresentRungSpec"/> is the single table that pairs them.
/// </para>
/// </remarks>
internal enum PresentRung
{
    /// <summary>Rung 1: <c>R16G16B16A16_FLOAT</c> tagged <c>RGB_FULL_G10_NONE_P709</c> (scRGB, colour space 1).</summary>
    ScRgb = 1,

    /// <summary>Rung 2: <c>R10G10B10A2_UNORM</c> tagged <c>RGB_FULL_G2084_NONE_P2020</c> (HDR10 PQ, colour space 12).</summary>
    Hdr10Pq = 2,

    /// <summary>Rung 3: <c>B8G8R8A8_UNORM</c> tagged <c>RGB_FULL_G22_NONE_P709</c> (sRGB, colour space 0).</summary>
    Sdr = 3,
}

/// <summary>The back-buffer format a rung presents through.</summary>
/// <remarks>
/// The DXGI numbers live behind <see cref="PresentChainFormats.DxgiFormat"/>, because this enum exists
/// so that the ladder can be reasoned about - and tested - without a device.
/// </remarks>
internal enum PresentChainFormat
{
    /// <summary><c>DXGI_FORMAT_R16G16B16A16_FLOAT</c>: eight bytes a pixel, carries the extended range.</summary>
    Rgba16Float,

    /// <summary><c>DXGI_FORMAT_R10G10B10A2_UNORM</c>: four bytes a pixel, the format HDR10 presents in.</summary>
    Rgb10a2Unorm,

    /// <summary><c>DXGI_FORMAT_B8G8R8A8_UNORM</c>: four bytes a pixel, ordinary 8-bit sRGB.</summary>
    Bgra8Unorm,
}

/// <summary>Why one rung was dropped, in the order the ladder asks about it.</summary>
internal enum PresentRefusal
{
    /// <summary>No answer was obtained from the chain, so presentability was not assumed.</summary>
    SupportUnknown,

    /// <summary>The chain was asked and reported that it cannot present the colour space.</summary>
    SupportRefused,

    /// <summary>The rung needs a luminance the display did not report, and none was invented.</summary>
    LuminanceUnknown,

    /// <summary>
    /// The display path is not in an HDR mode, so an HDR chain would be presenting into an SDR desktop
    /// with no headroom above white.
    /// </summary>
    PathNotHdr,

    /// <summary>
    /// The application asked for an SDR present path, which is a choice rather than a refusal.
    /// </summary>
    SdrRequested,

    /// <summary>The rung needs the path's SDR white level to place white in PQ, and it was not reported.</summary>
    SdrWhiteUnknown,

    /// <summary>The chain would not be created, or resized, in the rung's format.</summary>
    FormatRefused,

    /// <summary>A measurement switch asked for a different rung, so this one was not offered.</summary>
    Forced,
}

/// <summary>One dropped rung and the reason it was dropped.</summary>
/// <param name="Rung">The rung that was passed over.</param>
/// <param name="Refusal">Why it was passed over.</param>
internal readonly record struct PresentRejection(PresentRung Rung, PresentRefusal Refusal);

/// <summary>
/// What the display path is in, which is a different question from what the chain presents in.
/// </summary>
/// <remarks>
/// <para>
/// <b>The path's colour space is not the chain's.</b> <c>IDXGIOutput6::GetDesc1</c>'s
/// <c>ColorSpace</c> describes the mode the desktop is compositing that output in; what this toolkit
/// sets with <c>SetColorSpace1</c> describes the chain it hands the compositor. They are allowed to
/// differ, and on a working setup they do: an scRGB chain on a desktop in Windows' HDR mode is colour
/// space 1 presented into a path reporting 12, and the compositor does the PQ conversion. Comparing one
/// to the other as though they were the same field is how "output still reports 12" was once read as a
/// failure.
/// </para>
/// <para>
/// An HDR rung is nonetheless only worth presenting when the path is in an HDR mode: an
/// <c>R16G16B16A16_FLOAT</c> scRGB chain on an 80-nit SDR desktop has no headroom to carry, costs double
/// the memory, and the display never leaves its SDR transfer.
/// </para>
/// </remarks>
internal static class DisplayPath
{
    /// <summary>
    /// Whether a colour space means the display path is in an HDR mode: the PQ and HLG modes, which is
    /// what Windows reports once HDR is switched on.
    /// </summary>
    /// <param name="space">The colour space the output descriptor reports.</param>
    /// <returns>True for the HDR transfer functions, false for gamma 2.2, linear or an unknown answer.</returns>
    /// <remarks>
    /// The numbers are <c>DXGI_COLOR_SPACE_TYPE</c>'s: 12 and 14 are PQ RGB, 13 and 15 are PQ and HLG
    /// YCbCr, 16 is HLG RGB. Gamma 2.2 (0), linear scRGB (1) and studio gamma (2, 3) are not HDR modes
    /// however wide the container is.
    /// </remarks>
    internal static bool IsHdr(DisplayColorSpace space) => (int)space is 12 or 13 or 14 or 15 or 16;

    /// <summary>
    /// Whether a description allows an HDR rung to exist on this output, which is what a working surface
    /// that can carry light above white is waiting for.
    /// </summary>
    /// <param name="known">Whether the output could be described at all.</param>
    /// <param name="space">The colour space it reports.</param>
    /// <remarks>
    /// <b>An unknown answer allows it.</b> Unknown is not a refusal: an output that could not be
    /// described is not one that said no, and treating the two alike is how a preference stops working
    /// silently - the surface is never built, so there is never anything to negotiate with, and asking
    /// again takes the same branch. Whether the rung actually exists is the ladder\u0027s question, asked
    /// with a chain; this one only decides whether to build the surface that could present it.
    /// </remarks>
    internal static bool MayPresentHdr(bool known, DisplayColorSpace space) =>
        !known || IsHdr(space);

    /// <summary>
    /// The working surface a window draws into, from the preference, the backend's ability to present an
    /// HDR path at all, and whether the display it is on reports one.
    /// </summary>
    /// <param name="preference">What the application asked for.</param>
    /// <param name="backendCanPresentHdr">Whether this tier has an HDR present path in principle.</param>
    /// <param name="displayHasHdrPath">Whether the output under the window reports a path one could use.</param>
    /// <returns>The surface, which is the SDR one unless all three agree there is something to present.</returns>
    /// <remarks>
    /// <para>
    /// <b>This is the one place the question is answered, for both paths that ask it.</b> Creation and the
    /// preference switch each used to decide for themselves, and they disagreed: creation passed
    /// <c>backendCanPresentHdr: true</c>, which on Direct3D 12 is always true, so <c>Auto</c> built a
    /// half-float surface on a display reporting gamma 2.2 as readily as on an HDR panel. The switch asked
    /// the display, so the same preference gave two answers on the same screen.
    /// </para>
    /// <para>
    /// The display fact is the conservative direction: an unknown answer allows the surface, a known gamma
    /// 2.2 path refuses it, because the memory is only worth spending where light above white can reach the
    /// screen.
    /// </para>
    /// </remarks>
    internal static WorkingSpace WorkingSurface(
        HdrPreference preference,
        bool backendCanPresentHdr,
        bool displayHasHdrPath) =>
        WorkingColorSpace.Resolve(preference, backendCanPresentHdr && displayHasHdrPath);

    /// <summary>
    /// True when moving from <paramref name="from"/> to <paramref name="to"/> has to rebuild the window,
    /// because the working surface is decided when the window is created.
    /// </summary>
    /// <param name="from">What the application had asked for.</param>
    /// <param name="to">What it is asking for now.</param>
    /// <param name="displayHasHdrPath">Whether the output the window is on reports an HDR path at all.</param>
    /// <remarks>
    /// <para>
    /// Three rules, in one place. A change that leaves the resolved surface alone rebuilds nothing: the
    /// rung gate moves and the chain is negotiated again. Asking for the automatic path on a display with
    /// no HDR path rebuilds nothing either, because a half-float surface nothing can present above white
    /// is the memory cost with none of the benefit. Everything else - either direction - is a surface
    /// rebuild, which is a window recreate and not a chain renegotiation.
    /// </para>
    /// <para>
    /// Nothing here fires on a monitor move: the surface is fixed for the window, and only the present
    /// rung follows the display.
    /// </para>
    /// </remarks>
    internal static bool NeedsSurfaceRebuild(HdrPreference from, HdrPreference to, bool displayHasHdrPath) =>
        WorkingSurface(from, backendCanPresentHdr: true, displayHasHdrPath) != WorkingSurface(to, backendCanPresentHdr: true, displayHasHdrPath)
        && (to != HdrPreference.Auto || displayHasHdrPath);
}

/// <summary>
/// What a rung presents through: its chain format, its colour space, and the two names a report uses.
/// </summary>
/// <param name="Rung">The rung this describes.</param>
/// <param name="Format">The back-buffer format.</param>
/// <param name="ColorSpace">The <c>DXGI_COLOR_SPACE_TYPE</c> the chain is set to.</param>
/// <param name="Name">A short name for a diagnostic line - <c>scRGB</c>, <c>HDR10 PQ</c> or <c>sRGB</c>.</param>
internal readonly record struct PresentRungSpec(
    PresentRung Rung,
    PresentChainFormat Format,
    DisplayColorSpace ColorSpace,
    string Name);

/// <summary>The rung's format and colour space, and the conversions a chain of that format needs.</summary>
internal static class PresentRungSpecs
{
    private static readonly PresentRungSpec ScRgbSpec = new(
        PresentRung.ScRgb,
        PresentChainFormat.Rgba16Float,
        DisplayColorSpace.RgbFullG10NoneP709,
        "scRGB");

    private static readonly PresentRungSpec Hdr10PqSpec = new(
        PresentRung.Hdr10Pq,
        PresentChainFormat.Rgb10a2Unorm,
        DisplayColorSpace.RgbFullG2084NoneP2020,
        "HDR10 PQ");

    private static readonly PresentRungSpec SdrSpec = new(
        PresentRung.Sdr,
        PresentChainFormat.Bgra8Unorm,
        DisplayColorSpace.RgbFullG22NoneP709,
        "sRGB");

    /// <summary>Every rung, best first.</summary>
    internal static IReadOnlyList<PresentRungSpec> All { get; } = [ScRgbSpec, Hdr10PqSpec, SdrSpec];

    /// <summary>The format, colour space and name of one rung.</summary>
    /// <param name="rung">The rung to describe.</param>
    internal static PresentRungSpec For(PresentRung rung) => rung switch
    {
        PresentRung.ScRgb => ScRgbSpec,
        PresentRung.Hdr10Pq => Hdr10PqSpec,
        _ => SdrSpec,
    };

    /// <summary>The rung a chain format belongs to, for a report about a chain that already exists.</summary>
    /// <param name="format">The chain format.</param>
    internal static PresentRung RungOf(PresentChainFormat format) => format switch
    {
        PresentChainFormat.Rgba16Float => PresentRung.ScRgb,
        PresentChainFormat.Rgb10a2Unorm => PresentRung.Hdr10Pq,
        _ => PresentRung.Sdr,
    };
}

/// <summary>The DXGI format numbers and the memory each chain format costs per pixel.</summary>
internal static class PresentChainFormats
{
    /// <summary><c>DXGI_FORMAT_R16G16B16A16_FLOAT</c>.</summary>
    internal const int Rgba16Float = 10;

    /// <summary><c>DXGI_FORMAT_R10G10B10A2_UNORM</c>.</summary>
    internal const int Rgb10a2Unorm = 24;

    /// <summary><c>DXGI_FORMAT_B8G8R8A8_UNORM</c>.</summary>
    internal const int Bgra8Unorm = 87;

    /// <summary>The <c>DXGI_FORMAT</c> a chain format is.</summary>
    /// <param name="format">The chain format.</param>
    internal static int DxgiFormat(this PresentChainFormat format) => format switch
    {
        PresentChainFormat.Rgba16Float => Rgba16Float,
        PresentChainFormat.Rgb10a2Unorm => Rgb10a2Unorm,
        _ => Bgra8Unorm,
    };

    /// <summary>Bytes one back buffer of this format costs per pixel.</summary>
    /// <param name="format">The chain format.</param>
    /// <remarks>
    /// Eight for half-float, four for either four-byte format. This is the multiplier behind every
    /// memory figure in the present ladder's documentation.
    /// </remarks>
    internal static int BytesPerPixel(this PresentChainFormat format) =>
        format == PresentChainFormat.Rgba16Float ? 8 : 4;

    /// <summary>The chain format a measurement switch names, or null for none.</summary>
    /// <param name="value">The switch's value: <c>8</c>, <c>10</c> or <c>16</c> bytes-per-pixel style.</param>
    internal static PresentChainFormat? Parse(string? value) => value switch
    {
        "16" => PresentChainFormat.Rgba16Float,
        "10" => PresentChainFormat.Rgb10a2Unorm,
        "8" => PresentChainFormat.Bgra8Unorm,
        _ => null,
    };
}

/// <summary>
/// The rung the present ladder lands on, the format and colour space it presents in, and every rung it
/// passed over with the reason.
/// </summary>
/// <remarks>
/// A negotiation is a value: the surface keeps the one in force and replaces it when the output moves,
/// changes, or the window is resized. It is also what the diagnostic reports, so nothing that decides
/// the rung is allowed to live only in the device path.
/// </remarks>
internal sealed class PresentNegotiation
{
    private PresentNegotiation(PresentRungSpec spec, PresentColorSpaceSupport support, IReadOnlyList<PresentRejection> rejections, bool forced)
    {
        Spec = spec;
        Support = support;
        Rejections = rejections;
        IsForced = forced;
    }

    /// <summary>The rung, its format, its colour space and its name.</summary>
    internal PresentRungSpec Spec { get; }

    /// <summary>The rung.</summary>
    internal PresentRung Rung => Spec.Rung;

    /// <summary>The back-buffer format the chain is in.</summary>
    internal PresentChainFormat Format => Spec.Format;

    /// <summary>The <c>DXGI_COLOR_SPACE_TYPE</c> the chain is set to.</summary>
    internal DisplayColorSpace ColorSpace => Spec.ColorSpace;

    /// <summary>The answers the chain gave, so a report can show what the decision was made from.</summary>
    internal PresentColorSpaceSupport Support { get; }

    /// <summary>Every rung passed over, best first.</summary>
    internal IReadOnlyList<PresentRejection> Rejections { get; }

    /// <summary>True when a measurement switch chose the rung rather than the ladder.</summary>
    internal bool IsForced { get; }

    /// <summary>True for anything above the SDR rung, which is what makes a window's memory cost.</summary>
    internal bool IsExtended => Rung != PresentRung.Sdr;

    /// <summary>Builds a negotiation from a rung that was chosen.</summary>
    /// <param name="rung">The chosen rung.</param>
    /// <param name="support">The chain's answers.</param>
    /// <param name="rejections">The rungs passed over.</param>

    /// <param name="forced">Whether a measurement switch chose it.</param>
    internal static PresentNegotiation Of(PresentRung rung, PresentColorSpaceSupport support, IReadOnlyList<PresentRejection> rejections, bool forced = false) =>
        new(PresentRungSpecs.For(rung), support, rejections, forced);

    /// <summary>The SDR rung with nothing asked: the ladder's state before it has ever run.</summary>
    internal static PresentNegotiation Default { get; } =
        Of(PresentRung.Sdr, PresentColorSpaceSupport.Unknown, []);

    /// <summary>
    /// The line a log or a report shows: the rung, its format and colour space, and why the rungs
    /// above it were not taken.
    /// </summary>
    internal string Describe()
    {
        string header = $"rung {(int)Rung} {Spec.Name}: {FormatName(Format)} / colour space {(int)ColorSpace}{(IsForced ? " (forced)" : string.Empty)}";

        return Rejections.Count == 0
            ? header
            : $"{header}; dropped {string.Join(", ", Rejections.Select(Describe))}";
    }

    /// <summary>Names a chain format the way DXGI does, for a report.</summary>
    /// <param name="format">The chain format.</param>
    internal static string FormatName(PresentChainFormat format) => format switch
    {
        PresentChainFormat.Rgba16Float => "R16G16B16A16_FLOAT",
        PresentChainFormat.Rgb10a2Unorm => "R10G10B10A2_UNORM",
        _ => "B8G8R8A8_UNORM",
    };

    /// <summary>One rejection as a report shows it.</summary>
    /// <param name="rejection">The rejection.</param>
    internal static string Describe(PresentRejection rejection)
    {
        string rung = PresentRungSpecs.For(rejection.Rung).Name;

        return $"{rung} ({PresentRefusalText(rejection.Refusal)})";
    }

    /// <summary>The sentence behind one refusal.</summary>
    /// <param name="refusal">The refusal.</param>
    /// <remarks>
    /// Every member is named, and a member that is not named is reported as unclassified rather than
    /// given a sentence that reads like a real reason. The wildcard arm used to be
    /// <c>"a measurement switch asked for another rung"</c>, so when <c>PathNotHdr</c> was added and
    /// left unhandled, the report said the ladder had been overridden by a switch on a display where
    /// the gate had simply refused - a correct decision that read as a wrong one. A default arm that
    /// renders plausible prose is how the next member goes mislabelled forever.
    /// </remarks>
    internal static string PresentRefusalText(PresentRefusal refusal) => refusal switch
    {
        PresentRefusal.SupportUnknown => "support unknown: the chain was not asked, so it is not assumed presentable",
        PresentRefusal.SupportRefused => "the chain reported it cannot present this colour space",
        PresentRefusal.LuminanceUnknown => "the display reported no luminance, and none was invented",
        PresentRefusal.PathNotHdr => "the display path is not in an HDR mode, so an HDR rung would buy nothing",
        PresentRefusal.SdrRequested => "the application asked for an SDR present path",
        PresentRefusal.SdrWhiteUnknown => "the display path reported no SDR white level, so white cannot be placed in PQ",
        PresentRefusal.FormatRefused => "the chain would not be built in this format",
        PresentRefusal.Forced => "a measurement switch asked for another rung",
        _ => $"unclassified refusal ({refusal}): this member has no description",
    };
}

/// <summary>
/// The rule that picks a rung: best format the output will actually present, per rung, or the SDR
/// rung it has always presented through.
/// </summary>
/// <remarks>
/// <para>
/// <b>Top down, and each rung gated on the answer it needs.</b> Rung 1 needs the chain to say it can
/// present colour space 1. Rung 2 needs colour space 12, a reported luminance to put in the HDR10
/// metadata, and the path's SDR white level to place white at its real brightness. Rung 3 needs
/// nothing: it is what an untagged <c>B8G8R8A8_UNORM</c> chain is by construction, and it is the rung
/// every machine has.
/// </para>
/// <para>
/// <b>Unknown is not presentable.</b> A chain that was never asked, or that refused the question,
/// cannot be read as "yes": taking a rung on an unknown answer is how content ends up presented in a
/// colour space the display does not understand, and the failure is silent. <see cref="ColorSpaceSupport"/>
/// keeps "not asked" and "asked and refused" apart so that a report can say which happened, and both
/// drop the rung.
/// </para>
/// <para>
/// <b>Nothing is invented.</b> A rung is dropped when the fact it needs was not reported rather than
/// being filled in with a plausible constant - a fabricated peak would be worse than an SDR present,
/// because it would announce clipping behaviour to the compositor that the panel does not have.
/// </para>
/// <para>
/// <b>The format is probed, not assumed.</b> A flip chain's accepted formats are the driver's answer,
/// not the header's, so <c>canUseFormat</c> is a real attempt to build the chain in that format. The
/// pure rule takes it as a delegate, which is what lets every ordering and every refusal be tested
/// without a display.
/// </para>
/// </remarks>
internal static class Win32PresentLadder
{
    /// <summary>
    /// Chooses the rung to present through.
    /// </summary>
    /// <param name="support">What the chain answered about colour spaces 0, 1 and 12.</param>
    /// <param name="pathIsHdr">
    /// Whether the display path is in an HDR mode, which is what gives an HDR rung any headroom to
    /// present into. An F16 chain on an 80-nit SDR desktop is double the memory for nothing.
    /// </param>
    /// <param name="luminance">What the display reported about its brightness, or unknown.</param>
    /// <param name="sdrWhiteLevelNits">
    /// Windows' SDR white level for the display path in nits, or null when it was not reported.
    /// </param>
    /// <param name="canUseFormat">
    /// Whether a chain of that format can be built on this output. Called for a rung's format only
    /// when the other gates have already passed, so a probe never builds a chain a rung did not earn.
    /// </param>
    /// <param name="hdrPreference">
    /// What the application asked for: <see cref="Kolvir.HdrPreference.SdrOnly"/> drops both HDR rungs
    /// for its own reason, which is a choice and is reported differently from a refusal.
    /// </param>
    /// <param name="forced">
    /// A rung a measurement switch insists on, or null. Forcing still falls through to SDR when the
    /// forced rung's own gates fail, so a switch cannot make the ladder present something the output
    /// refused; the surface applies a forced format separately, which is what makes the memory table
    /// measurable on a device that answers only the SDR rung.
    /// </param>
    /// <returns>The negotiation, whose <see cref="PresentNegotiation.Rejections"/> name every rung passed over.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="canUseFormat"/> is null.</exception>
    internal static PresentNegotiation Choose(
        PresentColorSpaceSupport support,
        bool pathIsHdr,
        DisplayLuminance luminance,
        double? sdrWhiteLevelNits,
        Func<PresentChainFormat, bool> canUseFormat,
        PresentRung? forced = null,
        HdrPreference hdrPreference = HdrPreference.SdrOnly)
    {
        ArgumentNullException.ThrowIfNull(support);
        ArgumentNullException.ThrowIfNull(luminance);
        ArgumentNullException.ThrowIfNull(canUseFormat);

        List<PresentRejection> rejections = [];

        // Rung 1: scRGB, colour space 1. The chain's answer, the path being in HDR and the white level
        // the scale needs, besides the format.
        if (forced is not null && forced != PresentRung.ScRgb)
        {
            rejections.Add(new PresentRejection(PresentRung.ScRgb, PresentRefusal.Forced));
        }
        else if (hdrPreference == HdrPreference.SdrOnly)
        {
            // The application asked for this one. It is a choice, not a refusal, and the report says so.
            rejections.Add(new PresentRejection(PresentRung.ScRgb, PresentRefusal.SdrRequested));
        }
        else if (!pathIsHdr)
        {
            // An HDR chain on an SDR desktop carries no headroom, costs double the memory and leaves
            // the display's own transfer function doing all the work.
            rejections.Add(new PresentRejection(PresentRung.ScRgb, PresentRefusal.PathNotHdr));
        }
        else if (Refuse(support.ScRgb) is { } reason)
        {
            rejections.Add(new PresentRejection(PresentRung.ScRgb, reason));
        }
        else if (sdrWhiteLevelNits is not { } scRgbWhite || !double.IsFinite(scRgbWhite) || scRgbWhite <= 0)
        {
            // scRGB's 1.0 is 80 cd/m2, not SDR white, so the chain needs a scale from the working
            // space into those units. Without the path's white level there is no scale to apply, and
            // handing the chain working-space values is what presents at 39% of desktop white.
            rejections.Add(new PresentRejection(PresentRung.ScRgb, PresentRefusal.SdrWhiteUnknown));
        }
        else if (!canUseFormat(PresentChainFormat.Rgba16Float))
        {
            rejections.Add(new PresentRejection(PresentRung.ScRgb, PresentRefusal.FormatRefused));
        }
        else
        {
            return PresentNegotiation.Of(PresentRung.ScRgb, support, rejections, forced is not null);
        }

        // Rung 2: HDR10 PQ, colour space 12, with metadata fitted to the reported luminance.
        if (forced is not null && forced != PresentRung.Hdr10Pq)
        {
            rejections.Add(new PresentRejection(PresentRung.Hdr10Pq, PresentRefusal.Forced));
        }
        else if (hdrPreference == HdrPreference.SdrOnly)
        {
            rejections.Add(new PresentRejection(PresentRung.Hdr10Pq, PresentRefusal.SdrRequested));
        }
        else if (!pathIsHdr)
        {
            rejections.Add(new PresentRejection(PresentRung.Hdr10Pq, PresentRefusal.PathNotHdr));
        }
        else if (Refuse(support.Hdr10Pq) is { } reason)
        {
            rejections.Add(new PresentRejection(PresentRung.Hdr10Pq, reason));
        }
        else if (!luminance.IsKnown || !(luminance.MaxLuminanceNits > 0))
        {
            // MaxCLL and MaxFALL are the compositor's clipping model for this content. A peak
            // nobody reported cannot be filled in: the metadata would describe a panel that is
            // not this one. The rung is dropped instead. A peak of zero nits counts as nobody
            // having reported one - a software rasteriser answers 0-0, and a chain advertising a
            // zero-nit ceiling describes nothing this feature should present into.
            rejections.Add(new PresentRejection(PresentRung.Hdr10Pq, PresentRefusal.LuminanceUnknown));
        }
        else if (sdrWhiteLevelNits is not { } white || !double.IsFinite(white) || white <= 0)
        {
            // PQ is an absolute encoding, so SDR white has to be placed in it at its real
            // brightness. Without the path's white level there is no such number.
            rejections.Add(new PresentRejection(PresentRung.Hdr10Pq, PresentRefusal.SdrWhiteUnknown));
        }
        else if (!canUseFormat(PresentChainFormat.Rgb10a2Unorm))
        {
            rejections.Add(new PresentRejection(PresentRung.Hdr10Pq, PresentRefusal.FormatRefused));
        }
        else
        {
            return PresentNegotiation.Of(PresentRung.Hdr10Pq, support, rejections, forced is not null);
        }

        // Rung 3: the SDR present, which is what an untagged 8-bit chain already is. It is never
        // gated: dropping it would leave the window with no chain at all, and every display has it.
        return PresentNegotiation.Of(PresentRung.Sdr, support, rejections, forced is not null);
    }

    /// <summary>Whether one colour-space answer drops its rung, and why.</summary>
    /// <param name="answer">The chain's answer for that colour space.</param>
    /// <returns>The refusal, or null when the answer permits the rung.</returns>
    internal static PresentRefusal? Refuse(ColorSpaceSupport answer) => answer switch
    {
        ColorSpaceSupport.Supported => null,
        ColorSpaceSupport.Unsupported => PresentRefusal.SupportRefused,
        _ => PresentRefusal.SupportUnknown,
    };
}
