using SkiaSharp;

namespace Kolvir.Spike.Hdr;

/// <summary>How the harness maps values above SDR white onto the display's measured ceiling.</summary>
internal enum PresentToneMode
{
    /// <summary>
    /// No curve. The image goes to the display as composed, so whatever clips it — Windows, the display's tone
    /// mapper — is the hard clip. This is what ships today, and it is the control in the experiment.
    /// </summary>
    None,

    /// <summary>Identity below the knee, exponential roll-off asymptotic at the ceiling.</summary>
    Shoulder,
}

/// <summary>
/// The tone operator applied to the composed scene at present time, so the two modes differ in nothing but this.
/// </summary>
/// <remarks>
/// <para>
/// The experiment this exists for: a display whose effective ceiling is ≈2x SDR white is handed content that goes
/// to 8x. Whatever compresses it — Windows, the display's own tone mapping, its local dimming — leaves a
/// <b>contour where the image crosses the compression knee</b>, and a contour drawn on a smooth gradient is
/// visible as a band or a ring (section 9.7 of the report has the ring this produced on a second monitor). The
/// hard clip and the shoulder put that knee in the same place with the same ceiling; only the shape of the
/// approach differs. If the contour goes with the shoulder, the display's own compression was the thing drawing
/// it, and a toolkit that measures the ceiling can keep it from being engaged at all.
/// </para>
/// <para>
/// The shoulder is <c>v</c> below <c>start</c> and <c>start + span * (1 - exp(-(v - start) / span))</c> above it,
/// with <c>span = ceiling - start</c> and <c>start = ceiling / 2</c> — the last stop below the ceiling. That
/// choice makes it <b>exactly the identity at the join</b> (value <c>start</c>, slope 1, so no visible kink) and
/// <b>asymptotic</b> at the ceiling (it approaches but never reaches it, so a display clipping at the ceiling is
/// never asked to clip). A Reinhard curve does neither: it bends from zero and never reaches its asymptote, so on
/// the same content it would darken the midtones the control strip lives in.
/// </para>
/// </remarks>
internal static class PresentTone
{
    /// <summary>The default ceiling: the G8's ladder merge, section 9.2 (4.00x bar vs its 50% twin).</summary>
    internal const double DefaultCeiling = 2.00;

    /// <summary>
    /// The ceiling given to the operator, in multiples of SDR white. Overridable because the second panel's ring
    /// geometry puts it nearer 1.6-1.75x (section 9.7), and the whole point of the ladder is that the number is
    /// measured per display rather than assumed.
    /// </summary>
    internal static double Ceiling
    {
        get
        {
            string? text = Environment.GetEnvironmentVariable("KOLVIR_SPIKE_CEILING");

            return double.TryParse(text, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double value) && value > 1.0
                ? value
                : DefaultCeiling;
        }
    }

    /// <summary>Where the shoulder leaves the identity: one stop below the ceiling.</summary>
    internal static double ShoulderStart(double ceiling) => ceiling / 2.0;

    /// <summary>Maps one linear value (multiples of SDR white) through the operator.</summary>
    internal static double Map(double linear, double ceiling, PresentToneMode mode)
    {
        if (mode == PresentToneMode.None || linear <= ShoulderStart(ceiling))
        {
            return linear;
        }

        double start = ShoulderStart(ceiling);
        double span = ceiling - start;

        return start + span * (1.0 - Math.Exp(-(linear - start) / span));
    }

    /// <summary>What a display clipping at the ceiling shows for a value — the plateau the contour sits on.</summary>
    internal static double Clipped(double linear, double ceiling) => Math.Min(linear, ceiling);

    /// <summary>
    /// Returns the scene with the operator applied, or <c>null</c> when the mode needs nothing. Works on the linear
    /// F16 surface in place terms: the values are unpremultiplied for the curve and premultiplied again after, so
    /// the operator is exact whether or not the scene has transparency, and the control strip's ordinary
    /// <see cref="SKColor"/>s pass through untouched because they never exceed 1.0.
    /// </summary>
    internal static SKImage? Apply(SKImage source, Pipeline pipeline, PresentToneMode mode, double ceiling)
    {
        if (mode == PresentToneMode.None)
        {
            return null;
        }

        using var bitmap = new SKBitmap(pipeline.Info(source.Width, source.Height));

        if (!source.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0))
        {
            return null;
        }

