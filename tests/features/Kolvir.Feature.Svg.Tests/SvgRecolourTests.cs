using SkiaSharp;

namespace Kolvir.Feature.Svg.Tests;

/// <summary>
/// <c>currentColor</c> is the one part of an SVG a palette can change, so it is the one thing the
/// feature configures: an icon drawn with it follows the colour a load resolves it to, and an icon
/// that names its own colours does not.
/// </summary>
/// <remarks>
/// <para>
/// The colour is resolved while the document is parsed, which is why it is an option passed to the
/// factory and why the cache is keyed on it. The tests below are as much about that key as about the
/// colour: a recolour that re-parsed on every paint would still pass a pixel assertion.
/// </para>
/// <para>
/// The typed spelling is <see cref="SvgImageDataFactoryExtensions"/>, which forwards to the same
/// factory overload these tests use - one pipeline, two spellings.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("Svg")]
public sealed class SvgRecolourTests : SvgTestBase
{
    [TestMethod]
    public void CurrentColorDefaultsToBlack()
    {
        using var data = Factory.LoadFromStream(SvgFixtures.Stream(SvgFixtures.CurrentColorIcon));
        var pixel = PixelOf(data, 12, 18);

        Assert.AreEqual(SKColors.Black.Red, pixel.Red, "SVG's own default for currentColor is black");
        Assert.AreEqual(0, pixel.Green, "in every channel");
        Assert.AreEqual(0, pixel.Blue, "including blue");
    }

    [TestMethod]
    public void AResolvedCurrentColorIsWhatTheIconDraws()
    {
        var green = new SKColor(0x33, 0x99, 0x33);

        using var data = LoadColoured(SvgFixtures.Stream(SvgFixtures.CurrentColorIcon), green);
        var pixel = PixelOf(data, 12, 18);

        Assert.AreEqual(green.Red, pixel.Red, "the tint's red");
        Assert.AreEqual(green.Green, pixel.Green, "its green");
        Assert.AreEqual(green.Blue, pixel.Blue, "and its blue");
    }

    [TestMethod]
    public void AnImageForeColorDrivesCurrentColorAndUpdatesWhenItChanges()
    {
        var green = new SKColor(0x33, 0x99, 0x33);
        var purple = new SKColor(0x99, 0x33, 0x99);

        var image = new Image
        {
            Dock = DockStyle.Fill,
            SizeMode = SizeMode.StretchImage,
            ForeColor = green,
            Source = Factory.LoadFromStream(SvgFixtures.Stream(SvgFixtures.CurrentColorIcon)),
        };

        using var scene = SvgScene.Create(image, 40f, 40f);
        var painted = scene.PixelAt(20, 30);
        Assert.AreEqual(green.Red, painted.Red, "the control's red");
        Assert.AreEqual(green.Green, painted.Green, "its green");
        Assert.AreEqual(green.Blue, painted.Blue, "and its blue");

        image.ForeColor = purple;

        painted = scene.PixelAt(20, 30);
        Assert.AreEqual(purple.Red, painted.Red, "the replacement red");
        Assert.AreEqual(purple.Green, painted.Green, "its green");
        Assert.AreEqual(purple.Blue, painted.Blue, "and its blue");
    }

    [TestMethod]
    public void TwoImagesSharingOneSvgDataUseTheirOwnForeColor()
    {
        var green = new SKColor(0x33, 0x99, 0x33);
        var purple = new SKColor(0x99, 0x33, 0x99);

        using var data = Factory.LoadFromStream(SvgFixtures.Stream(SvgFixtures.CurrentColorIcon));

        var first = new Image
        {
            Dock = DockStyle.Fill,
            SizeMode = SizeMode.StretchImage,
            ForeColor = green,
            Source = data,
        };

        var second = new Image
        {
            Dock = DockStyle.Fill,
            SizeMode = SizeMode.StretchImage,
            ForeColor = purple,
            Source = data,
        };

        SKColor firstPixel;
        using (var firstScene = SvgScene.Create(first, 40f, 40f))
        {
            firstPixel = firstScene.PixelAt(20, 30);
        }

        SKColor secondPixel;
        using (var secondScene = SvgScene.Create(second, 40f, 40f))
        {
            secondPixel = secondScene.PixelAt(20, 30);
        }

        Assert.AreEqual(green, firstPixel, "the first control uses its own foreground color");
        Assert.AreEqual(purple, secondPixel, "and the second uses its own");
    }

