using SkiaSharp;

namespace Kolvir;

/// <summary>
/// The operator that keeps the working surface's extended range below the peak the display actually
/// reports: the identity up to a knee, then a shoulder that approaches the ceiling without reaching it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a shoulder and not a clamp.</b> Handing a display content that goes above its peak does not
/// degrade gracefully — the panel (or the compositor) clips it, the clip has an edge, and the edge is
/// drawn on the picture. Measured on a real panel: a dark ring at the border of every blurred dot whose
/// content crossed the ceiling, in the mode that ships. Every shoulder tested removed it.
/// </para>
/// <para>
/// <b>The rule, and the property that makes it safe.</b> Fit the knee at the reported peak. Because the
/// shoulder approaches the ceiling asymptotically it never reaches it, so it never engages whatever
/// clamp sits there, wherever exactly that clamp starts. The descriptor's accuracy therefore governs
/// how much headroom is wasted rather than whether a contour appears — which is what makes the rule
/// robust to a peak figure that is only approximate.
/// </para>
/// <para>
/// <b>Unknown is the identity.</b> A ceiling derived from nothing is worse than no ceiling: an operator
/// fitted to an invented 1000 nits would have been wrong by 2.5× on the very display the decision was
/// measured on. <see cref="Identity"/> is what <see cref="For"/> returns whenever the capability query
/// did not report both a peak and the path's SDR white level.
/// </para>
/// <para>
/// <b>Ordinary SDR content is untouched by construction.</b> The knee is <c>min(max(c/2, 1), 0.9c)</c>:
/// half the ceiling, but never below SDR white and never so close to the ceiling that the span
/// degenerates, and the curve has slope 1 at the join. On a display reporting 2.12× SDR white an sRGB
/// white comes out at 1.0000× and on one reporting 1.92× at 1.0000× as well, while a 6.00× core is
/// flattened to 2.110× and 1.915×. A knee <em>below</em> white dims ordinary content (the spike's
/// probe states at 1.25× and 1.59× dimmed it by 9.3 % and 4.8 %) and is refused here except in the
/// narrow band above 1× where the alternative is a span of nothing — see <see cref="MaxKneeFraction"/>.
/// </para>
/// <para>
/// <b>Where it applies.</b> On linear light, in multiples of SDR white, inside the present conversion:
/// the working surface stores sRGB-encoded values, <see cref="PresentConversion"/> decodes them to light,
/// this operator curves that light, and the present path encodes the result for the destination it is
/// drawing into. The operator is deliberately not a shader of its own: applying it to encoded values
/// would be a different curve, and applying it to premultiplied values a different curve again.
/// </para>
/// </remarks>
public sealed class ToneMap
{
    /// <summary>
    /// No headroom: a peak at or below SDR white. A display that reports this cannot show anything
    /// above white, so it has no extended range to protect and the operator is the identity.
    /// </summary>
    private const double NoHeadroom = 1.0;

    /// <summary>
    /// The furthest up the ceiling the knee may sit, so that a display reporting barely any headroom
    /// still has a span to work in rather than a degenerate one.
    /// </summary>
    /// <remarks>
    /// Only reachable below a ceiling of about 1.11x, where half the ceiling is under white and the
    /// knee would otherwise be pinned at white: at 1.05x the span would be 0.05x of white, and at
    /// 1.0001x it would be 0.0001x, which is a step rather than a shoulder.
    /// </remarks>
    private const double MaxKneeFraction = 0.9;

    private readonly double _ceiling;
    private readonly double _knee;

    /// <summary>The operator that changes nothing. This is what every unknown ceiling gets.</summary>
    public static ToneMap Identity { get; } = new();

    private ToneMap()
    {
        _ceiling = double.PositiveInfinity;
        _knee = double.PositiveInfinity;
        IsIdentity = true;
    }

    private ToneMap(double ceiling)
    {
        _ceiling = ceiling;

        // Half the ceiling, held up to SDR white because a knee below white would compress the
        // ordinary SDR range that every control occupies - the one thing this operator must not do -
        // and held below the ceiling so that the span never degenerates on a display reporting almost
        // no headroom.
        _knee = Math.Min(Math.Max(ceiling * 0.5, NoHeadroom), ceiling * MaxKneeFraction);
    }

    /// <summary>
    /// The operator for one display, fitted to the peak it reports as a multiple of its own SDR white
    /// level.
    /// </summary>
    /// <param name="capabilities">What the display reported about itself.</param>
    /// <remarks>
    /// The identity is returned when the peak, the path's SDR white level, or both are unknown, and
    /// also when the reported peak is at or below SDR white.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="capabilities"/> is null.</exception>
    public static ToneMap For(DisplayCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);

        if (capabilities.MaxLuminanceInSdrWhite is not { } ceiling
            || !double.IsFinite(ceiling)
            || ceiling <= NoHeadroom)
        {
            return Identity;
        }

        return new ToneMap(ceiling);
    }

    /// <summary>True when the operator leaves every value alone.</summary>
    public bool IsIdentity { get; }

    /// <summary>
    /// The ceiling the operator approaches but never reaches, as a multiple of SDR white;
    /// <see cref="double.PositiveInfinity"/> for the identity.
    /// </summary>
    public double Ceiling => _ceiling;

    /// <summary>
    /// Where the shoulder starts, as a multiple of SDR white: half <see cref="Ceiling"/>, held between
    /// SDR white and nine tenths of the ceiling.
    /// </summary>
    public double Knee => _knee;

    /// <summary>Applies the operator to one channel of linear light, in multiples of SDR white.</summary>
    /// <param name="light">Linear light, where 1 is an ordinary sRGB white.</param>
    public float Apply(float light) => (float)Apply((double)light);

    /// <summary>Applies the operator to one channel of linear light, in multiples of SDR white.</summary>
    /// <param name="light">Linear light, where 1 is an ordinary sRGB white.</param>
    public double Apply(double light)
    {
        if (IsIdentity || light <= _knee)
        {
            return light;
        }

        double span = _ceiling - _knee;
        return _knee + (span * (1.0 - Math.Exp(-(light - _knee) / span)));
    }

    /// <summary>
    /// Applies the operator to a premultiplied colour, unpremultiplying, transforming and
    /// premultiplying again.
    /// </summary>
    /// <param name="premultiplied">A colour whose channels are already multiplied by its alpha.</param>
    /// <remarks>
    /// The unfold matters: the operator is not linear, so applying it to premultiplied channels would
    /// compress a translucent colour by more than an opaque one of the same hue, and an edge between
    /// the two would show a fringe. Alpha itself is untouched — it is already light-independent.
    /// </remarks>
    public SKColorF Apply(SKColorF premultiplied)
    {
        float alpha = premultiplied.Alpha;

        if (IsIdentity || alpha <= 0f)
        {
            return premultiplied;
        }

        return new SKColorF(
            Apply(premultiplied.Red / alpha) * alpha,
            Apply(premultiplied.Green / alpha) * alpha,
            Apply(premultiplied.Blue / alpha) * alpha,
            alpha);
    }

    /// <summary>Applies the operator to one sRGB-encoded code in [0, 1], returning an encoded code.</summary>
    /// <param name="encoded">A stored value, where 1 is sRGB white. Values above 1 are light above white.</param>
    /// <remarks>
    /// The full present-path arithmetic for one channel: decode, curve, encode. It is here rather than
    /// only in the shader so that the property this operator is judged on — that it cannot move an
    /// 8-bit sRGB present — can be swept without a graphics device.
    /// </remarks>
    public double ApplyEncoded(double encoded) =>
        Srgb.Encode(Apply(Srgb.Decode(encoded)));
}
