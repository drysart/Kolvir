namespace Kolvir;

/// <summary>
/// Everything one display output reports about itself: what its swap chain can present, its colour
/// description, its luminance, and the SDR white level Windows puts on its path.
/// </summary>
/// <remarks>
/// <para>
/// <b>Unknown is the default and the record is built from parts that are independently unknown.</b>
/// An output may describe its luminance but have no chain to ask about present formats, or the path's
/// SDR white level may be unavailable while the descriptor was read. Each section therefore carries
/// its own <c>IsKnown</c> rather than sharing one sentinel. <see cref="IsKnown"/> says an output was
/// matched and described at all; it does not promise any particular section answered.
/// </para>
/// <para>
/// <b>Nothing here is inferred.</b> The present answers are the chain's, the luminance and colour
/// description are the output descriptor's, and the SDR white level is the display path's. A backend
/// that cannot ask any of them returns <see cref="Unknown"/>, and a caller must treat that as an
/// absence of information, never as "SDR only" or "no HDR".
/// </para>
/// <para>
/// <b>Re-read, do not cache.</b> The figures are per output and move when a window is dragged to
/// another display or a display changes mode. The query is a per-output enumeration and is safe to
/// call repeatedly; a window's display change messages are when to call it again.
/// </para>
/// </remarks>
public sealed class DisplayCapabilities
{
    /// <summary>
    /// The report when no output was matched, or no backend could ask. Every section is unknown, and
    /// this is the default on every platform that has not implemented the query.
    /// </summary>
    public static DisplayCapabilities Unknown { get; } = new();

    private DisplayCapabilities()
    {
        PresentSupport = PresentColorSpaceSupport.Unknown;
        Luminance = DisplayLuminance.Unknown;
        Color = DisplayColorDescription.Unknown;
    }

    /// <summary>Creates a report for one output.</summary>
    /// <param name="presentSupport">What the output's swap chain can present.</param>
    /// <param name="luminance">The luminance figures the output reported.</param>
    /// <param name="color">The output's colour description.</param>
    /// <param name="sdrWhiteLevelNits">
    /// Windows' SDR white level for the output's display path, in nits, or null when it could not be
    /// obtained. This is the path's white, not <see cref="DisplayLuminance.ReferenceWhiteNits"/>.
    /// </param>
    /// <exception cref="ArgumentNullException">A section is null.</exception>
    public DisplayCapabilities(
        PresentColorSpaceSupport presentSupport,
        DisplayLuminance luminance,
        DisplayColorDescription color,
        double? sdrWhiteLevelNits)
    {
        ArgumentNullException.ThrowIfNull(presentSupport);
        ArgumentNullException.ThrowIfNull(luminance);
        ArgumentNullException.ThrowIfNull(color);

        if (sdrWhiteLevelNits is { } white && (!double.IsFinite(white) || white <= 0))
        {
            throw new ArgumentOutOfRangeException(
                nameof(sdrWhiteLevelNits),
                sdrWhiteLevelNits,
                "An SDR white level is a positive, finite number of nits, or null when unknown.");
        }

        PresentSupport = presentSupport;
        Luminance = luminance;
        Color = color;
        SdrWhiteLevelNits = sdrWhiteLevelNits;
        IsKnown = true;
    }

    /// <summary>
    /// True when an output was matched and described. False for <see cref="Unknown"/> and for a query
    /// that found no output.
    /// </summary>
    public bool IsKnown { get; }

    /// <summary>What the output's swap chain can present, per colour space.</summary>
    public PresentColorSpaceSupport PresentSupport { get; }

    /// <summary>The luminance figures the output reported.</summary>
    public DisplayLuminance Luminance { get; }

    /// <summary>The output's colour description.</summary>
    public DisplayColorDescription Color { get; }

    /// <summary>
    /// Windows' SDR white level for the output's display path, in nits, or null when the platform did
    /// not report one.
    /// </summary>
    /// <remarks>
    /// This is where Windows puts SDR white on this path, and it is a separate quantity from
    /// <see cref="DisplayLuminance.ReferenceWhiteNits"/>. It is not a fallback for an unknown peak and
    /// must not be used as one.
    /// </remarks>
    public double? SdrWhiteLevelNits { get; }

    /// <summary>
    /// The advertised peak as a multiple of this path's SDR white level, or null when either is
    /// unknown.
    /// </summary>
    public double? MaxLuminanceInSdrWhite =>
        SdrWhiteLevelNits is { } white && Luminance.IsKnown
            ? DisplayLuminance.ToMultiple(Luminance.MaxLuminanceNits, white)
            : null;

    /// <summary>
    /// The advertised peak as a multiple of <see cref="DisplayLuminance.ReferenceWhiteNits"/> (203
    /// nits, BT.2408's HDR10 reference white), or null when the peak is unknown.
    /// </summary>
    /// <remarks>
    /// This is the convention the HDR spike's report uses, stated separately from
    /// <see cref="MaxLuminanceInSdrWhite"/> so that neither is mistaken for the other.
    /// </remarks>
    public double? MaxLuminanceInReferenceWhite => Luminance.IsKnown
        ? DisplayLuminance.ToMultiple(
            Luminance.MaxLuminanceNits,
            DisplayLuminance.ReferenceWhiteNits)
        : null;
}
