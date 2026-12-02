using SkiaSharp;

namespace Kolvir;

/// <summary>
/// The two surfaces a window can draw into: the 8-bit sRGB one every build before this had, and the
/// half-float sRGB one that carries light above white.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why sRGB-encoded and not linear.</b> Blending is what decides a working space, and a linear one
/// is the textbook answer: a 50 % black scrim leaves half the <i>light</i> rather than half the code.
/// It is the wrong answer here, because a toolkit that changes the appearance of every translucent
/// pixel on every page has changed the product rather than the colour. Measured on all 75 pages of the
/// demo, linear Rec.2020 differs from the 8-bit sRGB result by 20 to 60 codes on every translucent
/// pixel — hover washes, list highlights, scrims, antialiased edges — and a half-alpha blend is the
/// smallest of those differences, not the largest.
/// </para>
/// <para>
/// <b>Why sRGB encodings with sRGB primaries, and not Rec.2020.</b> A Rec.2020 container is the same
/// mistake one step softer: encoded sRGB values converted into it move by up to 37 codes, 44 of 75
/// pages by more than 8, and half a million pixels by more than 2. Keeping the primaries as well as the
/// encoding — a container that is sRGB with more room — brings the worst pixel to <b>2 codes</b> with
/// <b>zero</b> pixels above 2, and those two-code pixels are 0.011 % of the frame: a blend landing on a
/// code boundary that half-float keeps and 8-bit discards.
/// </para>
/// <para>
/// <b>What above white means.</b> The sRGB transfer function is defined on [0, 1]. Above 1.0 this
/// container is <i>this toolkit's</i> convention rather than a standard colour space: the curves
/// continue algebraically past 1.0, so 2× SDR white is stored as the encoded value 1.3532 and decodes
/// back to 2.0000. scRGB is the standardised extended container and it is <i>linear</i>, which is
/// exactly why it is not this: adopting scRGB's space would put every blend back in light.
/// </para>
/// <para>
/// <b>Why half-float.</b> It is the only encoding of the candidates that carries the extended range
/// without quantising it: on a ramp rising 1× → 6× SDR white, 10-bit PQ gives about five pixels per
/// code and float gives no two adjacent columns the same value. 16 bits per channel is enough for that
/// and half the memory of 32.
/// </para>
/// <para>
/// <b>Wide gamut is deferred, and it is not cheap later.</b> This container cannot show a P3 or
/// Rec.2020 colour; a wide colour clips at composite. Widening it is not a configuration change — a
/// 2020-encoded container costs 37 codes on saturated blends, and a 709 container clips wide content.
/// It arrives as a parallel layer merged at present, where a linear-light matrix is correct, at the
/// cost of a second composite in the present path. Reproducing those figures is in
/// <c>dev-docs/WORKING-COLOR-SPACE.md</c>.
/// </para>
/// <para>
/// <b>This is the render surface, not the present target.</b> What the swap chain presents in is the
/// present ladder's decision, negotiated separately; a surface that hands the window's pixels to the
/// platform (the CPU DIB tiers, the GL default framebuffer, a Metal drawable) is 8-bit by construction
/// and is left alone. Presenting converts once, at the end.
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

    /// <summary>
    /// The extended working space: half-float RGBA, sRGB encoding, sRGB primaries, tagged sRGB. Values
    /// above 1.0 are light above white and are stored as they are.
    /// </summary>
    public static WorkingSpace Extended { get; }

    /// <summary>
    /// The sRGB colour space: sRGB primaries with the sRGB transfer function, which is what both
    /// working surfaces are tagged with.
    /// </summary>
    /// <remarks>
    /// One instance for the life of the process: it is immutable, it is compared by value, and the
    /// surfaces that hold it never outlive the process's use of it.
    /// </remarks>
    public static SKColorSpace SdrColorSpace { get; } =
        SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.Srgb);

    /// <summary>
    /// The extended surface's colour space: the same sRGB space as <see cref="SdrColorSpace"/>, because
    /// the half-float surface is that space with room above white rather than a different one.
    /// </summary>
    public static SKColorSpace ExtendedColorSpace => SdrColorSpace;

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
    /// <para>
    /// The build switch is the first condition for the same reason it is the first line of the ladder: an
    /// image published without <c>Kolvir.Hdr</c> has nothing that could present above white, so the
    /// extended surface would be memory bought for a chain that will clip it.
    /// </para>
    /// </remarks>
    public static WorkingSpace Resolve(HdrPreference preference, bool backendCanPresentHdr) =>
        KolvirHdrFeature.IsEnabled && preference == HdrPreference.Auto && backendCanPresentHdr ? Extended : Sdr;

    /// <summary>The extended surface's colour type: 16-bit half-float per channel, RGBA.</summary>
    public static SKColorType ColorType => SKColorType.RgbaF16;

    /// <summary>Eight bytes per pixel, which is what every memory figure in this change multiplies by.</summary>
    public const int BytesPerPixel = 8;

    /// <summary>The image description an extended working surface is created from.</summary>
    /// <param name="width">Width in device pixels.</param>
    /// <param name="height">Height in device pixels.</param>
    /// <param name="alphaType">Premultiplied unless a surface has a reason to say otherwise.</param>
    public static SKImageInfo CreateImageInfo(
        int width,
        int height,
        SKAlphaType alphaType = SKAlphaType.Premul) =>
        new(width, height, ColorType, alphaType, ExtendedColorSpace);

    // Built here rather than in field initialisers so they see SdrColorSpace, which static field
    // initialisers only guarantee in declaration order.
    static WorkingColorSpace()
    {
        Sdr = new("8-bit sRGB", SKColorType.Bgra8888, SdrColorSpace, 4, carriesExtendedRange: false);
        Extended = new("16-bit sRGB, extended", ColorType, ExtendedColorSpace, BytesPerPixel, carriesExtendedRange: true);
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
    internal WorkingSpace(
        string name,
        SKColorType colorType,
        SKColorSpace colorSpace,
        int bytesPerPixel,
        bool carriesExtendedRange)
    {
        Name = name;
        ColorType = colorType;
        ColorSpace = colorSpace;
        BytesPerPixel = bytesPerPixel;
        CarriesExtendedRange = carriesExtendedRange;
    }

    /// <summary>The surface in words, for a diagnostic page or log line.</summary>
    public string Name { get; }

    /// <summary>The colour type Skia allocates.</summary>
    public SKColorType ColorType { get; }

    /// <summary>The colour space the surface is tagged with.</summary>
    public SKColorSpace ColorSpace { get; }

    /// <summary>Bytes each pixel takes, which is what the memory figures multiply by.</summary>
    public int BytesPerPixel { get; }

    /// <summary>
    /// True when the surface can hold light above white, which is the half-float one. It says nothing
    /// about what a stored value means: both surfaces store sRGB-encoded values.
    /// </summary>
    public bool CarriesExtendedRange { get; }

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

    /// <summary>The surface in words.</summary>
    public override string ToString() => Name;
}
