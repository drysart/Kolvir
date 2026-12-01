using System.Globalization;
using System.Text;
using SkiaSharp;

namespace Kolvir.Spike.Hdr;

/// <summary>
/// The blur-halo diagnostic: does our own blur path put a dark ring at a bright edge, and does the surface's
/// alpha type change it?
/// </summary>
/// <remarks>
/// <para>
/// This exists because of a specific observation on a second monitor: over the blurred dots, "a ring of darker
/// blue around the actual border of the underlying dot that was blurred. The center of the dot looks right, then
/// there's the darker ring, and then the outside of the blur looks right."
/// </para>
/// <para>
/// A correct centre, correct far field, and a dark ring exactly at the source edge is an <b>overshoot</b>
/// signature: a filter with a negative lobe near the edge, or an alpha mistake. A Gaussian has no negative lobe
/// and a clamp cannot create one, so if this harness produces the ring then the ring is in our pixels; if it does
/// not, the ring is added downstream by the compositor or by the display's edge enhancement/local dimming.
/// </para>
/// <para>
/// Two numbers are measured, per radius and per alpha type:
/// </para>
/// <list type="bullet">
/// <item><b>The dip</b> - how far the darkest pixel in the annulus just outside the dot sits below the background,
/// as a fraction. Zero is no ring; a few percent is a visible halo.</item>
/// <item><b>Premultiplied versus unpremultiplied</b> - the same figure drawn into two surfaces that differ only in
/// <see cref="SKAlphaType"/>. A ring in one and not the other is an alpha-premultiplication bug, and it would
/// matter well beyond this harness, because the same mechanism draws Kolvir's shipped frost layer.</item>
/// </list>
/// <para>
/// The layout is deliberate: one dot per cell, well inside its cell, because a dot near a clip edge measures the
/// edge rather than the blur. The background sample is taken from the top of the same cell for the same reason.
/// </para>
/// </remarks>
internal static class BlurProbe
{
    private const int CellWidth = 360;
    private const int CellHeight = 140;

    private static readonly int[] Radii = [0, 8, 16, 32];

    private const double DotMultiple = 4.0;
    private const double BackgroundMultiple = 0.1877;
    private const float DotRadius = 34f;

    /// <summary>Draws the figure, writes the PNG, prints the dip for every combination, and returns its path.</summary>
    internal static string? Write(string directory, double clampMultiple, StringBuilder log)
    {
        var linear = Pipelines.Get(PipelineId.P2);

        int width = CellWidth * Radii.Length;
        const int TotalHeight = CellHeight * 2;

        using var premultiplied = SKSurface.Create(
            new SKImageInfo(width, TotalHeight, SKColorType.RgbaF16, SKAlphaType.Premul, linear.ColorSpace));

        using var straight = SKSurface.Create(
            new SKImageInfo(width, TotalHeight, SKColorType.RgbaF16, SKAlphaType.Unpremul, linear.ColorSpace));

        if (premultiplied is null || straight is null)
        {
            log.AppendLine("- The blur diagnostic needs `RgbaF16` surfaces, which this build could not create.");
            log.AppendLine();
            return null;
        }

        foreach (int radius in Radii)
        {
            int column = Array.IndexOf(Radii, radius);

            DrawCell(premultiplied.Canvas, linear, column, radius);
            DrawCell(straight.Canvas, linear, column, radius);
        }

        var rows = new List<string>();

        foreach (int radius in Radii)
        {
            int x = (Array.IndexOf(Radii, radius) * CellWidth) + (CellWidth / 2);

            rows.Add($"| {radius} px | {Percent(Dip(premultiplied, linear, x, CellHeight / 2))} | "
                + $"{Percent(Dip(premultiplied, linear, x, (CellHeight / 2) + CellHeight))} | "
                + $"{Percent(Dip(straight, linear, x, CellHeight / 2))} | "
                + $"{Percent(Dip(straight, linear, x, (CellHeight / 2) + CellHeight))} |");
        }

        string path = Path.Combine(directory, "blur-diagnostic.png");
        using var sheet = Compose(premultiplied, straight, linear);

        if (sheet is not null)
        {
            Directory.CreateDirectory(directory);
            DemoSweep.Save(sheet, path);
        }

        log.AppendLine("**Blur-halo diagnostic.** A dark ring at the edge of a bright dot is an overshoot: a filter "
            + "with a negative lobe, or an alpha-premultiplication mistake. A Gaussian cannot make one. The number is "
            + "how far the darkest pixel just outside the dot sits below the background - zero is no ring.");
        log.AppendLine();
        log.AppendLine("| Blur radius | premultiplied, opaque | premultiplied, 50% alpha | unpremultiplied, opaque | unpremultiplied, 50% alpha |");
        log.AppendLine("|---|---|---|---|---|");

        foreach (string row in rows)
        {
            log.AppendLine(row);
        }

        log.AppendLine();
        log.AppendLine($"- Figure: `{path}` - premultiplied above, unpremultiplied below; opaque dot above a 50 % dot; "
            + $"radii {string.Join(" / ", Radii.Select(radius => $"{radius} px"))} left to right.");
        log.AppendLine($"- Both surfaces were drawn clamped at {clampMultiple:F2}x SDR white and tone-mapped only for "
            + "the PNG; the numbers come from the stored F16 values, not from the picture.");
        log.AppendLine();

        Profiles(linear, log);

        return File.Exists(path) ? path : null;
    }

