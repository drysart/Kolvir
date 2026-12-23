namespace Kolvir;

/// <summary>
/// What an <see cref="ImageData"/> currently holds in memory.
/// </summary>
/// <remarks>
/// Residency is about the logical image, not about any display proxy a control may hold beside it: a
/// control showing a downscaled copy is tracked by its own lease, while the image itself is
/// <see cref="Decoded"/>, <see cref="Encoded"/> or <see cref="Detached"/>. A one-shot image - one
/// with no way to obtain its pixels again - stays <see cref="Decoded"/> for as long as it is alive
/// and is never trimmed.
/// </remarks>
public enum ImageResidency
{
    /// <summary>Decoded, full-resolution frames are resident and can be drawn.</summary>
    Decoded,

    /// <summary>
    /// The original compressed bytes are retained, but the decoded frames have been dropped. The
    /// pixels can be decoded again on demand without any external source.
    /// </summary>
    Encoded,

    /// <summary>
    /// Neither decoded frames nor encoded bytes are resident. Only the image's metadata and its
    /// recipe for obtaining the pixels again are kept.
    /// </summary>
    Detached,
}
