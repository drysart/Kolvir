using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// Passing per-call rendering options through <see cref="ImageData"/> and its leases, and keeping
/// display materialisations distinct for controls sharing one image with different colors.
/// </summary>
[TestClass]
[TestCategory("Core")]
public sealed class ImageFrameArgsTests
{
    [TestMethod]
    public async Task FrameArgsReachTheSourceThroughTheImageAndAFullLease()
    {
        var source = new ColourFrameSource();
        using var data = new ImageData(source);
        var args = new RenderImageFrameArgs
        {
            ForeColor = new SKColor(0x33, 0x99, 0x33),
            RenderSize = new SKSize(40f, 30f),
        };

        Assert.IsNotNull(data.GetCurrentFrame(args));
        Assert.AreEqual(args, source.Requests[^1], "the image forwards every option to the source");

        using ImageResolutionLease lease = await data.AcquireFullResolutionAsync();
        Assert.IsNotNull(lease.FrameAt(TimeSpan.Zero, args));
        Assert.AreEqual(args, source.Requests[^1], "and so does a full-resolution lease");
    }

    [TestMethod]
    public async Task DisplayMaterialisationsAreKeyedByForeColorAndReceiveTheResolvedSize()
    {
        var green = new SKColor(0x33, 0x99, 0x33);
        var purple = new SKColor(0x99, 0x33, 0x99);
        var source = new ColourFrameSource();
        using var data = new ImageData(source);

        using (ImageResolutionLease greenLease = await data.AcquireDisplayAsync(
            new SKSize(20f, 20f),
            isVisible: true,
            new RenderImageFrameArgs { ForeColor = green }))
        using (ImageResolutionLease purpleLease = await data.AcquireDisplayAsync(
            new SKSize(20f, 20f),
            isVisible: true,
            new RenderImageFrameArgs { ForeColor = purple }))
        {
            Assert.AreEqual(2, data.DisplayMaterializationCount, "two colors need two materialisations");
            Assert.AreEqual(green, PixelOf(greenLease.FrameAt(TimeSpan.Zero)!), "the green copy keeps its color");
            Assert.AreEqual(purple, PixelOf(purpleLease.FrameAt(TimeSpan.Zero)!), "the purple copy keeps its color");

            Assert.IsTrue(
                source.Requests.TrueForAll(r => r.RenderSize == new SKSize(20f, 20f)),
                "a source that supports render size receives the requested pixel size");
        }

        Assert.AreEqual(0, data.DisplayMaterializationCount, "both are dropped with their leases");
    }

    private static SKColor PixelOf(SKPicture picture)
    {
        using var bitmap = new SKBitmap(100, 100);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.DrawPicture(picture);
            canvas.Flush();
        }

        return bitmap.GetPixel(50, 50);
    }

    private sealed class ColourFrameSource : IImageDataSource
    {
        private readonly List<SKPicture> _pictures = [];
        private readonly object _gate = new();
        private bool _disposed;

        internal List<RenderImageFrameArgs> Requests { get; } = [];

        public TimeSpan Duration => TimeSpan.Zero;

        public SKSize NaturalSize => new(100f, 100f);

        public bool Loops => false;

        public bool SupportsRenderSize => true;

        public SKPicture FrameAt(TimeSpan position, RenderImageFrameArgs args = default)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                Requests.Add(args);

                using var recorder = new SKPictureRecorder();
                SKCanvas canvas = recorder.BeginRecording(new SKRect(0f, 0f, 100f, 100f));
                canvas.Clear(args.ForeColor ?? SKColors.Black);

                SKPicture picture = recorder.EndRecording();
                _pictures.Add(picture);
                return picture;
            }
        }

        public TimeSpan? TimeUntilNextFrame(TimeSpan position) => null;

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;

                foreach (SKPicture picture in _pictures)
                {
                    picture.Dispose();
                }

                _pictures.Clear();
            }
        }
    }
}
