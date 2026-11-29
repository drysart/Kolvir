using Kolvir;
using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// The fitting arithmetic of the gauge, without a canvas: every box in the design note is a number a
/// test can assert, and none of them needs a surface, a host or a font.
/// </summary>
/// <remarks>
/// The four rows of the note's box table are the four shapes a gauge is: the semicircle at 2:1, the
/// three-quarter arc at 1.17:1, the quadrant whose centre is on a corner of its own box, and the full
/// ring at 1:1. They are asserted as sizes and as where the box lands, because centring the box rather
/// than the centre is the whole of the fit.
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class GaugeGeometryTests
{
    private const float Tolerance = 0.001f;

    [TestMethod]
    public void ASemicircleIsExactlyTwoToOneAtEveryThickness()
    {
        foreach (float ratio in new[] { 0.1f, 0.4f, 0.75f, 1f })
        {
            var unit = GaugeGeometry.UnitBounds(180f, 180f, ratio);

            Assert.AreEqual(2f, unit.Width, Tolerance, $"width at ratio {ratio}");
            Assert.AreEqual(1f, unit.Height, Tolerance, $"height at ratio {ratio}");
        }
    }

    [TestMethod]
    public void ASemicircleFitsAWideRectangleToItsWidthAndATallOneToItsHeight()
    {
        var wide = GaugeGeometry.Fit(new SKRect(0f, 0f, 400f, 100f), 180f, 180f, 0.4f);
        Assert.AreEqual(200f, wide.Bounds.Width, Tolerance, "the width is the limiting dimension");
        Assert.AreEqual(100f, wide.Bounds.Height, Tolerance);
        Assert.AreEqual(100f, wide.Radius, Tolerance);
        Assert.AreEqual(40f, wide.Thickness, Tolerance, "the band is four tenths of the outer radius");

        var tall = GaugeGeometry.Fit(new SKRect(0f, 0f, 100f, 400f), 180f, 180f, 0.4f);
        Assert.AreEqual(100f, tall.Bounds.Width, Tolerance, "the height is the limiting dimension");
        Assert.AreEqual(50f, tall.Bounds.Height, Tolerance);
        Assert.AreEqual(50f, tall.Radius, Tolerance);
    }

    [TestMethod]
    public void TheBoxIsCentredInTheRectangleRatherThanTheArcCentre()
    {
        foreach (var (start, sweep) in new[] { (180f, 180f), (135f, 270f), (180f, 90f), (0f, 360f) })
        {
            var geometry = GaugeGeometry.Fit(new SKRect(10f, 20f, 410f, 320f), start, sweep, 0.4f);

            Assert.AreEqual(210f, geometry.Bounds.MidX, Tolerance, $"mid x for {start}/{sweep}");
            Assert.AreEqual(170f, geometry.Bounds.MidY, Tolerance, $"mid y for {start}/{sweep}");
        }
    }

    [TestMethod]
    public void AThreeQuarterGaugeIsTwoToOnePlusSineFortyFiveAndNotSquare()
    {
        var unit = GaugeGeometry.UnitBounds(135f, 270f, 0.4f);

        float expected = 2f / (1f + MathF.Sin(45f * MathF.PI / 180f));

        Assert.AreEqual(expected, unit.Width / unit.Height, Tolerance);
        Assert.IsTrue(unit.Width / unit.Height > 1.15f, "the opening at the bottom is what stops it being square");
    }

    [TestMethod]
    public void AQuadrantHasItsCentreOnACornerOfItsOwnBox()
    {
        var geometry = GaugeGeometry.Fit(new SKRect(0f, 0f, 200f, 200f), 180f, 90f, 0.4f);

        Assert.AreEqual(geometry.Bounds.Right, geometry.Center.X, Tolerance, "the centre is on the box's right edge");
        Assert.AreEqual(geometry.Bounds.Bottom, geometry.Center.Y, Tolerance, "and on its bottom edge");
        Assert.AreEqual(200f, geometry.Bounds.Width, Tolerance, "a quadrant is 1:1");
        Assert.AreEqual(200f, geometry.Bounds.Height, Tolerance);
    }

    [TestMethod]
    public void ANegativeSweepMirrorsThePositiveOnesBox()
    {
        var forwards = GaugeGeometry.UnitBounds(180f, 180f, 0.4f);
        var backwards = GaugeGeometry.UnitBounds(180f, -180f, 0.4f);

        Assert.AreEqual(forwards.Width, backwards.Width, Tolerance, "the same width");
        Assert.AreEqual(forwards.Height, backwards.Height, Tolerance, "the same height");
        Assert.AreEqual(-1f, forwards.Top, Tolerance, "the positive sweep rises from the diameter");
        Assert.AreEqual(0f, forwards.Bottom, Tolerance);
        Assert.AreEqual(0f, backwards.Top, Tolerance, "and the negative one falls from it");
        Assert.AreEqual(1f, backwards.Bottom, Tolerance);
    }

    [TestMethod]
    public void AFullTurnIsARingWithNoCornersAndASquareBox()
    {
        var unit = GaugeGeometry.UnitBounds(0f, 360f, 0.4f);

        Assert.AreEqual(-1f, unit.Left, Tolerance);
        Assert.AreEqual(-1f, unit.Top, Tolerance);
        Assert.AreEqual(1f, unit.Right, Tolerance);
        Assert.AreEqual(1f, unit.Bottom, Tolerance);

        var geometry = GaugeGeometry.Fit(new SKRect(0f, 0f, 100f, 300f), 0f, 360f, 0.4f);
        Assert.AreEqual(100f, geometry.Bounds.Width, Tolerance, "a ring is 1:1, whatever the rectangle's shape");
        Assert.AreEqual(100f, geometry.Bounds.Height, Tolerance);
        Assert.AreEqual(geometry.Bounds.MidX, geometry.Center.X, Tolerance, "and its centre is its box's centre");
        Assert.AreEqual(geometry.Bounds.MidY, geometry.Center.Y, Tolerance);
    }

    [TestMethod]
    public void AThicknessOfOneCollapsesTheInnerRadiusWithoutNaN()
    {
        var unit = GaugeGeometry.UnitBounds(180f, 180f, 1f);
        var geometry = GaugeGeometry.Fit(new SKRect(0f, 0f, 200f, 100f), 180f, 180f, 1f);

        Assert.AreEqual(2f, unit.Width, Tolerance, "the box is still 2:1");
        Assert.AreEqual(1f, unit.Height, Tolerance);
        Assert.AreEqual(geometry.Radius, geometry.Thickness, Tolerance, "the band is the whole radius");
        Assert.IsFalse(float.IsNaN(geometry.Center.X) || float.IsNaN(geometry.Bounds.Width), "no NaN anywhere");
    }

    [TestMethod]
    public void NoRoomAndNoSweepProduceAnEmptyBoxRatherThanNaN()
    {
        var empty = GaugeGeometry.Fit(new SKRect(0f, 0f, 0f, 0f), 180f, 180f, 0.4f);
        Assert.AreEqual(0f, empty.Radius);
        Assert.IsFalse(float.IsNaN(empty.Bounds.Width));

        var still = GaugeGeometry.Fit(new SKRect(0f, 0f, 200f, 200f), 0f, 0f, 0.4f);
        Assert.AreEqual(0f, still.Radius, "a zero sweep has no area to fit");
        Assert.IsFalse(float.IsNaN(still.Center.Y));
    }
}
