namespace Kolvir;

/// <summary>
/// Per-load options that decide whether an image loaded from bytes or a stream can be obtained
/// again after its pixels are released.
/// </summary>
/// <remarks>
/// The default - an empty <see cref="ImageLoadOptions"/> - keeps today's contract: a byte or stream
/// load is self-contained and one-shot. A path load is reloadable from its path without asking, and
/// an asset-loader load is reloadable from its URI. This type is how the other loads opt in.
/// </remarks>
public sealed class ImageLoadOptions
{
    /// <summary>
    /// True to keep a copy of the encoded bytes in memory as the <see cref="ImageResidency.Encoded"/>
    /// level, so the pixels can be decoded again after being released. False by default: streams and
    /// byte arrays are not retained.
    /// </summary>
    public bool RetainEncodedData { get; init; }

    /// <summary>
    /// A caller-supplied recipe for obtaining the image again, or null. When set, the image is
    /// reloadable even without retained bytes; when both are set, retained bytes are the fast level
    /// and this recipe is the fallback after they are released.
    /// </summary>
    public IImageDataRetriever? Retriever { get; init; }
}
