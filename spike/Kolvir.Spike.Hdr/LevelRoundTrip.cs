using System.Globalization;
using System.Text;

namespace Kolvir.Spike.Hdr;

/// <summary>
/// Step 2.4: why a page differs at all, level by level.
/// </summary>
/// <remarks>
/// A per-page pixel count says a pipeline changed the picture; it does not say whether the change is
/// a rounding step on every pixel or a real loss on some. This pushes all 256 ordinary sRGB levels
/// through each pipeline's encoding and back, so the two cases can be told apart. It is arithmetic,
/// and it is checked against the samples the capability probe read out of real surfaces.
/// </remarks>
internal static class LevelRoundTrip
{
    internal static void Run(StringBuilder log)
    {
        log.AppendLine("### 2.4 Round trip of every sRGB level, level by level");
        log.AppendLine();
        log.AppendLine("All 256 levels of an ordinary sRGB grey pushed through each pipeline's encoding and "
            + "back through the documented conversion. Arithmetic, not a render: it says whether a pipeline "
            + "loses precision uniformly or only somewhere.");
        log.AppendLine();
        log.AppendLine("| Pipeline | Levels exact | Levels within 1 | Max error (codes) | Levels off by more than 1 | Worst level |");
        log.AppendLine("|---|---|---|---|---|---|");

        foreach (var pipeline in Pipelines.Build())
        {
            var errors = new int[256];

            for (var level = 0; level < 256; level++)
            {
                errors[level] = RoundTrip(pipeline.Id, level) - level;
            }

            int exact = errors.Count(error => error == 0);
            int withinOne = errors.Count(error => Math.Abs(error) <= 1);
            int worst = errors.Max(error => Math.Abs(error));
            int beyond = errors.Count(error => Math.Abs(error) > 1);
            int worstLevel = Array.FindIndex(errors, error => Math.Abs(error) == worst);

            log.AppendLine($"| {pipeline.Id} | {exact} of 256 | {withinOne} of 256 | {worst} | {beyond} | "
                + $"{(worst == 0 ? "-" : $"level {worstLevel} -> {worstLevel + errors[worstLevel]} ({(errors[worstLevel] > 0 ? "+" : string.Empty)}{errors[worstLevel]})")} |");
        }

        log.AppendLine();

        // Where the error lives, in ten bands, because "uniform rounding" and "bad in the shadows" are
        // different answers for a control toolkit.
        log.AppendLine("| Pipeline | 0-25 | 26-51 | 52-76 | 77-102 | 103-127 | 128-153 | 154-178 | 179-204 | 205-229 | 230-255 |");
        log.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|");

        foreach (var pipeline in Pipelines.Build())
        {
            var cells = new List<string>();

            for (var band = 0; band < 10; band++)
            {
                int from = band * 26;
                int to = Math.Min(255, from + 25);
                double mean = Enumerable.Range(from, to - from + 1)
                    .Select(level => Math.Abs(RoundTrip(pipeline.Id, level) - level))
                    .Average();

                cells.Add(mean.ToString("F2", CultureInfo.InvariantCulture));
            }

            log.AppendLine($"| {pipeline.Id} | {string.Join(" | ", cells)} |");
        }

        log.AppendLine();
        log.AppendLine("Mean absolute error in codes per band. P0 is the reference and is exact by construction.");
        log.AppendLine();
    }

    /// <summary>One sRGB level through the pipeline and back, by the documented conversion.</summary>
    internal static int RoundTrip(PipelineId id, int level)
    {
        double encoded = level / 255.0;
        double linear = ColorMath.SrgbToLinear(encoded);

        return id switch
        {
            PipelineId.P0 => level,

            // PQ on the HDR10 203-nit white scale, quantised to the 10 bits the format has.
            PipelineId.P1 => ColorMath.ToByte(
                ColorMath.PqToLinearRelativeTo10000Nits(
                    Math.Round(
                        ColorMath.LinearToPqRelativeTo10000Nits(linear * ColorMath.Hdr10SdrWhiteNits / 10000.0) * 1023.0,
                        MidpointRounding.AwayFromZero) / 1023.0)
                * 10000.0 / ColorMath.Hdr10SdrWhiteNits),

            // Linear light quantised to half precision.
            PipelineId.P2 => ColorMath.ToByte((double)(Half)(float)linear),

            // The encoded value kept as a float; the stored number is what a control wrote.
            PipelineId.P3 => ColorMath.ToByte(ColorMath.SrgbToLinearStrict((float)encoded)),
        };
    }
}
