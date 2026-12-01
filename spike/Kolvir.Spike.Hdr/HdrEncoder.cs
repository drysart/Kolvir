using SkiaSharp;

namespace Kolvir.Spike.Hdr;

/// <summary>
/// Turns "n multiples of SDR white" into a paint, by the one mechanism step 1.4 measured to behave
/// the same way in every pipeline.
/// </summary>
/// <remarks>
/// <para>
/// <b>The mechanism.</b> <see cref="SKPaint.ColorF"/> carries an <b>sRGB-encoded</b> float, and it
/// extrapolates past 1.0 correctly. Measured in step 1.4: a <c>ColorF</c> of 0.5 lands at code 128 in
/// P0, at PQ code 436 in P1, at linear 0.214 in P2 and at 0.5 in P3 - the same sRGB value through four
/// different encodings. A <c>ColorF</c> of 10.0 lands at 223.76 in P2, which is exactly
/// <c>((10.055/1.055)^2.4)</c>, so the extrapolation is the same curve rather than a clamp.
/// </para>
/// <para>
/// <b>Why not a shader.</b> <see cref="SKShader.CreateColor(SKColorF, SKColorSpace)"/> with the
/// surface's own colour space writes the float straight into the destination's storage field - PQ code
/// 767 for 0.75, and zero for 2.0, because the 10-bit quantiser wraps. That is a trap, not a
/// mechanism, and step 1.4 records it as one.
/// </para>
/// </remarks>
internal static class HdrEncoder
{
    /// <summary>
    /// A paint that writes <paramref name="multiple"/> multiples of SDR white, optionally tinted.
    /// </summary>
    /// <param name="pipeline">The surface the paint will be drawn into.</param>
    /// <param name="multiple">Brightness as a multiple of SDR white: 1.0 is white, 4.0 is 4x white.</param>
    /// <param name="hue">The tint; white by default.</param>
    /// <param name="alpha">Coverage, as a fraction of the tint's own alpha.</param>
    internal static SKPaint Nits(Pipeline pipeline, double multiple, SKColor? hue = null, float alpha = 1f)
    {
        SKColor tint = hue ?? SKColors.White;

        double red = multiple * ColorMath.SrgbToLinear(tint.Red / 255.0);
        double green = multiple * ColorMath.SrgbToLinear(tint.Green / 255.0);
        double blue = multiple * ColorMath.SrgbToLinear(tint.Blue / 255.0);
        double coverage = alpha * (tint.Alpha / 255.0);

        // The extended sRGB-encoded colour. On P0 the 8-bit quantiser clamps it, which is the
        // limitation being measured rather than something the encoder hides.
        return new SKPaint
        {
            ColorF = new SKColorF(
                (float)ColorMath.LinearToSrgb(red),
                (float)ColorMath.LinearToSrgb(green),
                (float)ColorMath.LinearToSrgb(blue),
                (float)coverage),
        };
    }

    /// <summary>A white paint at <paramref name="multiple"/> multiples of SDR white.</summary>
    internal static SKPaint White(Pipeline pipeline, double multiple) => Nits(pipeline, multiple);

    /// <summary>
    /// A black scrim at <paramref name="coverage"/>: drawn with an ordinary <see cref="SKColor"/>
    /// because that is what a control painting a scrim does. Black is zero in every encoding, so this
    /// is the same paint in all four pipelines and the number that differs is the one underneath it.
    /// </summary>
    internal static SKPaint Scrim(float coverage = 0.5f) =>
        new() { Color = new SKColor(0, 0, 0, (byte)MathF.Round(coverage * 255f)) };
}