    /// <summary>One cell: the background, then an opaque dot and a 50 %-alpha dot blurred by <paramref name="radius"/>.</summary>
    private static void DrawCell(SKCanvas canvas, Pipeline linear, int column, int radius)
    {
        int left = column * CellWidth;

        canvas.Save();
        canvas.ClipRect(new SKRect(left, 0, left + CellWidth, CellHeight * 2));

        using (var background = HdrEncoder.Nits(linear, BackgroundMultiple))
        {
            canvas.DrawRect(new SKRect(left, 0, left + CellWidth, CellHeight * 2), background);
        }

        DrawDot(canvas, linear, left + (CellWidth / 2), CellHeight / 2, radius, alpha: 1f);
        DrawDot(canvas, linear, left + (CellWidth / 2), (CellHeight / 2) + CellHeight, radius, alpha: 0.5f);

        canvas.Restore();
    }

    /// <summary>
    /// One dot. The blur is the same image filter the scene's backdrop uses, so this measures the mechanism that
    /// draws the frost rather than a stand-in for it.
    /// </summary>
    private static void DrawDot(SKCanvas canvas, Pipeline linear, int x, int y, int radius, float alpha)
    {
        using var paint = HdrEncoder.Nits(linear, DotMultiple, new SKColor(120, 200, 255), alpha);

        if (radius > 0)
        {
            paint.ImageFilter = SKImageFilter.CreateBlur(radius, radius);
        }

        canvas.DrawCircle(x, y, DotRadius, paint);
    }

    /// <summary>
    /// The darkest value in the annulus just outside the dot, as a fraction of the background taken from the far
    /// edge of the same row. The cell is wide enough that the background sample is outside the widest halo, which
    /// is what makes the annulus measurement mean anything at 32 px.
    /// </summary>
    private static double Dip(SKSurface surface, Pipeline linear, int cx, int cy)
    {
        using var bitmap = PixelReader.ReadRaw(linear, surface);

        var (background, _, _) = PixelReader.Linear(linear, bitmap, cx - 150, cy);
        double darkest = double.MaxValue;

        for (int x = cx + (int)DotRadius; x < Math.Min(bitmap.Width, cx + (int)(DotRadius * 1.8)); x++)
        {
            var (r, _, _) = PixelReader.Linear(linear, bitmap, x, cy);

            if (r < darkest)
            {
                darkest = r;
            }
        }

        return background <= 0 || darkest == double.MaxValue ? 0 : Math.Max(0, (background - darkest) / background);
    }

    private static string Percent(double dip) => (dip * 100.0).ToString("F1", CultureInfo.InvariantCulture) + "%";

    /// <summary>Which drawing mechanism drew the blurred disc.</summary>
    private enum Mechanism
    {
        /// <summary>The disc drawn through an <see cref="SKImageFilter"/> blur, one pass.</summary>
        Filter,

        /// <summary>The disc drawn plainly, then a <c>SaveLayer</c> with a blurd <c>Backdrop</c> over it.</summary>
        Backdrop,

        /// <summary>The same layer with a <b>plain</b> backdrop: isolates "layer + backdrop" from "blur".</summary>
        BackdropNoBlur,
    }