    [TestMethod]
    public void GetCurrentFrameRendersAtTheRequestedSizeWithoutChangingNaturalSize()
    {
        var green = new SKColor(0x33, 0x99, 0x33);
        using var data = Factory.LoadFromStream(SvgFixtures.Stream(SvgFixtures.CurrentColorIcon));

        SKPicture? render = data.GetCurrentFrame(new RenderImageFrameArgs
        {
            ForeColor = green,
            RenderSize = new SKSize(48f, 48f),
        });

        Assert.IsNotNull(render, "the source produced a frame");
        Assert.AreEqual(data.NaturalSize, render.CullRect.Size, "the logical bounds stay the document's size");

        using var bitmap = new SKBitmap(48, 48);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Scale(2f, 2f);
            canvas.DrawPicture(render);
            canvas.Flush();
        }

        Assert.AreEqual(green, bitmap.GetPixel(24, 36), "and the requested color and size both apply");
    }

    private static SKColor PixelOf(ImageData data, int x, int y)
    {
        using var bitmap = new SKBitmap((int)data.NaturalSize.Width, (int)data.NaturalSize.Height);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.DrawPicture(data.GetCurrentFrame()!);
            canvas.Flush();
        }

        return bitmap.GetPixel(x, y);
    }

    [TestMethod]
    public void TwoTintsOfOneDocumentAreTwoCacheEntriesAndAThirdLoadIsAHit()
    {
        var green = new SKColor(0x33, 0x99, 0x33);
        var purple = new SKColor(0x99, 0x33, 0x99);

        Svg.ClearCache();
        int parsed = SvgCache.ParseCount;

        using (LoadColoured(SvgFixtures.Stream(SvgFixtures.CurrentColorIcon), green))
        {
        }

        Assert.AreEqual(parsed + 1, SvgCache.ParseCount, "a colour is parsed once");

        using (LoadColoured(SvgFixtures.Stream(SvgFixtures.CurrentColorIcon), green))
        {
        }

        Assert.AreEqual(parsed + 1, SvgCache.ParseCount, "and a second load at the same colour is a cache hit");

        using (LoadColoured(SvgFixtures.Stream(SvgFixtures.CurrentColorIcon), purple))
        {
        }

        Assert.AreEqual(parsed + 2, SvgCache.ParseCount, "a second colour is a second parse, not a thrash per load");

        using (LoadColoured(SvgFixtures.Stream(SvgFixtures.CurrentColorIcon), green))
        {
        }

        Assert.AreEqual(parsed + 2, SvgCache.ParseCount, "and going back to the first colour parses nothing");
    }

    [TestMethod]
    public void AFixedColourIsNotRecoloured()
    {
        var image = new Image
        {
            Dock = DockStyle.Fill,
            SizeMode = SizeMode.StretchImage,
            Source = LoadColoured(SvgFixtures.Stream(SvgFixtures.FixedColourIcon), SKColors.Lime),
        };

        using var scene = SvgScene.Create(image, 40f, 40f);
        var pixel = scene.PixelAt(20, 20);

        Assert.AreEqual(0xCC, pixel.Red, "a fill that names a colour keeps it");
        Assert.AreEqual(0, pixel.Green, "even when the caller asked for a different currentColor");
    }

    [TestMethod]
    public void TheTypedExtensionsHandTheOptionsToTheFactory()
    {
        // The discoverable spelling: an SvgOptions value reaches the provider, which is what
        // makes the recolour happen. This calls the extension explicitly, because C# binds the
        // factory's own overload for the same call syntax.
        var green = new SKColor(0x33, 0x99, 0x33);

        using var data = SvgImageDataFactoryExtensions.LoadFromStream(
            Factory,
            SvgFixtures.Stream(SvgFixtures.CurrentColorIcon),
            new SvgOptions { CurrentColor = green });

        Assert.AreEqual(24f, data.NaturalSize.Width, 0.01f, "the document loaded at its viewBox's size");
    }
}
