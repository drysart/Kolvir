using SkiaSharp;

namespace Kolvir;

/// <summary>
/// A pinned materialisation of an <see cref="ImageData"/>: frames decoded at a particular
/// resolution, held alive for as long as the lease exists.
/// </summary>
/// <remarks>
/// <para>
/// A lease is what lets a consumer - normally an <see cref="Image"/> control, or an application
/// doing a copy/export - use pixels without owning the logical image. While a full-resolution lease
/// is held, <see cref="ImageData.ReleaseDecodedPixels"/> refuses to drop the pixels, so the frames
/// cannot vanish underneath the consumer. A display-size lease pins a downscaled materialisation
/// instead; when the last lease on one is disposed its pixels are dropped immediately. Disposing
/// any lease drops that pin.
/// </para>
/// <para>
/// Disposing the lease twice is a no-op. A lease whose image has been disposed reports no frames
/// rather than throwing, matching <see cref="ImageData.GetCurrentFrame"/>.
/// </para>
/// </remarks>
public sealed class ImageResolutionLease : IDisposable
{
    private readonly IImageDataSource? _source;
    private readonly ImageMaterialization? _materialization;
    private readonly bool _isFullResolution;
    private ImageData? _owner;
    private bool _disposed;

    internal ImageResolutionLease(ImageData owner, IImageDataSource source, SKSize pixelSize, bool isFullResolution)
    {
        _owner = owner;
        _source = source;
        PixelSize = pixelSize;
        _isFullResolution = isFullResolution;
    }

    internal ImageResolutionLease(ImageData owner, ImageMaterialization materialization)
    {
        _owner = owner;
        _materialization = materialization;
        PixelSize = materialization.PixelSize;
        _isFullResolution = false;
    }

    /// <summary>The resolution these frames were decoded at, in pixels.</summary>
    public SKSize PixelSize { get; }

    /// <summary>True when these frames are the image's full-resolution materialisation.</summary>
    public bool IsFullResolution => _isFullResolution;

    /// <summary>The frame at a logical position within one pass, or null when this lease is no
    /// longer usable.</summary>
    /// <param name="position">The position within one pass, as <see cref="ImageData.Position"/>.</param>
    /// <param name="args">Per-call rendering options.</param>
    public SKPicture? FrameAt(TimeSpan position, RenderImageFrameArgs args = default)
    {
        if (_disposed || _owner is null || _owner.IsDisposed)
        {
            return null;
        }

        return _materialization is { } materialization
            ? materialization.FrameAt(position, args)
            : _source?.FrameAt(position, args);
    }

    /// <summary>How long until the picture changes at a position, or null when nothing will change
    /// or the lease is no longer usable.</summary>
    /// <param name="position">The position to ask about.</param>
    public TimeSpan? TimeUntilNextFrame(TimeSpan position)
    {
        if (_disposed || _owner is null || _owner.IsDisposed)
        {
            return null;
        }

        return _materialization is { } materialization
            ? materialization.TimeUntilNextFrame(position)
            : _source?.TimeUntilNextFrame(position);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        ImageData? owner = _owner;
        _owner = null;

        if (_materialization is { } materialization)
        {
            owner?.ReleaseDisplayLease(materialization);
        }
        else
        {
            owner?.ReleaseLease(_isFullResolution);
        }
    }
}