using SkiaSharp;

namespace Kolvir;

/// <summary>
/// Per-call rendering options for a frame obtained from an <see cref="ImageData"/> or an
/// <see cref="ImageResolutionLease"/>.
/// </summary>
/// <remarks>
/// <para>
/// The control passes these on every frame instead of mutating shared <see cref="ImageData"/>, so
/// two controls showing one image can ask for different foreground colours or sizes. A source that
/// does not have a use for a value ignores it.
/// </para>
/// </remarks>
public readonly record struct RenderImageFrameArgs
{
    /// <summary>
    /// What <c>currentColor</c> resolves to for a source that supports recolouring, or null for the
    /// source's own default.
    /// </summary>
    public SKColor? ForeColor { get; init; }

    /// <summary>
    /// The target size in physical pixels for a source that can render directly at a requested
    /// size, or null for the source's natural resolution.
    /// </summary>
    /// <remarks>
    /// The returned picture keeps its logical bounds; a source that honours this renders its
    /// content into a recording that draws at those bounds at the requested pixel density.
    /// </remarks>
    public SKSize? RenderSize { get; init; }
}
