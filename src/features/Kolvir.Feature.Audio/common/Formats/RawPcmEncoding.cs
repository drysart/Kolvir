namespace Kolvir.Feature.Audio;

/// <summary>
/// How a raw capture's samples are stored, which nothing in the bytes says.
/// </summary>
/// <remarks>
/// Every member is little-endian, which is what a capture on all three platforms is. <see cref="Int8"/>
/// is unsigned with 128 as silence, exactly as inside a WAV file, and every other width is signed.
/// </remarks>
public enum RawPcmEncoding
{
    /// <summary>Unsigned 8-bit samples, with 128 as silence.</summary>
    Int8,

    /// <summary>Signed 16-bit little-endian samples.</summary>
    Int16,

    /// <summary>Signed 24-bit little-endian samples.</summary>
    Int24,

    /// <summary>Signed 32-bit little-endian samples.</summary>
    Int32,

    /// <summary>32-bit little-endian IEEE floating point samples.</summary>
    Float32,
}
