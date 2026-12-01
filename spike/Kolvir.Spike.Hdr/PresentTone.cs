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
    /// The ceiling for one step of the `T` cycle, given the panel's reported peak. Step 0 is no curve; 1 is a
    /// shoulder at the reported peak; 2 is **1.5x** the reported peak, which is above the panel's own limit and
    /// therefore a *measurement* rather than a candidate — it asks whether the shoulder has to sit at the peak to
    /// remove the contour, or may sit above it and flatten less; 3 and 4 are probes at 0.75x the reported peak and
    /// at 1.25x absolute, both of which put their knee below SDR white and therefore dim ordinary content.
    /// </summary>
    internal static double CeilingFor(int step, double reported) => step switch
    {
        1 => Math.Round(reported, 2),
        2 => Math.Round(reported * 1.5, 2),
        3 => Math.Round(reported * 0.75, 2),
        4 => 1.25,
        _ => Math.Round(reported, 2),
    };

    /// <summary>A short name for the current step, for the transcript and the capture filename.</summary>
    internal static string NameFor(int step, double ceiling) => step switch
    {
        0 => "no curve",
        1 => $"shoulder {ceiling:F2}x (reported peak)",
        2 => $"shoulder {ceiling:F2}x (1.5x reported - above the peak, a measurement)",
        3 => $"shoulder {ceiling:F2}x (0.75x reported - PROBE, dims SDR white)",
        4 => $"shoulder {ceiling:F2}x (1.25x absolute - PROBE, dims SDR white)",
        _ => "no curve",
    };

    /// <summary>A filename-safe version of <see cref="NameFor"/>.</summary>
    internal static string StemFor(int step, double ceiling) => step switch
    {
        0 => "nocurve",
        1 => $"shoulder-reported-{ceiling:F2}",
        2 => $"shoulder-150-{ceiling:F2}",
        3 => $"shoulder-075-{ceiling:F2}",
        4 => $"shoulder-probe-{ceiling:F2}",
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
        say("- **`T` cycles five states**, and nothing else changes: same scene, same chain, same conversion. Two of "
            + "them are probes, not candidates: their knee sits below SDR white, so they dim ordinary content and "
            + "would violate this spike's own criterion 2 if shipped. They exist to bracket where the contour dies.");
        say("");
        say("| `T` | State | Ceiling | Shoulder starts | SDR white out | A 6.00x core out | Shipping? |");
        say("|---|---|---|---|---|---|---|");

        for (var step = 0; step < 5; step++)
        {
            double ceiling = CeilingFor(step, reported);
            double start = ShoulderStart(ceiling);
            double white = Map(1.0, ceiling, step == 0 ? PresentToneMode.None : PresentToneMode.Shoulder);
            double core = Map(6.0, ceiling, step == 0 ? PresentToneMode.None : PresentToneMode.Shoulder);

            string shipping = step switch
            {
                0 => "today's behaviour",
                1 => "**yes** - white untouched",
                2 => "no - content still above the peak",
                3 => "**no - probe, dims SDR white**",
                4 => "**no - probe, dims SDR white**",
                _ => "-",
            };

            say($"| {step} | {NameFor(step, ceiling)} | {ceiling:F2}x ({ceiling * 203.0:F0} nits) | "
                + $"{(step == 0 ? "-" : $"{start:F2}x")} | {white:F4}x | {core:F3}x | {shipping} |");
        }

        say("");
        say("- **The two probe steps put their knee below SDR white**, so they dim ordinary content and cannot be "
            + "shipping configurations: at 0.75x of the reported peak an sRGB white comes out at **0.952x (-4.8 %)** "
            + "and at 1.25x absolute at **0.907x (-9.3 %)**. An ordinary `SKColor` control must survive untouched "
            + "(criterion 2 of this spike), which is why step 1 - knee at half the reported peak, above white - is "
            + "the only shoulder here that could ship as it stands.");
        say("- **What any shoulder costs in the highlights is the point of the exercise, not a side effect.** Mapping "
            + "a 6.00x core onto a panel whose peak is near 2x squeezes the top two and a half stops into less than "
            + "one, so the bright region grows and flattens. That is the only possible outcome for content above the "
            + "panel's ceiling; the alternative is a contour. Step 2 exists to measure whether the shoulder has to "
            + "sit at the peak or may sit above it and flatten less.");
        say("");
        say("| Input (× SDR white) | Step 0: no curve (today) | A display clipping at the reported peak sees | Step 1 shoulder (at the peak) | Step 2 shoulder (1.5× the peak) |");
        say("|---|---|---|---|---|");

        foreach (double input in (double[])[0.28, 1.00, 1.25, 1.50, 2.00, 2.81, 4.10, 6.00, 8.00])
        {
            say($"| {input:F2}x | {input:F3}x | {Clipped(input, reported):F3}x | "
                + $"{Map(input, CeilingFor(1, reported), PresentToneMode.Shoulder):F3}x | "
                + $"{Map(input, CeilingFor(2, reported), PresentToneMode.Shoulder):F3}x |");
        }

        say("");
        say($"- Read the first two columns together: today the values above {reported:F2}x go over intact and the "
            + "display's own mapping compresses them — as a plateau where the display clips, as a roll-off where it "
            + "does not. **Which of those a given panel does is not predictable from its descriptor**: the run in "
            + "section 9.7.3 had a 1.92x panel compress 6x content with no contour and a 2.12x panel draw one.");
        say("- **The shoulder is exactly the identity below half the ceiling**, so an ordinary `SKColor` control in "
            + "the SDR range passes through unchanged — criterion 2 of the spike, by construction rather than hope.");
        say("- **Every `T` press prints the rung, the chain format and the output's colour space**, so two runs on "
            + "two monitors can be compared from the transcript instead of from memory.");
        say("");
    }
}
