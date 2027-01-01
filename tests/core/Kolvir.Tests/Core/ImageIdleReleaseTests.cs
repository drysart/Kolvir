using System.Diagnostics;
using Kolvir.Undo;
using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// The idle release: a hidden control asks a reloadable source to let its decoded pixels go after
/// <see cref="Image.IdleReleaseTimeout"/>, and obtains them again when it is shown.
/// </summary>
[TestClass]
[TestCategory("Core")]
public sealed class ImageIdleReleaseTests : HeadlessTestBase
{
    private readonly TestClock _clock = new();

    [TestInitialize]
    public void InstallClock() => UndoClock.Current = _clock;

    [TestMethod]
    public void AHiddenReloadableImageReleasesPixelsAfterTheIdleTimeoutAndRestoresThemOnShow()
    {
        string path = TempPng(200, 200);

        try
        {
            using var data = new ImageDataFactory().LoadFromPath(path);
            var backend = new TestApplicationBackend();
            var image = new Image
            {
                Dock = DockStyle.Fill,
                Source = data,
                IdleReleaseTimeout = TimeSpan.FromSeconds(10),
            };

            using var scene = HeadlessScene.Create(backend, image, 64f, 64f);

            scene.RunWhileShown(() =>
            {
                scene.Paint();
                Assert.AreEqual(ImageResidency.Decoded, data.Residency);
                Assert.IsFalse(backend.Timer.IsRunning, "displayed with a still image, the control holds no timer");

                image.Visible = false;

                Assert.IsTrue(backend.Timer.IsRunning, "hidden with a reloadable image, it arms the idle wait");
                Assert.AreEqual(TimeSpan.FromSeconds(10), backend.Timer.Interval);

                backend.Timer.Fire();
                backend.Drain();

                Assert.AreEqual(ImageResidency.Detached, data.Residency, "the idle wait released the decoded pixels");
                Assert.IsNull(data.GetCurrentFrame());
                Assert.IsFalse(backend.Timer.IsRunning, "and the idle wait is not left running");

                image.Visible = true;

                PumpUntil(backend, () => data.Residency == ImageResidency.Decoded, "showing it again rehydrates the pixels");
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
    public void TheIdleWaitIsNotArmedForAOneShotSource()
    {
        byte[] png = Png(64, 64);
        using var data = new ImageDataFactory().LoadFromBytes(png);
        var backend = new TestApplicationBackend();
        var image = new Image
        {
            Dock = DockStyle.Fill,
            Source = data,
        };

        using var scene = HeadlessScene.Create(backend, image, 64f, 64f);

        scene.RunWhileShown(() =>
        {
            scene.Paint();
            image.Visible = false;

            Assert.IsFalse(backend.Timer.IsRunning, "a one-shot image has no reloadable pixels to release");
            Assert.AreEqual(ImageResidency.Decoded, data.Residency);
        });
    }

    [TestMethod]
    public void InfiniteTimeoutDisablesTheAutomaticRelease()
    {
        string path = TempPng(64, 64);

        try
        {
            using var data = new ImageDataFactory().LoadFromPath(path);
            var backend = new TestApplicationBackend();
            var image = new Image
            {
                Dock = DockStyle.Fill,
                Source = data,
                IdleReleaseTimeout = Timeout.InfiniteTimeSpan,
            };

            using var scene = HeadlessScene.Create(backend, image, 64f, 64f);

            scene.RunWhileShown(() =>
            {
                scene.Paint();
                image.Visible = false;

                Assert.IsFalse(backend.Timer.IsRunning, "the idle wait is disabled");
                Assert.AreEqual(ImageResidency.Decoded, data.Residency);
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void AChangedTimeoutRearmsTheHiddenControlsWait()
    {
        string path = TempPng(64, 64);

        try
        {
            using var data = new ImageDataFactory().LoadFromPath(path);
            var backend = new TestApplicationBackend();
            var image = new Image
            {
                Dock = DockStyle.Fill,
                Source = data,
            };

            using var scene = HeadlessScene.Create(backend, image, 64f, 64f);

            scene.RunWhileShown(() =>
            {
                scene.Paint();
                image.Visible = false;
                Assert.AreEqual(TimeSpan.FromSeconds(30), backend.Timer.Interval, "the default timeout");

                image.IdleReleaseTimeout = TimeSpan.FromSeconds(5);

                Assert.IsTrue(backend.Timer.IsRunning);
                Assert.AreEqual(TimeSpan.FromSeconds(5), backend.Timer.Interval, "the new timeout is armed");
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void DisplaySizeModeDropsAFullResolutionDisplayLeaseAndRebuildsOnShow()
    {
        string path = TempPng(40, 40);

        try
        {
            using var data = new ImageDataFactory().LoadFromPath(path);
            var backend = new TestApplicationBackend();
            var image = new Image
            {
                Dock = DockStyle.Fill,
                Source = data,
                RenderResolution = ImageRenderResolution.DisplaySize,
                IdleReleaseTimeout = TimeSpan.FromSeconds(5),
            };

            using var scene = HeadlessScene.Create(backend, image, 64f, 64f);

            scene.RunWhileShown(() =>
            {
                scene.Paint();
                PumpUntil(
                    backend,
                    () => image.DisplayLease is not null,
                    "the display materialisation should be leased");

                // A 40 px image shown in a 64 px control is smaller than the request, so its
                // display lease is the full-resolution materialisation and pins it.
                Assert.IsTrue(image.DisplayLease!.IsFullResolution);
                Assert.AreEqual(ImageResidency.Decoded, data.Residency);

                image.Visible = false;
                Assert.IsTrue(backend.Timer.IsRunning, "the hidden control arms the idle wait");

                backend.Timer.Fire();
                backend.Drain();

                Assert.IsNull(image.DisplayLease, "the full-resolution display lease was dropped");
                Assert.AreEqual(ImageResidency.Detached, data.Residency, "and the pixels were released");

                image.Visible = true;
                scene.Paint();

                PumpUntil(
                    backend,
                    () => data.Residency == ImageResidency.Decoded && image.DisplayLease is not null,
                    "showing it again rebuilds the display materialisation");
                scene.Paint();

                Assert.IsTrue(image.DisplayLease!.IsFullResolution, "40 px is still smaller than the request");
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
    public void ADisplaySizeControlsSmallCopyStaysWhileItsFullPixelsAreAlreadyGone()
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
                    "the thumbnailing control should hold a proxy and no full pixels");

                ImageResolutionLease proxy = image.DisplayLease!;
                Assert.IsFalse(proxy.IsFullResolution);

                image.Visible = false;

                Assert.IsFalse(backend.Timer.IsRunning, "nothing decoded remains for the idle wait to release");
                Assert.AreSame(proxy, image.DisplayLease, "the small copy is kept while hidden");

                image.Visible = true;
                scene.Paint();

                Assert.AreSame(proxy, image.DisplayLease, "and is still what draws on return");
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
    public void AnAnimationHiddenPastTheIdleTimeoutResumesAtTheClockPositionOnShow()
    {
        var backend = new TestApplicationBackend();
        using var data = new ImageData(new TwoFrameSource(width: 20, delayMs: 250) { Loops = true });
        data.AttachRetriever(new ScriptedRetriever(
            Task.FromResult(new ImageData(new TwoFrameSource(width: 20, delayMs: 250) { Loops = true }))));

        var image = new Image
        {
            Dock = DockStyle.Fill,
            Source = data,
            IdleReleaseTimeout = TimeSpan.FromSeconds(5),
        };

        using var scene = HeadlessScene.Create(backend, image, 40f, 40f);

        scene.RunWhileShown(() =>
        {
            scene.Paint();
            data.Play();
            _clock.Advance(300);

            image.Visible = false;

            Assert.IsTrue(backend.Timer.IsRunning, "the hidden control swaps the frame clock for the idle wait");
            Assert.AreEqual(TimeSpan.FromSeconds(5), backend.Timer.Interval);

            backend.Timer.Fire();
            backend.Drain();

            Assert.AreEqual(ImageResidency.Detached, data.Residency, "the frames were released while hidden");
            Assert.IsTrue(data.IsPlaying, "and the animation clock is still running");

            _clock.Advance(150);
            Assert.AreEqual(TimeSpan.FromMilliseconds(450), data.Position, "time hidden still counts");

            image.Visible = true;
            PumpUntil(backend, () => data.Residency == ImageResidency.Decoded, "showing the animation rehydrates it");

            Assert.AreEqual(ImageResidency.Decoded, data.Residency);
            Assert.IsNotNull(data.GetCurrentFrame());
            Assert.AreEqual(TimeSpan.FromMilliseconds(450), data.Position, "the frame is the one the clock says, not the one it left on");
        });
    }

    [TestMethod]
    public void IdleReleaseTimeoutRejectsZeroAndNegativeValues()
    {
        var image = new Image();

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => image.IdleReleaseTimeout = TimeSpan.Zero);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => image.IdleReleaseTimeout = TimeSpan.FromSeconds(-1));
    }

    private static void PumpUntil(TestApplicationBackend backend, Func<bool> condition, string because, int timeoutMs = 5000)
    {
        var watch = Stopwatch.StartNew(); // wall-clock-exempt: polling an asynchronous rehydrate

        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs)
            {
                Assert.Fail($"Timed out waiting: {because}");
            }

            backend.Drain();
            Thread.Sleep(1); // wall-clock-exempt: polling an asynchronous rehydrate
        }
    }

    private static string TempPng(int width, int height)
    {
        string path = Path.Combine(Path.GetTempPath(), $"kolvir-idle-{Guid.NewGuid():N}.png");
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
        public bool CanRetrieve => true;

        public ValueTask<ImageData> RetrieveAsync(ImageRetrievalContext context, CancellationToken cancellationToken) =>
            new(result);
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
