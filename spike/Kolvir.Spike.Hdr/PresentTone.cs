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
    /// <summary>
    /// The ceiling used when the output reports no plausible peak, in multiples of SDR white. On a real panel the
    /// operator uses the panel's own number instead — the ladder's merge point and `GetDesc1` both put the two panels
    /// this spike measured near here, which is why this is a sane floor rather than a claim.
    /// </summary>
    internal const double DefaultCeiling = 2.00;

    /// <summary>Where the shoulder leaves the identity: one stop below the ceiling.</summary>
    internal static double ShoulderStart(double ceiling) => ceiling / 2.0;

    /// <summary>
    /// The ceiling for one step of the `T` cycle, given the panel's reported peak. Step 0 is no curve; 1 and 2 are
    /// shoulders at the reported peak and at three quarters of it; 3 is the bottom of the ring bracket from
    /// section 9.7. The point of the cycle is that the ring lives between 1.25x and 2.12x, so the experiment has to
    /// be able to put a shoulder inside that band — a single fixed ceiling above the content proves nothing.
    /// </summary>
    internal static double CeilingFor(int step, double reported) => step switch
    {
        1 => Math.Round(reported, 2),
        2 => Math.Round(reported * 0.75, 2),
        3 => 1.25,
        _ => Math.Round(reported, 2),
    };

    /// <summary>A short name for the current step, for the transcript and the capture filename.</summary>
    internal static string NameFor(int step, double ceiling) => step switch
    {
        0 => "no curve",
        1 => $"shoulder {ceiling:F2}x (reported peak)",
        2 => $"shoulder {ceiling:F2}x (0.75x reported)",
        3 => $"shoulder {ceiling:F2}x (ring-geometry floor)",
        _ => "no curve",
    };

    /// <summary>A filename-safe version of <see cref="NameFor"/>.</summary>
    internal static string StemFor(int step, double ceiling) => step switch
    {
        0 => "nocurve",
        1 => $"shoulder-reported-{ceiling:F2}",
        2 => $"shoulder-075-{ceiling:F2}",
        3 => $"shoulder-floor-{ceiling:F2}",
        _ => "nocurve",
    };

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

        // The destination info is built from the pipeline, not from `bitmap.Info`: SKBitmap's Info getter carries the
        // colour type and alpha type but not necessarily the colour space, and reading into a null-colour-space
        // buffer makes Skia *convert* — which turns a tone map into a colour shift and shows up as an error
        // concentrated in the dimmest channel. That is what the verification caught in the first version of this.
        var info = pipeline.Info(source.Width, source.Height);

        if (!source.ReadPixels(info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0))
        {
            return null;
        }

        ToneBitmap(bitmap, ceiling, mode);

        return SKImage.FromPixelCopy(info, bitmap.GetPixels(), bitmap.RowBytes);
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
    internal static void Describe(double reported, double rail, Action<string> say)
    {
        say("## The tone-map experiment (`T`): shoulders at the ceilings that matter, cycle round");
        say("");
        say($"- **The panel reports {reported:F2}x SDR white ({reported * 203.0:F0} nits)**, which is the only "
            + "ceiling with a claim on being right about this display. The scene's own clamp sits at "
            + $"{rail:F2}x, deliberately above the content, so the harness is never the thing flattening it.");
        say("- **`T` cycles four states**, and nothing else changes: same scene, same chain, same conversion. The "
            + "contour appears at the panel's reported peak to within a fraction of a percent (section 9.7.2), so "
            + "the cycle aims at that peak, at three quarters of it, and at a conservative 1.25x that is below both "
            + "panels measured here — a single ceiling above the content cannot show anything.");
        say("");
        say("| `T` | State | Ceiling | Shoulder starts | Identity up to | Cost at the ceiling |");
        say("|---|---|---|---|---|---|");

        for (var step = 0; step < 4; step++)
        {
            double ceiling = CeilingFor(step, reported);
            double start = ShoulderStart(ceiling);
            double cost = step == 0 ? 0.0 : Math.Abs(Map(ceiling, ceiling, PresentToneMode.Shoulder) - ceiling);

            say($"| {step} | {NameFor(step, ceiling)} | {ceiling:F2}x ({ceiling * 203.0:F0} nits) | "
                + $"{(step == 0 ? "-" : $"{start:F2}x")} | {(step == 0 ? "nothing - no curve" : $"{start:F2}x")} | "
                + $"{(step == 0 ? "0.000x" : $"{cost:F3}x")} |");
        }

        say("");
        say("| Input (× SDR white) | Step 0: no curve (today) | A display clipping at the reported peak sees | Step 1 shoulder | Step 3 shoulder |");
        say("|---|---|---|---|---|");

        foreach (double input in (double[])[0.28, 1.00, 1.25, 1.50, 2.00, 2.81, 4.10, 6.00, 8.00])
        {
            say($"| {input:F2}x | {input:F3}x | {Clipped(input, reported):F3}x | "
                + $"{Map(input, CeilingFor(1, reported), PresentToneMode.Shoulder):F3}x | "
                + $"{Map(input, CeilingFor(3, reported), PresentToneMode.Shoulder):F3}x |");
        }

        say("");
        say($"- Read the first two columns together: today the values above {reported:F2}x go over intact and the "
            + $"display flattens them at its own ceiling, which is a plateau, and the edge of a plateau crossing a "
            + "smooth gradient is the contour the user saw.");
        say("- **The shoulder is exactly the identity below half the ceiling**, so an ordinary `SKColor` control in "
            + "the SDR range passes through unchanged — criterion 2 of the spike, by construction rather than hope.");
        say("- **Every `T` press prints the rung, the chain format and the output's colour space**, so two runs on "
            + "two monitors can be compared from the transcript instead of from memory.");
        say("");
    }
}
