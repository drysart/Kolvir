using Kolvir.Undo;
using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// The residency model on <see cref="ImageData"/>: which images can be obtained again, how their
/// pixels leave and come back, and what a lease pins.
/// </summary>
[TestClass]
[TestCategory("Core")]
public sealed class ImageResidencyTests : HeadlessTestBase
{
    private readonly TestClock _clock = new();

    [TestInitialize]
    public void InstallClock() => UndoClock.Current = _clock;

    [TestMethod]
    public async Task APathLoadIsReloadableFromItsPath()
    {
        string path = TempPng(4, 2);

        try
        {
            using var data = new ImageDataFactory().LoadFromPath(path);

            Assert.AreEqual(ImageResidency.Decoded, data.Residency);
            Assert.IsTrue(data.CanReload, "a path is its own recipe");
            Assert.AreEqual(4f * 2f * 4f, data.DecodedByteSize, "one decoded frame at four bytes a pixel");
            Assert.IsNotNull(data.GetCurrentFrame());

            Assert.IsTrue(data.ReleaseDecodedPixels(), "the pixels are released");
            Assert.AreEqual(ImageResidency.Detached, data.Residency, "the path is the recipe that remains");
            Assert.IsNull(data.GetCurrentFrame(), "nothing is resident to draw");
            Assert.AreEqual(4f, data.NaturalSize.Width, "layout metadata survives the release");
            Assert.AreEqual(2f, data.NaturalSize.Height);
            Assert.AreEqual(0, data.DecodedByteSize);

            using (ImageResolutionLease lease = await data.AcquireFullResolutionAsync())
            {
                Assert.AreEqual(ImageResidency.Decoded, data.Residency, "the path was read again");
                Assert.AreEqual(new SKSize(4f, 2f), lease.PixelSize);
                Assert.IsTrue(lease.IsFullResolution);
                Assert.IsNotNull(lease.FrameAt(TimeSpan.Zero), "the full-resolution frame is usable");
                Assert.IsNotNull(data.GetCurrentFrame(), "and the image itself is drawable again");
                Assert.AreEqual(4f * 2f * 4f, data.DecodedByteSize);
            }

            Assert.IsTrue(data.ReleaseDecodedPixels(), "a released lease no longer pins the pixels");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void AByteLoadIsOneShotByDefault()
    {
        using var data = new ImageDataFactory().LoadFromBytes(Png(4, 2));

        Assert.AreEqual(ImageResidency.Decoded, data.Residency);
        Assert.IsFalse(data.CanReload, "a byte load is self-contained and one-shot");
        Assert.IsFalse(data.ReleaseDecodedPixels(), "and is never trimmed");
        Assert.IsFalse(data.ReleaseEncodedData(), "there are no encoded bytes to drop either");
        Assert.AreEqual(ImageResidency.Decoded, data.Residency);
        Assert.IsNotNull(data.GetCurrentFrame());
    }

    [TestMethod]
    public async Task RetainingEncodedBytesAddsTheEncodedLevel()
    {
        byte[] png = Png(6, 3);

        using var data = new ImageDataFactory().LoadFromBytes(
            png,
            options: null,
            new ImageLoadOptions { RetainEncodedData = true });

        Assert.IsTrue(data.CanReload);
        Assert.AreEqual(png.Length, data.EncodedByteSize, "the compressed bytes are retained");

        Assert.IsTrue(data.ReleaseDecodedPixels());
        Assert.AreEqual(ImageResidency.Encoded, data.Residency, "the encoded bytes remain");
        Assert.IsNull(data.GetCurrentFrame());
        Assert.AreEqual(0, data.DecodedByteSize);
        Assert.AreEqual(png.Length, data.EncodedByteSize);

        Assert.IsFalse(
            data.ReleaseEncodedData(),
            "dropping the only recipe while unloaded would strand the image");

        using (ImageResolutionLease lease = await data.AcquireFullResolutionAsync())
        {
            Assert.AreEqual(ImageResidency.Decoded, data.Residency, "the retained bytes were decoded again");
            Assert.IsNotNull(lease.FrameAt(TimeSpan.Zero));
        }

        Assert.IsTrue(data.ReleaseEncodedData(), "while decoded, the redundant bytes can be dropped");
        Assert.IsFalse(data.CanReload, "which makes the image one-shot from then on");
        Assert.IsFalse(data.ReleaseDecodedPixels());
        Assert.AreEqual(ImageResidency.Decoded, data.Residency);
    }

    [TestMethod]
    public async Task APathLoadWithRetainedBytesHasBothReloadableLevels()
    {
        string path = TempPng(5, 4);

        try
        {
            using var data = new ImageDataFactory().LoadFromPath(
                path,
                options: null,
                new ImageLoadOptions { RetainEncodedData = true });

            Assert.AreEqual(new SKSize(5f, 4f), data.NaturalSize);
            Assert.IsTrue(data.EncodedByteSize > 0, "the bytes are retained as the fast level");

            Assert.IsTrue(data.ReleaseDecodedPixels());
            Assert.AreEqual(ImageResidency.Encoded, data.Residency);

            Assert.IsTrue(data.ReleaseEncodedData(), "the path remains when the bytes are dropped");
            Assert.AreEqual(ImageResidency.Detached, data.Residency);
            Assert.IsTrue(data.CanReload, "and the image is still reloadable from the path");

            using (ImageResolutionLease lease = await data.AcquireFullResolutionAsync())
            {
                Assert.AreEqual(ImageResidency.Decoded, data.Residency, "the path served the acquire");
                Assert.IsNotNull(lease.FrameAt(TimeSpan.Zero));
            }

            Assert.IsTrue(data.ReleaseDecodedPixels());
            Assert.AreEqual(ImageResidency.Detached, data.Residency, "the bytes stay dropped after the rehydrate");

            File.Delete(path);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => data.AcquireFullResolutionAsync());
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
    public async Task ADetachedPathLoadFailsWhenTheFileIsGone()
    {
        string path = TempPng(3, 3);

        using var data = new ImageDataFactory().LoadFromPath(path);
        Assert.IsTrue(data.ReleaseDecodedPixels());
        File.Delete(path);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => data.AcquireFullResolutionAsync());
        Assert.AreEqual(ImageResidency.Detached, data.Residency, "a failed retrieve leaves the image unloaded");
        Assert.IsNull(data.GetCurrentFrame());
    }

    [TestMethod]
    public void AFullResolutionLeasePinsTheDecodedPixels()
    {
        string path = TempPng(4, 4);

        try
        {
            using var data = new ImageDataFactory().LoadFromPath(path);
            ImageResolutionLease lease = data.AcquireFullResolutionAsync().GetAwaiter().GetResult();

            Assert.IsFalse(data.ReleaseDecodedPixels(), "a held full-resolution lease pins the pixels");
            Assert.IsNotNull(lease.FrameAt(TimeSpan.Zero));

            lease.Dispose();
            lease.Dispose();

            Assert.IsTrue(data.ReleaseDecodedPixels(), "and releasing the last lease unpins them");
            Assert.IsNull(lease.FrameAt(TimeSpan.Zero), "a disposed lease reports no frames");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task ACustomRetrieverMakesAnImageReloadableAndDeduplicatesAcquires()
    {
        byte[] png = Png(4, 2);
        var factory = new ImageDataFactory();
        var gate = new TaskCompletionSource<ImageData>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retriever = new ScriptedRetriever(gate.Task);
        using var data = factory.LoadFromBytes(png, null, new ImageLoadOptions { Retriever = retriever });

        Assert.IsTrue(data.CanReload);
        Assert.AreEqual(0, retriever.Calls, "attaching a retriever retrieves nothing");

        Assert.IsTrue(data.ReleaseDecodedPixels());
        Assert.AreEqual(ImageResidency.Detached, data.Residency);

        Task<ImageResolutionLease> first = data.AcquireFullResolutionAsync();
        Task<ImageResolutionLease> second = data.AcquireFullResolutionAsync();

        Assert.AreEqual(1, retriever.Calls, "the two concurrent acquires share one retrieve");
        Assert.AreEqual(ImageRetrievalReason.FullResolution, retriever.LastContext?.Reason);
        Assert.IsNull(retriever.LastContext?.DesiredSize, "full resolution asks for no size limit");

        gate.SetResult(factory.LoadFromBytes(png));

        using (ImageResolutionLease a = await first)
        using (ImageResolutionLease b = await second)
        {
            Assert.AreEqual(ImageResidency.Decoded, data.Residency);
            Assert.IsNotNull(a.FrameAt(TimeSpan.Zero));
            Assert.IsNotNull(b.FrameAt(TimeSpan.Zero));
        }
    }

    [TestMethod]
    public async Task MetadataAndPlaybackPositionSurviveARelease()
    {
        using var data = new ImageData(new TwoFrameSource(width: 5, delayMs: 250) { Loops = true });
        var retriever = new ScriptedRetriever(
            Task.FromResult(new ImageData(new TwoFrameSource(width: 5, delayMs: 250) { Loops = true })));

        data.AttachRetriever(retriever);
        data.Play();
        _clock.Advance(300);

        TimeSpan position = data.Position;
        Assert.AreEqual(TimeSpan.FromMilliseconds(300), position);

        Assert.IsTrue(data.ReleaseDecodedPixels());
        Assert.AreEqual(ImageResidency.Detached, data.Residency);
        Assert.AreEqual(new SKSize(5f, 5f), data.NaturalSize, "the natural size is metadata and survives");
        Assert.AreEqual(TimeSpan.FromMilliseconds(500), data.Duration, "so does the duration");
        Assert.IsTrue(data.Loop, "and the loop setting");
        Assert.AreEqual(position, data.Position, "and the playback position");

        using (ImageResolutionLease lease = await data.AcquireFullResolutionAsync())
        {
            Assert.IsNotNull(lease.FrameAt(data.Position));
            Assert.AreEqual(TimeSpan.FromMilliseconds(200), lease.TimeUntilNextFrame(data.Position), "with the same frame timing");
        }

        Assert.AreEqual(position, data.Position, "playback position is unchanged by the round trip");
        _clock.Advance(100);
        Assert.AreEqual(TimeSpan.FromMilliseconds(400), data.Position, "and the clock kept running");
    }

    [TestMethod]
    public async Task ARehydrateThatProducesADifferentImageIsRefused()
    {
        string path = TempPng(4, 2);

        try
        {
            using var data = new ImageDataFactory().LoadFromPath(path);
            Assert.IsTrue(data.ReleaseDecodedPixels());

            using (var bitmap = new SKBitmap(8, 8))
            {
                bitmap.Erase(SKColors.Blue);
                using SKImage image = SKImage.FromBitmap(bitmap);
                using SKData encoded = image.Encode(SKEncodedImageFormat.Png, 100);
                File.WriteAllBytes(path, encoded.ToArray());
            }

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => data.AcquireFullResolutionAsync());
            Assert.AreEqual(ImageResidency.Detached, data.Residency, "the mismatched image did not replace the metadata");
            Assert.IsNull(data.GetCurrentFrame());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task ResidencyHandlersHearTransitions()
    {
        string path = TempPng(2, 2);

        try
        {
            using var data = new ImageDataFactory().LoadFromPath(path);
            var transitions = new List<ImageResidency>();

            using (data.AddResidencyChangedHandler(sender =>
            {
                var image = (ImageData)sender;
                transitions.Add(image.Residency);
            }))
            {
                Assert.IsTrue(data.ReleaseDecodedPixels());
                using (await data.AcquireFullResolutionAsync())
                {
                    Assert.AreEqual(ImageResidency.Decoded, data.Residency);
                }

                Assert.IsTrue(data.ReleaseDecodedPixels());
            }

            CollectionAssert.AreEqual(
                new[] { ImageResidency.Detached, ImageResidency.Decoded, ImageResidency.Detached },
                transitions);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void FromPictureIsOneShot()
    {
        using var picture = Picture(3);
        using var data = ImageData.FromPicture(picture, disposePictureWithData: false);

        Assert.IsFalse(data.CanReload);
        Assert.IsFalse(data.ReleaseDecodedPixels());
        Assert.IsNotNull(data.GetCurrentFrame());
    }

    [TestMethod]
    public async Task ALeaseSurvivesNothingAfterItsImageIsDisposed()
    {
        string path = TempPng(2, 2);

        try
        {
            var data = new ImageDataFactory().LoadFromPath(path);
            ImageResolutionLease lease = await data.AcquireFullResolutionAsync();

            data.Dispose();

            Assert.IsNull(lease.FrameAt(TimeSpan.Zero), "a disposed image's lease reports no frames");
            Assert.IsNull(lease.TimeUntilNextFrame(TimeSpan.Zero));
            lease.Dispose();
            lease.Dispose();
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string TempPng(int width, int height)
    {
        string path = Path.Combine(Path.GetTempPath(), $"kolvir-residency-{Guid.NewGuid():N}.png");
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

    private static SKPicture Picture(int width)
    {
        using var recorder = new SKPictureRecorder();
        var canvas = recorder.BeginRecording(new SKRect(0f, 0f, width, width));
        using var paint = new SKPaint { Color = SKColors.Red };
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
            _frames = [Picture(width), Picture(width)];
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
