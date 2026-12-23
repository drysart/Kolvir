using SkiaSharp;

namespace Kolvir;

/// <summary>Why an image's pixels are being obtained again.</summary>
public enum ImageRetrievalReason
{
    /// <summary>The pixels are needed to draw the image at a display size.</summary>
    Display,

    /// <summary>The full-resolution pixels are needed - for a copy operation, an export, or a
    /// viewer that will zoom in.</summary>
    FullResolution,

    /// <summary>The pixels are being obtained ahead of being shown.</summary>
    Prefetch,
}

/// <summary>
/// What a <see cref="IImageDataRetriever"/> is asked for: the size the caller needs and a hint
/// about whether the image is currently on screen.
/// </summary>
/// <remarks>
/// The context is advisory apart from the reproduced metadata contract: a retriever may ignore
/// <see cref="DesiredSize"/> and decode at full resolution, and the caller will still receive the
/// full-resolution materialisation. A retriever that can decode at <see cref="DesiredSize"/> should
/// do so, because that is what lets a thumbnail avoid ever allocating the full-resolution bitmap.
/// </remarks>
public sealed class ImageRetrievalContext
{
    /// <summary>
    /// True while the control asking for the pixels is on screen. A retriever that fetches over the
    /// network may use it to choose a priority or to skip a background prefetch.
    /// </summary>
    public bool IsVisible { get; init; }

    /// <summary>
    /// The largest pixel size the caller needs, or null for full resolution. A retriever that can
    /// decode at a size should decode no larger than this.
    /// </summary>
    public SKSize? DesiredSize { get; init; }

    /// <summary>Why the pixels are being obtained.</summary>
    public ImageRetrievalReason Reason { get; init; }
}
