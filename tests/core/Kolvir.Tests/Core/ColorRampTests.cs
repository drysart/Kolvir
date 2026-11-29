using Kolvir;
using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// The one colour blend in the library: its three spaces, the rounding the sRGB path has to keep, alpha
/// outside the transform, the gamut edge and the stop list.
/// </summary>
/// <remarks>
/// <para>
/// The anchors in <see cref="TheValidatedAnchorsMatchTheirSpace"/> are the numbers, not a recording of
/// the code: both endpoints were round-tripped through the transform unchanged before the midpoints
/// were computed, so a disagreement means the arithmetic is wrong rather than that the table is out of
/// date.
/// </para>
/// <para>
/// The rounding tie and the lightness invariant are here because they are the two things a later
/// "tidy-up" is most likely to break quietly: banker's rounding moves a real colour by one byte, and
/// defaulting to sRGB moves the midpoint's lightness by 0.075, which nobody would notice in a diff.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class ColorRampTests
{
    /// <summary>The green the anchors are measured from.</summary>
    private static readonly SKColor Green = new(0x22, 0xC5, 0x5E);

    /// <summary>The red the anchors are measured to.</summary>
    private static readonly SKColor Red = new(0xEF, 0x44, 0x44);

    public static IEnumerable<object[]> Spaces =>
    [
        [ColorSpace.Srgb],
        [ColorSpace.LinearSrgb],
        [ColorSpace.Oklab],
    ];

    public static IEnumerable<object[]> Anchors =>
    [
        // The two endpoints round-trip unchanged through the transform, so these are the blend's own
        // numbers rather than a conversion artefact at either end.
        [0.25d, ColorSpace.Srgb, new SKColor(0x55, 0xA5, 0x58)],
        [0.50d, ColorSpace.Srgb, new SKColor(0x89, 0x85, 0x51)],
        [0.75d, ColorSpace.Srgb, new SKColor(0xBC, 0x64, 0x4B)],
        [0.25d, ColorSpace.LinearSrgb, new SKColor(0x83, 0xB0, 0x58)],
        [0.50d, ColorSpace.LinearSrgb, new SKColor(0xB1, 0x97, 0x52)],
        [0.75d, ColorSpace.LinearSrgb, new SKColor(0xD3, 0x77, 0x4C)],
        [0.25d, ColorSpace.Oklab, new SKColor(0x87, 0xAE, 0x57)],
        [0.50d, ColorSpace.Oklab, new SKColor(0xB4, 0x93, 0x51)],
        [0.75d, ColorSpace.Oklab, new SKColor(0xD5, 0x73, 0x4A)],
    ];

    [TestMethod]
    public void SrgbIsTheChannelByChannelArithmeticItReplaced()
    {
        Assert.AreEqual(
            new SKColor(100, 50, 20, 130),
            ColorRamp.Lerp(new SKColor(0, 0, 0, 255), new SKColor(200, 100, 40, 5), 0.5d, ColorSpace.Srgb),
            "the midpoint is the midpoint of the bytes, in every channel and in alpha");
    }

    [TestMethod]
    public void AnOvershootingFractionStopsAtTheChannelsEndRatherThanWrapping()
    {
        Assert.AreEqual(
            new SKColor(255, 255, 255, 255),
            ColorRamp.Lerp(new SKColor(0, 0, 0, 0), new SKColor(200, 200, 200, 200), 2d, ColorSpace.Srgb),
            "an ease that goes past 1 is blended faithfully and lands on the endpoint");
    }

    [TestMethod]
    public void SrgbRoundsHalvesAwayFromZeroWhichGreenToRedAtThreeQuartersPins()
    {
        SKColor midway = ColorRamp.Lerp(Green, Red, 0.75d, ColorSpace.Srgb);

        // The blue channel is 94 + ((68 - 94) * 0.75) = 74.5 exactly, and 75 is the answer the old
        // channel blend gave. ToEven would take it to 74, which is the whole reason the rounding mode
        // is written down rather than left to the default.
        Assert.AreEqual(new SKColor(0xBC, 0x64, 0x4B), midway);
        Assert.AreNotEqual(new SKColor(0xBC, 0x64, 0x4A), midway);
    }

    [TestMethod]
    [DynamicData(nameof(Anchors))]
    public void TheValidatedAnchorsMatchTheirSpace(double t, ColorSpace space, SKColor expected)
    {
        Assert.AreEqual(expected, ColorRamp.Lerp(Green, Red, t, space), $"{space} at t = {t}");
    }

    [TestMethod]
    [DynamicData(nameof(Spaces))]
    public void EachEndpointComesBackUnchangedInEverySpace(ColorSpace space)
    {
        Assert.AreEqual(Green, ColorRamp.Lerp(Green, Red, 0d, space), $"{space} at t = 0");
        Assert.AreEqual(Red, ColorRamp.Lerp(Green, Red, 1d, space), $"{space} at t = 1");
    }

    [TestMethod]
    public void TheDefaultSpaceIsOkLabBecauseOkLabIsTheZeroValue()
    {
        Assert.AreEqual(ColorSpace.Oklab, default(ColorSpace));
        Assert.AreEqual(
            ColorRamp.Lerp(Green, Red, 0.5d, ColorSpace.Oklab),
            ColorRamp.Lerp(Green, Red, 0.5d),
            "a caller who never names a space gets the perceptual one");
    }

    [TestMethod]
    [DynamicData(nameof(Spaces))]
    public void AlphaIsLinearInStraightAlphaAndNeverEntersTheTransform(ColorSpace space)
    {
        var translucent = new SKColor(0x10, 0x20, 0x30, 20);
        var opaque = new SKColor(0xF0, 0xE0, 0xD0, 220);

        foreach (double t in new[] { 0d, 0.25d, 0.5d, 0.75d, 1d })
        {
            byte expected = (byte)Math.Clamp(
                Math.Round(20d + (200d * t), MidpointRounding.AwayFromZero),
                0d,
                255d);

            Assert.AreEqual(expected, ColorRamp.Lerp(translucent, opaque, t, space).Alpha, $"{space} at t = {t}");
        }

        Assert.AreEqual(
            255,
            ColorRamp.Lerp(translucent, opaque, 2d, space).Alpha,
            "alpha is clamped at 255 like every other channel");
    }

    [TestMethod]
    public void OkLabsMidpointLightnessIsTheMeanOfItsEndsWhichSrgbMisses()
    {
        double mean = (Lightness(Green) + Lightness(Red)) / 2d;
        double midway = Lightness(ColorRamp.Lerp(Green, Red, 0.5d));

        Assert.AreEqual(mean, midway, 0.002d, "the perceptual midpoint is the mean lightness, by construction");

        // The same comparison against the space this used to default to: it is off by 0.075, which is
        // what makes OkLab the default a decision rather than a preference.
        double srgbMidway = Lightness(ColorRamp.Lerp(Green, Red, 0.5d, ColorSpace.Srgb));
        Assert.IsTrue(
            Math.Abs(srgbMidway - mean) > 0.05d,
            $"straight sRGB misses the mean lightness by {Math.Abs(srgbMidway - mean)}, so this assertion would catch a default that slid back to it");
    }

    [TestMethod]
    public void AnOkLabMidpointOutsideTheGamutIsClippedAtTheChannelRatherThanThrown()
    {
        // Blue and lime sit about opposite each other in Oklab, so the straight line between them
        // passes outside the sRGB gamut: red comes out at about -0.08 in linear light at the midpoint.
        // Blue to yellow - the pair the documentation names - leaves the gamut too, but only past its
        // midpoint, so this pair is the one that exercises the clip.
        SKColor midway = ColorRamp.Lerp(new SKColor(0, 0, 255), new SKColor(0, 255, 0), 0.5d);

        Assert.AreEqual(new SKColor(0x00, 0xAA, 0xBF), midway, "clipped at the channel, not reduced in chroma");
        Assert.AreEqual(0, midway.Red, "the negative linear channel became 0 rather than a constructor error");
    }

    [TestMethod]
    public void ASpaceThatIsNotAMemberIsRejectedRatherThanGuessed()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => ColorRamp.Lerp(Green, Red, 0.5d, (ColorSpace)99));
    }

    [TestMethod]
    public void ARampOfOneStopIsThatColourEverywhere()
    {
        var only = new SKColor(0x12, 0x34, 0x56, 0x78);

        foreach (double t in new[] { -1d, 0d, 0.4d, 1d, 2d })
        {
            Assert.AreEqual(only, ColorRamp.At([only], t), $"t = {t}");
        }
    }

    [TestMethod]
    public void ARampIsExactOnAStopAndPiecesTheNeighboursBetweenTwo()
    {
        SKColor[] stops =
        [
            new(0x00, 0x00, 0x00, 255),
            new(0x80, 0x80, 0x80, 255),
            new(0xFF, 0xFF, 0xFF, 255),
        ];

        Assert.AreEqual(stops[0], ColorRamp.At(stops, 0d, ColorSpace.Srgb));
        Assert.AreEqual(stops[1], ColorRamp.At(stops, 0.5d, ColorSpace.Srgb));
        Assert.AreEqual(stops[2], ColorRamp.At(stops, 1d, ColorSpace.Srgb));

        // The first half of the range is the first pair, the second half the second pair, and neither
        // segment carries anything from the other.
        Assert.AreEqual(new SKColor(0x40, 0x40, 0x40, 255), ColorRamp.At(stops, 0.25d, ColorSpace.Srgb));
        Assert.AreEqual(new SKColor(0xC0, 0xC0, 0xC0, 255), ColorRamp.At(stops, 0.75d, ColorSpace.Srgb));

        Assert.AreEqual(stops[0], ColorRamp.At(stops, -0.5d, ColorSpace.Srgb), "outside the ramp is the near end");
        Assert.AreEqual(stops[2], ColorRamp.At(stops, 1.5d, ColorSpace.Srgb));
    }

    [TestMethod]
    public void ARampBlendsInTheDefaultSpaceEvenWhenTheCallerSaysNothing()
    {
        Assert.AreEqual(
            new SKColor(0xB4, 0x93, 0x51),
            ColorRamp.At([Green, Red], 0.5d),
            "the stop list is the same blend, so it is Oklab unless told otherwise");
    }

    [TestMethod]
    public void AnEmptyRampIsAProgrammingErrorRatherThanAColour()
    {
        Assert.ThrowsExactly<ArgumentException>(() => ColorRamp.At([], 0.5d));
        Assert.ThrowsExactly<ArgumentNullException>(() => ColorRamp.At(null!, 0.5d));
    }

    /// <summary>
    /// The OkLab lightness of a colour, recomputed here so the invariant is asserted against the
    /// published transform rather than against the code under test.
    /// </summary>
    private static double Lightness(SKColor color)
    {
        static double Decode(byte channel)
        {
            double value = channel / 255d;
            return value <= 0.04045d ? value / 12.92d : Math.Pow((value + 0.055d) / 1.055d, 2.4d);
        }

        double l = (0.4122214708d * Decode(color.Red))
            + (0.5363325363d * Decode(color.Green))
            + (0.0514459929d * Decode(color.Blue));
        double m = (0.2119034982d * Decode(color.Red))
            + (0.6806995451d * Decode(color.Green))
            + (0.1073969566d * Decode(color.Blue));
        double s = (0.0883024619d * Decode(color.Red))
            + (0.2817188376d * Decode(color.Green))
            + (0.6299787005d * Decode(color.Blue));

        return (0.2104542553d * Math.Cbrt(l))
            + (0.7936177850d * Math.Cbrt(m))
            - (0.0040720468d * Math.Cbrt(s));
    }
}
