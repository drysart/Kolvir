using SkiaSharp;

namespace Kolvir;

/// <summary>
/// One decoded rendering of an <see cref="ImageData"/> at a particular pixel size: shared by all
/// the leases that hold it and disposed when the last one lets go.
/// </summary>
internal sealed class ImageMaterialization : IDisposable
{
    private readonly IImageDataSource _source;
    private int _pins;
    private bool _disposed;

    internal ImageMaterialization(IImageDataSource source, SKSize pixelSize, SKColor? foreColor = null)
    {
        _source = source;
        PixelSize = pixelSize;
        ForeColor = foreColor;
    }

    internal SKSize PixelSize { get; }

    internal SKColor? ForeColor { get; }

    internal int Pins => _pins;

    internal void Pin()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _pins++;
    }

    /// <summary>Drops one pin; true when this was the last one.</summary>
    internal bool Unpin()
    {
        if (_pins > 0)
        {
            _pins--;
        }

        return _pins == 0;
    }

    internal SKPicture? FrameAt(TimeSpan position, RenderImageFrameArgs args = default) =>
        _disposed ? null : _source.FrameAt(position, args);

    internal TimeSpan? TimeUntilNextFrame(TimeSpan position) =>
        _disposed ? null : _source.TimeUntilNextFrame(position);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _source.Dispose();
    }
}
