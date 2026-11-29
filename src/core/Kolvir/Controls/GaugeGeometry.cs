using SkiaSharp;

namespace Kolvir;

/// <summary>
/// Where a <see cref="Gauge"/>'s arc goes for a content rectangle: its centre, its outer radius, the
/// width of its band and the tight box of what is drawn.
/// </summary>
/// <remarks>
/// <para>
/// The fitting arithmetic is the most testable part of the gauge and the least visible, so it is a
/// value of its own rather than a block inside a paint method - the same reason
/// <see cref="BusyIndicator.RingBounds"/> is a static that returns a rectangle. Every number a test
/// asserts here is the number the paint path uses.
/// </para>
/// <para>
/// The drawn shape is an annular sector with radial butt ends, so its box is the union of the four
/// corner points - both ends at both radii - and the outer radius in each cardinal direction the
/// sweep crosses. Every coordinate of that box is proportional to the outer radius, which makes the
/// fit a division: measure the box once at a radius of one and scale it.
/// </para>
/// </remarks>
internal readonly record struct GaugeGeometry(SKPoint Center, float Radius, float Thickness, SKRect Bounds)
{
    /// <summary>
    /// Fits the arc into <paramref name="content"/>, which is the rectangle the arc has to fill.
    /// </summary>
    /// <param name="content">The rectangle available to the arc, in the control's own coordinates.</param>
    /// <param name="startAngle">Where the sweep begins, in degrees clockwise from 3 o'clock.</param>
    /// <param name="sweepAngle">
    /// How far the sweep runs, in degrees and signed: a negative sweep runs anticlockwise.
    /// </param>
    /// <param name="thicknessRatio">The band's width as a fraction of the outer radius.</param>
    /// <returns>
    /// The geometry, fitted at the largest radius that keeps the arc's box inside
    /// <paramref name="content"/> and with that box centred in it. A degenerate rectangle - a zero
    /// sweep, or no room at all - answers a zero radius rather than a NaN.
    /// </returns>
    /// <remarks>
    /// The box is centred rather than the arc's centre, and that difference is the whole point: a
    /// 90 degree arc's centre sits on a corner of its own box, so centring the centre would push the
    /// visible shape against one side of the rectangle.
    /// </remarks>
    internal static GaugeGeometry Fit(
        SKRect content,
        float startAngle,
        float sweepAngle,
        float thicknessRatio)
    {
        var unit = UnitBounds(startAngle, sweepAngle, thicknessRatio);

        float radius = unit.Width <= 0f || unit.Height <= 0f
            ? 0f
            : MathF.Max(0f, MathF.Min(content.Width / unit.Width, content.Height / unit.Height));

        float width = unit.Width * radius;
        float height = unit.Height * radius;
        float left = content.MidX - (width / 2f);
        float top = content.MidY - (height / 2f);

        return new GaugeGeometry(
            new SKPoint(left - (unit.Left * radius), top - (unit.Top * radius)),
            radius,
            radius * thicknessRatio,
            new SKRect(left, top, left + width, top + height));
    }

    /// <summary>
    /// The tight box of the drawn shape at an outer radius of one, in coordinates relative to the
    /// arc's centre.
    /// </summary>
    /// <param name="startAngle">Where the sweep begins, in degrees clockwise from 3 o'clock.</param>
    /// <param name="sweepAngle">How far the sweep runs, in degrees and signed.</param>
    /// <param name="thicknessRatio">The band's width as a fraction of the outer radius.</param>
    /// <returns>
    /// A box of unit radius, so its width and height are the box's dimensions in radii and its edges
    /// are the offsets of the box from the arc's centre.
    /// </returns>
    /// <remarks>
    /// The inner arc never contributes to this box - at every angle it is nearer the centre than the
    /// outer arc is at the same angle - but its corners are included anyway because that is the shape
    /// being bounded, and a later change to how the band is drawn should not silently change a proof.
    /// </remarks>
    internal static SKRect UnitBounds(float startAngle, float sweepAngle, float thicknessRatio)
    {
        float inner = 1f - thicknessRatio;
        float endAngle = startAngle + sweepAngle;

        float minX = float.PositiveInfinity;
        float minY = float.PositiveInfinity;
        float maxX = float.NegativeInfinity;
        float maxY = float.NegativeInfinity;

        IncludeAt(ref minX, ref minY, ref maxX, ref maxY, startAngle, 1f);
        IncludeAt(ref minX, ref minY, ref maxX, ref maxY, endAngle, 1f);
        IncludeAt(ref minX, ref minY, ref maxX, ref maxY, startAngle, inner);
        IncludeAt(ref minX, ref minY, ref maxX, ref maxY, endAngle, inner);

        foreach (float cardinal in Cardinals)
        {
            if (!Covers(startAngle, sweepAngle, cardinal))
            {
                continue;
            }

            var point = Cardinal(cardinal);
            Include(ref minX, ref minY, ref maxX, ref maxY, point.X, point.Y);
        }

        return new SKRect(minX, minY, maxX, maxY);
    }

    /// <summary>The four directions the box takes its extremes from, in degrees.</summary>
    private static readonly float[] Cardinals = [0f, 90f, 180f, 270f];

    private const float DegreesToRadians = MathF.PI / 180f;

    /// <summary>
    /// The closest a difference has to be to look like it is on a boundary: enough to absorb a
    /// right angle that arrived as 89.99999 degrees through a normalisation, and far too small to
    /// include a cardinal the sweep does not reach.
    /// </summary>
    private const float AngleTolerance = 0.001f;

    /// <summary>The unit vector of a right angle, exactly, so a quadrant's box is exactly square.</summary>
    private static SKPoint Cardinal(float angle) => angle switch
    {
        0f => new SKPoint(1f, 0f),
        90f => new SKPoint(0f, 1f),
        180f => new SKPoint(-1f, 0f),
        _ => new SKPoint(0f, -1f),
    };

    private static void IncludeAt(
        ref float minX,
        ref float minY,
        ref float maxX,
        ref float maxY,
        float angle,
        float radius)
    {
        float normalized = PositiveModulo(angle, 360f);

        // A right angle is taken from the exact table rather than from a rounded cosine, which is
        // what makes the semicircle's box exactly 2:1 instead of 1.9999999:1.
        foreach (float exact in Cardinals)
        {
            if (MathF.Abs(normalized - exact) <= AngleTolerance)
            {
                var point = Cardinal(exact);
                Include(ref minX, ref minY, ref maxX, ref maxY, Snap(point.X * radius), Snap(point.Y * radius));
                return;
            }
        }

        float radians = angle * DegreesToRadians;
        Include(
            ref minX,
            ref minY,
            ref maxX,
            ref maxY,
            Snap(radius * MathF.Cos(radians)),
            Snap(radius * MathF.Sin(radians)));
    }

    private static void Include(
        ref float minX,
        ref float minY,
        ref float maxX,
        ref float maxY,
        float x,
        float y)
    {
        minX = MathF.Min(minX, x);
        minY = MathF.Min(minY, y);
        maxX = MathF.Max(maxX, x);
        maxY = MathF.Max(maxY, y);
    }

    /// <summary>
    /// Whether a sweep from <paramref name="startAngle"/> covers <paramref name="angle"/>, in either
    /// direction. A sweep of a full turn covers every angle, which is what makes a 360 degree gauge a
    /// ring rather than a sector.
    /// </summary>
    private static bool Covers(float startAngle, float sweepAngle, float angle)
    {
        float span = MathF.Abs(sweepAngle);
        if (span >= 360f)
        {
            return true;
        }

        float from = MathF.Min(startAngle, startAngle + sweepAngle);
        return PositiveModulo(angle - from, 360f) <= span + AngleTolerance;
    }

    /// <summary>The angle in <c>[0, 360)</c>, so the arithmetic never depends on the sign of a sweep.</summary>
    private static float PositiveModulo(float value, float modulus)
    {
        float remainder = value % modulus;
        return remainder < 0f ? remainder + modulus : remainder;
    }

    /// <summary>
    /// A coordinate that is a hair away from zero becomes zero, so a box edge that lands on the
    /// centre is not reported as -0.0000001 and does not make a number a test reads look wrong.
    /// </summary>
    private static float Snap(float value) => MathF.Abs(value) < 0.00001f ? 0f : value;
}
