using SkiaSharp;

namespace Kolvir;

/// <summary>
/// The one colour space every render surface draws into: half-float RGBA, linear transfer, Rec.2020
/// primaries, tagged.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why linear.</b> Blending is what decides a working space, and only a linear one composites
/// correctly: a 50 % black scrim must leave half the <em>light</em>. Measured on a 4× SDR-white bar, a
/// linear surface leaves 0.498 of it, an sRGB-encoded one 0.201 and a PQ one 0.027. Every translucent
/// overlay, every fade and every antialiased glyph edge is that blend.
/// </para>
/// <para>
/// <b>Why half-float.</b> It is the only encoding of the candidates that carries the extended range
/// without quantising it: on a ramp rising 1× → 6× SDR white, 10-bit PQ gives about five pixels per
/// code and float gives no two adjacent columns the same value. 16 bits per channel is enough for
/// that and half the memory of 32.
/// </para>
/// <para>
/// <b>Why tagged, and why Rec.2020.</b> An untagged surface makes Skia skip colour management
/// entirely, which locks a control developer out of saying which space a colour is in. Rec.2020 is
/// the primaries an HDR present path needs, and it contains sRGB, so ordinary content converts into
/// it without clipping.
/// </para>
/// <para>
/// <b>The cost.</b> Eight bytes per pixel instead of four, and every 8-bit sRGB draw is converted on
/// the way in. On hardware that conversion measured 1.05× on a page at 1080p and 0.91× at 4K, worst
/// case 1.40× on a fill-heavy scene — the threshold was 1.5×.
/// </para>
/// <para>
/// <b>This is the render surface, not the present target.</b> What the swap chain presents in is the
/// present format, negotiated separately; a surface that hands the window's pixels to the platform
/// (the CPU DIB tiers, the GL default framebuffer, a Metal drawable) is 8-bit by construction and is
/// left alone. Presenting converts once, at the end.
/// </para>
/// </remarks>
public static class WorkingColorSpace
{
    /// <summary>The surface's colour type: 16-bit half-float per channel, RGBA.</summary>
    public static SKColorType ColorType => SKColorType.RgbaF16;

    /// <summary>
    /// The surface's colour space: Rec.2020 primaries with a linear (gamma 1.0) transfer function.
    /// </summary>
    /// <remarks>
    /// One instance for the life of the process: it is immutable, it is compared by value, and the
    /// surfaces that hold it never outlive the process's use of it.
    /// </remarks>
    public static SKColorSpace ColorSpace { get; } =
        SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Linear, SKColorSpaceXyz.Rec2020);

    /// <summary>Eight bytes per pixel, which is what every memory figure in this change multiplies by.</summary>
    public const int BytesPerPixel = 8;

    /// <summary>The image description a working surface is created from.</summary>
    /// <param name="width">Width in device pixels.</param>
    /// <param name="height">Height in device pixels.</param>
    /// <param name="alphaType">Premultiplied unless a surface has a reason to say otherwise.</param>
    public static SKImageInfo CreateImageInfo(
        int width,
        int height,
        SKAlphaType alphaType = SKAlphaType.Premul) =>
        new(width, height, ColorType, alphaType, ColorSpace);

    /// <summary>True when <paramref name="colorSpace"/> is the working space, by value.</summary>
    /// <param name="colorSpace">The space to test, or null for an untagged surface.</param>
    public static bool IsWorkingSpace(SKColorSpace? colorSpace) =>
        colorSpace is not null && SKColorSpace.Equal(colorSpace, ColorSpace);
}
