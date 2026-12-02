namespace Kolvir;

/// <summary>
/// The sRGB transfer function, extended past 1.0 instead of clamped there.
/// </summary>
/// <remarks>
/// <para>
/// The standard is defined on [0, 1]. The extended working surface stores values above white, and the
/// convention it stores them by is this: both branches of the curve keep their algebraic form above
/// 1.0, so the function stays smooth and invertible for any positive light. 2× SDR white is therefore
/// the encoded 1.3532 and encodes back to 2.0000 exactly. scRGB would instead be linear above white —
/// and linear throughout, which is the reason it is not the container.
/// </para>
/// <para>
/// A value of 0 decodes to 0 and 1 decodes to 1, and both round-trip within a float's precision, which
/// is what lets the present conversion be the identity where the tone map is.
/// </para>
/// </remarks>
public static class Srgb
{
    private const double DecodeBreak = 0.04045;
    private const double EncodeBreak = 0.0031308;

    /// <summary>Decodes an sRGB-encoded value to linear light, where 1 is SDR white.</summary>
    /// <param name="encoded">The stored value, unclamped above 1.</param>
    public static double Decode(double encoded) =>
        encoded <= DecodeBreak
            ? encoded / 12.92
            : Math.Pow((encoded + 0.055) / 1.055, 2.4);

    /// <summary>Encodes linear light, where 1 is SDR white, as an sRGB-encoded value.</summary>
    /// <param name="light">Linear light, unclamped above 1.</param>
    public static double Encode(double light) =>
        light <= EncodeBreak
            ? light * 12.92
            : (1.055 * Math.Pow(light, 1.0 / 2.4)) - 0.055;
}
