using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// A control that has been given a width or a height in pixels draws in that box and clips its content
/// to it, so the box is the size it reports when a container asks how big it wants to be.
/// </summary>
/// <remarks>
/// <para>
/// The reported defect: a panel given <c>Height = 47</c> whose children came to about 75 reported the
/// 75, so every container above it - an AutoSize row, a stack, the window - honoured a height the panel
/// never drew in.
/// </para>
/// <para>
/// The four cases below are one rule read four ways: the box beats the content in both directions, a
/// <see cref="Control.MinimumSize"/> and a <see cref="Control.MaximumSize"/> still clamp it last, and a
/// request that is not a number - a percentage, <c>auto</c>, or nothing at all - leaves the answer to
/// the content exactly as before. Everything here is asserted through <see cref="Control.Measure"/> and
/// through a container's answer, never against a panel's internal arithmetic.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class ExplicitSizeMeasureTests : HeadlessTestBase
{
    /// <summary>The size the controls are given, which is not the size of their content.</summary>
    private const float Box = 47f;

    /// <summary>What the content in these tests comes to: larger than <see cref="Box"/> on both axes.</summary>
    private const float Content = 75f;

    private static readonly SKSize Room = new(400f, 800f);

    // ---- the reported shape ----

    /// <summary>
    /// A panel given a height reports it, whether it is larger than its content or smaller: the same
    /// panel measures its content until it is given a height, and the box from then on.
    /// </summary>
    [TestMethod]
    public void APanelGivenAHeightMeasuresThatBoxAndNotItsTallerContent()
    {
        var panel = TallPanel();

        Assert.AreEqual(
            Content,
            panel.Measure(Room).Height,
            0.01f,
            "with no height of its own the panel is as tall as the content it holds");

        panel.Height = Box;

        Assert.AreEqual(
            Box,
            panel.Measure(Room).Height,
            0.01f,
            "given a height the panel draws in that box and clips its content to it, so that is what it reports");
    }

    /// <summary>The same along the other axis.</summary>
    [TestMethod]
    public void APanelGivenAWidthMeasuresThatBoxAndNotItsWiderContent()
    {
        var panel = WidePanel();

        Assert.AreEqual(
            Content,
            panel.Measure(Room).Width,
            0.01f,
            "with no width of its own the panel is as wide as the content it holds");

        panel.Width = Box;

        Assert.AreEqual(
            Box,
            panel.Measure(Room).Width,
            0.01f,
            "given a width the panel draws in that box and clips its content to it, so that is what it reports");
    }

    /// <summary>
    /// The reported consequence: an AutoSize row holds the panel at the height it was given, not at the
    /// height of what is inside it.
    /// </summary>
    [TestMethod]
    public void AnAutoSizeRowHoldsAPanelAtTheHeightItWasGiven()
    {
        var panel = TallPanel();
        panel.Height = Box;

        var table = Table();
        table.RowStyles.Add(RowStyle.AutoSize());
        table.Controls.Add(panel);

        Assert.AreEqual(
            Box,
            table.Measure(Room).Height,
            0.01f,
            "the row is as tall as the panel's box, which is all the panel draws in");
    }

    /// <summary>The same for an AutoSize column and a panel given a width.</summary>
    [TestMethod]
    public void AnAutoSizeColumnHoldsAPanelAtTheWidthItWasGiven()
    {
        var panel = WidePanel();
        panel.Width = Box;

        var table = Table();
        table.ColumnStyles.Add(ColumnStyle.AutoSize());
        table.Controls.Add(panel);

        Assert.AreEqual(
            Box,
            table.Measure(Room).Width,
            0.01f,
            "the column is as wide as the panel's box, which is all the panel draws in");
    }

    /// <summary>
    /// A box larger than the content is still the box: a control given room it does not fill reports
    /// the room it was given, because that is the rectangle it draws in.
    /// </summary>
    [TestMethod]
    public void AnExplicitSizeLargerThanTheContentIsReported()
    {
        var roomy = Box + Content;

        var panel = TallPanel();
        panel.Height = roomy;
        panel.Width = roomy;

        var measured = panel.Measure(Room);

        Assert.AreEqual(roomy, measured.Height, 0.01f, "a height larger than the content is the box, and the box is the answer");
        Assert.AreEqual(roomy, measured.Width, 0.01f, "and so is a width larger than the content");
    }

    // ---- the clamps still come last ----

    /// <summary>A floor above the explicit height beats it, exactly as it beats a content height.</summary>
    [TestMethod]
    public void AMinimumSizeAboveTheExplicitHeightWins()
    {
        var panel = TallPanel();
        panel.Height = Box;
        panel.MinimumSize = new SKSize(0f, Box + 20f);

        Assert.AreEqual(
            Box + 20f,
            panel.Measure(Room).Height,
            0.01f,
            "an explicit floor is still the last word on how small the control may be");
    }

    /// <summary>A ceiling below the explicit height beats it, exactly as it beats a content height.</summary>
    [TestMethod]
    public void AMaximumSizeBelowTheExplicitHeightWins()
    {
        var panel = TallPanel();
        panel.Height = Box;
        panel.MaximumSize = new SKSize(float.PositiveInfinity, Box - 20f);

        Assert.AreEqual(
            Box - 20f,
            panel.Measure(Room).Height,
            0.01f,
            "an explicit ceiling is still the last word on how large the control may be");
    }

    // ---- what a request that is not a number leaves behind ----

    /// <summary>A share of the parent is the layout's to answer, so the control reports its content.</summary>
    [TestMethod]
    public void APercentageHeightStillMeasuresTheContent()
    {
        var panel = TallPanel();
        panel.Height = ControlLength.Percent(50);

        Assert.AreEqual(
            Content,
            panel.Measure(Room).Height,
            0.01f,
            "a percentage is not a box the control was given, so the content is what it reports");
    }

    /// <summary><c>auto</c> is the request to be sized to content, which is what a measure already answers.</summary>
    [TestMethod]
    public void AnAutoHeightStillMeasuresTheContent()
    {
        var panel = TallPanel();
        panel.Height = ControlLength.Auto;

        Assert.AreEqual(
            Content,
            panel.Measure(Room).Height,
            0.01f,
            "auto asks for the content, so the content is what it reports");
    }

    /// <summary>A control that was given nothing at all measures its content, as it always did.</summary>
    [TestMethod]
    public void AControlWithNoRequestMeasuresItsContent()
    {
        var panel = new Panel { Padding = Thickness.Empty };
        panel.Controls.Add(new Panel { Width = Content, Height = Content, Padding = Thickness.Empty });

        var measured = panel.Measure(Room);

        Assert.AreEqual(Content, measured.Height, 0.01f, "nothing was asked for, so the content decides the height");
        Assert.AreEqual(Content, measured.Width, 0.01f, "and the width");
    }

    /// <summary>
    /// A percentage or auto assigned over an explicit size stops being a box: the request a parent or a
    /// measure answers replaces the number rather than sitting under it.
    /// </summary>
    [TestMethod]
    public void ARequestAssignedOverAnExplicitSizeMeasuresTheContentAgain()
    {
        var panel = TallPanel();
        panel.Height = Box;

        Assert.AreEqual(Box, panel.Measure(Room).Height, 0.01f, "the box is the answer to start with");

        panel.Height = ControlLength.Auto;

        Assert.AreEqual(
            Content,
            panel.Measure(Room).Height,
            0.01f,
            "and once the height is auto again there is no box left to report");
    }

    private static TableLayoutPanel Table() => new()
    {
        Dock = DockStyle.Fill,
        Padding = Thickness.Empty,
        CellPadding = Thickness.Empty,
    };

    /// <summary>A panel holding content that is taller than <see cref="Box"/>, and no size of its own.</summary>
    private static Panel TallPanel()
    {
        var panel = new Panel { Padding = Thickness.Empty };
        panel.Controls.Add(new Panel { Width = 10f, Height = Content, Padding = Thickness.Empty });
        return panel;
    }

    /// <summary>A panel holding content that is wider than <see cref="Box"/>, and no size of its own.</summary>
    private static Panel WidePanel()
    {
        var panel = new Panel { Padding = Thickness.Empty };
        panel.Controls.Add(new Panel { Width = Content, Height = 10f, Padding = Thickness.Empty });
        return panel;
    }
}
