using SkiaSharp;

namespace Kolvir;

/// <summary>
/// A display-resolution copy of another source's timeline: every frame scaled once into its own
/// pixels, with the original's timing and coordinate space preserved.
/// </summary>
/// <remarks>
/// <para>
/// The frames are rasterised copies, not references to the originals: the source they were built
/// from can be disposed immediately and the full-resolution pixels are free to go. Each proxy
/// picture keeps the source frame's <see cref="SKPicture.CullRect"/> and draws the scaled bitmap
/// back into that coordinate space, so the <see cref="Image"/> control's existing destination
/// transform lays it out identically to the full-resolution frame - including an animation whose
/// frames differ in bounds.
/// </para>
/// </remarks>
internal sealed class ProxyImageDataSource : IImageDataSource, IImageDataSourceMemory
{
    private const int MaxFrames = 100_000;

    private static readonly SKSamplingOptions Sampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    private readonly SKPicture[] _frames;
    private readonly TimeSpan[] _starts;
    private readonly TimeSpan _duration;
    private readonly SKSize _naturalSize;
    private readonly SKSize _pixelSize;
    private readonly bool _loops;
    private bool _disposed;

    private ProxyImageDataSource(
        SKPicture[] frames,
        TimeSpan[] starts,
        TimeSpan duration,
        SKSize naturalSize,
        SKSize pixelSize,
        bool loops)
    {
        _frames = frames;
        _starts = starts;
        _duration = duration;
        _naturalSize = naturalSize;
        _pixelSize = pixelSize;
        _loops = loops;
    }

    /// <summary>Builds a display-resolution copy of <paramref name="source"/> no larger than
    /// <paramref name="targetPixelSize"/>, keeping its aspect ratio.</summary>
    /// <param name="source">The timeline to copy frames from.</param>
    /// <param name="naturalSize">The source's logical size.</param>
    /// <param name="targetPixelSize">The largest pixel size the copy may occupy.</param>
    /// <param name="args">The per-call rendering options, including the foreground color.</param>
    internal static ProxyImageDataSource Build(
        IImageDataSource source,
        SKSize naturalSize,
        SKSize targetPixelSize,
        RenderImageFrameArgs args = default)
    {
        float scale = ScaleFor(naturalSize, targetPixelSize);
        SKSize pixelSize = new(
            MathF.Max(1f, MathF.Ceiling(naturalSize.Width * scale)),
            MathF.Max(1f, MathF.Ceiling(naturalSize.Height * scale)));

        bool direct = source.SupportsRenderSize;
        RenderImageFrameArgs frameArgs = direct
            ? args with { RenderSize = pixelSize }
            : args;

        SKPicture Render(TimeSpan at)
        {
            SKPicture frame = source.FrameAt(at, frameArgs);
            return direct ? CopyFrame(frame) : ScaleFrame(frame, scale);
        }

        var frames = new List<SKPicture>();
        var starts = new List<TimeSpan>();
        TimeSpan duration = source.Duration;

        if (duration <= TimeSpan.Zero)
        {
            frames.Add(Render(TimeSpan.Zero));
            starts.Add(TimeSpan.Zero);
        }
        else
        {
            TimeSpan position = TimeSpan.Zero;

            for (int count = 0; count < MaxFrames; count++)
            {
                frames.Add(Render(position));
                starts.Add(position);

                if (source.TimeUntilNextFrame(position) is not { } wait || wait <= TimeSpan.Zero)
                {
                    break;
                }

                TimeSpan next = position + wait;
                if (next >= duration)
                {
                    break;
                }

                position = next;
            }

            if (frames.Count == MaxFrames)
            {
                foreach (SKPicture frame in frames)
                {
                    frame.Dispose();
                }

                throw new InvalidOperationException(
                    $"The image's timeline did not finish within {MaxFrames} frames.");
            }
        }

        return new ProxyImageDataSource(
            [.. frames],
            [.. starts],
            duration,
            naturalSize,
            pixelSize,
            source.Loops);
    }

    private static float ScaleFor(SKSize naturalSize, SKSize targetPixelSize)
    {
        if (naturalSize.Width <= 0f || naturalSize.Height <= 0f)
        {
            return 1f;
        }

        float scale = MathF.Min(
            targetPixelSize.Width / naturalSize.Width,
            targetPixelSize.Height / naturalSize.Height);

        return Math.Clamp(scale, 0f, 1f);
    }

    private static SKPicture CopyFrame(SKPicture frame)
    {
        using var recorder = new SKPictureRecorder();
        SKRect bounds = frame.CullRect;
        SKCanvas canvas = recorder.BeginRecording(bounds);
        canvas.DrawPicture(frame);
        return recorder.EndRecording();
    }

    private static SKPicture ScaleFrame(SKPicture frame, float scale)
    {
        SKRect bounds = frame.CullRect;
        if (bounds.Width <= 0f || bounds.Height <= 0f)
        {
            // A degenerate frame has nothing to rasterise; keep an empty picture with the same bounds.
            using var empty = new SKPictureRecorder();
            _ = empty.BeginRecording(bounds);
            return empty.EndRecording();
        }

        int width = Math.Max(1, (int)MathF.Ceiling(bounds.Width * scale));
        int height = Math.Max(1, (int)MathF.Ceiling(bounds.Height * scale));

        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.Transparent);

        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Scale(scale, scale);
            canvas.Translate(-bounds.Left, -bounds.Top);
            canvas.DrawPicture(frame);
            canvas.Flush();
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var recorder = new SKPictureRecorder();
        SKCanvas recording = recorder.BeginRecording(bounds);
        recording.Translate(bounds.Left, bounds.Top);
        recording.Scale(1f / scale, 1f / scale);

        using var paint = new SKPaint { IsAntialias = true };
        recording.DrawImage(image, 0f, 0f, Sampling, paint);

        return recorder.EndRecording();
    }

    /// <inheritdoc/>
    public TimeSpan Duration => _duration;

    /// <inheritdoc/>
    public SKSize NaturalSize => _naturalSize;

    /// <inheritdoc/>
    public bool Loops => _loops;

    /// <inheritdoc/>
    public SKPicture FrameAt(TimeSpan position, RenderImageFrameArgs args = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _frames[_frames.Length == 1 ? 0 : IndexAt(position)];
    }

    /// <inheritdoc/>
    public TimeSpan? TimeUntilNextFrame(TimeSpan position)
    {
        if (_disposed || _duration <= TimeSpan.Zero || _frames.Length == 1)
        {
            return null;
        }

        int index = IndexAt(position);
        TimeSpan boundary = index + 1 < _starts.Length ? _starts[index + 1] : _duration;
        TimeSpan wait = boundary - position;
        return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
    }

    /// <inheritdoc/>
    public long DecodedByteSize =>
        _frames.Length
        * (long)Math.Ceiling(Math.Max(0f, _pixelSize.Width))
        * (long)Math.Ceiling(Math.Max(0f, _pixelSize.Height))
        * 4L;

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        foreach (SKPicture frame in _frames)
        {
            frame.Dispose();
        }
    }

    private int IndexAt(TimeSpan position)
    {
        int index = 0;
        while (index + 1 < _starts.Length && _starts[index + 1] <= position)
        {
            index++;
        }

        return index;
    }
}
