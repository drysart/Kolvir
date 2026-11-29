using Kolvir;
using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// The gauge as an application uses it: its value arithmetic, its readout, its colour rule, its
/// invalidation and the pixels it paints.
/// </summary>
/// <remarks>
/// <para>
/// The raster assertions sample the middle of the band rather than an edge, so they are about what
/// is painted rather than about anti-aliasing, and they sample two angles of the same fill to show
/// that the arc is one flat colour rather than a gradient along it.
/// </para>
/// <para>
/// <see cref="SkiaSharpClosesAFullTurnArcIntoACircle"/> is a pin on the renderer rather than on this
/// control: the design note left "does DrawArc close at exactly 360?" open, and the answer here is
/// measured on the SkiaSharp build the library ships against. It matters because the paint path has
/// no `DrawCircle` branch, and this is the test that says so.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class GaugeTests : HeadlessTestBase
{
    private static readonly SKColor Green = new(0x22, 0xC5, 0x5E);
    private static readonly SKColor Red = new(0xEF, 0x44, 0x44);
    private static readonly SKColor GreyTrack = new(0x53, 0x53, 0x53);

    /// <summary>OkLab's midpoint of green and red, pinned by the core ramp suite as well.</summary>
    private static readonly SKColor OkLabMidpoint = new(0xB4, 0x93, 0x51);

    [TestMethod]
    public void ValueIsClampedToTheRangeAsOrdered()
    {
        var gauge = new Gauge();

        gauge.Value = -20f;
        Assert.AreEqual(0f, gauge.Value, "below the minimum is the minimum");
        Assert.AreEqual(0f, gauge.Percent, 0.000001f);

        gauge.Value = 300f;
        Assert.AreEqual(100f, gauge.Value, "above the maximum is the maximum");
        Assert.AreEqual(1f, gauge.Percent, 0.000001f);

        gauge.Value = 25f;
        Assert.AreEqual(0.25f, gauge.Percent, 0.000001f, "and the fraction follows the value");
    }

    [TestMethod]
    public void AZeroWidthAndAnInvertedRangeBothReadAsZeroPercent()
    {
        var inverted = new Gauge { Minimum = 100f, Maximum = 0f, Value = 50f };
        Assert.AreEqual(0f, inverted.Percent, 0.000001f);

        var flat = new Gauge { Minimum = 50f, Maximum = 50f, Value = 50f };
        Assert.AreEqual(0f, flat.Percent, 0.000001f);
    }

    [TestMethod]
    public void IncrementClampsLikeAnyOtherAssignment()
    {
        var gauge = new Gauge { Value = 95f };

        gauge.Increment(20f);
        Assert.AreEqual(100f, gauge.Value);

        gauge.Increment(-200f);
        Assert.AreEqual(0f, gauge.Value);
    }

    [TestMethod]
    public void AValueThatIsNotANumberIsRejectedRatherThanClamped()
    {
        var gauge = new Gauge();

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => gauge.Value = float.NaN);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => gauge.Percent = float.NaN);
    }

    [TestMethod]
    public void AHandlerThatHoldsTheFractionTakesTheTransitionOverWithoutMovingIt()
    {
        var gauge = new Gauge { Value = 50f };

        // The whole point of the flag being set before the early-out: assigning the value the gauge
        // already has is a driver saying "I have this", not a no-op.
        gauge.AddValueChangedHandler(_ => gauge.Percent = gauge.Percent);

        gauge.Value = 80f;

        Assert.AreEqual(80f, gauge.Value);
        Assert.AreEqual(0.5f, gauge.Percent, 0.000001f, "the automatic follow stood down");
    }

    [TestMethod]
    public void WithoutAnInterestedHandlerTheFractionFollowsTheValue()
    {
        var gauge = new Gauge { Value = 50f };
        gauge.AddValueChangedHandler(_ => { });

        gauge.Value = 80f;

        Assert.AreEqual(0.8f, gauge.Percent, 0.000001f);
    }

    [TestMethod]
    public void TheReadoutIsTheValueFormattedThroughValueFormat()
    {
        var gauge = new Gauge { Value = 64f };

        Assert.AreEqual("64%", gauge.ValueText, "the default format is the percentage on the default range");

        gauge.ValueFormat = "{0:0.0} units";
        Assert.AreEqual("64.0 units", gauge.ValueText, "a custom format is applied and nothing else is added");

        gauge.ValueFormat = "{0:0}";
        Assert.AreEqual("64", gauge.ValueText, "and a format with no sign has none");

        gauge.ShowValue = false;
        Assert.AreEqual(string.Empty, gauge.ValueText, "a hidden readout formats nothing it does not draw");
    }

    [TestMethod]
    public void TheReadoutShowsTheValueEvenWhenTheArcIsElsewhere()
    {
        var gauge = new Gauge { Value = 50f, ArcColor = [Green, Red], TrackColor = GreyTrack };
        using var scene = new GaugeScene(gauge, 200, 100);

        scene.Render();
        Assert.AreEqual("50%", gauge.ValueText, "the value and the fill agree to begin with");

        gauge.Percent = 0.2f;

        scene.Render();

        Assert.AreEqual(50f, gauge.Value, "assigning the fraction does not touch the value");
        Assert.AreEqual(0.2f, gauge.Percent, 0.000001f, "the arc is where it was told to be");
        Assert.AreEqual("50%", gauge.ValueText, "and the readout still shows the value the application set");

        // 200 degrees is inside a fifth of a semicircle and 225 degrees is not, so the pixels and the
        // text describe the same disagreement: the arc is at 0.2 and the number says 50.
        Assert.AreEqual(gauge.ArcColorAt(0.2f), scene.PixelAt(25, 73), "the fill is painted at the assigned fraction");
        Assert.AreEqual(GreyTrack, scene.PixelAt(43, 43), "and beyond it is the track");
    }

    [TestMethod]
    public void AValueFormatHandlerReplacesTheFormatAndTheLastOneWins()
    {
        var gauge = new Gauge { Value = 64f, ValueFormat = "{0:0} units" };

        Assert.AreEqual("64 units", gauge.ValueText, "the format string, while no handler is installed");

        using (gauge.AddValueFormatCalculateHandler((_, value) => $"load {value:0}"))
        {
            Assert.AreEqual("load 64", gauge.ValueText, "the handler is the authority");

            using (gauge.AddValueFormatCalculateHandler((_, value) => $"peaked {value:0}"))
            {
                Assert.AreEqual("peaked 64", gauge.ValueText, "a multicast returns its last value");
            }

            Assert.AreEqual("load 64", gauge.ValueText, "and removal leaves the other one in charge");
        }

        Assert.AreEqual("64 units", gauge.ValueText, "removing the last one restores ValueFormat");
    }

    [TestMethod]
    public void AHiddenReadoutDoesNotRunTheHandler()
    {
        var gauge = new Gauge { Value = 64f };
        int invoked = 0;

        using (gauge.AddValueFormatCalculateHandler((_, _) =>
        {
            invoked++;
            return "never";
        }))
        {
            gauge.ShowValue = false;

            Assert.AreEqual(string.Empty, gauge.ValueText, "a hidden readout is empty");
            Assert.AreEqual(0, invoked, "and the handler was never consulted");

            using var scene = new GaugeScene(gauge, 200, 100);
            scene.Render();

            Assert.AreEqual(0, invoked, "painting a hidden readout does not run it either");
        }
    }

    [TestMethod]
    public void AHandlerThatReturnsNullPaintsNothingRatherThanThrowing()
    {
        var gauge = new Gauge { Value = 64f };

        using var scene = new GaugeScene(gauge, 200, 100);

        using (gauge.AddValueFormatCalculateHandler((_, _) => null))
        {
            Assert.AreEqual(string.Empty, gauge.ValueText, "a null format is an empty readout");

            scene.Render();

            Assert.AreEqual(string.Empty, gauge.ValueText, "and painting it does not throw");
        }
    }

    [TestMethod]
    public void TheReadoutUsesTheCurrentCulture()
    {
        using var culture = new CultureScope("de-DE");
        var gauge = new Gauge { Value = 64f, ValueFormat = "{0:0.0}%" };

        Assert.AreEqual("64,0%", gauge.ValueText, "a user-facing number is formatted in the user's culture");
    }

    [TestMethod]
    public void TheColourSpaceIsTheOneArcColorAtAnswersIn()
    {
        var gauge = new Gauge
        {
            Minimum = 0f,
            Maximum = 100f,
            Value = 50f,
            ArcColor = [Green, Red],
        };

        Assert.AreEqual(OkLabMidpoint, gauge.ArcColorAt(0.5f), "OkLab is the default");

        gauge.ArcColorSpace = ColorSpace.LinearSrgb;
        Assert.AreEqual(new SKColor(0xB1, 0x97, 0x52), gauge.ArcColorAt(0.5f));

        gauge.ArcColorSpace = ColorSpace.Srgb;
        Assert.AreEqual(new SKColor(0x89, 0x85, 0x51), gauge.ArcColorAt(0.5f));

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => gauge.ArcColorSpace = (ColorSpace)99);
    }

    [TestMethod]
    public void ArcColorIsSnapshottedSoMutatingTheAssignedListChangesNothing()
    {
        var stops = new List<Union<SKColor, ThemeColor>> { Green, Red };
        using var scene = new GaugeScene(new Gauge { Value = 50f, ArcColor = stops }, 200, 100);

        Assert.AreEqual(OkLabMidpoint, scene.PixelAt(43, 43));

        stops[0] = SKColors.Blue;

        Assert.AreEqual(2, scene.Gauge.ArcColor.Count);
        Assert.AreEqual(OkLabMidpoint, scene.PixelAt(43, 43), "the gauge kept its own copy");
    }

    [TestMethod]
    public void AnEmptyOrMissingCollectionIsAProgrammingError()
    {
        var gauge = new Gauge();

        Assert.ThrowsExactly<ArgumentException>(
            () => gauge.ArcColor = Array.Empty<Union<SKColor, ThemeColor>>());
        Assert.ThrowsExactly<ArgumentNullException>(() => gauge.ArcColor = null!);
    }

    [TestMethod]
    public void TheFillIsTheRampSampledAtTheFillAndTheRestIsTheTrack()
    {
        using var scene = new GaugeScene(
            new Gauge { Value = 50f, ArcColor = [Green, Red], TrackColor = GreyTrack },
            200,
            100);

        // Left of the top: 50 percent of a semicircle from 180 degrees ends at 270, so 225 is inside
        // the fill and 315 is the unfilled remainder.
        Assert.AreEqual(OkLabMidpoint, scene.PixelAt(43, 43), "the filled part is the ramp at 0.5");
        Assert.AreEqual(GreyTrack, scene.PixelAt(156, 43), "and the rest is the track");
    }

    [TestMethod]
    public void TheFillIsOneFlatColourRatherThanAGradientAlongTheArc()
    {
        using var scene = new GaugeScene(
            new Gauge { Value = 50f, ArcColor = [Green, Red], TrackColor = GreyTrack },
            200,
            100);

        // Two very different places along the same fill - 200 degrees and 250 degrees round the
        // band - are the same colour, which is what "sampled at the fill" means and "swept along the
        // arc" does not.
        SKColor nearStart = scene.PixelAt(25, 73);
        SKColor nearEnd = scene.PixelAt(73, 25);

        Assert.AreEqual(nearStart, nearEnd, "one colour, whatever part of the arc is looked at");
        Assert.AreEqual(OkLabMidpoint, nearStart, "and that colour is the ramp sampled at the fill");
    }

    [TestMethod]
    public void TheGaugePaintsInTheSpaceItReports()
    {
        var gauge = new Gauge { Value = 50f, ArcColor = [Green, Red] };
        using var scene = new GaugeScene(gauge, 200, 100);

        Assert.AreEqual(gauge.ArcColorAt(0.5f), scene.PixelAt(43, 43), "the paint agrees with the question");

        SKColor okLab = scene.PixelAt(43, 43);

        gauge.ArcColorSpace = ColorSpace.LinearSrgb;

        Assert.AreEqual(gauge.ArcColorAt(0.5f), scene.PixelAt(43, 43), "and it keeps agreeing after the space changed");
        Assert.AreNotEqual(okLab, scene.PixelAt(43, 43), "the space really changed the colour that is painted");
    }

    [TestMethod]
    public void ACalculateHandlerReplacesTheCollectionAndTheLastOneWins()
    {
        var gauge = new Gauge { Value = 50f, ArcColor = [Green, Red] };
        using var scene = new GaugeScene(gauge, 200, 100);

        Assert.AreEqual(OkLabMidpoint, scene.PixelAt(43, 43), "the collection, while no handler is installed");

        using (gauge.AddArcColorCalculateHandler((_, _) => SKColors.Red))
        {
            scene.Render();
            Assert.AreEqual(SKColors.Red, scene.PixelAt(43, 43), "the handler is the authority");

            using (gauge.AddArcColorCalculateHandler((_, _) => SKColors.Blue))
            {
                scene.Render();
                Assert.AreEqual(SKColors.Blue, scene.PixelAt(43, 43), "a multicast returns its last value");
            }

            scene.Render();
            Assert.AreEqual(SKColors.Red, scene.PixelAt(43, 43), "and removal leaves the other one in charge");
        }

        scene.Render();
        Assert.AreEqual(OkLabMidpoint, scene.PixelAt(43, 43), "removing the last one restores the collection");

        Assert.AreEqual(
            OkLabMidpoint,
            gauge.ArcColorAt(0.5f),
            "which the collection still answered with while a handler was installed");
    }

    [TestMethod]
    public void EverySetterAsksForAFrame()
    {
        var gauge = new Gauge();
        using var scene = new GaugeScene(gauge, 200, 100);

        void Changed(string member, Action change)
        {
            scene.Render();
            Assert.IsFalse(scene.Host.IsUpdatePending, $"{member}: nothing is outstanding before the assignment");

            change();

            Assert.IsTrue(scene.Host.IsUpdatePending, $"{member} invalidates");
        }

        Changed(nameof(Gauge.Value), () => gauge.Value = 40f);
        Changed(nameof(Gauge.Percent), () => gauge.Percent = 0.25f);
        Changed(nameof(Gauge.Minimum), () => gauge.Minimum = -10f);
        Changed(nameof(Gauge.Maximum), () => gauge.Maximum = 250f);
        Changed(nameof(Gauge.StartAngle), () => gauge.StartAngle = 200f);
        Changed(nameof(Gauge.SweepAngle), () => gauge.SweepAngle = 270f);
        Changed(nameof(Gauge.ThicknessRatio), () => gauge.ThicknessRatio = 0.3f);
        Changed(nameof(Gauge.ArcColor), () => gauge.ArcColor = [SKColors.Red]);
        Changed(nameof(Gauge.ArcColorSpace), () => gauge.ArcColorSpace = ColorSpace.Srgb);
        Changed(nameof(Gauge.TrackColor), () => gauge.TrackColor = SKColors.Gray);
        Changed(nameof(Gauge.ShowValue), () => gauge.ShowValue = false);
        Changed(nameof(Gauge.ValueFormat), () => gauge.ValueFormat = "{0:0.0}");
    }

    [TestMethod]
    public void ThePreferredSizeIsFiveLineHeightsByTwoAndAHalfAndAThreeQuarterGaugeIsTaller()
    {
        var gauge = new Gauge { LineHeight = 20f };

        var semicircle = gauge.Measure(new SKSize(1000f, 1000f));
        Assert.AreEqual(100f, semicircle.Width, 0.01f, "5 x 20");
        Assert.AreEqual(50f, semicircle.Height, 0.01f, "2.5 x 20");

        gauge.StartAngle = 135f;
        gauge.SweepAngle = 270f;

        var threeQuarter = gauge.Measure(new SKSize(1000f, 1000f));
        Assert.AreEqual(100f, threeQuarter.Width, 0.01f, "still 2 x the outer radius across");
        Assert.AreEqual(85.36f, threeQuarter.Height, 0.01f, "and 1.707 x it down");
    }

    [TestMethod]
    public void AnglesAreNormalisedAndAnImpossibleSweepIsRefused()
    {
        var gauge = new Gauge { StartAngle = 450f };
        Assert.AreEqual(90f, gauge.StartAngle, 0.000001f, "450 is 90, normalised");

        gauge.StartAngle = -180f;
        Assert.AreEqual(180f, gauge.StartAngle, 0.000001f, "and -180 is 180");

        gauge.ThicknessRatio = 1f;
        Assert.AreEqual(1f, gauge.ThicknessRatio, "a full band is a legitimate setting");

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => gauge.ThicknessRatio = 0f);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => gauge.SweepAngle = 400f);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => gauge.StartAngle = float.NaN);
    }

    [TestMethod]
    public void AFullTurnSweepPaintsARingWithNoSeam()
    {
        var gauge = new Gauge
        {
            Minimum = 0f,
            Maximum = 100f,
            Value = 100f,
            StartAngle = 0f,
            SweepAngle = 360f,
            ArcColor = [SKColors.Red],
            TrackColor = GreyTrack,
        };

        using var scene = new GaugeScene(gauge, 200, 200);

        // Every cardinal at the mid radius is the fill: the ring is closed and there is no seam.
        Assert.AreEqual(SKColors.Red, scene.PixelAt(100, 20));
        Assert.AreEqual(SKColors.Red, scene.PixelAt(180, 100));
        Assert.AreEqual(SKColors.Red, scene.PixelAt(100, 180));
        Assert.AreEqual(SKColors.Red, scene.PixelAt(20, 100));
    }

    [TestMethod]
    public void SkiaSharpClosesAFullTurnArcIntoACircle()
    {
        const int size = 200;
        var circle = new SKRect(30f, 30f, 170f, 170f);

        using var arc = DrawArcFrame(size, (canvas, paint) => canvas.DrawArc(circle, 0f, 360f, false, paint));
        using var stroked = DrawArcFrame(size, (canvas, paint) => canvas.DrawCircle(100f, 100f, 70f, paint));

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                Assert.AreEqual(
                    stroked.GetPixel(x, y),
                    arc.GetPixel(x, y),
                    $"an arc of exactly 360 degrees differs from a stroked circle at {x},{y}");
            }
        }
    }

    /// <summary>Paints one frame with the same stroke the gauge paints with, and returns the pixels.</summary>
    private static SKBitmap DrawArcFrame(int size, Action<SKCanvas, SKPaint> draw)
    {
        var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Black);

        using var paint = new SKPaint
        {
            Color = SKColors.White,
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 20f,
            StrokeCap = SKStrokeCap.Butt,
        };

        draw(canvas, paint);
        canvas.Flush();
        return bitmap;
    }

    /// <summary>
    /// One gauge laid out to fill a window, kept alive so a test can render it more than once after
    /// changing something.
    /// </summary>
    private sealed class GaugeScene : IDisposable
    {
        private readonly HeadlessScene _scene;

        public GaugeScene(Gauge gauge, int width, int height)
        {
            Gauge = gauge;
            gauge.AutoSize = false;
            gauge.Dock = DockStyle.Fill;

            var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
            root.Controls.Add(gauge);

            _scene = HeadlessScene.Create(root, width, height);
        }

        public Gauge Gauge { get; }

        public UiHost Host => _scene.Host;

        public SKBitmap Render() => _scene.Render();

        public SKColor PixelAt(int x, int y) => _scene.PixelAt(x, y);

        public void Dispose() => _scene.Dispose();
    }
}
