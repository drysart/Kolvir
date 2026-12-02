namespace Kolvir;

/// <summary>
/// One CIE 1931 chromaticity point, as a display reports its primaries and white point.
/// </summary>
/// <remarks>
/// The values are the platform's numbers, passed through unchanged. They are not validated against a
/// gamut: a driver that reports a point outside every known gamut is saying something, and clamping
/// it here would hide that.
/// </remarks>
public readonly struct DisplayChromaticity
{
    /// <summary>Creates a chromaticity point.</summary>
    /// <param name="x">The CIE 1931 <c>x</c> coordinate.</param>
    /// <param name="y">The CIE 1931 <c>y</c> coordinate.</param>
    public DisplayChromaticity(double x, double y)
    {
        X = x;
        Y = y;
    }

    /// <summary>The CIE 1931 <c>x</c> coordinate.</summary>
    public double X { get; }

    /// <summary>The CIE 1931 <c>y</c> coordinate.</summary>
    public double Y { get; }
}
