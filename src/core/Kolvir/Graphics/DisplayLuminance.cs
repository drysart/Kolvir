namespace Kolvir;

/// <summary>
/// The luminance figures an output reports for itself, and the conversions that turn them into the
/// multiples of white downstream code works in.
/// </summary>
/// <remarks>
/// <para>
/// <b>Unknown is a value.</b> <see cref="Unknown"/> is the default, and reading a figure from it
/// throws rather than returning a plausible zero. That matters more here than anywhere else in this
/// type family: a tone map that clamps against an invented ceiling is worse than one that knows it has
/// no ceiling. No constant is substituted anywhere in this type.
/// </para>
/// <para>
/// <b><see cref="MaxFullFrameLuminanceNits"/> is not an ABL measurement.</b> On every display measured
/// while the capability query was designed, it was bit-for-bit equal to <see cref="MaxLuminanceNits"/>.
/// That equality is the driver exposing no full-frame figure, not a panel without average-brightness
/// limiting, so <see cref="HasFullFrameInformation"/> reports false and no ratio between the two is
/// offered here. A ratio computed from equal numbers is 1.00 and would read as a measurement of
/// something that was never measured.
/// </para>
/// <para>
/// <b>Two whites, two questions.</b> <see cref="ReferenceWhiteNits"/> is BT.2408's HDR10 reference
/// white and it is what the spike's figures are multiples of. Windows also reports an SDR white level
/// per display path, which is a different quantity and is carried on
/// <see cref="DisplayCapabilities.SdrWhiteLevelNits"/>. Both multiples are derived, because a caller
/// that needs one convention must not silently receive the other.
/// </para>
/// </remarks>
public sealed class DisplayLuminance
{
    /// <summary>
    /// BT.2408's HDR10 reference white, 203 nits. Every multiple in the HDR spike's report is against
    /// this value, and it is not the same as a display path's SDR white level.
    /// </summary>
    public const double ReferenceWhiteNits = 203;

    /// <summary>
    /// The figures when the output could not be read. This is the default wherever a capability
    /// record is created without a luminance query.
    /// </summary>
    public static DisplayLuminance Unknown { get; } = new();

    private readonly double _minNits;
    private readonly double _maxNits;
    private readonly double _maxFullFrameNits;

    private DisplayLuminance()
    {
    }

