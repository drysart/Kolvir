using SkiaSharp;

namespace Kolvir.Feature.Svg;

/// <summary>
/// A still SVG timeline that records a picture for each requested foreground color and pixel size.
/// </summary>
/// <remarks>
/// <para>
/// The encoded document is kept so a later frame request can resolve <c>currentColor</c> or a
/// target render size without parsing the document again; the parse cache is keyed by color as
/// well. Each recording is owned by this source and disposed with it.
/// </para>
/// <para>
/// Draw requests are per caller, so two <see cref="Image"/> controls showing one
/// <see cref="ImageData"/> can ask for different colors or sizes without mutating shared state.
/// </para>
/// </remarks>
internal sealed class SvgImageDataSource : IImageDataSource
{
    private static readonly SKSamplingOptions Sampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    private readonly byte[] _content;
    private readonly SKColor? _defaultColor;
    private readonly SKSize _naturalSize;
    private readonly object _gate = new();
    private readonly Dictionary<FrameKey, SKPicture> _frames = [];
    private bool _disposed;

    /// <summary>Wraps a loaded SVG document as an <see cref="IImageDataSource"/>.</summary>
    /// <param name="content">The document bytes, which are retained for later renders.</param>
    /// <param name="defaultColor">What <c>currentColor</c> resolves to when a caller supplies none.</param>
    internal SvgImageDataSource(byte[] content, SKColor? defaultColor)
    {
        ArgumentNullException.ThrowIfNull(content);

        _content = content;
        _defaultColor = defaultColor;

        SKPicture initial = CreateFrame(defaultColor, size: null);
        _naturalSize = new SKSize(initial.CullRect.Width, initial.CullRect.Height);
        _frames.Add(new FrameKey(defaultColor, null), initial);
    }

    /// <inheritdoc/>
    public TimeSpan Duration => TimeSpan.Zero;

    /// <inheritdoc/>
    public SKSize NaturalSize => _naturalSize;

    /// <inheritdoc/>
    public bool Loops => false;

    /// <inheritdoc/>
    public bool SupportsRenderSize => true;

    /// <inheritdoc/>
    public SKPicture FrameAt(TimeSpan position, RenderImageFrameArgs args = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, nameof(SvgImageDataSource));

            if (args.RenderSize is { } size && (size.Width <= 0f || size.Height <= 0f))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(args),
                    "RenderSize must have positive width and height.");
            }

            SKColor? color = args.ForeColor ?? _defaultColor;
            var key = new FrameKey(color, args.RenderSize);

            if (!_frames.TryGetValue(key, out SKPicture? picture))
            {
                picture = CreateFrame(color, args.RenderSize);
                _frames.Add(key, picture);
            }

            return picture;
        }
    }

    /// <inheritdoc/>
    public TimeSpan? TimeUntilNextFrame(TimeSpan position) => null;

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            foreach (SKPicture picture in _frames.Values)
            {
                picture.Dispose();
            }

            _frames.Clear();
        }
    }

    private SKPicture CreateFrame(SKColor? color, SKSize? size)
    {
        SvgCacheEntry entry = SvgCache.Get(_content, color);
        SKPicture vector = entry.Record();

        if (size is not { } target)
        {
            return vector;
        }

        SKRect bounds = vector.CullRect;
        if (bounds.Width <= 0f || bounds.Height <= 0f)
        {
            return vector;
        }

        int pixelWidth = Math.Max(1, (int)MathF.Ceiling(target.Width));
        int pixelHeight = Math.Max(1, (int)MathF.Ceiling(target.Height));

        using (vector)
        {
            using var bitmap = new SKBitmap(pixelWidth, pixelHeight);
            bitmap.Erase(SKColors.Transparent);

            float scaleX = pixelWidth / bounds.Width;
            float scaleY = pixelHeight / bounds.Height;

            using (var canvas = new SKCanvas(bitmap))
            {
                canvas.Scale(scaleX, scaleY);
                canvas.Translate(-bounds.Left, -bounds.Top);
                canvas.DrawPicture(vector);
                canvas.Flush();
            }

            using var image = SKImage.FromBitmap(bitmap);
            using var paint = new SKPaint { IsAntialias = true };
            using var recorder = new SKPictureRecorder();
            SKCanvas recording = recorder.BeginRecording(bounds);
            recording.Translate(bounds.Left, bounds.Top);
            recording.Scale(1f / scaleX, 1f / scaleY);
            recording.DrawImage(image, 0f, 0f, Sampling, paint);

            return recorder.EndRecording();
        }
    }

    private readonly record struct FrameKey(SKColor? Color, SKSize? Size);
}