    /// <summary>
    /// Prints a horizontal run of stored F16 values across the disc's edge for every mechanism and alpha type,
    /// which is the measurement that separates a negative-lobe kernel from a premultiply mistake.
    /// </summary>
    /// <remarks>
    /// The distinction this table is built for: a Gaussian's fall-off is smooth through the source boundary and has
    /// no feature there, so a dip below <b>both</b> the core and the field at exactly the source radius is not a
    /// kernel artefact — it is alpha being filtered as straight colour, or premultiplied twice, which produces a
    /// dark fringe precisely where alpha is fractional. A dip whose depth tracks alpha is that bug; a dip that does
    /// not is the kernel.
    /// </remarks>
    private static void Profiles(Pipeline linear, StringBuilder log)
    {
        const int Radius = 12;
        const int Width = 360;
        const int Height = 220;
        const int Cx = 180;
        const int Cy = 110;

        (string Name, Mechanism Mechanism, SKAlphaType AlphaType, int BlurRadius, float Alpha)[] cases =
        [
            ("filter, premultiplied, full alpha", Mechanism.Filter, SKAlphaType.Premul, Radius, 1f),
            ("filter, unpremultiplied, full alpha", Mechanism.Filter, SKAlphaType.Unpremul, Radius, 1f),
            ("backdrop, premultiplied, full alpha", Mechanism.Backdrop, SKAlphaType.Premul, Radius, 1f),
            ("backdrop, unpremultiplied, full alpha", Mechanism.Backdrop, SKAlphaType.Unpremul, Radius, 1f),
            ("backdrop, no blur, premultiplied, full alpha", Mechanism.BackdropNoBlur, SKAlphaType.Premul, 0, 1f),
            ("backdrop, no blur, unpremultiplied, full alpha", Mechanism.BackdropNoBlur, SKAlphaType.Unpremul, 0, 1f),
            ("backdrop, premultiplied, 50% alpha", Mechanism.Backdrop, SKAlphaType.Premul, Radius, 0.5f),
            ("backdrop, unpremultiplied, 50% alpha", Mechanism.Backdrop, SKAlphaType.Unpremul, Radius, 0.5f),
        ];

        // Offset from the disc's own edge, which is where the reported ring sits.
        int[] offsets = [-6, -4, -2, 0, 2, 4, 6, 8, 10, 12];

        log.AppendLine("**Edge profile.** Red channel in multiples of SDR white, stored F16, read left to right "
            + $"across the disc edge at {DotRadius:F0} px radius. `alpha` is the stored alpha. A correct blur is "
            + "monotonic through the edge: core, fall-off, field. A dip below **both** the core and the field at "
            + "offset 0 is a premultiply mistake, not a kernel.");
        log.AppendLine();
        log.AppendLine("| Offset from the edge (px) | " + string.Join(" | ", offsets.Select(offset => offset.ToString(CultureInfo.InvariantCulture))) + " |");
        log.AppendLine("|---" + string.Concat(offsets.Select(_ => "|---")) + "|");

        foreach (var (name, mechanism, alphaType, blurRadius, alpha) in cases)
        {
            using var surface = Render(linear, alphaType, mechanism, blurRadius, alpha, Width, Height, Cx, Cy);

            log.AppendLine($"| r: {name} | " + string.Join(" | ",
                offsets.Select(offset => Sample(surface, linear, Cx + (int)DotRadius + offset, Cy, channel: 0))) + " |");

            log.AppendLine($"| a: {name} | " + string.Join(" | ",
                offsets.Select(offset => Sample(surface, linear, Cx + (int)DotRadius + offset, Cy, channel: 3))) + " |");
        }

        log.AppendLine();
        log.AppendLine("- `filter` draws the disc once through an image-filter blur; `backdrop` draws it plainly and "
            + "then re-renders the region through a blurred `Backdrop`, which is how the frost and the scene's blur "
            + "actually work; `no blur` keeps the layer and drops the kernel. If a dip appears in `backdrop` and not "
            + "in `filter`, the defect is in how the backdrop is sampled against the layer's alpha. If it appears in "
            + "`no blur` too, the kernel has nothing to do with it.");
        log.AppendLine();
    }

