using SkiaSharp;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// The three coordinate systems macOS puts between a request and a window, asserted as arithmetic.
/// </summary>
/// <remarks>
/// <para>
/// This is the platform's version of the physical-versus-logical bug layer 4 hit on Windows, with an
/// axis flip on top, so it is tested here rather than on a Mac: none of it needs a window, a display or
/// a permission, and all of it is the part that is wrong if a native click lands somewhere else. The
/// numbers are the ones the reference machine produces - a 2x Retina display, a window at a non-zero
/// position, and a second display whose origin is negative.
/// </para>
/// <para>
/// Nothing in these cases touches CoreGraphics. They assert the conversions
/// <c>macos/MacPlatformInput</c> performs, which is the only way to have this checked on a CI runner
/// with no Mac in it at all.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("Automation")]
public sealed class MacCoordinateSpaceTests
{
    [TestMethod]
    public void AnAppKitRectangleAtTheTopOfTheMainDisplayFlipsToZero()
    {
        // AppKit measures from the bottom-left upwards; the global display space from the top-left
        // downwards. A rectangle touching the top of the display is therefore the origin of the other.
        Assert.AreEqual(0f, MacCoordinateSpace.AppKitTop(1000d, 900d, 100d), 0.001f);
    }

    [TestMethod]
    public void AnAppKitRectangleAtTheBottomOfTheMainDisplayFlipsToItsTopEdge()
    {
        Assert.AreEqual(900f, MacCoordinateSpace.AppKitTop(1000d, 0d, 100d), 0.001f);
    }

    [TestMethod]
    public void AWindowAtANonZeroPositionConvertsToTheSamePositionInGlobalSpace()
    {
        // A 820-point client area with a 20-point title bar, 200 points below the top of a 1000-point
        // display: the frame's AppKit origin is 1000 - 200 - 840 = -40, and the flip has to give back 200.
        SKRect global = MacCoordinateSpace.AppKitRectToGlobal(100d, -40d, 1380d, 840d, 1000d);

        Assert.AreEqual(100f, global.Left, 0.001f);
        Assert.AreEqual(200f, global.Top, 0.001f);
        Assert.AreEqual(1480f, global.Right, 0.001f);
        Assert.AreEqual(1040f, global.Bottom, 0.001f);
    }

    [TestMethod]
    public void ADisplayToTheLeftOfTheMainOneKeepsItsNegativeOrigin()
    {
        // A second display at (-1512, 0) has an AppKit frame whose x is already negative, and the flip
        // is a vertical one: it must not touch x, or a window on that display would land on the main one.
        SKRect global = MacCoordinateSpace.AppKitRectToGlobal(-1512d, 500d, 800d, 600d, 982d);

        Assert.AreEqual(-1512f, global.Left, 0.001f);
        Assert.AreEqual(-118f, global.Top, 0.001f, "982 - 500 - 600 = -118: the window's top is above the main display's top");
        Assert.AreEqual(-712f, global.Right, 0.001f);
        Assert.AreEqual(482f, global.Bottom, 0.001f);
    }

    [TestMethod]
    public void TheClientOriginIsTheFramesTopPlusTheTitleBarMeasuredFromTheFrame()
    {
        // 840 points of frame for 820 points of client: a 20-point title bar, which is measured rather
        // than assumed, because a borderless window's is zero and a standard one's is not.
        SKRect bounds = new(313.5f, 88f, 1693.5f, 928f);

        SKPoint origin = MacCoordinateSpace.ClientOrigin(bounds, new SKSize(1280f, 820f));

        Assert.AreEqual(313.5f, origin.X, 0.001f);
        Assert.AreEqual(108f, origin.Y, 0.001f);
    }

    [TestMethod]
    public void AClientPointBecomesAGlobalPointByAdditionAndNothingElse()
    {
        // No scaling: both ends are points. The multiplication by the backing scale happens where pixels
        // do, in the reported screen figure and in a capture's crop, and nowhere else.
        SKPoint global = MacCoordinateSpace.ClientToGlobal(new SKPoint(313.5f, 108f), new SKPoint(40f, 40f));

        Assert.AreEqual(353.5f, global.X, 0.001f);
        Assert.AreEqual(148f, global.Y, 0.001f);
    }

