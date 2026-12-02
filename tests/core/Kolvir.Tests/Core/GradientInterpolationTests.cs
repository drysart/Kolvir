using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// What a gradient does on the working surface: the 50 % point of a black-to-white ramp, the two
/// interpolation modes, and the stop expansion that keeps an ordinary gradient looking the way it did
/// on the 8-bit sRGB surface it replaced.
/// </summary>
/// <remarks>
/// Every figure here is read out of the surface the paint landed in rather than from the shader, so
/// what is measured is what Skia actually produced. The surface is 256 px wide and the sample is the
/// middle column, which is where a two-stop Clamp gradient puts the exact midpoint.
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class GradientInterpolationTests
{
    private const int Width = 256;

    /// <summary>The linear light of an sRGB mid-grey: 0.5 encoded, decoded.</summary>
    private const double SrgbMidpoint = 0.2158;

    /// <summary>Half the ramp's light, which is where an interpolation in light puts its midpoint.</summary>
    private const double LightMidpoint = 0.5;

    [TestMethod]
    public void AnSrgbGradientPutsItsMidpointOnTheEncodedValue()
    {
        using SKShader shader = Gradient.CreateLinear(
            new SKPoint(0f, 0f), new SKPoint(Width, 0f), [SKColors.Black, SKColors.White]);

        double midpoint = Midpoint(shader);

        Assert.AreEqual(
            SrgbMidpoint,
            midpoint,
            0.002,
            "the ramp must rise in encoded values, landing mid-grey at the midpoint");
    }

    [TestMethod]
    public void TheShaderInterpolatesInLightWithoutTheFactory()
    {
        // The behaviour the factory exists to correct, kept as a measurement rather than an argument:
        // on a linear surface Skia interpolates two SKColor stops in light, so the midpoint reads half
        // the ramp's light - 2.33x brighter than the sRGB value, and visibly front-loaded.
        using SKShader shader = SKShader.CreateLinearGradient(
            new SKPoint(0f, 0f), new SKPoint(Width, 0f), [SKColors.Black, SKColors.White], SKShaderTileMode.Clamp);

        double midpoint = Midpoint(shader);

        Assert.AreEqual(LightMidpoint, midpoint, 0.01, "a bare SKColor shader interpolates in the destination");
        Assert.IsTrue(
            midpoint > SrgbMidpoint * 2,
            "which is the defect: the colour arrives in the first fifth of the ramp, not at its middle");
    }

    [TestMethod]
    public void TheColourSpaceArgumentDoesNotChangeTheInterpolation()
    {
        // The obvious fix - declare the stops' colour space - was measured to change nothing, because
        // the argument says where the stops are rather than where to interpolate. Pinned here so the
        // difference between the two APIs is a test rather than a note.
        using SKShader withSpace = SKShader.CreateLinearGradient(
            new SKPoint(0f, 0f),
            new SKPoint(Width, 0f),
            [new SKColorF(0f, 0f, 0f, 1f), new SKColorF(1f, 1f, 1f, 1f)],
            SKColorSpace.CreateSrgb(),
            SKShaderTileMode.Clamp);

        Assert.AreEqual(LightMidpoint, Midpoint(withSpace), 0.01, "the colour-space argument interpolates in the destination too");
    }

    [TestMethod]
    public void LinearInterpolationIsAvailableAsAnOptIn()
    {
        using SKShader shader = Gradient.CreateLinear(
            new SKPoint(0f, 0f),
            new SKPoint(Width, 0f),
            [SKColors.Black, SKColors.White],
            GradientInterpolation.Linear);

        Assert.AreEqual(LightMidpoint, Midpoint(shader), 0.01, "linear interpolation is the opt-in, and it lands at half the light");
    }

    [TestMethod]
    public void TheExpandedRampIsWithinTwoCodesOfTheTrueCurve()
    {
        using SKSurface surface = CreateWorkingSurface(Width, 1);
        using SKShader shader = Gradient.CreateLinear(
            new SKPoint(0f, 0f), new SKPoint(Width, 0f), [SKColors.Black, SKColors.White]);

        Paint(surface, shader);

        int worst = 0;
        int worstAt = -1;

        for (int x = 0; x < Width; x++)
        {
            double expected = Decode(x / (double)(Width - 1));
            int deviation = Math.Abs(Codes(ReadLinear(surface, x)) - Codes(expected));

            if (deviation > worst)
            {
                worst = deviation;
                worstAt = x;
            }
        }

        Assert.IsTrue(
            worst <= 2,
            $"the worst deviation is {worst} codes at column {worstAt}; seventeen stops measured at most two");
    }

    [TestMethod]
    public void AStopPositionIsHonouredAndTheEndsAreClamped()
    {
        // Stops at 0.25 and 0.75: everything before the first is the first colour, everything after
        // the last is the last, and the middle is the mix.
        using SKSurface surface = CreateWorkingSurface(Width, 1);
        using SKShader shader = Gradient.CreateLinear(
            new SKPoint(0f, 0f),
            new SKPoint(Width, 0f),
            [SKColors.Black, SKColors.White],
            [0.25f, 0.75f]);

        Paint(surface, shader);

        Assert.AreEqual(0.0, ReadLinear(surface, 10), 1e-3, "before the first stop is the first stop");
        Assert.AreEqual(1.0, ReadLinear(surface, 245), 1e-3, "after the last stop is the last stop");
        Assert.AreEqual(SrgbMidpoint, ReadLinear(surface, Width / 2), 0.01, "and the middle is the encoded mix");
    }

    [TestMethod]
    public void AlphaIsInterpolatedWithTheColour()
    {
        using SKSurface surface = CreateWorkingSurface(Width, 1);
        using SKShader shader = Gradient.CreateLinear(
            new SKPoint(0f, 0f),
            new SKPoint(Width, 0f),
            [new SKColor(0, 0, 0, 0), new SKColor(0, 0, 0, 255)]);

        Paint(surface, shader);

        Assert.AreEqual(0f, ReadAlpha(surface, 0), 0.02, "the transparent end is transparent");
        Assert.AreEqual(1f, ReadAlpha(surface, Width - 1), 0.02, "the opaque end is opaque");
        Assert.AreEqual(0.5f, ReadAlpha(surface, Width / 2), 0.02, "and alpha rises with the ramp");
    }

    [TestMethod]
    public void OneStopIsASolidColour()
    {
        using SKShader shader = Gradient.CreateLinear(
            new SKPoint(0f, 0f), new SKPoint(Width, 0f), [new SKColor(0x20, 0x40, 0x60)]);

        using SKSurface surface = CreateWorkingSurface(2, 1);
        Paint(surface, shader);

        double left = ReadLinear(surface, 0);
        double right = ReadLinear(surface, 1);
        Assert.AreEqual(left, right, 1e-6, "a single stop paints the same colour everywhere");
    }

    [TestMethod]
    public void NoStopsIsRefused()
    {
        Assert.ThrowsExactly<ArgumentException>(() =>
            Gradient.CreateLinear(new SKPoint(0f, 0f), new SKPoint(1f, 0f), ReadOnlySpan<SKColor>.Empty));
    }

    [TestMethod]
    public void PositionsOutsideTheRangeAreRefused()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            Gradient.CreateLinear(
                new SKPoint(0f, 0f),
                new SKPoint(1f, 0f),
                [SKColors.Black, SKColors.White],
                [0f, 1.5f]));
    }

    [TestMethod]
    public void PositionsMustAscend()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            Gradient.CreateLinear(
                new SKPoint(0f, 0f),
                new SKPoint(1f, 0f),
                [SKColors.Black, SKColors.White],
                [0.75f, 0.25f]));
    }

    [TestMethod]
    public void OnePositionPerStopIsRequired()
    {
        Assert.ThrowsExactly<ArgumentException>(() =>
            Gradient.CreateLinear(
                new SKPoint(0f, 0f),
                new SKPoint(1f, 0f),
                [SKColors.Black, SKColors.White],
                [0f]));
    }

    /// <summary>The radial factory follows the same rules, which is the reason it shares the expansion.</summary>
    [TestMethod]
    public void ARadialGradientAlsoInterpolatesInEncodedValues()
    {
        using SKShader shader = Gradient.CreateRadial(new SKPoint(0f, 0f), Width / 2f, [SKColors.Black, SKColors.White]);

        using SKSurface surface = CreateWorkingSurface(Width, 1);
        Paint(surface, shader);

        // Half the radius is the midpoint of the ramp, which is the encoded middle.
        Assert.AreEqual(SrgbMidpoint, ReadLinear(surface, Width / 4), 0.02, "the radial ramp rises the same way");
    }

    internal static SKSurface CreateWorkingSurface(int width, int height)
    {
        SKSurface surface = SKSurface.Create(WorkingColorSpace.CreateImageInfo(width, height));

        Assert.IsNotNull(surface, "a raster surface in the working space is always available");
        Assert.AreEqual(SKColorType.RgbaF16, surface.PeekPixels().Info.ColorType, "the surface is half-float");
        Assert.IsTrue(
            WorkingColorSpace.IsWorkingSpace(surface.PeekPixels().Info.ColorSpace),
            "and it is tagged with the working space");

        return surface;
    }

    private static void Paint(SKSurface surface, SKShader shader)
    {
        using var paint = new SKPaint { Shader = shader };
        surface.Canvas.DrawRect(new SKRect(0f, 0f, surface.PeekPixels().Width, surface.PeekPixels().Height), paint);
    }

    private static double Midpoint(SKShader shader)
    {
        using SKSurface surface = SKSurface.Create(WorkingColorSpace.CreateImageInfo(Width, 1));
        Paint(surface, shader);
        return ReadLinear(surface, Width / 2);
    }

    /// <summary>Reads one pixel's red channel in linear light, which is the surface's own units.</summary>
    internal static double ReadLinear(SKSurface surface, int x)
    {
        using SKImage image = surface.Snapshot();
        using SKPixmap pixmap = image.PeekPixels();
        return (double)BinaryPrimitives.ReadHalfLittleEndian(pixmap.GetPixelSpan()[(x * WorkingColorSpace.BytesPerPixel)..]);
    }

    /// <summary>Reads one pixel's alpha in linear light.</summary>
    private static float ReadAlpha(SKSurface surface, int x)
    {
        using SKImage image = surface.Snapshot();
        using SKPixmap pixmap = image.PeekPixels();
        return (float)BinaryPrimitives.ReadHalfLittleEndian(
            pixmap.GetPixelSpan()[((x * WorkingColorSpace.BytesPerPixel) + 6)..]);
    }

    /// <summary>The 8-bit code a linear light value is drawn as on an sRGB surface.</summary>
    private static int Codes(double linear) => (int)Math.Round(Encode(linear) * 255.0);

    private static double Decode(double encoded) =>
        encoded <= 0.04045 ? encoded / 12.92 : Math.Pow((encoded + 0.055) / 1.055, 2.4);

    private static double Encode(double linear) =>
        linear <= 0.0031308 ? linear * 12.92 : (1.055 * Math.Pow(linear, 1.0 / 2.4)) - 0.055;
}
