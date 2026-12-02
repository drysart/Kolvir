using System.Globalization;
using SkiaSharp;

namespace Kolvir.Backend.Win32;

/// <summary>
/// The ST 2084 (PQ) transfer function: the code a luminance in nits is presented as on the HDR10
/// rung, and the arithmetic back again.
/// </summary>
/// <remarks>
/// <para>
/// PQ is an <b>absolute</b> encoding: a code names a luminance, with 1.0 at 10 000 nits, so SDR white
/// sits wherever the display path says it does (about 0.58 at 203 nits, about 0.63 at 390). That is
/// why the HDR10 rung cannot be built without the path's SDR white level - and why Skia cannot be
/// asked to do this conversion itself, since an <see cref="SKColorSpace"/> has no notion of nits.
/// </para>
/// <para>
/// The constants are ST 2084's own fractions rather than their decimal expansions, so the value in the
/// shader, the value in the test and the standard cannot drift apart.
/// </para>
/// </remarks>
internal static class Win32PqEncode
{
    /// <summary>The reference white of the PQ encoding, in nits.</summary>
    internal const double PeakNits = 10000.0;

    /// <summary>Rec.709 light -> Rec.2020 light, row one: BT.709 to BT.2020's own coefficients.</summary>
    internal static readonly (double R, double G, double B) To2020R = (0.6274, 0.3293, 0.0433);

    /// <summary>Rec.709 light -> Rec.2020 light, row two.</summary>
    internal static readonly (double R, double G, double B) To2020G = (0.0691, 0.9195, 0.0114);

    /// <summary>Rec.709 light -> Rec.2020 light, row three.</summary>
    internal static readonly (double R, double G, double B) To2020B = (0.0164, 0.0880, 0.8956);

    private const double M1 = 2610.0 / 16384.0;
    private const double M2 = 2523.0 / 4096.0 * 128.0;
    private const double C1 = 3424.0 / 4096.0;
    private const double C2 = 2413.0 / 4096.0 * 32.0;
    private const double C3 = 2392.0 / 4096.0 * 32.0;

    /// <summary>The PQ code for a luminance in nits: 0 at 0 nits and 1 at 10 000.</summary>
    /// <param name="nits">The luminance in nits. Negative values encode as 0.</param>
    internal static double Encode(double nits)
    {
        double normalized = Math.Pow(Math.Max(nits, 0) / PeakNits, M1);
        return Math.Pow((C1 + (C2 * normalized)) / (1 + (C3 * normalized)), M2);
    }

    /// <summary>The luminance in nits a PQ code names.</summary>
    /// <param name="code">The PQ code, from 0 to 1.</param>
    internal static double Decode(double code)
    {
        double clamped = Math.Clamp(code, 0.0, 1.0);
        double powered = Math.Pow(clamped, 1.0 / M2);
        double numerator = Math.Max(powered - C1, 0.0);
        double denominator = C2 - (C3 * powered);

        return denominator <= 0 ? PeakNits : Math.Pow(numerator / denominator, 1.0 / M1) * PeakNits;
    }