        ToneBitmap(bitmap, ceiling, mode);

        // FromPixelCopy, not FromBitmap: the bitmap is disposed when this method returns.
        return SKImage.FromPixelCopy(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes);
    }

    /// <summary>Applies the operator to an RgbaF16 bitmap in place. Split out so the self-test can call it.</summary>
    internal static unsafe void ToneBitmap(SKBitmap bitmap, double ceiling, PresentToneMode mode)
    {
        var pixels = new Span<ushort>((void*)bitmap.GetPixels(), bitmap.Width * bitmap.Height * 4);

        for (var i = 0; i < pixels.Length; i += 4)
        {
            double alpha = (double)BitConverter.UInt16BitsToHalf(pixels[i + 3]);

            if (alpha <= 0.0)
            {
                continue;
            }

            // Premultiplied on the way in, straight for the curve, premultiplied again on the way out: a curve is
            // not affine, so applying it to premultiplied channels would darken every partially covered pixel by
            // an amount that depends on its alpha.
            for (var channel = 0; channel < 3; channel++)
            {
                double value = (double)BitConverter.UInt16BitsToHalf(pixels[i + channel]) / alpha;

                pixels[i + channel] = BitConverter.HalfToUInt16Bits(
                    (Half)(Math.Max(0.0, Map(value, ceiling, mode)) * alpha));
            }
        }
    }

    /// <summary>The operator's parameters and its effect on a few representative values, for the transcript.</summary>
    internal static void Describe(double ceiling, Action<string> say)
    {
        double start = ShoulderStart(ceiling);

        say("## The tone-map experiment (`T`): no curve versus a soft shoulder, same ceiling");
        say("");
        say($"- **Ceiling: {ceiling:F2}x SDR white ({ceiling * 203.0:F0} nits)** - the measured ladder merge where "
            + "available, not a constant. Override with `KOLVIR_SPIKE_CEILING` (e.g. `1.60`) to test the second "
            + "panel's ring-geometry estimate.");
        say($"- **Shoulder starts at {start:F2}x** (one stop below the ceiling) and is asymptotic at {ceiling:F2}x. "
            + $"Identity below {start:F2}x, slope 1 at the join, so nothing in the SDR range is touched: an sRGB "
            + "white at 1.00x comes through at 1.00x in both modes.");
        say("- **`T` toggles**, and the two modes differ in nothing else: same scene, same ceiling, same chain, same "
            + "conversion. `T` off is what ships today - the image goes to the display uncurved, so **the display's "
            + "own clip is the hard clip**, with its contour where smooth content crosses it. `T` on pre-shapes the "
            + "approach so the display never has to clip at all.");
        say("");
        say("| Input (× SDR white) | No curve - today (`T` off) | A display clipping at the ceiling sees | Soft shoulder (`T` on) | Shoulder's cost |");
        say("|---|---|---|---|---|");

        foreach (double input in (double[])[0.28, 1.00, 1.25, 1.50, 2.00, 2.81, 4.10, 6.00, 8.00])
        {
            double plain = Map(input, ceiling, PresentToneMode.None);
            double shoulder = Map(input, ceiling, PresentToneMode.Shoulder);

            say($"| {input:F2}x | {plain:F3}x | {Clipped(input, ceiling):F3}x | {shoulder:F3}x | "
                + $"{shoulder - plain:+0.000;-0.000;0.000}x |");
        }

        say("");
        say($"- Read the middle two columns together: today the values above {ceiling:F2}x are handed over intact and "
            + $"the display flattens them at {ceiling:F2}x, which is a plateau, and the edge of a plateau crossing a "
            + "smooth gradient is the contour. The shoulder's column approaches the ceiling without reaching it, so "
            + "there is no plateau and no contour to draw.");
        say($"- **The shoulder costs at most {Math.Abs(Map(ceiling, ceiling, PresentToneMode.Shoulder) - ceiling):F3}x "
            + $"(~{Math.Abs(Map(ceiling, ceiling, PresentToneMode.Shoulder) - ceiling) * 203.0:F0} nits) at the "
            + "ceiling itself**, and nothing at all below the knee - the SDR control strip is untouched, which is "
            + "criterion 2 of the spike measured rather than asserted.");
        say("");
    }
}
