using System.Globalization;
using SkiaSharp;

namespace Kolvir;

/// <summary>
/// The one conversion between the working surface and what the window presents in: decode the stored
/// sRGB-encoded values to light, apply the tone map in multiples of SDR white, and encode the result for
/// the destination.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why the work is here and not in the surface.</b> The working surface stores encoded values, so a
/// tone map cannot be applied to them directly: the shoulder is defined on light, and applying it to
/// codes would be a different curve. Decoding first is what makes the operator the operator it is
/// documented to be. The present path already has to move every pixel once, so this costs a decode and
/// an encode rather than a new pass.
/// </para>
/// <para>
/// <b>What it composes to on an 8-bit sRGB chain.</b> Decode, curve, encode. With the identity operator
/// that is the identity apart from the float round-trip, so <see cref="ColorFilter"/> is null and the
/// draw is a plain blit — which is what makes a window with no HDR present path draw exactly what it
/// drew before this change. With an operator fitted to a known ceiling it compresses light above the
/// knee and then quantises to eight bits, where everything above white clipped anyway: the operator is
/// visually inert on this rung and the tests sweep that rather than assert it.
/// </para>
/// <para>
/// <b>The matrix this does not have.</b> Skia's own colour management does the primaries conversion when
/// a draw's source and destination colour spaces differ, so there is no matrix here and none anywhere
/// else in the path: the working surface, the 8-bit sRGB chain and every ordinary colour are all tagged
/// sRGB, and the conversion between them is the transfer function alone. The one matrix that will be
/// needed is at the PQ rung, where the destination really is Rec.2020 — that arrives with the present
/// ladder, and so do the scRGB scale and the PQ encode. This type is the rung that exists today.
/// </para>
/// </remarks>
public sealed class PresentConversion : IDisposable
{
    private readonly SKColorFilter? _filter;

    private PresentConversion(ToneMap toneMap, SKColorFilter? filter)
    {
        ToneMap = toneMap;
        _filter = filter;
    }

    /// <summary>The operator this conversion applies.</summary>
    public ToneMap ToneMap { get; }

    /// <summary>
    /// The colour filter for drawing the working surface into the present target, or null when there is
    /// nothing to apply and the draw is a plain blit.
    /// </summary>
    public SKColorFilter? ColorFilter => _filter;

    /// <summary>
    /// The conversion for <paramref name="toneMap"/>, built once so that a present loop does not compile
    /// a shader per frame.
    /// </summary>
    /// <param name="toneMap">The operator fitted to the display.</param>
    /// <exception cref="ArgumentNullException"><paramref name="toneMap"/> is null.</exception>
    public static PresentConversion For(ToneMap toneMap)
    {
        ArgumentNullException.ThrowIfNull(toneMap);

        return toneMap.IsIdentity
            ? new PresentConversion(toneMap, null)
            : new PresentConversion(toneMap, Build(toneMap.Knee, toneMap.Ceiling - toneMap.Knee));
    }

    /// <inheritdoc />
    public void Dispose() => _filter?.Dispose();

    private static SKColorFilter? Build(double knee, double span)
    {
        // The two constants are baked into the source rather than passed as uniforms: a conversion is
        // fitted once per surface, so there is nothing to update between draws, and a literal cannot be
        // left unset.
        //
        // The identity below the knee is written without a branch: min(light, knee) is the light itself
        // there and the knee above it, and the shoulder is the knee at the join, so the sum is the light
        // below the knee and the shoulder above it. SkSL offers no `select`, and a comparison cannot be
        // taken on a vector here, so the two transfer-function branches are picked with `mix` and
        // `step`, which are.
        //
        // The pow arguments are floored at zero because both branches are evaluated for every pixel:
        // an unused branch that produced a NaN would poison the mix.
        //
        // Skia hands a colour filter premultiplied values, and neither the curve nor the transfer
        // functions are linear, so the colour is unfolded, converted and folded again: converting a
        // premultiplied channel would compress a translucent colour by more than an opaque one of the
        // same hue and fringe every antialiased edge.
        string source = string.Create(
            CultureInfo.InvariantCulture,
            $$"""
            half4 main(half4 color)
            {
                half alpha = color.a;
                float3 encoded = float3(color.rgb) / max(float(alpha), 1e-6);

                float3 high = pow(max((encoded + 0.055) / 1.055, float3(0.0)), float3(2.4));
                float3 light = mix(encoded / 12.92, high, step(float3(0.04045), encoded));

                float3 over = max(light - float3({{knee:R}}), float3(0.0));
                float3 shoulder = {{knee:R}} + {{span:R}} * (1.0 - exp(-over / {{span:R}}));
                float3 mapped = min(light, float3({{knee:R}})) + (shoulder - float3({{knee:R}}));

                float3 low = mapped * 12.92;
                float3 highOut = 1.055 * pow(max(mapped, float3(0.0)), float3(1.0 / 2.4)) - 0.055;
                float3 encodedOut = mix(low, highOut, step(float3(0.0031308), mapped));

                return half4(half3(encodedOut * float(alpha)), alpha);
            }
            """);

        SKRuntimeEffect? effect = SKRuntimeEffect.CreateColorFilter(source, out _);

        // A build whose Skia cannot compile the effect falls back to the plain blit rather than to a
        // half-applied curve. Nothing else in the pipeline depends on the filter existing.
        return effect?.ToColorFilter();
    }
}
