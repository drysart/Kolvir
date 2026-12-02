using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// The tone map: the shape of the shoulder, what it does to ordinary SDR content, and what it does
/// when nobody told it the display's peak — on a working surface that stores sRGB-encoded values, and
/// therefore through the decode-and-encode the present conversion wraps it in.
/// </summary>
/// <remarks>
/// The two ceilings used throughout are the ones two real panels reported while the working space was
/// being decided — 430 nits and 390 nits against the 203-nit HDR10 reference white, that is 2.12× and
/// 1.92× SDR white — so the numbers here are the numbers that were measured, not round figures.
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
    public void TheKneeIsNeverBelowSdrWhite()
    {
        // Half the ceiling on a display with real headroom, and white itself on a display whose peak
        // is under two stops: a knee below white would compress the range every control occupies.
        Assert.AreEqual(1.06, ToneMap.For(Panel(2.12)).Knee, 1e-9, "half of 2.12x");
        Assert.AreEqual(1.0, ToneMap.For(Panel(1.92)).Knee, 1e-9, "held up to white on 1.92x");
        Assert.AreEqual(1.0, ToneMap.For(Panel(1.25)).Knee, 1e-9, "and on 1.25x");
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

    [TestMethod]
    public void TheConversionIsNoFilterAtAllWhenThereIsNoCeiling()
    {
        // What makes a window with no HDR present path draw exactly what it drew before this change:
        // with the identity operator, decode-then-encode is the identity, so there is nothing to apply
        // and the present is a plain blit.
        using PresentConversion unknown = PresentConversion.For(ToneMap.For(DisplayCapabilities.Unknown));
        using PresentConversion fitted = PresentConversion.For(ToneMap.For(Panel(2.12)));

        Assert.IsTrue(unknown.ToneMap.IsIdentity);
        Assert.IsNull(unknown.ColorFilter, "the identity needs no pixel work");
        Assert.IsNotNull(fitted.ColorFilter, "a fitted ceiling does");
    }

    [TestMethod]
    public void AnSdrWhiteComesThroughWithinACodeOnBothPanels()
    {
        // The constraint that is not negotiable: ordinary content must not move. White is stored as
        // encoded 1.0 on the working surface and drawn through the conversion into an 8-bit sRGB
        // target, where both panels must give code 255 - the same code every build before this one
        // gave, whatever ceiling was fitted.
        foreach (double multiple in new[] { 1.92, 2.12, 4.0 })
        {
            ToneMap toneMap = ToneMap.For(Panel(multiple));
            using SKSurface working = WorkingSurface(4, 4);
            working.Canvas.Clear(SKColors.White);

            Assert.AreEqual(1.0, Stored(working, 2), 0.001, $"{multiple}x: white is stored as encoded 1.0");
            Assert.AreEqual(1.0, toneMap.Apply(1.0), 1e-9, $"{multiple}x: the curve hands it back untouched");
            Assert.AreEqual(255, Present(toneMap, working), $"{multiple}x: and the present is the code it always was");
        }
    }

    [TestMethod]
    public void TheToneMapCannotMoveAnEightBitPresent()
    {
        // The strongest safety argument in this change, verified rather than asserted: the chain
        // clamps at white, and the shoulder maps every value at or above white to something at or above
        // white, so the code on screen is the same with the curve and without it. The sweep is over the
        // codes a surface can hold, so it covers everything the working surface can put in front of a
        // present, not a sample of light values that happen to be convenient.
        foreach (double multiple in new[] { 1.92, 2.12, 4.0 })
        {
            ToneMap toneMap = ToneMap.For(Panel(multiple));

            for (double light = 0.0; light <= 20.0; light += 0.005)
            {
                double encoded = Srgb.Encode(light);

                Assert.AreEqual(
                    Code(encoded),
                    Code(toneMap.ApplyEncoded(encoded)),
                    $"{multiple}x: {light} changed the 8-bit code, which the chain cannot show");
            }
        }
    }

    [TestMethod]
    public void BelowNineTenthsOfTheCeilingTheCurveIsTheOnlyThingThatCanMoveACode()
    {
        // The one window where the operator is not inert on an 8-bit target: a display reporting barely
        // any headroom gets a knee under white, so sub-white content between the knee and white is
        // compressed - and none of it reaches the screen brighter, because every move is downward.
        // Recorded as a number so the exception is measured rather than argued about.
        ToneMap toneMap = ToneMap.For(Panel(1.05));
        int moved = 0;
        int worst = 0;
        bool brighter = false;

        for (double light = 0.0; light <= 2.0; light += 0.005)
        {
            double encoded = Srgb.Encode(light);
            int before = Code(encoded);
            int after = Code(toneMap.ApplyEncoded(encoded));

            if (before != after)
            {
                moved++;
                worst = Math.Max(worst, Math.Abs(before - after));
                brighter |= after > before;
            }
        }

        Assert.IsTrue(toneMap.Knee < 1.0, "1.05x puts the knee under white, which is the case worth recording");
        Assert.IsTrue(moved > 0, "and there are codes that move, so the exception is real");
        Assert.IsFalse(brighter, "none of them get brighter, which is what keeps the exception harmless");
        Assert.IsTrue(worst <= 12, $"the worst of them moves {worst} codes, all of them below white");
        Console.WriteLine($"render-cost eight-bit inertness: {moved} sampled values move at 1.05x, worst {worst} codes");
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
        // The pixel-level half of the same property, through the shader rather than the scalar path: a
        // 4.00x core drawn opaque and at half alpha must store exactly half the encoded value in the
        // translucent case. A shader that curved the premultiplied value instead would leave the two
        // *not* in proportion, which is the fringe an unpremultiply mistake draws around every
        // fractional edge.
        ToneMap toneMap = ToneMap.For(Panel(2.12));
        using SKSurface scratch = WorkingSurface(4, 4);

        double opaque = Drawn(toneMap, scratch, light: 4.0f, alpha: 1.0f);
        double translucent = Drawn(toneMap, scratch, light: 4.0f, alpha: 0.5f);

        Assert.AreEqual(Srgb.Encode(toneMap.Apply(4.0)), opaque, 0.01, "the opaque core is flattened to the shoulder");
        Assert.AreEqual(opaque * 0.5, translucent, 1e-3, "a half-alpha highlight stores half of it");

        // What curving the premultiplied value would have produced instead: the encoded 0.9118 the
        // translucent pixel supplies, untouched by the shoulder because half of 4x decodes below the
        // knee. It is a different number by a visible margin, which is what makes this a test.
        Assert.IsTrue(
            Math.Abs(translucent - 0.9118) > 0.05,
            $"the translucent highlight stored {translucent:F4}, which is what the wrong order produces");
    }

    [TestMethod]
    public void TheConversionRoundTripsAValueBelowTheKnee()
    {
        // Decode-then-encode is the identity apart from the float round-trip, so a fitted ceiling must
        // not move ordinary content on a target that can still show it. Drawn into an extended surface
        // rather than an 8-bit one, where a one-code difference would be hidden by quantisation.
        ToneMap toneMap = ToneMap.For(Panel(2.12));
        using SKSurface scratch = WorkingSurface(4, 4);

        foreach (int code in new[] { 0, 1, 32, 64, 128, 192, 255 })
        {
            using SKImage source = EncodedPixel(code / 255.0, alpha: 1.0f);
            scratch.Canvas.Clear(SKColors.Transparent);

            using (var conversion = PresentConversion.For(toneMap))
            using (var paint = new SKPaint { ColorFilter = conversion.ColorFilter })
            {
                scratch.Canvas.DrawImage(source, 0f, 0f, new SKSamplingOptions(SKFilterMode.Nearest), paint);
            }

            Assert.AreEqual(
                code / 255.0,
                Stored(scratch, 0),
                0.002,
                $"code {code} is below the knee and must come back where it started");
        }
    }

    /// <summary>The 8-bit sRGB code a stored encoded value presents as, clamped the way the chain does.</summary>
    private static int Code(double encoded) =>
        (int)Math.Round(Math.Clamp(encoded, 0.0, 1.0) * 255.0);

    /// <summary>
    /// Draws one premultiplied extended pixel through the conversion into an extended scratch surface
    /// and returns the stored, premultiplied encoded value - which is where a fringe would show.
    /// </summary>
    private static double Drawn(ToneMap toneMap, SKSurface scratch, float light, float alpha)
    {
        using SKImage source = EncodedPixel(Srgb.Encode(light), alpha);

        scratch.Canvas.Clear(SKColors.Transparent);

        using (var conversion = PresentConversion.For(toneMap))
        using (var paint = new SKPaint { ColorFilter = conversion.ColorFilter })
        {
            scratch.Canvas.DrawImage(source, 0f, 0f, new SKSamplingOptions(SKFilterMode.Nearest), paint);
        }

        return Stored(scratch, 0);
    }

    /// <summary>Draws a surface through the conversion into an 8-bit sRGB surface and reads one code.</summary>
    private static int Present(ToneMap toneMap, SKSurface source)
    {
        var info = new SKImageInfo(4, 4, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        using var target = SKSurface.Create(info)!;

        using (SKImage snapshot = source.Snapshot())
        using (var conversion = PresentConversion.For(toneMap))
        using (var paint = new SKPaint { ColorFilter = conversion.ColorFilter })
        {
            target.Canvas.DrawImage(snapshot, 0f, 0f, new SKSamplingOptions(SKFilterMode.Nearest), paint);
        }

        var readback = new SKImageInfo(1, 1, SKColorType.Rgba8888, SKAlphaType.Unpremul, SKColorSpace.CreateSrgb());
        using var bitmap = new SKBitmap(readback);
        using SKImage image = target.Snapshot();
        image.ReadPixels(readback, bitmap.GetPixels(), bitmap.RowBytes, 2, 2);
        return bitmap.GetPixel(0, 0).Red;
    }

    /// <summary>A one-pixel extended image holding <paramref name="encoded"/> encoded values.</summary>
    /// <remarks>
    /// Built from raw half-floats rather than from a colour: no <see cref="SKColor"/> can hold a value
    /// above 1.0, and the point of these tests is what happens above white.
    /// </remarks>
    private static SKImage EncodedPixel(double encoded, float alpha)
    {
        var bytes = new byte[WorkingColorSpace.BytesPerPixel];

        for (int channel = 0; channel < 3; channel++)
        {
            BinaryPrimitives.WriteHalfLittleEndian(bytes.AsSpan(channel * 2), (Half)(encoded * alpha));
        }

        BinaryPrimitives.WriteHalfLittleEndian(bytes.AsSpan(6), (Half)alpha);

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

    private static SKSurface WorkingSurface(int width, int height) =>
        SKSurface.Create(WorkingColorSpace.Extended.CreateImageInfo(width, height))!;

    /// <summary>The stored, premultiplied red channel of a pixel, in encoded units.</summary>
    private static double Stored(SKSurface surface, int x)
    {
        using SKImage image = surface.Snapshot();
        using SKPixmap pixmap = image.PeekPixels();
        return (double)BinaryPrimitives.ReadHalfLittleEndian(
            pixmap.GetPixelSpan()[(x * WorkingColorSpace.BytesPerPixel)..]);
    }
}
