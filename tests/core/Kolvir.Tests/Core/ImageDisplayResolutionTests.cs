using System.Diagnostics;
using Kolvir.Undo;
using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// Display-resolution materialisations: <see cref="ImageData.AcquireDisplayAsync"/>'s proxies and
/// the <see cref="Image.RenderResolution"/> choice that drives them.
/// </summary>
[TestClass]
[TestCategory("Core")]
public sealed class ImageDisplayResolutionTests : HeadlessTestBase
{
    private readonly TestClock _clock = new();

    [TestInitialize]
    public void InstallClock() => UndoClock.Current = _clock;

    [TestMethod]
    public async Task ADisplayAcquireOfADecodedImageBuildsAProxyWithoutPinningFullResolution()
    {
        string path = TempPng(100, 50);

        try
        {
            using var data = new ImageDataFactory().LoadFromPath(path);

            using (ImageResolutionLease display = await data.AcquireDisplayAsync(new SKSize(20f, 20f), isVisible: true))
            {
                Assert.IsFalse(display.IsFullResolution);
                Assert.AreEqual(new SKSize(20f, 10f), display.PixelSize, "the proxy keeps the aspect ratio");
                Assert.IsNotNull(display.FrameAt(TimeSpan.Zero));

                Assert.AreEqual(ImageResidency.Decoded, data.Residency, "the full pixels stay resident until asked to leave");
                Assert.IsTrue(data.ReleaseDecodedPixels(), "a display lease does not pin the full pixels");
                Assert.AreEqual(ImageResidency.Detached, data.Residency);
                Assert.IsNull(data.GetCurrentFrame());
                Assert.IsNotNull(display.FrameAt(TimeSpan.Zero), "the display copy survives the full release");
            }

            Assert.AreEqual(0, data.DisplayMaterializationCount, "the proxy is dropped with its last lease");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task TheDisplayProxyActuallyDrawsTheImage()
    {
        string path = TempPng(100, 50);

        try
        {
            using var data = new ImageDataFactory().LoadFromPath(path);
            using ImageResolutionLease display = await data.AcquireDisplayAsync(new SKSize(20f, 20f), isVisible: true);

            using var bitmap = new SKBitmap(100, 50);
            using (var canvas = new SKCanvas(bitmap))
            {
                canvas.DrawPicture(display.FrameAt(TimeSpan.Zero)!);
                canvas.Flush();
            }

            SKColor centre = bitmap.GetPixel(50, 25);
            Assert.IsTrue(centre.Red > 200 && centre.Green < 50 && centre.Blue < 50, $"expected red, got {centre}");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task ADisplayAcquireOfAnEncodedImageDoesNotMakeFullPixelsResident()
    {
        byte[] png = Png(100, 50);
        using var data = new ImageDataFactory().LoadFromBytes(
            png,
            options: null,
            new ImageLoadOptions { RetainEncodedData = true });

        Assert.IsTrue(data.ReleaseDecodedPixels());
        Assert.AreEqual(ImageResidency.Encoded, data.Residency);

        using (ImageResolutionLease display = await data.AcquireDisplayAsync(new SKSize(20f, 20f), isVisible: false))
        {
            Assert.IsFalse(display.IsFullResolution);
            Assert.AreEqual(new SKSize(20f, 10f), display.PixelSize);
            Assert.IsNotNull(display.FrameAt(TimeSpan.Zero));

            Assert.AreEqual(ImageResidency.Encoded, data.Residency, "building a proxy does not materialise full pixels");
            Assert.AreEqual(0, data.DecodedByteSize);
            Assert.IsNull(data.GetCurrentFrame());
        }

        Assert.AreEqual(0, data.DisplayMaterializationCount);

        using (ImageResolutionLease full = await data.AcquireFullResolutionAsync())
        {
            Assert.IsTrue(full.IsFullResolution);
            Assert.AreEqual(new SKSize(100f, 50f), full.PixelSize);
            Assert.AreEqual(ImageResidency.Decoded, data.Residency);
        }
    }

    [TestMethod]
    public async Task ADisplayAcquireOfADetachedPathImageRetrievesItWithoutKeepingFullPixels()
    {
        string path = TempPng(100, 50);

        try
        {
            using var data = new ImageDataFactory().LoadFromPath(path);
            Assert.IsTrue(data.ReleaseDecodedPixels());

            using (ImageResolutionLease display = await data.AcquireDisplayAsync(new SKSize(20f, 20f), isVisible: false))
            {
                Assert.AreEqual(new SKSize(20f, 10f), display.PixelSize);
                Assert.IsNotNull(display.FrameAt(TimeSpan.Zero));
                Assert.AreEqual(ImageResidency.Detached, data.Residency, "the path image stays detached");
                Assert.IsNull(data.GetCurrentFrame());
            }

            File.Delete(path);

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => data.AcquireDisplayAsync(new SKSize(30f, 30f), isVisible: false));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [TestMethod]
    public async Task ConcurrentDisplayAcquiresOfTheSameSizeShareOneBuild()
    {
        byte[] png = Png(100, 50);
        var factory = new ImageDataFactory();
        var gate = new TaskCompletionSource<ImageData>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retriever = new ScriptedRetriever(gate.Task);
        using var data = factory.LoadFromBytes(png, null, new ImageLoadOptions { Retriever = retriever });

        Assert.IsTrue(data.ReleaseDecodedPixels());

        Task<ImageResolutionLease> first = data.AcquireDisplayAsync(new SKSize(20f, 20f), isVisible: true);
        Task<ImageResolutionLease> second = data.AcquireDisplayAsync(new SKSize(20f, 20f), isVisible: true);

        Assert.AreEqual(1, retriever.Calls, "the two concurrent acquires share one retrieve");
        Assert.AreEqual(ImageRetrievalReason.Display, retriever.LastContext?.Reason);
        Assert.AreEqual(new SKSize(20f, 10f), retriever.LastContext?.DesiredSize);

        gate.SetResult(factory.LoadFromBytes(png));

        using (ImageResolutionLease a = await first)
        using (ImageResolutionLease b = await second)
        {
            Assert.AreEqual(new SKSize(20f, 10f), a.PixelSize);
            Assert.AreEqual(a.PixelSize, b.PixelSize);
            Assert.AreEqual(1, data.DisplayMaterializationCount, "one materialisation is shared by both leases");
            Assert.AreEqual(ImageResidency.Detached, data.Residency);
        }

        Assert.AreEqual(0, data.DisplayMaterializationCount, "and dropped when both leases are gone");
    }

    [TestMethod]
    public async Task ARequestAsLargeAsTheNaturalSizeReturnsTheFullMaterialisation()
    {
        string path = TempPng(100, 50);

        try
        {
            using var data = new ImageDataFactory().LoadFromPath(path);

            using (ImageResolutionLease lease = await data.AcquireDisplayAsync(new SKSize(500f, 500f), isVisible: true))
            {
                Assert.IsTrue(lease.IsFullResolution);
                Assert.AreEqual(new SKSize(100f, 50f), lease.PixelSize);
                Assert.IsFalse(data.ReleaseDecodedPixels(), "the full lease pins the pixels");
            }

            Assert.IsTrue(data.ReleaseDecodedPixels());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task AProxyKeepsAnAnimationsTimingAndFrames()
    {
        using var data = new ImageData(new TwoFrameSource(width: 20, delayMs: 250) { Loops = true });
        data.AttachRetriever(new ScriptedRetriever(
            Task.FromResult(new ImageData(new TwoFrameSource(width: 20, delayMs: 250) { Loops = true }))));
        Assert.IsTrue(data.ReleaseDecodedPixels());

        using (ImageResolutionLease display = await data.AcquireDisplayAsync(new SKSize(8f, 8f), isVisible: true))
        {
            Assert.AreEqual(new SKSize(8f, 8f), display.PixelSize);
            Assert.AreEqual(TimeSpan.FromMilliseconds(250), display.TimeUntilNextFrame(TimeSpan.Zero));
            Assert.AreEqual(TimeSpan.FromMilliseconds(200), display.TimeUntilNextFrame(TimeSpan.FromMilliseconds(300)));
            Assert.IsNotNull(display.FrameAt(TimeSpan.Zero));
            Assert.IsNotNull(display.FrameAt(TimeSpan.FromMilliseconds(300)));
        }
    }

    [TestMethod]
    public void ADisplaySizeControlReleasesReloadableFullPixelsAndStillPaints()
    {
        string path = TempPng(400, 400);

        try
        {
            using var data = new ImageDataFactory().LoadFromPath(path);
            var backend = new TestApplicationBackend();
            var image = new Image
            {
                Dock = DockStyle.Fill,
                Source = data,
                RenderResolution = ImageRenderResolution.DisplaySize,
            };

            using var scene = HeadlessScene.Create(backend, image, 64f, 64f);

            scene.RunWhileShown(() =>
            {
                scene.Paint();

                PumpUntil(
                    backend,
                    () => image.DisplayLease is not null && data.Residency != ImageResidency.Decoded,
                    "the control should build a display copy and release the full pixels");

                Assert.IsNotNull(image.DisplayLease);
                Assert.IsFalse(image.DisplayLease!.IsFullResolution);
                Assert.AreEqual(ImageResidency.Detached, data.Residency);
                Assert.AreEqual(0, data.DecodedByteSize);

                scene.Paint();

                SKColor centre = scene.PixelAt(32, 32);
                Assert.IsTrue(centre.Red > 200 && centre.Green < 50 && centre.Blue < 50, $"expected the red image from the proxy, got {centre}");

                Task<ImageResolutionLease> fullTask = image.AcquireFullResolutionAsync();
                PumpUntil(backend, () => fullTask.IsCompleted, "the full-resolution image should materialise");

                using (ImageResolutionLease full = fullTask.GetAwaiter().GetResult())
                {
                    Assert.IsTrue(full.IsFullResolution);
                    Assert.AreEqual(new SKSize(400f, 400f), full.PixelSize);
                    Assert.AreEqual(ImageResidency.Decoded, data.Residency);
                    Assert.IsNotNull(full.FrameAt(TimeSpan.Zero), "the full-resolution image is still available");
                }

                Assert.IsTrue(data.ReleaseDecodedPixels(), "the full pixels can be released again after the lease is gone");
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void ADisplaySizeControlNeverTrimsAOneShotSource()
    {
        using var data = new ImageDataFactory().LoadFromBytes(Png(400, 400));
        var backend = new TestApplicationBackend();
        var image = new Image
        {
            Dock = DockStyle.Fill,
            Source = data,
            RenderResolution = ImageRenderResolution.DisplaySize,
        };

        using var scene = HeadlessScene.Create(backend, image, 64f, 64f);

        scene.RunWhileShown(() =>
        {
            scene.Paint();
            PumpUntil(backend, () => image.DisplayLease is not null, "the control should build a display copy");

            Assert.IsFalse(image.DisplayLease!.IsFullResolution);
            Assert.IsFalse(data.CanReload);
            Assert.AreEqual(ImageResidency.Decoded, data.Residency, "a one-shot image is never trimmed");
            Assert.IsFalse(data.ReleaseDecodedPixels());

            scene.Paint();
            SKColor centre = scene.PixelAt(32, 32);
            Assert.IsTrue(centre.Red > 200 && centre.Green < 50 && centre.Blue < 50, $"expected the red image, got {centre}");
        });
    }

    [TestMethod]
    public void ResizingPastTheProxyRebuildsAtTheNewSize()
    {
        string path = TempPng(400, 400);

        try
        {
            using var data = new ImageDataFactory().LoadFromPath(path);
            var backend = new TestApplicationBackend();
            var image = new Image
            {
                Dock = DockStyle.Fill,
                Source = data,
                RenderResolution = ImageRenderResolution.DisplaySize,
            };

            using var scene = HeadlessScene.Create(backend, image, 64f, 64f);

            scene.RunWhileShown(() =>
            {
                scene.Paint();
                PumpUntil(
                    backend,
                    () => image.DisplayLease is not null && data.Residency != ImageResidency.Decoded,
                    "the first display copy should be ready");

                SKSize firstSize = image.DisplayLease!.PixelSize;
                Assert.AreEqual(new SKSize(80f, 80f), firstSize, "64 px plus a quarter of headroom");

                scene.Resize(128f, 128f);

                PumpUntil(
                    backend,
                    () => image.DisplayLease is not null && image.DisplayLease.PixelSize.Width >= 160f,
                    "growing the control should rebuild the display copy");

                Assert.AreEqual(new SKSize(160f, 160f), image.DisplayLease!.PixelSize, "128 px plus a quarter of headroom");
                Assert.AreEqual(ImageResidency.Detached, data.Residency, "rebuilding the proxy did not keep full pixels");
                Assert.AreEqual(0, data.DecodedByteSize);
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void SwitchingBackToFullRestoresTheFullResolutionPixels()
    {
        string path = TempPng(400, 400);

        try
        {
            using var data = new ImageDataFactory().LoadFromPath(path);
            var backend = new TestApplicationBackend();
            var image = new Image
            {
                Dock = DockStyle.Fill,
                Source = data,
                RenderResolution = ImageRenderResolution.DisplaySize,
            };

            using var scene = HeadlessScene.Create(backend, image, 64f, 64f);

            scene.RunWhileShown(() =>
            {
                scene.Paint();
                PumpUntil(
                    backend,
                    () => image.DisplayLease is not null && data.Residency != ImageResidency.Decoded,
                    "the display copy should have replaced the full pixels");

                image.RenderResolution = ImageRenderResolution.Full;

                PumpUntil(backend, () => data.Residency == ImageResidency.Decoded, "switching to Full should materialise the full pixels");
                Assert.IsNull(image.DisplayLease, "and drop the display copy");
                scene.Paint();
                SKColor centre = scene.PixelAt(32, 32);
                Assert.IsTrue(centre.Red > 200 && centre.Green < 50 && centre.Blue < 50, $"expected the red image, got {centre}");
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void MaximumRenderSizeCapsTheDisplayCopy()
    {
        string path = TempPng(400, 400);

        try
        {
            using var data = new ImageDataFactory().LoadFromPath(path);
            var backend = new TestApplicationBackend();
            var image = new Image
            {
                Dock = DockStyle.Fill,
                Source = data,
                RenderResolution = ImageRenderResolution.DisplaySize,
                MaximumRenderSize = new SKSize(64f, 64f),
            };

            using var scene = HeadlessScene.Create(backend, image, 256f, 256f);

            scene.RunWhileShown(() =>
            {
                scene.Paint();
                PumpUntil(backend, () => image.DisplayLease is not null, "the display copy should be ready");

                Assert.AreEqual(new SKSize(80f, 80f), image.DisplayLease!.PixelSize, "capped at 64 px plus headroom, not the control's 256 px");
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void PumpUntil(TestApplicationBackend backend, Func<bool> condition, string because, int timeoutMs = 5000)
    {
        var watch = Stopwatch.StartNew(); // wall-clock-exempt: polling an asynchronous display-copy build

        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs)
            {
                Assert.Fail($"Timed out waiting: {because}");
            }

            backend.Drain();
            Thread.Sleep(1); // wall-clock-exempt: polling an asynchronous display-copy build
        }

        backend.Drain();
    }

    private static string TempPng(int width, int height)
    {
        string path = Path.Combine(Path.GetTempPath(), $"kolvir-display-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, Png(width, height));
        return path;
    }

    private static byte[] Png(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.Red);
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static SKPicture Picture(int width, SKColor color)
    {
        using var recorder = new SKPictureRecorder();
        var canvas = recorder.BeginRecording(new SKRect(0f, 0f, width, width));
        using var paint = new SKPaint { Color = color };
        canvas.DrawRect(0f, 0f, width, width, paint);
        return recorder.EndRecording();
    }

    private sealed class ScriptedRetriever(Task<ImageData> result) : IImageDataRetriever
    {
        private int _calls;

        internal int Calls => _calls;

        internal ImageRetrievalContext? LastContext { get; private set; }

        public bool CanRetrieve => true;

        public ValueTask<ImageData> RetrieveAsync(ImageRetrievalContext context, CancellationToken cancellationToken)
        {
            _calls++;
            LastContext = context;
            return new ValueTask<ImageData>(result);
        }
    }

    private sealed class TwoFrameSource : IImageDataSource
    {
        private readonly SKPicture[] _frames;
        private readonly TimeSpan _duration;

        internal TwoFrameSource(int width, int delayMs)
        {
            _frames = [Picture(width, SKColors.Red), Picture(width, SKColors.Blue)];
            _duration = TimeSpan.FromMilliseconds(delayMs * 2);
        }

        public TimeSpan Duration => _duration;

        public SKSize NaturalSize => new(_frames[0].CullRect.Width, _frames[0].CullRect.Height);

        public bool Loops { get; init; }

        public SKPicture FrameAt(TimeSpan position, RenderImageFrameArgs args = default) =>
            position.Ticks < _duration.Ticks / 2 ? _frames[0] : _frames[1];

        public TimeSpan? TimeUntilNextFrame(TimeSpan position)
        {
            TimeSpan half = TimeSpan.FromTicks(_duration.Ticks / 2);
            return position < half ? half - position : _duration - position;
        }

        public void Dispose()
        {
            foreach (SKPicture frame in _frames)
            {
                frame.Dispose();
            }
        }
    }
}
