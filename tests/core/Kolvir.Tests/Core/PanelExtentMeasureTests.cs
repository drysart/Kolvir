using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// An auto-sized <see cref="Panel"/> is as large as the children it holds: the extent they occupy
/// from its content origin, not the sum of their sizes.
/// </summary>
/// <remarks>
/// <para>
/// A panel without a flow arranges its children where they asked to be, so two children at the same
/// <see cref="Control.Top"/> are drawn on top of each other. The reported defect was a gauge with a
/// caption over its corner in a panel marked <see cref="Control.AutoSize"/>: the panel measured the
/// gauge's height plus the caption's and drew only the gauge, so every row holding it was eleven
/// pixels too tall and the panel's own background hung below the arc.
/// </para>
/// <para>
/// The error runs the other way too, with children that do not overlap: a sum ignores the offsets
/// entirely, so two children at different <see cref="Control.Top"/> values measured less than the
/// room they need. Both cases are covered here, and the position is read from the request rather
/// than from <see cref="Control.Bounds"/>, which is the panel's own answer to the last pass.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class PanelExtentMeasureTests : HeadlessTestBase
{
    /// <summary>An offer the children never bind on, so a measurement is their own content.</summary>
    private static readonly SKSize Roomy = new(1000f, 1000f);

    /// <summary>
    /// The reported shape: a gauge and a caption both at the top-left corner of an auto-sized panel
    /// measure the gauge, not the two added together.
    /// </summary>
    [TestMethod]
    public void AGaugeAndACaptionAtTheSameCornerMeasureTheGaugeNotTheSum()
    {
        var gauge = new Gauge();
        var caption = new Label("CPU");

        var panel = new Panel
        {
            AutoSize = true,
            Padding = Thickness.Empty,
        };

        panel.Controls.Add(gauge);
        panel.Controls.Add(caption);

        float gaugeHeight = gauge.Measure(Roomy).Height;
        float captionHeight = caption.Measure(Roomy).Height;

        var measured = panel.Measure(Roomy);

        Assert.AreEqual(
            gaugeHeight,
            measured.Height,
            0.01f,
            "the caption is drawn over the gauge's corner, so the taller child is the whole height");
        Assert.IsTrue(
            measured.Height < gaugeHeight + captionHeight,
            $"{measured.Height} is the union of the two children, not the {gaugeHeight + captionHeight} they add up to");

        Assert.AreEqual(
            MathF.Max(gauge.Measure(Roomy).Width, caption.Measure(Roomy).Width),
            measured.Width,
            0.01f,
            "the width is the furthest right edge either child reaches");
    }

    /// <summary>
    /// Two children at different offsets: the panel is as tall as the furthest bottom edge, which is
    /// more than the sum the flow calculation reported and exactly what the arrangement occupies.
    /// </summary>
    [TestMethod]
    public void TwoChildrenAtDifferentOffsetsMeasureTheFarEdgeNotTheSum()
    {
        var first = new FixedControl(new SKSize(40f, 20f));
        var lower = new FixedControl(new SKSize(40f, 20f))
        {
            Top = 50f,
        };

        var panel = new Panel { AutoSize = true, Padding = Thickness.Empty };
        panel.Controls.Add(first);
        panel.Controls.Add(lower);

        var measured = panel.Measure(Roomy);

        Assert.AreEqual(70f, measured.Height, 0.01f, "the lower child's bottom edge is at 70");
        Assert.AreEqual(40f, measured.Width, 0.01f, "both children are 40 wide from the same left edge");

        // The far child's right edge is what the width is, not the width of the children.
        var right = new FixedControl(new SKSize(25f, 10f))
        {
            Left = 60f,
        };

        var wide = new Panel { AutoSize = true, Padding = Thickness.Empty };
        wide.Controls.Add(right);

        Assert.AreEqual(85f, wide.Measure(Roomy).Width, 0.01f, "60 plus 25 is where the child ends");
    }

    /// <summary>
    /// A child given a number of pixels is drawn at that size whatever it would measure, so that is
    /// the size it contributes - the rule a table track and a stack run keep as well.
    /// </summary>
    [TestMethod]
    public void AChildWithAPixelSizeContributesItEvenWhenItMeasuresOtherwise()
    {
        var child = new FixedControl(new SKSize(10f, 10f))
        {
            Width = 120f,
            Height = 30f,
        };

        var panel = new Panel { AutoSize = true, Padding = Thickness.Empty };
        panel.Controls.Add(child);

        var measured = panel.Measure(Roomy);

        Assert.AreEqual(120f, measured.Width, 0.01f, "the width was decided, so the measurement is not the answer");
        Assert.AreEqual(30f, measured.Height, 0.01f, "and the height the same way");
    }

    /// <summary>
    /// A dock-filled child is the viewport rather than its content, so it asks the panel for nothing.
    /// </summary>
    [TestMethod]
    public void AFillChildContributesNothingToTheMeasurement()
    {
        var fill = new FixedControl(new SKSize(200f, 200f))
        {
            Dock = DockStyle.Fill,
        };

        var free = new FixedControl(new SKSize(40f, 20f));

        var panel = new Panel { AutoSize = true, Padding = Thickness.Empty };
        panel.Controls.Add(fill);
        panel.Controls.Add(free);

        var measured = panel.Measure(Roomy);

        Assert.AreEqual(40f, measured.Width, 0.01f, "the Fill child fills whatever the panel turns out to be");
        Assert.AreEqual(20f, measured.Height, 0.01f);
    }

    /// <summary>
    /// A dock-filled child that is <see cref="Control.AutoSize"/> is asking to be its own content, so
    /// that content is what the panel has to hold and what it measures.
    /// </summary>
    /// <remarks>
    /// This is the exception WinForms makes in the same place, and for the same reason: a child that
    /// cannot say how big the box is contributes nothing, but a child sized to its content has an
    /// answer the panel would otherwise clip. Without it an AutoSize row holding a panel whose only
    /// child fills it measured zero and the row collapsed.
    /// </remarks>
    [TestMethod]
    public void AFillChildThatIsAutoSizeIsWhatThePanelHasToHold()
    {
        var fill = new FixedControl(new SKSize(200f, 120f))
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
        };

        var panel = new Panel { AutoSize = true, Padding = Thickness.Empty };
        panel.Controls.Add(fill);

        var measured = panel.Measure(Roomy);

        Assert.AreEqual(200f, measured.Width, 0.01f, "the panel is as wide as the child that sizes to content");
        Assert.AreEqual(120f, measured.Height, 0.01f, "and as tall, or it would clip it");
    }

    /// <summary>The margin is room the child occupies, and a zoomed panel reports the extent scaled.</summary>
    [TestMethod]
    public void MarginIsIncludedAndTheScaleFactorMultipliesTheExtent()
    {
        var child = new FixedControl(new SKSize(100f, 40f))
        {
            Margin = new Thickness(10f, 5f, 3f, 7f),
        };

        var panel = new Panel { AutoSize = true, Padding = Thickness.Empty };
        panel.Controls.Add(child);

        var measured = panel.Measure(Roomy);
        Assert.AreEqual(103f, measured.Width, 0.01f, "the right margin is room the child takes");
        Assert.AreEqual(47f, measured.Height, 0.01f, "and so is the bottom one");

        panel.ScaleFactor = 2f;

        var zoomed = panel.Measure(Roomy);
        Assert.AreEqual(206f, zoomed.Width, 0.01f, "the extent is in the panel's own space, so it doubles");
        Assert.AreEqual(94f, zoomed.Height, 0.01f);
    }

    /// <summary>
    /// A share is resolved against the room the children are offered, and <c>auto</c> - which the
    /// layout pass puts at the start of the content area - contributes the origin.
    /// </summary>
    [TestMethod]
    public void APercentOffsetIsResolvedAgainstTheRoomOfferedAndAutoIsTheOrigin()
    {
        var half = new FixedControl(new SKSize(40f, 20f))
        {
            Left = ControlLength.Percent(50),
        };

        var panel = new Panel { AutoSize = true, Padding = Thickness.Empty };
        panel.Controls.Add(half);

        Assert.AreEqual(
            540f,
            panel.Measure(Roomy).Width,
            0.01f,
            "half of the 1000 offered is 500, and the child is 40 wide from there");

        Assert.AreEqual(
            40f,
            panel.Measure(new SKSize(float.PositiveInfinity, float.PositiveInfinity)).Width,
            0.01f,
            "an unbounded basis resolves no share, so the child contributes only its own width");

        var autosized = new FixedControl(new SKSize(40f, 20f))
        {
            Top = ControlLength.Auto,
        };

        var origin = new Panel { AutoSize = true, Padding = Thickness.Empty };
        origin.Controls.Add(autosized);

        Assert.AreEqual(
            20f,
            origin.Measure(Roomy).Height,
            0.01f,
            "auto is the start of the content area, which is where the layout pass puts the child");
    }

    /// <summary>
    /// The row the defect showed up in: an <see cref="TableLayoutPanel"/> row that sizes itself to
    /// its content is as tall as the gauge, because the panel in it measures the gauge.
    /// </summary>
    [TestMethod]
    public void AnAutoSizeRowHoldingTheGaugeAndItsCaptionIsTheGaugeHeight()
    {
        var gauge = new Gauge();
        var caption = new Label("CPU");

        var panel = new Panel { AutoSize = true, Padding = Thickness.Empty };
        panel.Controls.Add(gauge);
        panel.Controls.Add(caption);

        var table = new TableLayoutPanel
        {
            Padding = Thickness.Empty,
            CellPadding = Thickness.Empty,
        };
        table.RowStyles.Add(RowStyle.AutoSize());
        table.Controls.Add(panel);

        float gaugeHeight = gauge.Measure(Roomy).Height;

        Assert.AreEqual(
            gaugeHeight,
            table.Measure(Roomy).Height,
            0.01f,
            "the row holds the panel, and the panel measures the gauge the caption is drawn over");
    }

    /// <summary>
    /// The sidebar shape that reported this: an AutoSize row whose cell holds a panel that exists only
    /// to tint the region, with content that sizes to itself filling it. The row is as tall as that
    /// content, not zero.
    /// </summary>
    [TestMethod]
    public void AnAutoSizeRowHoldingAPanelWhoseOnlyChildFillsItIsTheChildsHeight()
    {
        const float content = 24f;

        var child = new FixedControl(new SKSize(120f, content))
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
        };

        var row = new Panel { AutoSize = true, Dock = DockStyle.Fill, Padding = Thickness.Empty };
        row.Controls.Add(child);
        row.TableRow = 2;

        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = Thickness.Empty,
            CellPadding = Thickness.Empty,
        };
        table.ColumnStyles.Add(ColumnStyle.Percent(100f));
        table.RowStyles.Add(RowStyle.Absolute(60f));
        table.RowStyles.Add(RowStyle.Percent(100f));
        table.RowStyles.Add(RowStyle.AutoSize());
        table.Controls.Add(row);

        var host = new Panel { Padding = Thickness.Empty };
        host.Controls.Add(table);

        using var scene = HeadlessScene.Create(host, 300f, 600f);

        Assert.AreEqual(
            content,
            row.Height,
            0.01f,
            "the AutoSize row holds the panel, and the panel holds what fills it");
        Assert.AreEqual(600f - content, row.Top, 0.01f, "so the row sits at the bottom of the table");
    }

    /// <summary>
    /// A panel has no padding unless one is assigned, so a child at an offset measures its extent
    /// with no inset at all. The 8 px default used to add 16 px to every auto-sized panel here.
    /// </summary>
    [TestMethod]
    public void APanelWithNoPaddingMeasuresItsChildrenWithNoInset()
    {
        var child = new FixedControl(new SKSize(20f, 10f))
        {
            Bounds = new SKRect(10f, 10f, 30f, 20f),
        };

        var panel = new Panel { AutoSize = true };

        Assert.AreEqual(Thickness.Empty, panel.Padding, "a panel brings no padding of its own");
        panel.Controls.Add(child);

        var measured = panel.Measure(Roomy);

        Assert.AreEqual(30f, measured.Width, 0.01f, "the extent runs to the child's right edge, with no inset");
        Assert.AreEqual(20f, measured.Height, 0.01f, "and to its bottom edge");
    }

    /// <summary>
    /// The reported symptom: an auto-sized panel around a gauge-sized child measured 58.25 where
    /// the child measured 42.25, and the missing 16 px was the old default padding.
    /// </summary>
    [TestMethod]
    public void AnAutoSizedPanelHoldingAGaugeSizedChildMeasuresTheChildHeight()
    {
        var child = new FixedControl(new SKSize(42.25f, 42.25f));
        var panel = new Panel { AutoSize = true };
        panel.Controls.Add(child);

        var measured = panel.Measure(Roomy);

        Assert.AreEqual(42.25f, measured.Height, 0.01f, "the panel is the gauge's height, not 16 px more");
        Assert.AreEqual(42.25f, measured.Width, 0.01f, "and the width carries no inset either");
    }

    /// <summary>
    /// The rule itself did not change: a panel that assigns a padding is measured with it.
    /// </summary>
    [TestMethod]
    public void AssigningPaddingStillMeasuresWithIt()
    {
        var child = new FixedControl(new SKSize(42.25f, 42.25f));
        var panel = new Panel
        {
            AutoSize = true,
            Padding = new Thickness(8f),
        };
        panel.Controls.Add(child);

        var measured = panel.Measure(Roomy);

        Assert.AreEqual(58.25f, measured.Height, 0.01f, "8 px on each side is room the panel still holds");
        Assert.AreEqual(58.25f, measured.Width, 0.01f, "and the width with it");
    }

    /// <summary>A control of a size of its own, which is what a measurement answers around.</summary>
    private sealed class FixedControl(SKSize size) : Control
    {
        protected override SKSize MeasureContent(SKSize availableSize) => size;
    }
}