    /// <summary>The SkSL source of the present filter for the HDR10 rung.</summary>
    /// <param name="knee">Where the shoulder starts, in multiples of SDR white.</param>
    /// <param name="span">The ceiling minus the knee, or null for the identity operator.</param>
    /// <param name="sdrWhiteLevelNits">Where SDR white sits on the display path, in nits.</param>
    /// <remarks>
    /// <para>
    /// The shader is the decode, the tone map, the primaries matrix and then the PQ encode, in that
    /// order. The surface the filter is handed is the working space itself - Skia does no conversion of
    /// its own - so the values arrive sRGB-encoded in multiples of SDR white; decoding them is what
    /// puts the operator back in linear light, its own domain. Multiplying by the path's white level
    /// and encoding is what turns that into the absolute codes a PQ chain expects.
    /// </para>
    /// <para>
    /// <b>The primaries matrix is not optional.</b> Rec.2020 is the only RGB container DXGI offers for
    /// PQ and the working space is Rec.709's, so a code written without the matrix would be presented
    /// as a <em>Rec.2020</em> red - a more saturated one than was painted. It runs after the tone map
    /// because the knee and the ceiling are fitted in the working space's multiples, and every row of
    /// it sums to one, so white is white on either side.
    /// </para>
    /// <para>
    /// The same unfold-curve-fold as <see cref="ToneMap"/>: a colour filter is handed premultiplied
    /// values and the operator is not linear, so curving a premultiplied channel would compress a
    /// translucent colour more than an opaque one of the same hue.
    /// </para>
    /// </remarks>
    internal static string FilterSource(double knee, double? span, double sdrWhiteLevelNits)
    {
        string curve = span is { } width
            ? string.Create(
                CultureInfo.InvariantCulture,
                $$"""
                          float3 over = max(light - {{knee:R}}, 0.0);
                          float3 shoulder = {{knee:R}} + {{width:R}} * (1.0 - exp(-over / {{width:R}}));
                          float3 mapped = min(light, float3({{knee:R}})) + (shoulder - float3({{knee:R}}));
                  """)
            : "      float3 mapped = light;";

        return string.Create(
            CultureInfo.InvariantCulture,
            $$"""
            half4 main(half4 color)
            {
                half alpha = color.a;
                float3 encoded = float3(color.rgb) / max(float(alpha), 1e-6);

                float3 high = pow(max((encoded + 0.055) / 1.055, float3(0.0)), float3(2.4));
                float3 light = mix(encoded / 12.92, high, step(float3(0.04045), encoded));
            {{curve}}
                float3 wide = float3(
                    {{To2020R.R:R}} * mapped.r + {{To2020R.G:R}} * mapped.g + {{To2020R.B:R}} * mapped.b,
                    {{To2020G.R:R}} * mapped.r + {{To2020G.G:R}} * mapped.g + {{To2020G.B:R}} * mapped.b,
                    {{To2020B.R:R}} * mapped.r + {{To2020B.G:R}} * mapped.g + {{To2020B.B:R}} * mapped.b);

                float3 nits = wide * {{sdrWhiteLevelNits:R}};
                float3 normalized = pow(max(nits, float3(0.0)) / {{PeakNits:R}}, float3({{M1:R}}));
                float3 pq = pow(({{C1:R}} + {{C2:R}} * normalized) / (1.0 + {{C3:R}} * normalized), float3({{M2:R}}));
                return half4(half3(clamp(pq, 0.0, 1.0) * float(alpha)), alpha);
            }
            """);
    }

    /// <summary>
    /// Compiles a present filter's SkSL, reporting why it would not compile.
    /// </summary>
    /// <param name="source">The shader source.</param>
    /// <param name="error">The compiler's message, empty on success.</param>
    /// <remarks>
    /// The shader is generated text, so a typo in it would otherwise show up only as a silently missing
    /// filter - which is a wrong picture rather than a failed build. The message is kept so a test can
    /// fail with it.
    /// </remarks>
    internal static SKColorFilter? CreateFilter(string source, out string error)
    {
        SKRuntimeEffect? effect = SKRuntimeEffect.CreateColorFilter(source, out error);
        return effect?.ToColorFilter();
    }

    /// <summary>The SkSL source of a plain (no shoulder) PQ present filter.</summary>
    /// <param name="sdrWhiteLevelNits">Where SDR white sits on the display path, in nits.</param>
    internal static string IdentityFilterSource(double sdrWhiteLevelNits) =>
        FilterSource(knee: 0, span: null, sdrWhiteLevelNits);
}

