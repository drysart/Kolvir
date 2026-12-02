namespace Kolvir;

/// <summary>
/// A display output's colour space, as the platform describes it.
/// </summary>
/// <remarks>
/// <para>
/// The values are <c>DXGI_COLOR_SPACE_TYPE</c>'s, kept numerically rather than translated through a
/// table in core. That is what lets a value this enum does not name - a future colour space, or one
/// of the YCbCr variants - arrive as its own number instead of collapsing to
/// <see cref="Unknown"/>. Read it as the raw answer; the members below are the ones the present
/// ladder and the working-space decision name. The YCbCr member is here so that 10 - a video format -
/// cannot silently be mistaken for scRGB, which is 1.
/// </para>
/// <para>
/// This is the colour space the output currently advertises, not a statement that the output can
/// present each of these. Presentability is a property of a swap chain and is reported separately by
/// <see cref="PresentColorSpaceSupport"/>.
/// </para>
/// </remarks>
public enum DisplayColorSpace
{
    /// <summary>
    /// No colour space was reported, because the output could not be described at all. Any other
    /// number is the platform's own value, including values this enum does not name.
    /// </summary>
    Unknown = -1,

    /// <summary>
    /// <c>DXGI_COLOR_SPACE_TYPE</c> 0, <c>RGB_FULL_G22_NONE_P709</c>: gamma 2.2, Rec.709 primaries.
    /// The ordinary SDR present format.
    /// </summary>
    RgbFullG22NoneP709 = 0,

    /// <summary>
    /// <c>DXGI_COLOR_SPACE_TYPE</c> 1, <c>RGB_FULL_G10_NONE_P709</c>: linear transfer, Rec.709
    /// primaries. This is scRGB, and it is the format a half-float chain presents in.
    /// </summary>
    /// <remarks>
    /// One, not ten. Ten is <see cref="YcbcrStudioG22LeftP2020"/>, a video format an RGB desktop
    /// chain does not present. The spike that studied the working space asked the chain about ten,
    /// read the refusal as "scRGB is unsupported", and so never made the real scRGB query.
    /// </remarks>
    RgbFullG10NoneP709 = 1,

    /// <summary>
    /// <c>DXGI_COLOR_SPACE_TYPE</c> 10, <c>YCBCR_STUDIO_G22_LEFT_P2020</c>: a video format with
    /// studio-range gamma, not an RGB desktop format and not scRGB.
    /// </summary>
    YcbcrStudioG22LeftP2020 = 10,

    /// <summary>
    /// <c>DXGI_COLOR_SPACE_TYPE</c> 12, <c>RGB_FULL_G2084_NONE_P2020</c>: PQ transfer, Rec.2020
    /// primaries. This is HDR10.
    /// </summary>
    RgbFullG2084NoneP2020 = 12,
}
