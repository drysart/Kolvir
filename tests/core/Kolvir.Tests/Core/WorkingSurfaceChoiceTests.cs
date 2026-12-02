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
/// The pixel tests are here because the two surfaces differ in exactly one way that matters: the
/// extended one keeps light above white and the 8-bit one clips it. Below white they store the same
/// sRGB-encoded values, which is the property that lets ordinary content keep its appearance.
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
        Assert.IsFalse(space.CarriesExtendedRange, "and holds nothing above white");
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
    public void OnlyABackendThatCanPresentHdrGetsTheExtendedSurface()
    {
        WorkingSpace space = WorkingColorSpace.Resolve(HdrPreference.Auto, backendCanPresentHdr: true);

        Assert.AreSame(WorkingColorSpace.Extended, space, "opting in where HDR can be presented buys the extended one");
        Assert.AreEqual(SKColorType.RgbaF16, space.ColorType);
        Assert.AreEqual(8, space.BytesPerPixel, "at twice the bytes a pixel");
        Assert.IsTrue(space.CarriesExtendedRange, "and it is the one that holds light above white");
        Assert.IsTrue(
            SKColorSpace.Equal(space.ColorSpace, SKColorSpace.CreateSrgb()),
            "tagged sRGB: the same space as the 8-bit surface, with more room, rather than Rec.2020");
    }

    [TestMethod]
    public void TheSdrSurfaceCostsHalfTheMemoryAndThatIsTheMostItSaves()
    {
        // The figure the decision was waiting for, as arithmetic rather than prose: the chain is the
        // other half of the cost and is not in this number.
        Assert.AreEqual(3840L * 2160 * 4, WorkingColorSpace.Sdr.BytesAt(3840, 2160));
        Assert.AreEqual(3840L * 2160 * 8, WorkingColorSpace.Extended.BytesAt(3840, 2160));
    }

    [TestMethod]
    public void LightAboveWhiteSurvivesOnlyOnTheExtendedSurface()
    {
        // Twice white on the extended surface is the encoded 1.3532 - our own convention above 1.0,
        // not a standard colour space - and it decodes back to exactly 2.0000x. The 8-bit surface
        // clips the same content to code 255, which is what it always did.
        using SKImage twiceWhite = EncodedGrey(Srgb.Encode(2.0));

        double stored = StoredEncoded(WorkingColorSpace.Extended, twiceWhite);

        Assert.AreEqual(2.0, Srgb.Decode(stored), 0.01, "twice white must still be twice white");
        Assert.AreEqual(255.0, RenderedCode(WorkingColorSpace.Sdr, twiceWhite), 0.5, "and must clip on the 8-bit one");
    }

    [TestMethod]
    public void BelowWhiteBothSurfacesStoreTheSameEncodedValue()
    {
        // The property ordinary content depends on: half of white is the encoded 0.5, which the 8-bit
        // surface stores as code 128 and the extended one as an exact half. Nothing is decoded on the
        // way in and nothing is re-encoded, so a control looks the same on both.
        using SKImage halfWhite = EncodedGrey(0.5);

        Assert.AreEqual(0.5, StoredEncoded(WorkingColorSpace.Extended, halfWhite), 0.002, "half, stored as half");
        Assert.AreEqual(128.0, RenderedCode(WorkingColorSpace.Sdr, halfWhite), 0.5, "and as code 128 on 8-bit");
    }

    [TestMethod]
    public void TheExtendedContainerRoundTripsLightThroughItsOwnCurve()
    {
        // The convention stated as a number: encode then decode is the identity at every multiple of
        // white, including above it, which is what makes the present conversion's decode the inverse
        // of the encode the surface's contents were produced with.
        foreach (double light in new[] { 0.0, 0.05, 0.5, 1.0, 1.92, 2.0, 4.0, 6.0 })
        {
            double encoded = Srgb.Encode(light);

            Assert.AreEqual(light, Srgb.Decode(encoded), 1e-9, $"{light}x did not round-trip");
            Assert.AreEqual(1.0, Srgb.Decode(1.0), 1e-12, "sRGB white decodes to exactly 1.0");
            Assert.AreEqual(1.0, Srgb.Encode(1.0), 1e-12, "and encodes from exactly 1.0");
        }
    }

    /// <summary>A one-pixel image holding <paramref name="encoded"/> sRGB-encoded values.</summary>
    /// <remarks>
    /// Built from bytes rather than from an <see cref="SKColorF"/> because a colour is clamped to white
    /// by its own type, and the point of these tests is what happens above it.
    /// </remarks>
    private static SKImage EncodedGrey(double encoded)
    {
        var bytes = new byte[WorkingColorSpace.BytesPerPixel];

        for (int channel = 0; channel < 3; channel++)
        {
            BinaryPrimitives.WriteHalfLittleEndian(bytes.AsSpan(channel * 2), (Half)encoded);
        }

        BinaryPrimitives.WriteHalfLittleEndian(bytes.AsSpan(6), (Half)1f);

        GCHandle handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);

        try
        {
            var info = new SKImageInfo(1, 1, SKColorType.RgbaF16, SKAlphaType.Premul, WorkingColorSpace.ExtendedColorSpace);
            using SKPixmap pixmap = new(info, handle.AddrOfPinnedObject(), WorkingColorSpace.BytesPerPixel);
            return SKImage.FromPixels(pixmap);
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>The encoded value an extended surface stores for the image.</summary>
    private static double StoredEncoded(WorkingSpace space, SKImage image)
    {
        using SKSurface surface = SKSurface.Create(space.CreateImageInfo(1, 1))!;
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest));
        surface.Canvas.Flush();

        using SKPixmap pixmap = surface.PeekPixels();

        return (double)BinaryPrimitives.ReadHalfLittleEndian(pixmap.GetPixelSpan()[..]);
    }

    /// <summary>The 8-bit code the image renders as on this surface.</summary>
    private static double RenderedCode(WorkingSpace space, SKImage image)
    {
        using SKSurface surface = SKSurface.Create(space.CreateImageInfo(1, 1))!;
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest));
        surface.Canvas.Flush();

        using SKPixmap pixmap = surface.PeekPixels();

        return pixmap.GetPixelColor(0, 0).Red;
    }
}