    [TestMethod]
    public void TheReportedScreenPointIsInTheDisplaysOwnPixels()
    {
        // A 2x Retina display: the platform is handed a point and the reply reports a pixel, so the
        // number is twice the one CGEventPost carried. That is what keeps `screen` in one unit on both
        // platforms, and it is the one multiplication a script has to know about.
        SKPoint pixels = MacCoordinateSpace.ToPixels(new SKPoint(353.5f, 148f), 2d);

        Assert.AreEqual(707f, pixels.X, 0.001f);
        Assert.AreEqual(296f, pixels.Y, 0.001f);
    }

    [TestMethod]
    public void TheClientAreaOfARetinaCaptureIsTheLastRowsOfTheFrame()
    {
        // A 1280 by 820 client in a frame 20 points taller, captured at 2x: a 2560 by 1680 image whose
        // first 40 rows are the title bar.
        MacCaptureCrop crop = MacCoordinateSpace.CropClientArea(
            new SKRect(313.5f, 88f, 1593.5f, 928f),
            new SKSize(1280f, 820f),
            imageWidth: 2560,
            imageHeight: 1680);

        Assert.IsTrue(crop.FrameMatches, "1680 rows is 840 points at 2x, which is the frame's height");
        Assert.AreEqual(0, crop.Left);
        Assert.AreEqual(40, crop.Top, "the 20-point title bar, in pixels");
        Assert.AreEqual(2560, crop.Width);
        Assert.AreEqual(1640, crop.Height);
        Assert.AreEqual(2f, crop.Scale, 0.001f);
    }

    [TestMethod]
    public void ANonIntegralScaleIsMeasuredFromTheImageRatherThanAssumed()
    {
        // The scale is the image's width over the frame's width, not the window's own scale factor, so a
        // display at 1.5x crops correctly without trusting either number.
        MacCaptureCrop crop = MacCoordinateSpace.CropClientArea(
            new SKRect(0f, 0f, 1280f, 840f),
            new SKSize(1280f, 820f),
            imageWidth: 1920,
            imageHeight: 1260);

        Assert.IsTrue(crop.FrameMatches);
        Assert.AreEqual(1.5f, crop.Scale, 0.001f);
        Assert.AreEqual(30, crop.Top, "20 points of title bar at 1.5x");
        Assert.AreEqual(1230, crop.Height, "820 points at 1.5x");
    }

    [TestMethod]
    public void AWindowOnAnotherDisplayCropsToTheSameRows()
    {
        // The crop is relative to the window's own frame, so where the window sits on the desktop - a
        // second display, a negative origin, the far corner of the main one - cannot change it.
        MacCaptureCrop left = MacCoordinateSpace.CropClientArea(
            new SKRect(-1512f, 100f, -232f, 940f),
            new SKSize(1280f, 820f),
            2560,
            1680);

        MacCaptureCrop main = MacCoordinateSpace.CropClientArea(
            new SKRect(313.5f, 88f, 1593.5f, 928f),
            new SKSize(1280f, 820f),
            2560,
            1680);

        Assert.AreEqual(main, left);
    }

    [TestMethod]
    public void AnImageThatIsNotTheFrameAtOneScaleIsReportedRatherThanCropped()
    {
        // 2560 by 1600 for an 840-point frame is 2x across and 1.9x down: there is no single scale that
        // describes it, so the crop would put the client area somewhere it is not.
        MacCaptureCrop crop = MacCoordinateSpace.CropClientArea(
            new SKRect(0f, 0f, 1280f, 840f),
            new SKSize(1280f, 820f),
            imageWidth: 2560,
            imageHeight: 1600);

        Assert.IsFalse(crop.FrameMatches, "the image's height is not the frame's at the width's scale");
    }

    [TestMethod]
    public void AnEmptyFrameIsNotCropped()
    {
        MacCaptureCrop crop = MacCoordinateSpace.CropClientArea(
            new SKRect(0f, 0f, 0f, 0f),
            new SKSize(0f, 0f),
            imageWidth: 0,
            imageHeight: 0);

        Assert.IsFalse(crop.FrameMatches);
        Assert.AreEqual(0, crop.Width);
        Assert.AreEqual(0, crop.Height);
    }
}