/// <summary>
/// How the working surface reaches each rung's chain: the colour space Skia is told the back buffer
/// is in, and the filter that performs the conversion into it.
/// </summary>
/// <remarks>
/// <para>
/// <b>scRGB is a conversion Skia does.</b> Its primaries are Rec.709's with a linear transfer, which is
/// the working space's own primaries, so the back-buffer surface is tagged that way and Skia's
/// conversion is the decode from the working surface's sRGB encoding into linear light - no matrix,
/// because there is none to apply. The tone map then applies in linear light, which is the operator's
/// own domain, and the destination can carry values above 1.
/// </para>
/// <para>
/// <b>PQ is a conversion the toolkit does.</b> Skia has no way to say "this code means 390 nits", and
/// left to itself it would encode against its own 203-nit reference and its own matrix. So the
/// back-buffer surface is tagged as the <em>working space</em> - which makes Skia's conversion an
/// identity and hands the filter the working space's own encoded values - and the filter does the whole
/// of it: decode, tone map, the Rec.709-to-Rec.2020 matrix and the ST 2084 encode.
/// </para>
/// <para>
/// <b>The 8-bit rung needs no conversion at all, and that is the point of stage 2's container.</b> What
/// is being presented is half-float sRGB-encoded Rec.709, and <c>RGB_FULL_G22_NONE_P709</c> is sRGB
/// Rec.709, so the target is tagged with the space the pixels are already in and Skia's conversion is
/// an identity. A solid fill, a blend and an antialiased edge arrive as the arithmetic they always
/// were, and the SDR rung is unchanged from before any of this existed. The tone map still does not
/// apply here - an 8-bit target has already clipped at white, so the shoulder has nowhere to act.
/// </para>
/// </remarks>
internal static class Win32PresentConversion
{
    /// <summary>
    /// scRGB's colour space: linear transfer with Rec.709/sRGB primaries, which is what
    /// <c>RGB_FULL_G10_NONE_P709</c> means.
    /// </summary>
    internal static SKColorSpace ScRgbSpace { get; } =
        SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Linear, SKColorSpaceXyz.Srgb);

    /// <summary>
    /// sRGB's colour space: the 8-bit chain's own space, which is what <c>RGB_FULL_G22_NONE_P709</c>
    /// means.
    /// </summary>
    internal static SKColorSpace SrgbSpace { get; } = SKColorSpace.CreateSrgb();

    /// <summary>The Skia colour type a chain format is written as.</summary>
    /// <param name="format">The chain format.</param>
    internal static SKColorType FrameColorType(PresentChainFormat format) => format switch
    {
        PresentChainFormat.Rgba16Float => SKColorType.RgbaF16,
        PresentChainFormat.Rgb10a2Unorm => SKColorType.Rgba1010102,
        _ => SKColorType.Bgra8888,
    };

    /// <summary>
    /// The colour space the back-buffer surface is tagged with: never null, because the working surface
    /// reaching this point is tagged on every rung.
    /// </summary>
    /// <param name="rung">The rung presenting.</param>
    /// <remarks>
    /// The tag is not the chain's declared colour space - that is
    /// <see cref="PresentRungSpecs"/>' and DXGI's business. It is what Skia is told the pixels it is
    /// handed into are in, so it decides which conversions Skia performs and which the filter must.
    /// scRGB's tag makes Skia do the decode into linear light; the PQ rung's tag is the working space
    /// itself, which makes Skia do nothing and leaves the whole conversion to the filter; the 8-bit
    /// rung's tag is sRGB, which is the same space the pixels are already in.
    /// </remarks>
    internal static SKColorSpace DestinationSpace(PresentRung rung) => rung switch
    {
        PresentRung.ScRgb => ScRgbSpace,
        PresentRung.Hdr10Pq => WorkingColorSpace.ExtendedColorSpace,
        _ => SrgbSpace,
    };

    /// <summary>
    /// The filter that converts the working surface into the present target, or null when the target
    /// needs no conversion of its own.
    /// </summary>
    /// <param name="negotiation">The rung in force.</param>
    /// <param name="toneMap">The operator fitted to the display.</param>
    /// <param name="sdrWhiteLevelNits">
    /// The path's SDR white level: PQ needs it to place white in an absolute encoding, and scRGB needs
    /// it to leave the working space's units at all.
    /// </param>
    /// <remarks>
    /// <para>
    /// The SDR rung gets null even when the tone map is not the identity: an 8-bit target has already
    /// clipped at white, so the shoulder has nowhere to act and applying it would be a cost with no
    /// effect. That is stage 2's guarantee, kept. The rung is also a straight copy now - the working
    /// surface is sRGB-encoded Rec.709 and so is the target - so there is nothing left for a filter to
    /// convert either.
    /// </para>
    /// <para>
    /// Both HDR rungs do need a filter, and for scRGB the tone map alone was never enough: see
    /// <see cref="ScRgbWhiteNits"/>.
    /// </para>
    /// </remarks>
    internal static SKColorFilter? Filter(
        PresentNegotiation negotiation,
        ToneMap toneMap,
        double? sdrWhiteLevelNits) => negotiation.Rung switch
    {
        PresentRung.ScRgb when sdrWhiteLevelNits is { } scRgbWhite => ScRgbFilter(toneMap, scRgbWhite),
        PresentRung.Hdr10Pq when sdrWhiteLevelNits is { } white => PqFilter(toneMap, white),
        _ => null,
    };

    /// <summary>
    /// Whether <see cref="Filter"/> installs anything on a rung, which is a different question from whether
    /// the operator has a ceiling.
    /// </summary>
    /// <param name="negotiation">The rung in force.</param>
    /// <param name="sdrWhiteLevelNits">The path's SDR white level, or null when it did not report one.</param>
    /// <remarks>
    /// It exists so a report can say "no filter" instead of printing an operator that is never applied. A
    /// display can report a peak above white - so the tone map has a ceiling - while the rung in force is
    /// the 8-bit one, which is a straight blit; printing the ceiling there reads as a present that is being
    /// tone mapped when nothing is being tone mapped.
    /// </remarks>
    internal static bool InstallsFilter(PresentNegotiation negotiation, double? sdrWhiteLevelNits) =>
        negotiation.Rung switch
        {
            PresentRung.ScRgb or PresentRung.Hdr10Pq => sdrWhiteLevelNits is not null,
            _ => false,
        };

    /// <summary>
    /// scRGB's reference white, in nits: 1.0 in <c>RGB_FULL_G10_NONE_P709</c> means 80 cd/m², not the
    /// desktop's white.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is the constant the scRGB rung was missing.</b> The working space's 1.0 is SDR white, and
    /// a desktop reporting a 204-nit SDR white level therefore needs a chain value of 2.55 for white. A
    /// chain handed 1.0 shows 80 nits, which is 39% of the desktop's white - dim, and dim in the exact
    /// way "even pure white looks wrong" describes.
    /// </para>
    /// <para>
    /// PQ has the same shape of problem and solved it by multiplying by the path's white level, because
    /// PQ's codes are absolute too. scRGB's are absolute against a fixed 80 nits, so the factor is the
    /// path's white over 80.
    /// </para>
    /// </remarks>
    internal const double ScRgbWhiteNits = 80.0;

    /// <summary>The factor that turns working-space light into scRGB's own units.</summary>
    /// <param name="sdrWhiteLevelNits">Where SDR white sits on the display path.</param>
    /// <returns>The path's white level over scRGB's 80-nit white.</returns>
    internal static double ScRgbScale(double sdrWhiteLevelNits) => sdrWhiteLevelNits / ScRgbWhiteNits;

    private static SKColorFilter? PqFilter(ToneMap toneMap, double sdrWhiteLevelNits)
    {
        string source = toneMap.IsIdentity
            ? Win32PqEncode.IdentityFilterSource(sdrWhiteLevelNits)
            : Win32PqEncode.FilterSource(toneMap.Knee, toneMap.Ceiling - toneMap.Knee, sdrWhiteLevelNits);

        // A build whose Skia cannot compile the effect falls back to no filter rather than to a
        // half-applied curve, the same choice ToneMap makes. The frame is then wrong in the way a
        // missing conversion is wrong, which is visible rather than subtle.
        return Win32PqEncode.CreateFilter(source, out _);
    }

    /// <summary>
    /// The scRGB rung's filter: the tone map in working-space multiples, then the scale into scRGB's
    /// 80-nit units.
    /// </summary>
    /// <param name="toneMap">The operator fitted to the display.</param>
    /// <param name="sdrWhiteLevelNits">Where SDR white sits on the display path.</param>
    /// <remarks>
    /// <para>
    /// The order matters and cannot be swapped. The shoulder is defined in multiples of SDR white, so
    /// the operator runs first on the working space's own units; scaling first would put the knee and
    /// the ceiling in the wrong place and compress content that fits. The scale then moves the result
    /// onto the 80-nit reference the chain's colour space means.
    /// </para>
    /// <para>
    /// The shader is handed linear light, not the working surface's encoded values: the scRGB target is
    /// tagged linear Rec.709, which is the working space's primaries with a linear transfer, so Skia's
    /// own conversion is the decode and nothing else. That is why there is no curve in here.
    /// </para>
    /// <para>
    /// The same unfold-curve-fold as the PQ filter: a colour filter is handed premultiplied values and
    /// the operator is not linear, so curving a premultiplied channel would compress a translucent
    /// colour more than an opaque one of the same hue.
    /// </para>
    /// </remarks>
    private static SKColorFilter? ScRgbFilter(ToneMap toneMap, double sdrWhiteLevelNits)
    {
        string curve = toneMap.IsIdentity
            ? "      float3 mapped = light;"
            : string.Create(
                CultureInfo.InvariantCulture,
                $$"""
                          float3 over = max(light - {{toneMap.Knee:R}}, 0.0);
                          float3 shoulder = {{toneMap.Knee:R}} + {{(toneMap.Ceiling - toneMap.Knee):R}} * (1.0 - exp(-over / {{(toneMap.Ceiling - toneMap.Knee):R}}));
                          float3 mapped = min(light, float3({{toneMap.Knee:R}})) + (shoulder - float3({{toneMap.Knee:R}}));
                  """);

        double scale = ScRgbScale(sdrWhiteLevelNits);

        string source = string.Create(
            CultureInfo.InvariantCulture,
            $$"""
            half4 main(half4 color)
            {
                half alpha = color.a;
                float3 light = float3(color.rgb) / max(float(alpha), 1e-6);
            {{curve}}
                float3 scaled = mapped * {{scale:R}};

                return half4(half3(scaled * float(alpha)), alpha);
            }
            """);

        return Win32PqEncode.CreateFilter(source, out _);
    }
}
