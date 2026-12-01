namespace Kolvir.Spike.Hdr;

/// <summary>
/// The colour arithmetic the spike needs, written out rather than borrowed so the report can name the
/// exact operator it used. Everything here is in double precision; the 8-bit output is the only place
/// precision is given up, and the rounding rule is stated with it.
/// </summary>
internal static class ColorMath
{
    // ---------- sRGB ----------

    /// <summary>sRGB electro-optical transfer function: encoded 0..1 to linear 0..1.</summary>
    internal static double SrgbToLinear(double encoded)
    {
        encoded = Math.Clamp(encoded, 0.0, 1.0);
        return encoded <= 0.04045
            ? encoded / 12.92
            : Math.Pow((encoded + 0.055) / 1.055, 2.4);
    }

    /// <summary>
    /// The same curve with no upper clamp, for the extended range. An untagged F16 surface stores the
    /// encoded number a control wrote, so a bright highlight in it is an encoded value above 1 and its
    /// light has to come back out through the power branch rather than through the knee.
    /// </summary>
    internal static double SrgbToLinearStrict(double encoded)
    {
        if (encoded <= 0.0)
        {
            return 0.0;
        }

        return encoded <= 0.04045
            ? encoded / 12.92
            : Math.Pow((encoded + 0.055) / 1.055, 2.4);
    }

    /// <summary>sRGB opto-electronic transfer function: linear to encoded. Values above 1 are not clamped here.</summary>
    internal static double LinearToSrgb(double linear)
    {
        linear = Math.Max(0.0, linear);
        return linear <= 0.0031308
            ? linear * 12.92
            : (1.055 * Math.Pow(linear, 1.0 / 2.4)) - 0.055;
    }

    // ---------- PQ (SMPTE ST 2084) ----------

    private const double PqM1 = 2610.0 / 16384.0;
    private const double PqM2 = (2523.0 / 4096.0) * 128.0;
    private const double PqC1 = 3424.0 / 4096.0;
    private const double PqC2 = (2413.0 / 4096.0) * 32.0;
    private const double PqC3 = (2392.0 / 4096.0) * 32.0;

    /// <summary>
    /// PQ EOTF: encoded 0..1 to linear light as a multiple of <b>10000 cd/m²</b>, which is the
    /// definition the standard uses. 1.0 is 10000 nits, so SDR white inside an HDR10 signal is a
    /// small number here, not 1.0.
    /// </summary>
    internal static double PqToLinearRelativeTo10000Nits(double encoded)
    {
        encoded = Math.Clamp(encoded, 0.0, 1.0);
        double powered = Math.Pow(encoded, 1.0 / PqM2);
        double numerator = Math.Max(powered - PqC1, 0.0);
        double denominator = PqC2 - (PqC3 * powered);
        return denominator <= 0.0 ? 0.0 : Math.Pow(numerator / denominator, 1.0 / PqM1);
    }

    /// <summary>The inverse of <see cref="PqToLinearRelativeTo10000Nits"/>, per SMPTE ST 2084.</summary>
    internal static double LinearToPqRelativeTo10000Nits(double linear)
    {
        linear = Math.Max(0.0, linear);
        double powered = Math.Pow(linear, PqM1);

        // ST 2084 raises the ratio to m2, not to 1/m2. Getting that the wrong way round leaves 0
        // mapping to code 1021 rather than 0, which the level round trip in section 2.4 caught.
        return Math.Pow((PqC1 + (PqC2 * powered)) / (1.0 + (PqC3 * powered)), PqM2);
    }

    /// <summary>
    /// SDR white in an HDR10 signal, per BT.2408: 203 cd/m². It is the divisor that turns the PQ
    /// EOTF's 10000-nit scale into "multiples of SDR white", which is the unit every table in this
    /// spike is in.
    /// </summary>
    internal const double Hdr10SdrWhiteNits = 203.0;

    // ---------- gamut ----------

    // Rec.2020 linear to XYZ (D65), and XYZ to sRGB linear (D65). The product is what the pipeline
    // uses; both factors are written out because they are checkable and the product is not.
    private static readonly double[,] Rec2020ToXyz =
    {
        { 0.6369580, 0.1446169, 0.1688809 },
        { 0.2627002, 0.6779981, 0.0593017 },
        { 0.0000000, 0.0280727, 1.0609851 },
    };

    private static readonly double[,] XyzToSrgb =
    {
        { 3.2409699, -1.5373832, -0.4986108 },
        { -0.9692436, 1.8759675, 0.0415551 },
        { 0.0556301, -0.2039770, 1.0569715 },
    };

    private static readonly double[,] Rec2020ToSrgb = Multiply(XyzToSrgb, Rec2020ToXyz);

    /// <summary>Turns a linear Rec.2020 triple into linear sRGB. Values are not clamped.</summary>
    internal static (double R, double G, double B) Rec2020ToSrgbLinear(double r, double g, double b)
    {
        double[,] m = Rec2020ToSrgb;
        return (
            (m[0, 0] * r) + (m[0, 1] * g) + (m[0, 2] * b),
            (m[1, 0] * r) + (m[1, 1] * g) + (m[1, 2] * b),
            (m[2, 0] * r) + (m[2, 1] * g) + (m[2, 2] * b));
    }

    /// <summary>The combined matrix, for the report.</summary>
    internal static double[,] Rec2020ToSrgbMatrix => Rec2020ToSrgb;

    private static double[,] Multiply(double[,] a, double[,] b)
    {
        var result = new double[3, 3];

        for (var row = 0; row < 3; row++)
        {
            for (var column = 0; column < 3; column++)
            {
                double sum = 0;

                for (var k = 0; k < 3; k++)
                {
                    sum += a[row, k] * b[k, column];
                }

                result[row, column] = sum;
            }
        }

        return result;
    }

    // ---------- half floats ----------

    internal static double HalfToDouble(ushort bits) => (double)BitConverter.UInt16BitsToHalf(bits);

    internal static ushort DoubleToHalfBits(double value) => BitConverter.HalfToUInt16Bits((Half)value);

    // ---------- 8-bit output ----------

    /// <summary>
    /// The one rounding rule used to write every 8-bit sample in this spike: clamp to 0..1, scale to
    /// 255, round half away from zero. No dithering is applied anywhere, which is what makes the
    /// differing-pixel counts in the fidelity tables comparable between pipelines.
    /// </summary>
    internal static byte ToByte(double linear)
    {
        double encoded = LinearToSrgb(Math.Clamp(linear, 0.0, 1.0));
        double scaled = Math.Clamp(encoded, 0.0, 1.0) * 255.0;
        return (byte)Math.Round(scaled, MidpointRounding.AwayFromZero);
    }
}