    /// <summary>Creates the luminance figures an output reported.</summary>
    /// <param name="minNits">The minimum luminance, in nits.</param>
    /// <param name="maxNits">The maximum luminance, in nits.</param>
    /// <param name="maxFullFrameNits">
    /// The maximum full-frame luminance, in nits. Equal to <paramref name="maxNits"/> when the driver
    /// reports no full-frame figure; see <see cref="HasFullFrameInformation"/>.
    /// </param>
    public DisplayLuminance(double minNits, double maxNits, double maxFullFrameNits)
    {
        if (!double.IsFinite(minNits) || minNits < 0
            || !double.IsFinite(maxNits) || maxNits < 0
            || !double.IsFinite(maxFullFrameNits) || maxFullFrameNits < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxNits),
                "Luminance is a non-negative, finite number of nits.");
        }

        _minNits = minNits;
        _maxNits = maxNits;
        _maxFullFrameNits = maxFullFrameNits;
        IsKnown = true;
    }

    /// <summary>True when an output reported its luminance, so the figures below carry a report.</summary>
    public bool IsKnown { get; }

    /// <summary>The minimum luminance, in nits.</summary>
    /// <exception cref="InvalidOperationException">The figures are unknown.</exception>
    public double MinLuminanceNits => Known(_minNits);

    /// <summary>
    /// The maximum luminance, in nits: the advertised peak this toolkit must never exceed when it
    /// hands content to the display.
    /// </summary>
    /// <exception cref="InvalidOperationException">The figures are unknown.</exception>
    public double MaxLuminanceNits => Known(_maxNits);

    /// <summary>
    /// The maximum full-frame luminance, in nits, exactly as reported.
    /// </summary>
    /// <remarks>
    /// Read <see cref="HasFullFrameInformation"/> before using it. Equality with
    /// <see cref="MaxLuminanceNits"/> means the driver reported no separate figure.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The figures are unknown.</exception>
    public double MaxFullFrameLuminanceNits => Known(_maxFullFrameNits);

    /// <summary>
    /// True only when the reported full-frame figure is different from the peak, and so carries
    /// information about average-brightness limiting.
    /// </summary>
    /// <remarks>
    /// False when the two are equal, which is what a driver that has no full-frame data reports. It is
    /// also false when the figures are unknown. A false answer is not "no ABL": it is "nothing was
    /// said about ABL", and the behavioural ladder, not this descriptor, is the instrument for that
    /// question.
    /// </remarks>
    public bool HasFullFrameInformation => IsKnown && _maxFullFrameNits != _maxNits;

    /// <summary>
    /// The peak as a multiple of a white level, or null when either number is unknown.
    /// </summary>
    /// <param name="whiteNits">The white level to divide by, in nits.</param>
    /// <returns>The multiple, or null when the peak or the white level is unknown.</returns>
    public double? MaxLuminanceIn(double whiteNits) =>
        IsKnown ? ToMultiple(_maxNits, whiteNits) : null;

    /// <summary>
    /// The full-frame figure as a multiple of a white level, or null when either number is unknown.
    /// </summary>
    /// <param name="whiteNits">The white level to divide by, in nits.</param>
    /// <returns>The multiple, or null when the figure or the white level is unknown.</returns>
    public double? MaxFullFrameLuminanceIn(double whiteNits) =>
        IsKnown ? ToMultiple(_maxFullFrameNits, whiteNits) : null;

    /// <summary>
    /// Divides nits by a white level to produce the multiple downstream code works in.
    /// </summary>
    /// <param name="nits">The luminance in nits, or null when unknown.</param>
    /// <param name="whiteNits">The white level in nits, or null when unknown.</param>
    /// <returns>
    /// The multiple, or null when either argument is unknown, not finite, or outside its domain
    /// (luminance must be non-negative, the white level positive).
    /// </returns>
    /// <remarks>
    /// This is the single place the conversion is defined, and it never substitutes a default white
    /// level. A caller that wants the HDR10 convention passes <see cref="ReferenceWhiteNits"/>; a
    /// caller that wants the display path's own white passes a figure from
    /// <see cref="DisplayCapabilities.SdrWhiteLevelNits"/>.
    /// </remarks>
    public static double? ToMultiple(double? nits, double? whiteNits)
    {
        if (nits is not { } value || whiteNits is not { } white
            || !double.IsFinite(value) || !double.IsFinite(white)
            || value < 0 || white <= 0)
        {
            return null;
        }

        return value / white;
    }

    /// <summary>
    /// Multiplies a multiple of white back into nits.
    /// </summary>
    /// <param name="multiple">The multiple, or null when unknown.</param>
    /// <param name="whiteNits">The white level in nits, or null when unknown.</param>
    /// <returns>
    /// The luminance in nits, or null when either argument is unknown, not finite, or outside its
    /// domain (the multiple must be non-negative, the white level positive).
    /// </returns>
    /// <remarks>
    /// The inverse of <see cref="ToMultiple(double?, double?)"/>, and defined here so a test can pin
    /// that the two agree rather than trusting a second implementation.
    /// </remarks>
    public static double? ToNits(double? multiple, double? whiteNits)
    {
        if (multiple is not { } value || whiteNits is not { } white
            || !double.IsFinite(value) || !double.IsFinite(white)
            || value < 0 || white <= 0)
        {
            return null;
        }

        return value * white;
    }

    private T Known<T>(T value) => IsKnown
        ? value
        : throw new InvalidOperationException(
            "The display's luminance is unknown. Check DisplayLuminance.IsKnown first.");
}
