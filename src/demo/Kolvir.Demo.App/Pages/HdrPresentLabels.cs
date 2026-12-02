using System.Globalization;

namespace Kolvir.Demo;

/// <summary>
/// The words the HDR page shows, split out from the control that draws them so every combination of
/// preference and present state can be asserted without a window, a display or a driver.
/// </summary>
/// <remarks>
/// <para>
/// <b>The preference is application intent, not a backend observation.</b> Sourcing it from
/// <see cref="PresentState"/> made the row read "not reported by this backend" on every tier that does not
/// describe a present path - including the CPU path, where the window still knows perfectly well what it
/// was asked for. The same mistake put "SDR only" beside a half-float working surface on hardware. So the
/// preference is passed in from the window and shown whatever the state says, and only the rows that are
/// genuinely the renderer's own report fall back to "not reported".
/// </para>
/// </remarks>
internal static class HdrPresentLabels
{
    /// <summary>The label a preference gets on its own, whatever the present path reports.</summary>
    /// <param name="preference">What the application asked for.</param>
    public static string Preference(HdrPreference preference) => preference == HdrPreference.SdrOnly
        ? "SDR only - the application asked for it, whatever the display offers"
        : "automatic - the best rung the display allows";

    /// <summary>The button's caption, from the preference in force rather than from the last click.</summary>
    /// <param name="preference">What the application asks for now.</param>
    public static string Caption(HdrPreference preference) => preference == HdrPreference.SdrOnly
        ? "Present path: SDR only - click for automatic"
        : "Present path: automatic - click for SDR only";

    /// <summary>
    /// What the page says after a click, decided by whether the preference actually changed.
    /// </summary>
    /// <param name="before">What it was when the click arrived.</param>
    /// <param name="after">What it is once the window has answered.</param>
    /// <param name="windowNote">The window's own sentence about it, or null when it said nothing.</param>
    /// <returns>Never empty, and never "no change" when the value changed.</returns>
    /// <remarks>
    /// <b>The value decides, not the commentary.</b> The note is what the window had to say; its absence
    /// means the window was silent, not that nothing happened. Reading it the other way round is how
    /// "The preference did not change." appeared after both clicks while the rows, the working surface
    /// and <c>adopted yes</c> all said it had.
    /// </remarks>
    public static string Note(HdrPreference before, HdrPreference after, string? windowNote)
    {
        if (after == before)
        {
            return windowNote ?? "The preference did not change.";
        }

        return windowNote is { Length: > 0 } note
            ? note + " The labels below show the preference, what is queued and the rung in force."
            : $"The preference is now {CaptionPreference(after)}, which the window did not describe.";
    }

    /// <summary>The shortest name a preference has, for a sentence rather than a button.</summary>
    /// <param name="preference">The preference.</param>
    private static string CaptionPreference(HdrPreference preference) =>
        preference == HdrPreference.SdrOnly ? "SDR only" : "automatic";

    /// <summary>One row's text.</summary>
    /// <param name="preference">What the application asked for, which is always known.</param>
    /// <param name="state">What the present path reports, which may be nothing.</param>
    /// <param name="row">Which row, in the order the page adds them.</param>
    /// <returns>The row's text. Never empty.</returns>
    public static string Describe(HdrPreference preference, PresentState state, int row) => row switch
    {
        0 => Preference(preference),
        1 => state.WorkingSurface ?? NotReported(state),
        2 => state.IsKnown
            ? $"{state.Rung}{(state.IsFallback ? " (fallback - a higher rung was dropped)" : " (as asked)")}"
            : NotReported(state),
        3 => state.IsKnown ? state.ChainFormat : NotReported(state),
        4 => state.IsKnown
            ? $"set {Name(state.ColourSpaceSet)}, path reports {Name(state.ColourSpaceReported)}"
            : NotReported(state),
        5 => DescribeDisplay(state),
        6 => DescribeToneMap(state),
        7 => state.ScRgbScale is { } scale
            ? $"{scale.ToString("F2", CultureInfo.InvariantCulture)}x - "
                + $"{state.ScRgbScaleWhiteNits?.ToString("F0", CultureInfo.InvariantCulture) ?? "?"} nits over scRGB's 80-nit white"
            : state.IsKnown ? "not scaled on this rung" : NotReported(state),
        8 => DescribeSettle(state),
        9 => state.IsKnown
            ? state.LastChangeReason is { } why ? $"{state.LastChange} - {why}" : state.LastChange
            : NotReported(state),
        10 => state.IsKnown
            ? state.UpgradePending
                ? "pending - frames are still going out on the previous chain"
                : "none"
            : NotReported(state),
        _ => state.IsKnown
            ? "the chain is the rung's; the working surface is the window's and follows the preference"
            : NotReported(state),
    };

