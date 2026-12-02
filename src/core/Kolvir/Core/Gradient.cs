using SkiaSharp;

namespace Kolvir;

/// <summary>How the colours between two gradient stops are mixed.</summary>
public enum GradientInterpolation
{
    /// <summary>
    /// The default: the stops are pre-interpolated in the sRGB-encoded domain, so the ramp rises the
    /// way it did on an 8-bit sRGB surface. What an ordinary control means by a gradient.
    /// </summary>
    Srgb,

    /// <summary>
    /// Interpolate in the working space's own linear light. What a light-linear ramp or a physical
    /// falloff actually wants, and a visible change from <see cref="Srgb"/> on every ramp: its 50 %
    /// point sits at half the bar's length rather than in the first fifth.
    /// </summary>
    Linear,
}

/// <summary>
/// The gradient factory the toolkit hands out, so that a ramp reads the same on a linear working
/// surface as it did on the 8-bit sRGB one it replaced.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists.</b> On an untagged 8-bit surface Skia interpolates gradients in the stored
/// (encoded) values, which is what every existing ramp was designed against. On a linear surface the
/// same two stops are interpolated in light instead, and a black→white ramp reaches mid-grey in its
/// first 21.6 % instead of at 50 % — measured as 0.5015 of the bar's light against 0.2156, a 2.33×
/// difference, and visible to the eye on real hardware.
/// </para>
/// <para>
/// <b>Why the stops are expanded rather than the shader parameterised.</b>
/// <c>SKShader.CreateLinearGradient</c>'s colour-space argument declares the <em>stops'</em> space, so
/// Skia converts them into the destination and then interpolates there: passing sRGB was measured to
/// change nothing at all (0.5015, identical to no argument). There is no interpolation-space parameter
/// in the API. So the ramp is emitted as <see cref="SrgbStopCount"/> stops that are already correct and
/// the shader interpolates between neighbours that are a few codes apart, which lands the midpoint at
/// 0.2159 against the true 0.2158 and costs at most two codes anywhere on the ramp.
/// </para>
/// <para>
/// <b>It costs a shader constant, not per-pixel work</b>: the stops are a small array the paint
/// carries, and the sixteen short interpolations replace one long one.
/// </para>
/// </remarks>
public static class Gradient
{
    /// <summary>
    /// The number of stops an sRGB gradient is expanded to: sixteen segments. Measured worst deviation
    /// from the true sRGB curve is 0.0015 × SDR white, two 8-bit codes; nine stops would be five.
    /// </summary>
    public const int SrgbStopCount = 17;

    private static SKColorSpace? _srgb;

    private static SKColorSpace Srgb => _srgb ??= SKColorSpace.CreateSrgb();

    /// <summary>Builds a linear gradient between two points.</summary>
    /// <param name="start">The point the gradient starts at.</param>
    /// <param name="end">The point it ends at.</param>
    /// <param name="colors">The stops, in order. One stop is a solid colour.</param>
    /// <param name="interpolation">How the colours between stops are mixed.</param>
    /// <param name="tileMode">What happens outside the two points.</param>
    /// <exception cref="ArgumentException">There are no stops.</exception>
    public static SKShader CreateLinear(
        SKPoint start,
        SKPoint end,
        ReadOnlySpan<SKColor> colors,
        GradientInterpolation interpolation = GradientInterpolation.Srgb,
        SKShaderTileMode tileMode = SKShaderTileMode.Clamp) =>
        CreateLinear(start, end, colors, ReadOnlySpan<float>.Empty, interpolation, tileMode);

    /// <summary>Builds a linear gradient between two points, with explicit stop positions.</summary>
    /// <param name="start">The point the gradient starts at.</param>
    /// <param name="end">The point it ends at.</param>
    /// <param name="colors">The stops, in order. One stop is a solid colour.</param>
    /// <param name="positions">Where each stop sits, from 0 to 1, ascending; empty for even spacing.</param>
    /// <param name="interpolation">How the colours between stops are mixed.</param>
    /// <param name="tileMode">What happens outside the two points.</param>
    /// <exception cref="ArgumentException">
    /// There are no stops, or there are not exactly as many positions as stops.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A position is outside 0 to 1 or out of order.
    /// </exception>
    public static SKShader CreateLinear(
        SKPoint start,
        SKPoint end,
        ReadOnlySpan<SKColor> colors,
        ReadOnlySpan<float> positions,
        GradientInterpolation interpolation = GradientInterpolation.Srgb,
        SKShaderTileMode tileMode = SKShaderTileMode.Clamp)
    {
        if (colors.Length == 0)
        {
            throw new ArgumentException("A gradient needs at least one stop.", nameof(colors));
        }

        if (colors.Length == 1)
        {
            return SKShader.CreateColor(colors[0]);
        }

        if (!positions.IsEmpty && positions.Length != colors.Length)
        {
            throw new ArgumentException(
                "A gradient needs one position per stop.", nameof(positions));
        }

        Validate(positions);

        if (interpolation == GradientInterpolation.Linear)
        {
            return positions.IsEmpty
                ? SKShader.CreateLinearGradient(start, end, colors.ToArray(), tileMode)
                : SKShader.CreateLinearGradient(start, end, colors.ToArray(), positions.ToArray(), tileMode);
        }

        Expand(colors, positions, out SKColorF[] expanded, out float[] even);

        return SKShader.CreateLinearGradient(start, end, expanded, Srgb, even, tileMode);
    }

