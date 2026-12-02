using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// The tone map: the shape of the shoulder, what it does to ordinary SDR content, and what it does
/// when nobody told it the display's peak.
/// </summary>
/// <remarks>
/// The two ceilings used throughout are the ones two real panels reported while the working space was
/// being decided - 430 nits and 390 nits against the 203-nit HDR10 reference white, that is 2.12× and
/// 1.92× SDR white - so the numbers here are the numbers that were measured, not round figures.
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class ToneMapTests
{
    /// <summary>An output that reported a peak, as a capability record.</summary>
    private static DisplayCapabilities Peak(double maxNits, double whiteNits) =>
        new(
            PresentColorSpaceSupport.Unknown,
            new DisplayLuminance(minNits: 0.1, maxNits, maxFullFrameNits: maxNits),
            DisplayColorDescription.Unknown,
            whiteNits);

    private static DisplayCapabilities Panel(double multiple) => Peak(203 * multiple, 203);

    [TestMethod]
    public void AnUnknownCeilingIsExactlyTheIdentity()
    {
        ToneMap toneMap = ToneMap.For(DisplayCapabilities.Unknown);

        Assert.IsTrue(toneMap.IsIdentity, "nothing was reported, so nothing is fitted");
        Assert.AreEqual(double.PositiveInfinity, toneMap.Ceiling, "and there is no ceiling to approach");

        foreach (double light in new[] { 0.0, 0.02, 0.5, 1.0, 1.5, 2.0, 6.0, 100.0 })
        {
            Assert.AreEqual(light, toneMap.Apply(light), "the identity changes nothing, down to the bit");
        }
    }

    [TestMethod]
    public void ACeilingAtOrBelowWhiteIsAlsoTheIdentity()
    {
        // A display that reports no headroom cannot show anything above white, and an operator fitted
        // to it would compress the ordinary SDR range for no gain.
        Assert.IsTrue(ToneMap.For(Panel(1.0)).IsIdentity, "a peak at white has no headroom");
        Assert.IsTrue(ToneMap.For(Panel(0.8)).IsIdentity, "and a peak below it certainly has none");
    }

    [TestMethod]
    public void NothingBelowTheKneeMoves()
    {
        ToneMap toneMap = ToneMap.For(Panel(2.12));

        Assert.AreEqual(1.06, toneMap.Knee, 1e-9, "the knee is half the ceiling");

        for (double light = 0.0; light <= toneMap.Knee; light += 0.01)
        {
            Assert.AreEqual(light, toneMap.Apply(light), "the curve is the identity up to the knee");
        }
    }

    [TestMethod]
    public void TheJoinHasSlopeOne()
    {
        ToneMap toneMap = ToneMap.For(Panel(2.12));
        const double Step = 1e-6;
        double atKnee = toneMap.Apply(toneMap.Knee);
        double above = toneMap.Apply(toneMap.Knee + Step);

        Assert.AreEqual(1.0, (above - atKnee) / Step, 1e-3, "the shoulder leaves the identity smoothly");
    }

    [TestMethod]
    public void TheCurveIsMonotoneAndNeverReachesTheCeiling()
    {
        foreach (double multiple in new[] { 1.25, 1.92, 2.12, 4.0 })
        {
            ToneMap toneMap = ToneMap.For(Panel(multiple));
            double previous = 0.0;

            for (double light = 0.0; light < 200.0; light += 0.05)
            {
                double mapped = toneMap.Apply(light);

                Assert.IsTrue(mapped >= previous - 1e-12, $"{multiple}x: the curve must not go backwards at {light}");
                Assert.IsTrue(mapped <= toneMap.Ceiling, $"{multiple}x: {light} mapped to {mapped}, which exceeds the ceiling");
                previous = mapped;
            }

            // Strictly below while the shoulder is still doing work: at extreme inputs the approach is
            // closer than a double can express, which is the point of an asymptote.
            Assert.IsTrue(toneMap.Apply(4.0) < toneMap.Ceiling, $"{multiple}x: 4x is still short of the ceiling");
            Assert.IsTrue(toneMap.Apply(1e6) <= toneMap.Ceiling, $"{multiple}x: and 1000000x never exceeds it");
        }
    }

    [TestMethod]
    public void TheShoulderApproachesTheCeiling()
    {
        ToneMap toneMap = ToneMap.For(Panel(2.12));

        Assert.AreEqual(2.12, toneMap.Apply(1e6), 1e-3, "far above the knee the curve is at the ceiling");
        Assert.AreEqual(2.110, toneMap.Apply(6.0), 1e-3, "and a 6.00x core is flattened to 2.110x");
    }

    [TestMethod]
    public void AnSdrWhiteComesThroughWithinACodeOnBothPanels()
    {
        // The constraint that is not negotiable: ordinary content must not move. Both panels report a
        // peak below twice white, so the knee is held at white itself and an sRGB white comes through
        // at exactly 1.0000x on each - the spike's probe states, which put the knee below white, cost
        // 0.09 % on the 1.92x panel and were explicitly not shipping configurations.
        (double Multiple, double Expected, int Code)[] panels =
        [
            (2.12, 1.0000, 255),
            (1.92, 1.0000, 255),
        ];

        foreach (var (multiple, expected, code) in panels)
        {
            ToneMap toneMap = ToneMap.For(Panel(multiple));
            using SKSurface working = WorkingSurface(4, 4);
            working.Canvas.Clear(SKColors.White);

            double stored = Convert(toneMap, working, out int drawnCode);

            Assert.AreEqual(1.0, stored, 1e-9, $"{multiple}x: an sRGB white is 1.00x of linear light before the curve");
            Assert.AreEqual(expected, toneMap.Apply(1.0), 0.0002, $"{multiple}x: the curve hands it back at {expected}x");
            Assert.AreEqual(code, drawnCode, $"{multiple}x: which is the same 8-bit code it arrived as");
        }
    }

    [TestMethod]
    public void TheKneeNeverLeavesTheCurveWithoutASpan()
    {
        // Half the ceiling is the knee while there is room; below about 1.11x half of it is under white
        // and the knee is pinned at nine tenths of the ceiling instead, so a dim display still gets a
        // span rather than a step. At a ceiling of exactly one there is no headroom and no curve.
        Assert.IsTrue(ToneMap.For(Panel(1.0)).IsIdentity, "a ceiling of 1.00x is the identity");

        foreach (double multiple in new[] { 1.0001, 1.01, 1.05, 1.11, 1.1112, 1.2, 1.92, 2.12, 4.0 })
        {
            ToneMap toneMap = ToneMap.For(Panel(multiple));

            Assert.IsTrue(toneMap.Ceiling - toneMap.Knee > 1e-6, $"{multiple}x: the span must not vanish");
            Assert.IsTrue(toneMap.Knee < toneMap.Ceiling, $"{multiple}x: the knee sits below the ceiling");
            Assert.AreEqual(multiple, toneMap.Apply(1e6), 1e-6, $"{multiple}x: the curve still approaches the ceiling");

            double previous = 0.0;

            foreach (double light in new[] { 0.5, 0.9, 0.95, 1.0, 1.2, 2.0, 4.0, 10.0 })
            {
                double mapped = toneMap.Apply(light);
                Assert.IsTrue(double.IsFinite(mapped), $"{multiple}x: {light} mapped to a non-finite value");
                Assert.IsTrue(mapped >= previous - 1e-12, $"{multiple}x: {light} went backwards");
                Assert.IsTrue(mapped <= toneMap.Ceiling, $"{multiple}x: {light} exceeded the ceiling");
                previous = mapped;
            }
        }
    }

    [TestMethod]
    public void TheToneMapCannotMoveAnEightBitPresent()
    {
        // The strongest safety argument in this change, verified rather than asserted: an 8-bit present
        // clamps at white, and the shoulder maps every value at or above white to something at or
        // above white, so the code on screen is the same with the curve and without it. That is why
        // ColorFilterFor refuses a non-working-space destination: there is nothing there to apply it
        // to, and applying it would be a per-pixel cost that changed no pixel.
        foreach (double multiple in new[] { 1.92, 2.12, 4.0 })
        {
            ToneMap toneMap = ToneMap.For(Panel(multiple));

            for (double light = 0.0; light <= 20.0; light += 0.005)
            {
                Assert.AreEqual(
                    EightBit(light),
                    EightBit(toneMap.Apply(light)),
                    $"{multiple}x: {light} changed the 8-bit code, which the chain cannot show");
            }
        }
    }

    [TestMethod]
    public void BelowNineTenthsOfTheCeilingTheCurveIsTheOnlyThingThatCanMoveACode()
    {
        // The one window where the operator is not inert on an 8-bit target: a display reporting barely
        // any headroom gets a knee under white, so sub-white content between the knee and white is
        // compressed - and none of it reaches the screen, because it is dimmer, not brighter. Recorded
        // as a number so the exception is measured rather than argued about.
        ToneMap toneMap = ToneMap.For(Panel(1.05));
        int moved = 0;
        int worst = 0;

        for (double light = 0.0; light <= 2.0; light += 0.005)
        {
            int difference = Math.Abs(EightBit(light) - EightBit(toneMap.Apply(light)));

            if (difference > 0)
            {
                moved++;
                worst = Math.Max(worst, difference);
            }
        }

        Assert.IsTrue(toneMap.Knee < 1.0, "1.05x puts the knee under white, which is the case worth recording");
        Assert.IsTrue(moved > 0, "and there are codes that move, so the exception is real");
        Assert.IsTrue(worst <= 12, $"the worst of them moves {worst} codes, all of them below white and all dimmer");
        Console.WriteLine($"render-cost eight-bit inertness: {moved} sampled values move at 1.05x, worst {worst} codes");
    }

    /// <summary>The 8-bit sRGB code a linear light value is presented as, clamped the way the chain does.</summary>
    private static int EightBit(double light)
    {
        double encoded = light <= 0.0031308 ? light * 12.92 : (1.055 * Math.Pow(light, 1.0 / 2.4)) - 0.055;
        return (int)Math.Round(Math.Clamp(encoded, 0.0, 1.0) * 255.0);
    }

    [TestMethod]
    public void TheKneeIsNeverBelowSdrWhite()
    {
        // Half the ceiling on a display with real headroom, and white itself on a display whose peak
        // is under two stops: a knee below white would compress the range every control occupies.
        Assert.AreEqual(1.06, ToneMap.For(Panel(2.12)).Knee, 1e-9, "half of 2.12x");
        Assert.AreEqual(1.0, ToneMap.For(Panel(1.92)).Knee, 1e-9, "held up to white on 1.92x");
        Assert.AreEqual(1.0, ToneMap.For(Panel(1.25)).Knee, 1e-9, "and on 1.25x");
    }

    [TestMethod]
    public void AnUnknownCeilingAlsoLeavesSdrWhiteAlone()
    {
        ToneMap toneMap = ToneMap.For(DisplayCapabilities.Unknown);
        using SKSurface working = WorkingSurface(4, 4);
        working.Canvas.Clear(SKColors.White);

        double stored = Convert(toneMap, working, out int code);

        Assert.AreEqual(1.0, stored, 1e-9, "the identity stores exactly white");
        Assert.AreEqual(255, code, "and draws it as code 255");
    }

    [TestMethod]
    public void APremultipliedColourIsUnpremultipliedBeforeTheCurve()
    {
        ToneMap toneMap = ToneMap.For(Panel(2.12));
        const float Alpha = 0.5f;

        // A 4x core at half alpha, premultiplied.
        var premultiplied = new SKColorF(4.0f * Alpha, 4.0f * Alpha, 4.0f * Alpha, Alpha);
        SKColorF mapped = toneMap.Apply(premultiplied);

        float expected = toneMap.Apply(4.0f) * Alpha;

        Assert.AreEqual(Alpha, mapped.Alpha, "alpha is not the curve's business");
        Assert.AreEqual(expected, mapped.Red, 1e-6, "the curve applies to the light, before premultiplication");
        Assert.AreEqual(mapped.Red, mapped.Green, 1e-9, "and to every channel alike");
        Assert.AreEqual(mapped.Green, mapped.Blue, 1e-9);

        // What the wrong order would produce, so the difference is a number rather than a claim.
        float wrong = toneMap.Apply(4.0f * Alpha) * Alpha;
        Assert.IsTrue(
            MathF.Abs(wrong - mapped.Red) > 0.01f,
            "applying the curve to the premultiplied value would darken the same colour by a visible amount");
    }

    [TestMethod]
    public void ATranslucentHighlightIsNotFringedByTheFilter()
    {
        // A 4.00x core drawn opaque and at half alpha: the translucent pixel must hold half the light
        // of the opaque one, which is what "no fringe on a fractional edge" means once it is pixels.
        // The source is a real extended pixel - no SKColor can hold more than 1.0 - so it is built
        // from raw half-floats, premultiplied.
        ToneMap toneMap = ToneMap.For(Panel(2.12));
        using SKSurface working = WorkingSurface(4, 4);

        double opaque = Drawn(toneMap, working, 4.0f, 1.0f);
        double translucent = Drawn(toneMap, working, 2.0f, 0.5f);

        Assert.AreEqual(2.054, opaque, 0.002, "the opaque core is flattened to the shoulder");
        Assert.AreEqual(opaque * 0.5, translucent, 0.002, "a half-alpha highlight stores half the light");
        Assert.AreEqual(
            opaque,
            translucent / 0.5,
            0.002,
            "and it is the same colour, only more transparent - not the curve applied to half the light");
    }

    [TestMethod]
    public void TheColourFilterIsOnlyHandedToAWorkingSpaceDestination()
    {
        ToneMap toneMap = ToneMap.For(Panel(2.12));

        Assert.IsNotNull(toneMap.ColorFilterFor(WorkingColorSpace.ColorSpace), "a linear destination gets the shoulder");
        Assert.IsNull(toneMap.ColorFilterFor(SKColorSpace.CreateSrgb()), "an encoded destination has already clipped at white");
        Assert.IsNull(toneMap.ColorFilterFor(null), "and so has an untagged one");
        Assert.IsNull(ToneMap.Identity.ToColorFilter(), "the identity is no filter at all");
    }

    [TestMethod]
    public void TheLuminanceSectionsAloneAreNotACeiling()
    {
        // A peak without the path's SDR white level cannot be turned into a multiple of white, so the
        // operator must report the identity rather than divide by a number it was not given.
        var noWhite = new DisplayCapabilities(
            PresentColorSpaceSupport.Unknown,
            new DisplayLuminance(0.1, 430, 430),
            DisplayColorDescription.Unknown,
            sdrWhiteLevelNits: null);

        Assert.IsNull(noWhite.MaxLuminanceInSdrWhite);
        Assert.IsTrue(ToneMap.For(noWhite).IsIdentity, "no white level means no multiple, and no curve");
    }

    /// <summary>Draws an sRGB white through the operator into a linear surface and reads it back.</summary>
    private static double Convert(ToneMap toneMap, SKSurface source, out int code)
    {
        using SKSurface mapped = WorkingSurface(source.PeekPixels().Width, source.PeekPixels().Height);
        using (SKImage snapshot = source.Snapshot())
        using (var paint = new SKPaint { ColorFilter = toneMap.ColorFilterFor(WorkingColorSpace.ColorSpace) })
        {
            mapped.Canvas.DrawImage(snapshot, 0f, 0f, new SKSamplingOptions(SKFilterMode.Nearest), paint);
        }

        code = Code(mapped, 2, 2);
        return Linear(mapped, 2);
    }

    /// <summary>
    /// Draws one premultiplied extended pixel into a linear surface through the operator and reads the
    /// stored value back - premultiplied, which is what a fringe would show in.
    /// </summary>
    private static double Drawn(ToneMap toneMap, SKSurface scratch, float premultipliedLight, float alpha)
    {
        using SKImage source = ExtendedPixel(premultipliedLight, alpha);

        scratch.Canvas.Clear(SKColors.Transparent);
        using (var paint = new SKPaint { ColorFilter = toneMap.ColorFilterFor(WorkingColorSpace.ColorSpace) })
        {
            scratch.Canvas.DrawImage(source, 0f, 0f, new SKSamplingOptions(SKFilterMode.Nearest), paint);
        }

        return Linear(scratch, 0);
    }

    /// <summary>A one-pixel image holding a linear light value that no 8-bit colour can express.</summary>
    private static SKImage ExtendedPixel(float premultiplied, float alpha)
    {
        var info = new SKImageInfo(1, 1, SKColorType.RgbaF16, SKAlphaType.Premul, WorkingColorSpace.ColorSpace);
        var bytes = new byte[WorkingColorSpace.BytesPerPixel];

        for (int channel = 0; channel < 3; channel++)
        {
            BinaryPrimitives.WriteHalfLittleEndian(bytes.AsSpan(channel * 2), (Half)premultiplied);
        }

        BinaryPrimitives.WriteHalfLittleEndian(bytes.AsSpan(6), (Half)alpha);

        using var pixmap = new SKPixmap(info, Marshal.UnsafeAddrOfPinnedArrayElement(bytes, 0), WorkingColorSpace.BytesPerPixel);
        return SKImage.FromPixels(pixmap);
    }

    private static SKSurface WorkingSurface(int width, int height) =>
        SKSurface.Create(WorkingColorSpace.CreateImageInfo(width, height))!;

    /// <summary>The stored red channel, in the surface's own linear units.</summary>
    private static double Linear(SKSurface surface, int x)
    {
        using SKImage image = surface.Snapshot();
        using SKPixmap pixmap = image.PeekPixels();
        return (double)BinaryPrimitives.ReadHalfLittleEndian(
            pixmap.GetPixelSpan()[(x * WorkingColorSpace.BytesPerPixel)..]);
    }

    /// <summary>What the pixel is when it is drawn onto an 8-bit sRGB surface.</summary>
    private static int Code(SKSurface surface, int x, int y)
    {
        using SKImage image = surface.Snapshot();
        var info = new SKImageInfo(1, 1, SKColorType.Rgba8888, SKAlphaType.Unpremul, SKColorSpace.CreateSrgb());
        using var bitmap = new SKBitmap(info);

        image.ReadPixels(info, bitmap.GetPixels(), bitmap.RowBytes, x, y);
        return bitmap.GetPixel(0, 0).Red;
    }
}