    /// <summary>The name a display colour space is shown by.</summary>
    /// <param name="space">The colour space.</param>
    public static string Name(DisplayColorSpace space) => space switch
    {
        DisplayColorSpace.Unknown => "unknown",
        DisplayColorSpace.RgbFullG22NoneP709 => "sRGB (0)",
        DisplayColorSpace.RgbFullG10NoneP709 => "scRGB (1)",
        DisplayColorSpace.RgbFullG2084NoneP2020 => "HDR10 PQ (12)",
        _ => $"colour space {(int)space}",
    };

    /// <summary>Why a row is empty, said so once, so a reader is not left guessing.</summary>
    /// <param name="state">What the backend reported.</param>
    private static string NotReported(PresentState state) =>
        state.IsKnown ? "not reported" : "not reported - this tier does not describe a present path";

    private static string DescribeDisplay(PresentState state)
    {
        if (!state.IsKnown)
        {
            return NotReported(state);
        }

        if (!state.Luminance.IsKnown)
        {
            return state.SdrWhiteLevelNits is { } white
                ? $"no luminance reported; SDR white {Nits(white)}"
                : "no luminance and no SDR white reported";
        }

        string peak = $"peak {Nits(state.Luminance.MaxLuminanceNits)}, min {Nits(state.Luminance.MinLuminanceNits)}";
        string whiteText = state.SdrWhiteLevelNits is { } nits ? $", SDR white {Nits(nits)}" : ", SDR white not reported";
        string headroom = state.Headroom is { } multiple
            ? $", headroom {multiple.ToString("F2", CultureInfo.InvariantCulture)}x SDR white"
            : string.Empty;

        return peak + whiteText + headroom;
    }

    private static string DescribeToneMap(PresentState state)
    {
        if (!state.IsKnown)
        {
            return NotReported(state);
        }

        return state.ToneMapIsIdentity
            ? $"identity - {state.ToneMapReason ?? "no reason reported"}"
            : $"ceiling {Multiple(state.ToneMapCeiling)}x SDR white, knee {Multiple(state.ToneMapKnee)}x";
    }

    private static string DescribeSettle(PresentState state)
    {
        if (!state.IsKnown)
        {
            return NotReported(state);
        }

        string elapsed = state.SettleElapsedMilliseconds > 0
            ? $"{state.SettleElapsedMilliseconds.ToString("F0", CultureInfo.InvariantCulture)} ms"
            : "no time reported";

        return state.Settle switch
        {
            PresentSettleState.Settled => $"settled in {elapsed}",
            PresentSettleState.Pending => $"pending, waiting {elapsed}",
            PresentSettleState.NotApplicable => "nothing to wait for on this rung",
            PresentSettleState.Diverged => $"diverged after {elapsed}",
            _ => "not reported",
        };
    }

    private static string Nits(double value) => value.ToString("F0", CultureInfo.InvariantCulture) + " nits";

    private static string Multiple(double? value) =>
        value?.ToString("F2", CultureInfo.InvariantCulture) ?? "?";
}
