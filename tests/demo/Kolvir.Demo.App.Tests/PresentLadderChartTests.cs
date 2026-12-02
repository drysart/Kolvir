using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Kolvir.Demo.Tests;

/// <summary>
/// What the HDR page's chart actually puts on the screen, read back out of rendered pixels.
/// </summary>
/// <remarks>
/// <para>
/// The assertion that matters is the pixel, not the label. The first version of this chart painted its
/// multiples with <c>SKColorF</c>, which Skia treats as sRGB and decodes into the linear destination, so
/// the patch captioned "2.5x SDR white" was drawn at about eight times white. A test that checked the
/// chart called the right helper would have passed; this one reads the rendered value and would not.
/// </para>
/// <para>
/// Both surfaces are rendered because the chart is used on both: the half-float one must carry the
/// multiples unchanged, and the sRGB one must clip them at white rather than darken them.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Demo")]
public sealed class PresentLadderChartTests
{
    private const int Width = 320;
    private const int Height = 200;

    [TestMethod]
    public void EachPatchIsDrawnAtTheMultipleItClaims()
    {
        using SKSurface surface = CreateSurface(WorkingColorSpace.Extended);
        var area = new SKRect(0f, 0f, Width, Height);

        PresentLadderChart.DrawPatches(surface.Canvas, area);

        for (int index = 0; index < PresentLadderChart.Multiples.Length; index++)
        {
            SKRect patch = PresentLadderChart.PatchRect(area, index);
            double drawn = ReadLight(surface, (int)(patch.MidX), (int)(patch.MidY));
            double claimed = PresentLadderChart.Multiples[index];

            Assert.AreEqual(
                claimed,
                drawn,
                0.01,
                $"the patch captioned {claimed}x SDR white must be drawn at {claimed} in the working space");
        }
    }

    [TestMethod]
    public void TheSdrSurfaceClipsTheLadderAtWhiteInsteadOfDarkeningIt()
    {
        using SKSurface surface = CreateSurface(WorkingColorSpace.Sdr);
        var area = new SKRect(0f, 0f, Width, Height);

        PresentLadderChart.DrawPatches(surface.Canvas, area);

        SKRect half = PresentLadderChart.PatchRect(area, 0);
        SKRect white = PresentLadderChart.PatchRect(area, 1);
        SKRect top = PresentLadderChart.PatchRect(area, PresentLadderChart.Multiples.Length - 1);

        Assert.AreEqual(188, ReadCode(surface, (int)half.MidX, (int)half.MidY), 1, "half the light is sRGB code 188");
        Assert.AreEqual(255, ReadCode(surface, (int)white.MidX, (int)white.MidY), "one times white is 255, not 128");
        Assert.AreEqual(255, ReadCode(surface, (int)top.MidX, (int)top.MidY), "and 2.5x clips at 255 rather than rendering dark");
    }

    [TestMethod]
    public void TheBandRisesFromHalfWhiteToTwoAndAHalfAndClipsOnlyOnTheSdrSurface()
    {
        var area = new SKRect(0f, 0f, Width, Height);

        using SKSurface linear = CreateSurface(WorkingColorSpace.Extended);
        PresentLadderChart.DrawBand(linear.Canvas, area);

        using SKSurface sdr = CreateSurface(WorkingColorSpace.Sdr);
        PresentLadderChart.DrawBand(sdr.Canvas, area);

        SKRect band = PresentLadderChart.BandRect(area);
        int y = (int)band.MidY;

        double first = ReadLight(linear, (int)band.Left + 1, y);
        double last = ReadLight(linear, (int)band.Right - 2, y);

        Assert.AreEqual(PresentLadderChart.BandFrom, first, 0.05, "the band starts at the lowest patch");
        Assert.AreEqual(PresentLadderChart.BandTo, last, 0.05, "and ends at the highest, so it crosses white");

        double previous = 0;

        for (int x = (int)band.Left + 1; x < band.Right - 1; x += 3)
        {
            double value = ReadLight(linear, x, y);
            Assert.IsTrue(value >= previous, "the band must not fall anywhere across the chart");
            previous = value;

            int code = ReadCode(sdr, x, y);
            Assert.IsTrue(code is >= 0 and <= 255, "the SDR band is 8-bit whatever the light is");
        }

        Assert.AreEqual(188, ReadCode(sdr, (int)band.Left + 1, y), 1, "and the SDR band starts at the same half-white");
        Assert.AreEqual(255, ReadCode(sdr, (int)band.Right - 2, y), "clipping at the top rather than going dark");
    }

    private static SKSurface CreateSurface(WorkingSpace space)
    {
        SKSurface surface = SKSurface.Create(space.CreateImageInfo(Width, Height))!;

        Assert.IsNotNull(surface, "a raster surface in either working space is always available");

        return surface;
    }

    private static double ReadLight(SKSurface surface, int x, int y)
    {
        using SKImage image = surface.Snapshot();
        using SKPixmap pixmap = image.PeekPixels();
        int offset = (y * pixmap.RowBytes) + (x * WorkingColorSpace.BytesPerPixel);

        // The working surface holds sRGB-encoded values, so a stored half of a multiple is read back
        // through the decoding before it means what the chart calls it.
        return Srgb.Decode((double)BinaryPrimitives.ReadHalfLittleEndian(pixmap.GetPixelSpan()[offset..]));
    }

    private static int ReadCode(SKSurface surface, int x, int y)
    {
        using SKImage image = surface.Snapshot();
        using SKPixmap pixmap = image.PeekPixels();

        return pixmap.GetPixelColor(x, y).Red;
    }
}
