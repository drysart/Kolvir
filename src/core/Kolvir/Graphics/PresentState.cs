namespace Kolvir;

/// <summary>How far the present rung has got towards the display path it asked for.</summary>
public enum PresentSettleState
{
    /// <summary>The backend does not report a settle window at all.</summary>
    Unknown = 0,

    /// <summary>The rung has nothing to wait for: the SDR rung has no path mode to arrive in.</summary>
    NotApplicable = 1,

    /// <summary>The window is open and the display path has not reached the mode the rung needs.</summary>
    Pending = 2,

    /// <summary>The display path is in the mode the rung needs.</summary>
    Settled = 3,

    /// <summary>The window closed, or is still open, with the path in another mode. Reported, not acted on.</summary>
    Diverged = 4,
}

/// <summary>
/// What the present path is doing right now: the rung in force, the chain it is presenting through,
/// the display figures it was negotiated from, and whether a change is still on its way.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is a report of the renderer's own state, not a query of the display.</b> Every figure here
/// is the value the present path decided on and is presenting with — the rung it chose, the format it
/// actually holds, the tone map it fitted, the scale it applies. A caller that re-derived any of them
/// from a capability query could disagree with what is on screen, and a page built to check the
/// renderer would then be describing something other than the renderer.
/// </para>
/// <para>
/// <b>Cached, not re-read.</b> This is the one place in the graphics types where a caller is meant to
/// keep the value and read it as often as it likes: answering it must not enumerate adapters, query an
/// output or touch a swap chain. A backend refreshes the snapshot when the state changes — a
/// negotiation, a settle completing, a monitor move, a mode change, a resize that changes the chain —
/// and hands the same instance out until then.
/// </para>
/// <para>
/// <b>Unknown is the default.</b> A backend that does not report present state returns
/// <see cref="Unknown"/>, and a caller must say so rather than substituting a guess, exactly as
/// <see cref="DisplayCapabilities.Unknown"/> is treated. The record compares by value, so a refresh
/// can skip publishing a snapshot that says the same thing as the last one.
/// </para>
/// </remarks>
public sealed record PresentState
{
    /// <summary>The report when no backend has been taught to describe its present path.</summary>
    public static PresentState Unknown { get; } = new();

    /// <summary>True when a present path described itself; false for <see cref="Unknown"/>.</summary>
    public bool IsKnown { get; init; }

    /// <summary>
    /// The working surface the window was created with, by name, such as <c>16-bit linear Rec.2020</c>, or
    /// null when the backend does not say.
    /// </summary>
    /// <remarks>
    /// The surface is chosen from the preference when the window is created and is not part of a rung
    /// change: turning the preference off on a running window buys the chain's memory and not the
    /// surface's, which is the difference between what the toggle does and what it would take to
    /// reclaim those bytes.
    /// </remarks>
    public string? WorkingSurface { get; init; }

    /// <summary>The rung in force, by name, such as <c>1 scRGB</c>.</summary>
    public string Rung { get; init; } = "not reported";

    /// <summary>
    /// True when the rung in force is not the rung that was asked for: the ladder fell through, or a
    /// forced rung could not be built, so the window is presenting on something lower.
    /// </summary>
    public bool IsFallback { get; init; }

    /// <summary>
    /// What the application asked of the present path. <see cref="Kolvir.HdrPreference.SdrOnly"/> with an
    /// SDR rung in force is the preference being honoured, not a display that could not do better.
    /// </summary>
    public HdrPreference Preference { get; init; } = HdrPreference.Auto;

    /// <summary>The chain format DXGI actually holds, such as <c>R16G16B16A16_FLOAT</c>.</summary>
    public string ChainFormat { get; init; } = "not reported";

    /// <summary>The colour space the chain was set to, or <see cref="DisplayColorSpace.Unknown"/> for none.</summary>
    public DisplayColorSpace ColourSpaceSet { get; init; } = DisplayColorSpace.Unknown;

    /// <summary>
    /// The colour space the display path reports. This is the desktop's mode, not the chain's, and the
    /// two are expected to differ: an scRGB chain on a desktop in Windows' HDR mode is set to 1 and
    /// reports 12, with the compositor doing the PQ conversion for scanout.
    /// </summary>
    public DisplayColorSpace ColourSpaceReported { get; init; } = DisplayColorSpace.Unknown;

    /// <summary>The luminance figures the negotiation used, or unknown when none were reported.</summary>
    public DisplayLuminance Luminance { get; init; } = DisplayLuminance.Unknown;

    /// <summary>Windows' SDR white level for the display path, in nits, or null when not reported.</summary>
    public double? SdrWhiteLevelNits { get; init; }

    /// <summary>True when the tone map is the identity, which is the case when the ceiling is unknown.</summary>
    public bool ToneMapIsIdentity { get; init; } = true;

    /// <summary>The tone map's ceiling in multiples of SDR white, or null when it is the identity.</summary>
    public double? ToneMapCeiling { get; init; }

    /// <summary>The tone map's knee in multiples of SDR white, or null when it is the identity.</summary>
    public double? ToneMapKnee { get; init; }

    /// <summary>Why the tone map is the identity, or null when it is not.</summary>
    public string? ToneMapReason { get; init; }

    /// <summary>
    /// The factor the scRGB rung multiplies by, or null on a rung that does not scale. scRGB's 1.0 is
    /// 80 cd/m² while the working space's is SDR white, so the two only agree when the path reports 80.
    /// </summary>
    public double? ScRgbScale { get; init; }

    /// <summary>The white level the scRGB scale was derived from, in nits.</summary>
    public double? ScRgbScaleWhiteNits { get; init; }

    /// <summary>How far the settle window has got.</summary>
    public PresentSettleState Settle { get; init; } = PresentSettleState.Unknown;

    /// <summary>How long the settle window has been open, or how long it took to close.</summary>
    public double SettleElapsedMilliseconds { get; init; }

    /// <summary>
    /// True while a rung change has been decided but is not adopted: frames are still going out on the
    /// previous chain. This is the state the frame-priority rule creates, and it is reported rather
    /// than left to be inferred from a log.
    /// </summary>
    public bool UpgradePending { get; init; }

    /// <summary>What last changed the present path, such as <c>monitor move</c> or <c>first negotiation</c>.</summary>
    public string LastChange { get; init; } = "nothing yet";

    /// <summary>Why it changed, when the trigger knew a reason.</summary>
    public string? LastChangeReason { get; init; }

    /// <summary>
    /// The display's peak as a multiple of SDR white, when both figures were reported.
    /// </summary>
    public double? Headroom =>
        Luminance.IsKnown && SdrWhiteLevelNits is > 0 ? Luminance.MaxLuminanceIn(SdrWhiteLevelNits.Value) : null;
}
