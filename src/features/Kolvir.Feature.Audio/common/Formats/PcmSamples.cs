namespace Kolvir.Feature.Audio;

/// <summary>
/// The one place a stored sample becomes the float the graph renders: scaling, sign extension and the
/// float pass-through every decoder in this package shares.
/// </summary>
/// <remarks>
/// It lives here rather than in either provider because the WAV reader and the raw capture reader ask
/// exactly the same question of the same byte widths, and two copies of a sign extension are two
/// copies that can disagree.
/// </remarks>
internal static class PcmSamples
{
    /// <summary>The number of bytes one sample of <paramref name="encoding"/> occupies.</summary>
    public static int BytesPerSample(RawPcmEncoding encoding) => encoding switch
    {
        RawPcmEncoding.Int8 => 1,
        RawPcmEncoding.Int16 => 2,
        RawPcmEncoding.Int24 => 3,
        RawPcmEncoding.Float32 => 4,
        _ => 4,
    };

    /// <summary>Converts a stored sample of <paramref name="encoding"/> to its float value.</summary>
    public static float Read(ReadOnlySpan<byte> source, RawPcmEncoding encoding) => encoding switch
    {
        RawPcmEncoding.Float32 => FromFloat(source),
        RawPcmEncoding.Int8 => FromInteger(source, 8),
        RawPcmEncoding.Int16 => FromInteger(source, 16),
        RawPcmEncoding.Int24 => FromInteger(source, 24),
        _ => FromInteger(source, 32),
    };

    /// <summary>Converts an integer sample of 8, 16, 24 or 32 bits to a float in [-1, 1].</summary>
    /// <param name="source">The sample's bytes, little-endian.</param>
    /// <param name="bitsPerSample">The width, which is what decides the scale and the sign convention.</param>
    public static float FromInteger(ReadOnlySpan<byte> source, int bitsPerSample) => bitsPerSample switch
    {
        // 8-bit PCM is unsigned, with 128 as silence, and every other width is signed.
        8 => (source[0] - 128) / 128f,
        16 => System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(source) / 32768f,
        24 => SignExtend24(source) / 8388608f,
        _ => System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(source) / 2147483648f,
    };

    /// <summary>Reads a 32-bit float sample, which is already in the graph's own format.</summary>
    /// <param name="source">The sample's four little-endian bytes.</param>
    /// <remarks>
    /// A non-finite sample becomes silence: it would otherwise poison every value it is mixed with,
    /// and a NaN in a file is a mistake rather than a very quiet or very loud sound.
    /// </remarks>
    public static float FromFloat(ReadOnlySpan<byte> source)
    {
        var value = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(source);

        return float.IsFinite(value) ? value : 0f;
    }

    /// <summary>The 24-bit sample as a signed 32-bit value, sign bit and all.</summary>
    private static int SignExtend24(ReadOnlySpan<byte> source)
    {
        int value = source[0] | (source[1] << 8) | (source[2] << 16);

        return (value & 0x800000) == 0 ? value : value | unchecked((int)0xFF000000);
    }
}