    /// <summary>Builds a radial gradient around a centre point, with the same interpolation rules.</summary>
    /// <param name="center">The centre the gradient starts at.</param>
    /// <param name="radius">The radius the gradient ends at.</param>
    /// <param name="colors">The stops, in order. One stop is a solid colour.</param>
    /// <param name="interpolation">How the colours between stops are mixed.</param>
    /// <param name="tileMode">What happens outside the radius.</param>
    /// <exception cref="ArgumentException">There are no stops.</exception>
    public static SKShader CreateRadial(
        SKPoint center,
        float radius,
        ReadOnlySpan<SKColor> colors,
        GradientInterpolation interpolation = GradientInterpolation.Srgb,
        SKShaderTileMode tileMode = SKShaderTileMode.Clamp)
    {
        if (colors.Length == 0)
        {
            throw new ArgumentException("A gradient needs at least one stop.", nameof(colors));
        }

        if (colors.Length == 1)
        {
            return SKShader.CreateColor(colors[0]);
        }

        if (interpolation == GradientInterpolation.Linear)
        {
            return SKShader.CreateRadialGradient(center, radius, colors.ToArray(), tileMode);
        }

        Expand(colors, ReadOnlySpan<float>.Empty, out SKColorF[] expanded, out float[] even);
        return SKShader.CreateRadialGradient(center, radius, expanded, Srgb, even, tileMode);
    }

    /// <summary>
    /// Re-expresses the stops as <see cref="SrgbStopCount"/> evenly spaced ones whose colours are the
    /// ramp's encoded values, which is what makes the shader interpolate in the encoded domain.
    /// </summary>
    private static void Expand(
        ReadOnlySpan<SKColor> colors,
        ReadOnlySpan<float> positions,
        out SKColorF[] stopColors,
        out float[] stopPositions)
    {
        stopColors = new SKColorF[SrgbStopCount];
        stopPositions = new float[SrgbStopCount];

        for (int i = 0; i < SrgbStopCount; i++)
        {
            float t = i / (float)(SrgbStopCount - 1);
            stopPositions[i] = t;
            stopColors[i] = Sample(colors, positions, t);
        }
    }

    private static void Validate(ReadOnlySpan<float> positions)
    {
        float previous = float.NegativeInfinity;

        for (int i = 0; i < positions.Length; i++)
        {
            float position = positions[i];

            if (!float.IsFinite(position) || position < 0f || position > 1f)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(positions), position, "A gradient stop sits between 0 and 1.");
            }

            if (position < previous)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(positions), position, "Gradient stops are given in ascending order.");
            }

            previous = position;
        }
    }

    /// <summary>
    /// The gradient's colour at <paramref name="t"/>, interpolated in the encoded domain between the
    /// two stops either side and clamped to the end stops outside them.
    /// </summary>
    private static SKColorF Sample(ReadOnlySpan<SKColor> colors, ReadOnlySpan<float> positions, float t)
    {
        int last = colors.Length - 1;

        if (positions.IsEmpty)
        {
            float scaled = t * last;
            int index = Math.Clamp((int)MathF.Floor(scaled), 0, last - 1);
            return Mix(colors[index], colors[index + 1], scaled - index);
        }

        if (t <= positions[0])
        {
            return ToColorF(colors[0]);
        }

        if (t >= positions[last])
        {
            return ToColorF(colors[last]);
        }

        for (int i = 0; i < last; i++)
        {
            float from = positions[i];
            float to = positions[i + 1];

            if (t >= from && t <= to)
            {
                // A hard stop - two stops at one position - is the later colour from that point on.
                return to > from
                    ? Mix(colors[i], colors[i + 1], (t - from) / (to - from))
                    : ToColorF(colors[i + 1]);
            }
        }

        return ToColorF(colors[last]);
    }

    private static SKColorF Mix(SKColor from, SKColor to, float amount) =>
        new(
            (from.Red + ((to.Red - from.Red) * amount)) / 255f,
            (from.Green + ((to.Green - from.Green) * amount)) / 255f,
            (from.Blue + ((to.Blue - from.Blue) * amount)) / 255f,
            (from.Alpha + ((to.Alpha - from.Alpha) * amount)) / 255f);

    private static SKColorF ToColorF(SKColor color) =>
        new(color.Red / 255f, color.Green / 255f, color.Blue / 255f, color.Alpha / 255f);
}
