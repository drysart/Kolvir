using SkiaSharp;

namespace Kolvir;

/// <summary>
/// Blends two colours in a colour space the caller chooses, and walks a list of colour stops.
/// </summary>
/// <remarks>
/// <para>
/// There is one colour blend in the library, and it lives here. A control that fades between two
/// colours calls this, and so does an animation: two blends with near-identical signatures and
/// different arithmetic would let a gauge and the rest of the tree draw the same darkness two
/// different ways. The space is a parameter rather than a second method so that choice stays
/// visible at the call site instead of becoming a different method to find.
/// </para>
/// <para>
/// <see cref="ColorSpace.Oklab"/> is the default and <see cref="ColorSpace.Srgb"/> is the
/// arithmetic a straight channel-by-channel blend does. Nothing here clamps the fraction, so an
/// easing function that overshoots is blended faithfully and lands on the endpoint it overshot
/// past; the channels are what is clamped.
/// </para>
/// <para>
/// Alpha is the exception to all of it: it is always interpolated linearly on the straight,
/// non-premultiplied value and never goes through the colour transform, which is what CSS does.
/// </para>
/// </remarks>
public static class ColorRamp
{
    /// <summary>
    /// Blends two colours, in <paramref name="space"/>, which is Oklab unless the caller says
    /// otherwise.
    /// </summary>
    /// <param name="from">The colour at <paramref name="t"/> 0.</param>
    /// <param name="to">The colour at <paramref name="t"/> 1.</param>
    /// <param name="t">
    /// The fraction of the way from <paramref name="from"/> to <paramref name="to"/>. It is not
    /// clamped, so a value below 0 or above 1 is blended and then lands on a channel's end.
    /// </param>
    /// <param name="space">The space to blend the colour channels in; Oklab by default.</param>
    /// <returns>The blended colour, with every channel clamped to <c>0..255</c>.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="space"/> is not one of the members of <see cref="ColorSpace"/>.
    /// </exception>
    /// <remarks>
    /// <para>
    /// <see cref="ColorSpace.Srgb"/> is <c>from + ((to - from) * t)</c> on each byte with no
    /// transfer function: the midpoint of two colours is the midpoint of their bytes.
    /// <see cref="ColorSpace.LinearSrgb"/> undoes the sRGB transfer first, blends in linear light and
    /// re-encodes it, so equal steps of <paramref name="t"/> are equal steps of light.
    /// <see cref="ColorSpace.Oklab"/> converts both endpoints to Oklab, blends its lightness and two
    /// opponent axes, and converts back, so the midpoint is the perceptual middle rather than the
    /// arithmetic one.
    /// </para>
    /// <para>
    /// Each channel is rounded with <see cref="MidpointRounding.AwayFromZero"/> and then clamped to
    /// <c>0..255</c>. The rounding mode is not incidental: sRGB has exact ties in real colours - green
    /// to red at <c>t = 0.75</c> has a blue channel of exactly 74.5 - so banker's rounding would turn
    /// that 75 into 74 and move a colour the sRGB path is meant to reproduce byte for byte.
    /// </para>
    /// <para>
    /// The Oklab path clips each linear channel to <c>0..1</c> before encoding it rather than reducing
    /// chroma toward the grey of the same lightness. That is a documented limitation, and it only
    /// bites on an extreme pair such as blue to yellow, whose OkLab straight line leaves the sRGB
    /// gamut partway along rather than at its midpoint: the result is the nearest colour on the
    /// gamut's edge along that channel, which is slightly more saturated than a chroma-reduced blend
    /// of the same lightness. Which is why the core suite's gamut test uses blue to lime instead - its
    /// departure is at the midpoint, where an interpolated colour actually has to be clipped - and both
    /// halves say so in the same words.
    /// </para>
    /// </remarks>
    public static SKColor Lerp(SKColor from, SKColor to, double t, ColorSpace space = ColorSpace.Oklab) =>
        space switch
        {
            ColorSpace.Srgb => BlendSrgb(from, to, t),
            ColorSpace.LinearSrgb => BlendLinearSrgb(from, to, t),
            ColorSpace.Oklab => BlendOklab(from, to, t),
            _ => throw new ArgumentOutOfRangeException(
                nameof(space),
                space,
                "The colour space must be one of Srgb, LinearSrgb or Oklab."),
        };

    /// <summary>
    /// The colour at <paramref name="t"/> along a list of stops, the first stop at 0 and the last at
    /// 1, blended in <paramref name="space"/>.
    /// </summary>
    /// <param name="stops">The colours to run through, in order. At least one.</param>
    /// <param name="t">
    /// The position along the ramp. It is clamped to <c>0..1</c>, so a fraction outside the ramp
    /// returns the nearest end rather than extrapolating past it.
    /// </param>
    /// <param name="space">The space to blend neighbouring stops in; Oklab by default.</param>
    /// <returns>
    /// One stop's colour exactly when <paramref name="t"/> lands on it, and the blend of the two
    /// stops either side of it in between. A single stop is that colour everywhere.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="stops"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stops"/> is empty.</exception>
    /// <remarks>
    /// Stops are evenly spaced, with each one taking an equal share of the 0-to-1 range, so the
    /// position is <c>t * (count - 1)</c> and the blended pair is the two stops around it. Nothing
    /// carries blend state between segments: the same two stops blended by the same fraction give the
    /// same colour whether the ramp has two stops or twenty.
    /// </remarks>
    internal static SKColor At(IReadOnlyList<SKColor> stops, double t, ColorSpace space = ColorSpace.Oklab)
    {
        ArgumentNullException.ThrowIfNull(stops);

        if (stops.Count == 0)
        {
            throw new ArgumentException("A colour ramp needs at least one stop.", nameof(stops));
        }

        if (stops.Count == 1)
        {
            return stops[0];
        }

        double position = Math.Clamp(t, 0d, 1d) * (stops.Count - 1);
        int index = (int)Math.Floor(position);
        if (index >= stops.Count - 1)
        {
            return stops[^1];
        }

        return Lerp(stops[index], stops[index + 1], position - index, space);
    }

