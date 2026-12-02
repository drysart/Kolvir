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
    /// <summary>
    /// The surface an application that has not opted into an HDR present path draws into: 8-bit BGRA
    /// with an sRGB transfer function, which is the surface every build before this one had.
    /// </summary>
    /// <remarks>
    /// Four bytes per pixel. It is the same surface a <see cref="HdrPreference.SdrOnly"/> window has
    /// had all along, so opting out costs nothing over the old behaviour rather than being cheaper.
    /// </remarks>
    public static WorkingSpace Sdr { get; }

    /// <summary>The linear working space as a value, for a surface that stores or compares it.</summary>
    public static WorkingSpace Linear { get; }

    /// <summary>The sRGB colour space: sRGB primaries with the sRGB transfer function.</summary>
    /// <remarks>
    /// One instance for the life of the process, for the reason <see cref="ColorSpace"/> is: it is
    /// immutable, it is compared by value, and nothing outlives the process's use of it.
    /// </remarks>
    public static SKColorSpace SdrColorSpace { get; } =
        SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.Srgb);

    /// <summary>
    /// The working surface a window gets, from its preference and from whether its backend can
    /// present an HDR path at all.
    /// </summary>
    /// <param name="preference">What the application asked for.</param>
    /// <param name="backendCanPresentHdr">
    /// True only for a backend that can actually present through a high-dynamic-range rung. A backend
    /// that cannot resolves <see cref="HdrPreference.Auto"/> to <see cref="Sdr"/>, because a
    /// half-float surface it could never present above white is the memory cost with none of the
    /// benefit.
    /// </param>
    /// <remarks>
    /// This is the one place the choice is made, so the rule "a backend without an HDR present path
    /// is always SDR" cannot be forgotten by a backend that has not been taught about HDR.
    /// </remarks>
    public static WorkingSpace Resolve(HdrPreference preference, bool backendCanPresentHdr) =>
        preference == HdrPreference.Auto && backendCanPresentHdr ? Linear : Sdr;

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

    // The two spaces are built here rather than in field initialisers so they see the colour spaces
    // above, which static field initialisers only guarantee in declaration order.
    static WorkingColorSpace()
    {
        Sdr = new("8-bit sRGB", SKColorType.Bgra8888, SdrColorSpace, 4);
        Linear = new("16-bit linear Rec.2020", ColorType, ColorSpace, BytesPerPixel);
    }
}

/// <summary>
/// One working surface's format: what Skia draws into, how big a pixel is, and the colour space the
/// pixels are in.
/// </summary>
/// <remarks>
/// A value rather than a set of statics because a window's surface is chosen once, when the window is
/// created, from its <see cref="HdrPreference"/>; see <see cref="WorkingColorSpace.Resolve"/>.
/// </remarks>
public sealed class WorkingSpace
{
    internal WorkingSpace(string name, SKColorType colorType, SKColorSpace colorSpace, int bytesPerPixel)
    {
        Name = name;
        ColorType = colorType;
        ColorSpace = colorSpace;
        BytesPerPixel = bytesPerPixel;
    }

    /// <summary>The surface in words, for a diagnostic page or log line.</summary>
    public string Name { get; }

    /// <summary>The colour type Skia allocates.</summary>
    public SKColorType ColorType { get; }

    /// <summary>The colour space the surface is tagged with.</summary>
    public SKColorSpace ColorSpace { get; }

    /// <summary>Bytes each pixel takes, which is what the memory figures multiply by.</summary>
    public int BytesPerPixel { get; }

    /// <summary>The image description this surface is created from.</summary>
    /// <param name="width">Width in device pixels.</param>
    /// <param name="height">Height in device pixels.</param>
    /// <param name="alphaType">Premultiplied unless a surface has a reason to say otherwise.</param>
    public SKImageInfo CreateImageInfo(
        int width,
        int height,
        SKAlphaType alphaType = SKAlphaType.Premul) =>
        new(width, height, ColorType, alphaType, ColorSpace);

    /// <summary>Bytes this surface holds at a given size, for a memory figure.</summary>
    /// <param name="width">Width in device pixels.</param>
    /// <param name="height">Height in device pixels.</param>
    public long BytesAt(int width, int height) => (long)width * height * BytesPerPixel;

    /// <summary>True when <paramref name="colorSpace"/> is this space, by value.</summary>
    /// <param name="colorSpace">The space to test, or null for an untagged surface.</param>
    public bool Is(SKColorSpace? colorSpace) =>
        colorSpace is not null && SKColorSpace.Equal(colorSpace, ColorSpace);

    /// <summary>True when this is the half-float linear surface, where light above white survives.</summary>
    public bool IsLinear => BytesPerPixel == WorkingColorSpace.BytesPerPixel;

    /// <summary>The surface in words.</summary>
    public override string ToString() => Name;
}