    /// <summary>Renders one disc with one mechanism into a surface of the given alpha type.</summary>
    private static SKSurface Render(
        Pipeline linear,
        SKAlphaType alphaType,
        Mechanism mechanism,
        int blurRadius,
        float alpha,
        int width,
        int height,
        int cx,
        int cy)
    {
        var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.RgbaF16, alphaType, linear.ColorSpace))!;
        var canvas = surface.Canvas;

        using (var background = HdrEncoder.Nits(linear, BackgroundMultiple))
        {
            canvas.DrawRect(new SKRect(0, 0, width, height), background);
        }

        using var paint = HdrEncoder.Nits(linear, DotMultiple, new SKColor(120, 200, 255), alpha);

        if (blurRadius > 0)
        {
            paint.ImageFilter = SKImageFilter.CreateBlur(blurRadius, blurRadius);
        }

        if (mechanism == Mechanism.Filter)
        {
            canvas.DrawCircle(cx, cy, DotRadius, paint);
        }
        else
        {
            // Draw the disc plainly, then put the layer (and its backdrop) over the region the way the scene does.
            using (var plain = HdrEncoder.Nits(linear, DotMultiple, new SKColor(120, 200, 255), alpha))
            {
                canvas.DrawCircle(cx, cy, DotRadius, plain);
            }

            var bounds = new SKRect(cx - 130, cy - 130, cx + 130, cy + 130);

            // Backdrop takes an image filter, not a paint - so "the layer without the kernel" is a null filter.
            using var filter = mechanism == Mechanism.Backdrop ? SKImageFilter.CreateBlur(blurRadius, blurRadius) : null;

            canvas.SaveLayer(new SKCanvasSaveLayerRec { Bounds = bounds, Backdrop = filter });
            canvas.Restore();
        }

        canvas.Flush();
        return surface;
    }

    /// <summary>One stored value at a pixel, as a number with four decimals, or <c>-</c> when out of bounds.</summary>
    private static string Sample(SKSurface surface, Pipeline linear, int x, int y, int channel)
    {
        using var bitmap = PixelReader.ReadRaw(linear, surface);

        if (x < 0 || y < 0 || x >= bitmap.Width || y >= bitmap.Height)
        {
            return "-";
        }

        ushort[] halves = PixelReader.Halves(bitmap, x, y);
        double value = (double)BitConverter.UInt16BitsToHalf(halves[channel]);

        return value.ToString("F4", CultureInfo.InvariantCulture);
    }

    /// <summary>Both surfaces as 8-bit sRGB, one above the other, each labelled.</summary>
    private static SKBitmap? Compose(SKSurface premultiplied, SKSurface straight, Pipeline linear)
    {
        using var top = PixelReader.ToSrgb8(linear, premultiplied, ToneMap.Clamp);
        using var bottom = PixelReader.ToSrgb8(linear, straight, ToneMap.Clamp);

        if (top is null || bottom is null)
        {
            return null;
        }

        const int Caption = 22;
        var info = new SKImageInfo(top.Width, (top.Height * 2) + (Caption * 2), SKColorType.Bgra8888, SKAlphaType.Premul);
        var composed = new SKBitmap(info);

        using (var canvas = new SKCanvas(composed))
        using (var face = SKTypeface.FromFamilyName("Segoe UI"))
        using (var font = new SKFont(face, 12f))
        using (var ink = new SKPaint { Color = new SKColor(235, 235, 235), IsAntialias = true })
        using (var background = new SKPaint { Color = new SKColor(28, 28, 28) })
        {
            canvas.DrawRect(new SKRect(0, 0, info.Width, info.Height), background);

            canvas.DrawText("PREMULTIPLIED F16 (what the harness and the frost layer use)", 8, 15, SKTextAlign.Left, font, ink);

            var sampling = new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None);

            using (var image = SKImage.FromBitmap(top))
            {
                canvas.DrawImage(image, 0, Caption, sampling, null);
            }

            int second = Caption + top.Height;

            canvas.DrawText("UNPREMULTIPLIED F16 (the control)", 8, second + 15, SKTextAlign.Left, font, ink);

            using (var image = SKImage.FromBitmap(bottom))
            {
                canvas.DrawImage(image, 0, second + Caption, sampling, null);
            }

            canvas.Flush();
        }

        return composed;
    }
}
