using System.Diagnostics;
using Kolvir.Backend.Headless;
using Kolvir.Feature.InView;
using Residency = Kolvir.ImageResidency;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Kolvir.Feature.ImageResidency.Tests;

/// <summary>
/// The residency policy: effective-in-view idle release, and the decoded and encoded byte budgets
/// over managed images.
/// </summary>
[TestClass]
[TestCategory("Feature")]
[TestCategory("ImageResidency")]
public sealed class ImageResidencyManagerTests
{
    [TestMethod]
    public void AnImageScrolledOutOfViewReleasesAfterItsIdleTimeoutAndRehydratesOnReturn()
    {
        string path = TempPng(80, 80);

        try
        {
            using var data = new ImageDataFactory().LoadFromPath(path);
            var panel = new Panel
            {
                VerticalScroll = ScrollStyle.Always,
                Padding = new Thickness(0f),
                BackColor = SKColors.White,
            };
            var image = new Image
            {
                AutoSize = false,
                Bounds = new SKRect(0f, 0f, 80f, 80f),
                Source = data,
                IdleReleaseTimeout = TimeSpan.FromMilliseconds(25),
            };
            panel.Controls.Add(image);
            panel.Controls.Add(new Panel { Bounds = new SKRect(0f, 200f, 60f, 500f), BackColor = SKColors.Gray });

            using var scene = new Scene(panel, 100f, 100f);
            scene.Drain();

            Assert.IsTrue(image.EffectiveInView, "the image starts in the viewport");
            Assert.AreEqual(Residency.Decoded, data.Residency);

            panel.ScrollTo(0f, 250f);
            scene.Layout();
            scene.Drain();

            Assert.IsFalse(image.EffectiveInView, "the image has scrolled out of the viewport");

            WaitUntil(scene, () => data.Residency != Residency.Decoded, "the out-of-view idle wait should release the pixels");

            Assert.AreEqual(Residency.Detached, data.Residency);
            Assert.IsNull(data.GetCurrentFrame());

            panel.ScrollTo(0f, 0f);
            scene.Layout();
            scene.Drain();

            Assert.IsTrue(image.EffectiveInView, "the image is back in view");
            scene.Paint();
            WaitUntil(scene, () => data.Residency == Residency.Decoded, "the visible image should obtain its pixels again");

            Assert.AreEqual(Residency.Decoded, data.Residency);
            Assert.IsNotNull(data.GetCurrentFrame());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void TheDecodedBudgetTrimsTheLeastRecentlyVisibleOffscreenImagesFirst()
    {
        string pathOne = TempPng(50, 50);
        string pathTwo = TempPng(50, 50);

        try
        {
            using var visible = new ImageDataFactory().LoadFromPath(pathOne);
            using var offscreen = new ImageDataFactory().LoadFromPath(pathTwo);

            var root = new Panel { Padding = new Thickness(0f), BackColor = SKColors.White };
            var one = new Image
            {
                AutoSize = false,
                Bounds = new SKRect(0f, 0f, 50f, 50f),
                Source = visible,
            };
            var two = new Image
            {
                AutoSize = false,
                Bounds = new SKRect(0f, 500f, 50f, 50f),
                Source = offscreen,
                Visible = false,
            };
            root.Controls.Add(one);
            root.Controls.Add(two);

            using var scene = new Scene(root, 200f, 200f, options =>
            {
                options.MaxDecodedBytes = 15000;
                options.MaxEncodedBytes = 0;
            });
            scene.Drain();

            Assert.IsTrue(one.EffectiveInView);
            Assert.IsFalse(two.EffectiveInView, "the second image is not on screen");

            // Two 50x50 images are 10,000 decoded bytes each: 20,000 over a 15,000 budget. The
            // off-screen one is the first candidate, so the visible image keeps its pixels.
            Assert.AreEqual(Residency.Decoded, visible.Residency);
            Assert.AreEqual(Residency.Detached, offscreen.Residency);
        }
        finally
        {
            File.Delete(pathOne);
            File.Delete(pathTwo);
        }
    }

    [TestMethod]
    public void TheEncodedBudgetDropsRetainedBytesOfOffscreenImages()
    {
        string path = TempPng(50, 50);

        try
        {
            using var data = new ImageDataFactory().LoadFromPath(
                path,
                options: null,
                new ImageLoadOptions { RetainEncodedData = true });

            Assert.IsTrue(data.ReleaseDecodedPixels(), "the image starts at the Encoded level");
            Assert.AreEqual(Residency.Encoded, data.Residency);

            var root = new Panel { Padding = new Thickness(0f), BackColor = SKColors.White };
            var image = new Image
            {
                AutoSize = false,
                Bounds = new SKRect(0f, 500f, 50f, 50f),
                Source = data,
                Visible = false,
            };
            root.Controls.Add(image);

            using var scene = new Scene(root, 200f, 200f, options =>
            {
                options.MaxDecodedBytes = 0;
                options.MaxEncodedBytes = 1;
            });
            scene.Drain();

            Assert.IsFalse(image.EffectiveInView);
            Assert.AreEqual(
                Residency.Detached,
                data.Residency,
                "the encoded bytes were dropped, and the path remains as the recipe");
            Assert.IsTrue(data.CanReload);
            Assert.AreEqual(0, data.EncodedByteSize);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void WaitUntil(Scene scene, Func<bool> condition, string because, int timeoutMs = 3000)
    {
        var watch = Stopwatch.StartNew(); // wall-clock-exempt: polling timers and async layout updates

        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs)
            {
                Assert.Fail($"Timed out waiting: {because}");
            }

            scene.Drain();
            Thread.Sleep(5); // wall-clock-exempt: gives the idle timer its firing window
        }
    }

    private static string TempPng(int width, int height)
    {
        string path = Path.Combine(Path.GetTempPath(), $"kolvir-residency-policy-{Guid.NewGuid():N}.png");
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

    private sealed class Scene : IDisposable
    {
        private readonly Application _application;
        private readonly HeadlessApplicationBackend _backend;

        internal Scene(Control root, float width, float height, Action<ImageResidencyOptions>? configure = null)
        {
            _backend = new HeadlessApplicationBackend();
            _application = new Application(_backend, new ApplicationOptions
            {
                ConfigureServices = services => services.AddImageResidency(configure),
            });
            Window = new Window("residency", root) { ClientSize = new SKSize(width, height) };
            Host = Window.Host;
            Host.PerformLayout();
        }

        internal Window Window { get; }

        internal UiHost Host { get; }

        internal void Layout() => Host.PerformLayout();

        internal void Drain() => _backend.DrainPending();

        internal void Paint()
        {
            var info = new SKImageInfo(
                Math.Max(1, (int)MathF.Round(Window.ClientSize.Width)),
                Math.Max(1, (int)MathF.Round(Window.ClientSize.Height)),
                SKColorType.Bgra8888,
                SKAlphaType.Premul);

            using SKSurface surface = SKSurface.Create(info);
            Host.Paint(surface.Canvas);
            surface.Canvas.Flush();
        }

        public void Dispose()
        {
            Window.Close();
            _application.Dispose();
        }
    }
}