    private static SKColor BlendSrgb(SKColor from, SKColor to, double t) => new(
        Channel(from.Red, to.Red, t),
        Channel(from.Green, to.Green, t),
        Channel(from.Blue, to.Blue, t),
        Channel(from.Alpha, to.Alpha, t));

    private static SKColor BlendLinearSrgb(SKColor from, SKColor to, double t) => new(
        LinearChannel(from.Red, to.Red, t),
        LinearChannel(from.Green, to.Green, t),
        LinearChannel(from.Blue, to.Blue, t),
        Channel(from.Alpha, to.Alpha, t));

    private static SKColor BlendOklab(SKColor from, SKColor to, double t)
    {
        var (fromL, fromA, fromB) = ToOklab(from);
        var (toL, toA, toB) = ToOklab(to);

        var (red, green, blue) = ToLinearSrgb(
            Lerp(fromL, toL, t),
            Lerp(fromA, toA, t),
            Lerp(fromB, toB, t));

        // Clipped rather than chroma-reduced: see the remarks on Lerp. Clamping before the encode is
        // also what keeps a negative linear channel out of Pow, which would return NaN for it.
        return new SKColor(
            ToByte(Encode(Clamp01(red)) * 255d),
            ToByte(Encode(Clamp01(green)) * 255d),
            ToByte(Encode(Clamp01(blue)) * 255d),
            Channel(from.Alpha, to.Alpha, t));
    }

    private static double Lerp(double from, double to, double t) => from + ((to - from) * t);

    /// <summary>
    /// One byte of a blend: rounded away from zero and clamped to the byte range, which is the
    /// arithmetic every space shares once its colour channels are back on the 0..255 scale.
    /// </summary>
    private static byte Channel(double from, double to, double t) => ToByte(Lerp(from, to, t));

    /// <summary>
    /// One byte of a linear-light blend: the bytes are decoded, blended, re-encoded and rounded, so
    /// the clamp in <see cref="ToByte"/> is the last word on an overshoot as it is everywhere else.
    /// </summary>
    private static byte LinearChannel(byte from, byte to, double t) =>
        ToByte(Encode(Clamp01(Lerp(Decode(from), Decode(to), t))) * 255d);

    private static byte ToByte(double value) =>
        (byte)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), 0d, 255d);

    private static double Clamp01(double value) => Math.Clamp(value, 0d, 1d);

    /// <summary>The sRGB transfer function, undone: a 0..255 channel as linear light in 0..1.</summary>
    private static double Decode(byte channel) => Decode(channel / 255d);

    private static double Decode(double channel) =>
        channel <= 0.04045d ? channel / 12.92d : Math.Pow((channel + 0.055d) / 1.055d, 2.4d);

    /// <summary>The sRGB transfer function itself: linear light in 0..1 as an sRGB value in 0..1.</summary>
    private static double Encode(double linear) =>
        linear <= 0.0031308d ? 12.92d * linear : (1.055d * Math.Pow(linear, 1d / 2.4d)) - 0.055d;

    /// <summary>
    /// Linear sRGB to Oklab, with Björn Ottosson's published matrices.
    /// </summary>
    /// <remarks>
    /// <see cref="Math.Cbrt"/> rather than <see cref="Math.Pow"/> for the cube roots: it is exact for
    /// negative inputs where a fractional power is not. The LMS values are non-negative for every
    /// real colour, so either would do today; a deliberate choice costs nothing and stops a later
    /// change to the matrix from turning into a NaN.
    /// </remarks>
    private static (double L, double A, double B) ToOklab(SKColor color)
    {
        double r = Decode(color.Red);
        double g = Decode(color.Green);
        double b = Decode(color.Blue);

        double l = (0.4122214708d * r) + (0.5363325363d * g) + (0.0514459929d * b);
        double m = (0.2119034982d * r) + (0.6806995451d * g) + (0.1073969566d * b);
        double s = (0.0883024619d * r) + (0.2817188376d * g) + (0.6299787005d * b);

        double l_ = Math.Cbrt(l);
        double m_ = Math.Cbrt(m);
        double s_ = Math.Cbrt(s);

        return (
            (0.2104542553d * l_) + (0.7936177850d * m_) - (0.0040720468d * s_),
            (1.9779984951d * l_) - (2.4285922050d * m_) + (0.4505937099d * s_),
            (0.0259040371d * l_) + (0.7827717662d * m_) - (0.8086757660d * s_));
    }

    /// <summary>Oklab back to linear sRGB, which may leave <c>0..1</c> for an out-of-gamut colour.</summary>
    private static (double R, double G, double B) ToLinearSrgb(double L, double a, double b)
    {
        double l_ = L + (0.3963377774d * a) + (0.2158037573d * b);
        double m_ = L - (0.1055613458d * a) - (0.0638541728d * b);
        double s_ = L - (0.0894841775d * a) - (1.2914855480d * b);

        double l = l_ * l_ * l_;
        double m = m_ * m_ * m_;
        double s = s_ * s_ * s_;

        return (
            (4.0767416621d * l) - (3.3077115913d * m) + (0.2309699292d * s),
            (-1.2684380046d * l) + (2.6097574011d * m) - (0.3413193965d * s),
            (-0.0041960863d * l) - (0.7034186147d * m) + (1.7076147010d * s));
    }
}
