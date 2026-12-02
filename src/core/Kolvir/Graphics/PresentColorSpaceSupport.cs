namespace Kolvir;

/// <summary>
/// Whether one output's swap chain can present each of the colour spaces the present ladder asks
/// about, or that nothing was asked.
/// </summary>
/// <remarks>
/// <para>
/// The three answers are the ones that decide a present format: colour space 0
/// (<see cref="DisplayColorSpace.RgbFullG22NoneP709"/>, ordinary sRGB), 1
/// (<see cref="DisplayColorSpace.RgbFullG10NoneP709"/>, scRGB) and 12
/// (<see cref="DisplayColorSpace.RgbFullG2084NoneP2020"/>, HDR10 PQ). They are answered by
/// <c>CheckColorSpaceSupport</c> on the swap chain, which is the only authority: a display that
/// reports HDR10 in its descriptor can still refuse it on a chain, and a chain's answer for one
/// colour space says nothing about another. Nothing here may be inferred from the other answers.
/// </para>
/// <para>
/// scRGB is 1, not 10. Ten is <c>YCBCR_STUDIO_G22_LEFT_P2020</c>, a video format an RGB desktop
/// chain does not present; asking about it and reading the refusal as "scRGB is unsupported" is the
/// mistake the HDR spike made, which is why the answer set is pinned to 0, 1 and 12.
/// </para>
/// <para>
/// Each value is a <see cref="ColorSpaceSupport"/>, so "not asked" and "asked and refused" stay
/// distinct. The default instance reports all three as unknown.
/// </para>
/// </remarks>
public sealed class PresentColorSpaceSupport
{
    /// <summary>
    /// The answers when no chain was asked: all three unknown. This is the default wherever a
    /// capability record is created without a present query.
    /// </summary>
    public static PresentColorSpaceSupport Unknown { get; } =
        new(ColorSpaceSupport.Unknown, ColorSpaceSupport.Unknown, ColorSpaceSupport.Unknown);

    /// <summary>Creates the three answers for one output.</summary>
    /// <param name="srgb">The answer for colour space 0, <c>RGB_FULL_G22_NONE_P709</c>.</param>
    /// <param name="scRgb">The answer for colour space 1, <c>RGB_FULL_G10_NONE_P709</c> (scRGB).</param>
    /// <param name="hdr10Pq">The answer for colour space 12, <c>RGB_FULL_G2084_NONE_P2020</c> (HDR10 PQ).</param>
    public PresentColorSpaceSupport(
        ColorSpaceSupport srgb,
        ColorSpaceSupport scRgb,
        ColorSpaceSupport hdr10Pq)
    {
        Srgb = srgb;
        ScRgb = scRgb;
        Hdr10Pq = hdr10Pq;
    }

    /// <summary>
    /// Whether colour space 0, <c>RGB_FULL_G22_NONE_P709</c>, is presentable: the ordinary sRGB rung.
    /// </summary>
    public ColorSpaceSupport Srgb { get; }

    /// <summary>
    /// Whether colour space 1, <c>RGB_FULL_G10_NONE_P709</c>, is presentable: scRGB, the rung a
    /// half-float chain needs.
    /// </summary>
    public ColorSpaceSupport ScRgb { get; }

    /// <summary>
    /// Whether colour space 12, <c>RGB_FULL_G2084_NONE_P2020</c>, is presentable: HDR10 PQ, the rung
    /// that carries HDR on a 10-bit chain.
    /// </summary>
    public ColorSpaceSupport Hdr10Pq { get; }
}
