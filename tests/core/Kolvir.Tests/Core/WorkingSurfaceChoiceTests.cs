using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// Which working surface a window gets, and what the two surfaces do with the same light.
/// </summary>
/// <remarks>
/// <para>
/// The rule these tests pin down is that the surface follows the <em>resolved</em> preference rather
/// than the property: <see cref="HdrPreference.SdrOnly"/> and "Auto on a backend with no HDR present
/// path" are the same surface, which is why the default costs nothing on every platform rather than
/// only on the one that can present HDR.
/// </para>
/// <para>
/// The pixel tests are here because the two surfaces differ in a way a colour conversion hides: light
/// above white survives the half-float one and clips on the 8-bit one, and an sRGB surface stores the
/// transfer-encoded code for a given amount of light rather than the light itself.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class WorkingSurfaceChoiceTests
{
    [TestMethod]
    public void TheDefaultPreferenceIsTheSurfaceEveryBuildBeforeThisOneHad()
    {
        WorkingSpace space = WorkingColorSpace.Resolve(HdrPreference.SdrOnly, backendCanPresentHdr: true);

        Assert.AreEqual(SKColorType.Bgra8888, space.ColorType, "the SDR surface is the 8-bit one");
        Assert.AreEqual(4, space.BytesPerPixel, "which is four bytes a pixel");
        Assert.IsTrue(
            SKColorSpace.Equal(space.ColorSpace, SKColorSpace.CreateSrgb()),
            "and is tagged sRGB, so an ordinary colour lands on the code it always did");
    }

    [TestMethod]
    public void ABackendWithoutAnHdrPresentPathResolvesAutoToTheFreeSurface()
    {
        WorkingSpace space = WorkingColorSpace.Resolve(HdrPreference.Auto, backendCanPresentHdr: false);

        Assert.AreSame(
            WorkingColorSpace.Sdr,
            space,
            "opting in on a backend that cannot present HDR must not buy a float surface it could never show");
    }

    [TestMethod]
    public void OnlyABackendThatCanPresentHdrGetsTheLinearSurface()
    {
        WorkingSpace space = WorkingColorSpace.Resolve(HdrPreference.Auto, backendCanPresentHdr: true);

        Assert.AreSame(WorkingColorSpace.Linear, space, "opting in where HDR can be presented buys the linear one");
        Assert.AreEqual(SKColorType.RgbaF16, space.ColorType);
        Assert.AreEqual(8, space.BytesPerPixel, "at twice the bytes a pixel");
        Assert.IsTrue(space.Is(WorkingColorSpace.ColorSpace), "tagged with the linear Rec.2020 working space");
    }

    [TestMethod]
    public void TheSdrSurfaceCostsHalfTheMemoryAndThatIsTheMostItSaves()
    {
        // The figure the deferred decision was waiting for, as arithmetic rather than prose: the chain
        // is the other half of the cost and is not in this number.
        Assert.AreEqual(3840L * 2160 * 4, WorkingColorSpace.Sdr.BytesAt(3840, 2160));
        Assert.AreEqual(3840L * 2160 * 8, WorkingColorSpace.Linear.BytesAt(3840, 2160));
    }

    [TestMethod]
    public void LightAboveWhiteSurvivesOnlyOnTheLinearSurface()
    {
        using SKImage twiceWhite = LinearGrey(2.0f);

        double linear = ReadGreyLight(WorkingColorSpace.Linear, twiceWhite);
        double sdr = ReadGreyCode(WorkingColorSpace.Sdr, twiceWhite);

        Assert.AreEqual(2.0, linear, 0.01, "twice white must still be twice white in the half-float surface");
        Assert.AreEqual(255.0, sdr, 0.5, "and must clip to white on the 8-bit one, which is what it always did");
    }

    [TestMethod]
    public void TheMidpointOfBlackAndWhiteLandsOnEachSurfaceOwnConvention()
    {
        // The same half-white image handed to both surfaces: the linear one stores half the light as
        // half, and the sRGB one stores the sRGB code for half the light, which is 188 rather than 128.
        // A gradient that means to cross white has to be drawn in the convention of the surface it is
        // drawn into, and this is the pair of numbers that says which is which.
        using SKImage halfWhite = LinearGrey(0.5f);

        double linear = ReadGreyLight(WorkingColorSpace.Linear, halfWhite);
        double sdr = ReadGreyCode(WorkingColorSpace.Sdr, halfWhite);

        Assert.AreEqual(0.5, linear, 0.01, "half the light, kept as light");
        Assert.AreEqual(188.0, sdr, 0.5, "half the light, as the sRGB code for it");
    }

    /// <summary>A one-pixel image holding <paramref name="value"/> times white, in the working space.</summary>
    /// <remarks>
    /// Built from bytes rather than from an <see cref="SKColorF"/> because a paint colour with no space
    /// of its own is sRGB, and Skia would decode it into the destination: 2.0 would arrive as 4.95×
    /// white rather than 2×. An image tagged with the working space is handed over unconverted.
    /// </remarks>
    private static SKImage LinearGrey(float value)
    {
        var bytes = new byte[WorkingColorSpace.BytesPerPixel];

        for (int channel = 0; channel < 3; channel++)
        {
            BinaryPrimitives.WriteHalfLittleEndian(bytes.AsSpan(channel * 2), (Half)value);
        }

        BinaryPrimitives.WriteHalfLittleEndian(bytes.AsSpan(6), (Half)1f);

        GCHandle handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);

        try
        {
            var info = new SKImageInfo(1, 1, SKColorType.RgbaF16, SKAlphaType.Premul, WorkingColorSpace.ColorSpace);
            using SKPixmap pixmap = new(info, handle.AddrOfPinnedObject(), WorkingColorSpace.BytesPerPixel);
            return SKImage.FromPixels(pixmap);
        }
        finally
        {
            handle.Free();
        }
    }

    private static double ReadGreyLight(WorkingSpace space, SKImage image) =>
        ReadGrey(space, image, halfFloat: space.ColorType == SKColorType.RgbaF16);

    private static double ReadGreyCode(WorkingSpace space, SKImage image) =>
        ReadGrey(space, image, halfFloat: false);

    private static double ReadGrey(WorkingSpace space, SKImage image, bool halfFloat)
    {
        using SKSurface surface = SKSurface.Create(space.CreateImageInfo(1, 1))!;
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.DrawImage(image, 0, 0);
        surface.Canvas.Flush();

        using SKPixmap pixmap = surface.PeekPixels();

        return halfFloat
            ? (double)BinaryPrimitives.ReadHalfLittleEndian(pixmap.GetPixelSpan()[..])
            : pixmap.GetPixelColor(0, 0).Red;
    }
}
