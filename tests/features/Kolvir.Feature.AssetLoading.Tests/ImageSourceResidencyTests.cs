using Kolvir.Feature.InView;
using SkiaSharp;

namespace Kolvir.Feature.AssetLoading.Tests;

/// <summary>
/// Residency cooperation in the image integration: a <c>SourceUri</c> image can be obtained again
/// through the asset loader when its pixels are released, and a failed retrieve returns the control
/// to the failed state with the placeholder and the error.
/// </summary>
[TestClass]
[TestCategory("Feature")]
[TestCategory("AssetLoading")]
public sealed class ImageSourceResidencyTests
{
    private const string Uri = "memory://residency-a.png";
    private const string OtherUri = "memory://residency-b.png";

    [TestMethod]
    public async Task ALoadedSourceUriImageIsReloadableThroughItsUri()
    {
        var factory = new ImageLoaderFactory();
        using var scene = new ImageSourceScene(services => services.AddAssetLoaderFactory(factory));
        var panel = new Panel();
        Window window = scene.Open(panel);

        var image = new Image
        {
            AutoSize = false,
            Bounds = new SKRect(0f, 0f, 10f, 10f),
            SourceUri = Uri,
        };
        panel.Controls.Add(image);
        ImageSourceScene.Layout(window);

        var loaded = new TestImage();
        factory.Last!.Complete(loaded.Data);

        Assert.AreEqual(ImageSourceLoadState.Loaded, image.SourceLoadState);
        Assert.IsTrue(loaded.Data.CanReload, "the loaded image carries a recipe for obtaining itself again");
        Assert.AreEqual(0, loaded.Data.EncodedByteSize, "the bytes are not retained; the URI is the recipe");

        Assert.IsTrue(loaded.Data.ReleaseDecodedPixels());
        Assert.AreEqual(ImageResidency.Detached, loaded.Data.Residency);
        Assert.IsNull(loaded.Data.GetCurrentFrame());

        Task<ImageResolutionLease> acquire = loaded.Data.AcquireFullResolutionAsync(isVisible: false);

        Assert.AreEqual(2, factory.Loaders.Count, "rehydrating asks the provider for a fresh handle");
        Assert.AreEqual(Uri, factory.Asked[1], "through the same URI");
        Assert.AreEqual(
            AssetLoadPriority.Visible,
            factory.Last!.Priority,
            "the control is still in view, so the re-fetch is visible work");

        var replacement = new TestImage();
        factory.Last!.Complete(replacement.Data);

        using (ImageResolutionLease lease = await acquire)
        {
            Assert.IsTrue(lease.IsFullResolution);
            Assert.AreEqual(new SKSize(10f, 10f), lease.PixelSize);
            Assert.AreEqual(ImageResidency.Decoded, loaded.Data.Residency, "the loaded image is drawable again");
        }

        Assert.AreEqual(ImageSourceLoadState.Loaded, image.SourceLoadState);
        Assert.AreSame(loaded.Data, image.Source, "the control keeps following the same image");
        Assert.IsNull(image.SourceLoadError);
    }

    [TestMethod]
    public async Task AFailedRehydrateReportsFailedWithTheErrorAndShowsThePlaceholder()
    {
        var factory = new ImageLoaderFactory();
        using var scene = new ImageSourceScene(services => services.AddAssetLoaderFactory(factory));
        var panel = new Panel();
        Window window = scene.Open(panel);
        var placeholder = new TestImage();

        var image = new Image
        {
            AutoSize = false,
            Bounds = new SKRect(0f, 0f, 10f, 10f),
            SourceUri = Uri,
            PlaceholderSource = placeholder.Data,
        };
        panel.Controls.Add(image);
        ImageSourceScene.Layout(window);

        var loaded = new TestImage();
        factory.Last!.Complete(loaded.Data);
        Assert.AreEqual(ImageSourceLoadState.Loaded, image.SourceLoadState);

        Assert.IsTrue(loaded.Data.ReleaseDecodedPixels());

        Task<ImageResolutionLease> acquire = loaded.Data.AcquireFullResolutionAsync(isVisible: true);
        Assert.AreEqual(2, factory.Loaders.Count);
        Assert.AreEqual(AssetLoadPriority.Visible, factory.Last!.Priority);

        var boom = new IOException("the server is gone");
        factory.Last!.Fail(boom);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => acquire);

        Assert.AreEqual(ImageSourceLoadState.Failed, image.SourceLoadState);
        Assert.AreSame(boom, image.SourceLoadError, "the original failure is reported, not the wrapper");
        Assert.AreSame(placeholder.Data, image.Source, "the placeholder is back on screen");
        Assert.AreEqual(Uri, image.SourceUri, "the URI is left intact for a retry");
        Assert.IsFalse(placeholder.IsDisposed, "the placeholder is borrowed, not owned");
    }

    [TestMethod]
    public async Task ChangingTheUriDuringARehydrateAbandonsIt()
    {
        var factory = new ImageLoaderFactory();
        using var scene = new ImageSourceScene(services => services.AddAssetLoaderFactory(factory));
        var panel = new Panel();
        Window window = scene.Open(panel);

        var image = new Image
        {
            AutoSize = false,
            Bounds = new SKRect(0f, 0f, 10f, 10f),
            SourceUri = Uri,
        };
        panel.Controls.Add(image);
        ImageSourceScene.Layout(window);

        var loaded = new TestImage();
        factory.Last!.Complete(loaded.Data);
        Assert.IsTrue(loaded.Data.ReleaseDecodedPixels());

        Task<ImageResolutionLease> acquire = loaded.Data.AcquireFullResolutionAsync(isVisible: true);
        FakeAssetLoader<ImageData> rehydrateLoader = factory.Last!;
        Assert.AreEqual(2, factory.Loaders.Count);

        image.SourceUri = OtherUri;

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => acquire);
        Assert.AreEqual(3, factory.Loaders.Count, "the new URI starts its own load");
        Assert.AreEqual(OtherUri, factory.Asked[2]);
        Assert.AreEqual(ImageSourceLoadState.Loading, image.SourceLoadState);
        Assert.IsNull(image.SourceLoadError, "an abandoned rehydrate is not a failure");
        Assert.AreEqual(1, rehydrateLoader.LoadCount, "the abandoned request was started once and cancelled");
    }
}
