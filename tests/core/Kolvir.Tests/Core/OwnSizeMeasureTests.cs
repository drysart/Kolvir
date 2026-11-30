using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// A container clamps a track - or a run - by the size its child asked for, never by the rectangle it
/// arranged the child into. An arrangement is the container's own decision about the last pass, so a
/// measurement taken from it can only ratchet: every pass that grew a track would keep it grown.
/// </summary>
/// <remarks>
/// <para>
/// The two cases are the same defect in two containers. A table's AutoSize track and a percent track's
/// content minimum used to be at least the child's arranged bounds, and a stack's run used to be as
/// long as the child's arranged length. Both now read the request: a number of pixels is a size of the
/// child's own, and <c>auto</c> - which means "size me to my content" - or a percentage is answered by
/// a measurement.
/// </para>
/// <para>
/// The user's shape is the last case: a table that is as tall as its content, in a vertical stack. A
/// percent row holding a dock-filled child used to measure the child's arranged height, so the table
/// reported the height it had been arranged at, and the stack then held that height forever.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class OwnSizeMeasureTests : HeadlessTestBase
{
    /// <summary>What every child in these tests holds, so "the content" is one number.</summary>
    private const float Content = 40f;

    /// <summary>A height or width the child is arranged at before its content comes down.</summary>
    private const float Tall = 300f;

    // ---- TableLayoutPanel ----

    /// <summary>
    /// The reported defect: a table laid out at 200 by 300, with an empty percent row holding a
    /// dock-filled child that asked for <c>auto</c> height, measures 300 whatever it is asked for.
    /// </summary>
    [TestMethod]
    public void APercentRowMeasuresADockedAutoHeightChildAtItsContentNotItsArrangement()
    {
        var table = Table();
        var box = Docked(Content);
        table.RowStyles.Add(RowStyle.Percent(100f));
        table.Controls.Add(box);

        using var scene = HeadlessScene.Create(table, 200f, 300f);

        Assert.AreEqual(300f, box.Bounds.Height, 0.5f, "the cell is the whole height, so that is what the child was arranged at");

        Assert.AreEqual(
            Content,
            table.Measure(new SKSize(200f, 50f)).Height,
            0.01f,
            "the row asks for its content, not for the 300 it was arranged at");

        Assert.AreEqual(
            Content,
            table.Measure(new SKSize(200f, 20f)).Height,
            0.01f,
            "asking a smaller room does not bring the arrangement back either");

        // The arrangement grows, which is the direction the ratchet used to be locked in.
        scene.Resize(200f, 500f);
        Assert.AreEqual(500f, box.Bounds.Height, 0.5f, "the child is arranged at the taller cell");

        Assert.AreEqual(
            Content,
            table.Measure(new SKSize(200f, 50f)).Height,
            0.01f,
            "and the row is still its content after the table was arranged taller");
    }

    /// <summary>
    /// <c>auto</c> is the declaration that asks to be sized to content, so the height the table
    /// reports must not depend on how tall it happened to be arranged: 30 and 300 answer the same.
    /// </summary>
    [TestMethod]
    public void ADockedAutoHeightChildMeasuresTheSameAtAThirtiethOfTheHeightAsAtTheWholeOfIt()
    {
        Assert.AreEqual(
            MeasuredAfterArrangingAt(30f),
            MeasuredAfterArrangingAt(300f),
            0.01f,
            "the height the table was arranged at is not part of what it measures");

        static float MeasuredAfterArrangingAt(float height)
        {
            var table = Table();
            var box = Docked(Content);
            table.RowStyles.Add(RowStyle.Percent(100f));
            table.Controls.Add(box);

            using var scene = HeadlessScene.Create(table, 200f, height);

            Assert.AreEqual(height, box.Bounds.Height, 0.5f, $"the docked child is arranged at the {height} px cell");

            return table.Measure(new SKSize(200f, 50f)).Height;
        }
    }

    /// <summary>
    /// The protection the clamp existed for, and it must not regress: a child that asked for more
    /// pixels than its content needs keeps the track at least that big.
    /// </summary>
    [TestMethod]
    public void AnAbsoluteHeightTallerThanTheContentStillGrowsTheRow()
    {
        var table = Table();
        table.RowStyles.Add(RowStyle.AutoSize());
        table.Controls.Add(new Panel { Width = 10f, Height = 80f, Padding = Thickness.Empty });

        using var scene = HeadlessScene.Create(table, 200f, 300f);

        Assert.AreEqual(
            80f,
            table.Measure(new SKSize(200f, 300f)).Height,
            0.01f,
            "the child asked for 80 px and holds nothing, so the row is 80");
    }

    /// <summary>
    /// A child that asked for fewer pixels than its content needs still grows the row by the pixels it
    /// asked for - and no further. Its content is clipped to the box it was given, so 20 is what it
    /// reports and 20 is what the row holds.
    /// </summary>
    [TestMethod]
    public void AnAbsoluteHeightShorterThanTheContentMeasuresTheBoxItWasGiven()
    {
        var box = new Panel { Width = 10f, Height = 20f, Padding = Thickness.Empty };
        box.Controls.Add(new Panel { Width = 10f, Height = 60f, Padding = Thickness.Empty });

        var table = Table();
        table.RowStyles.Add(RowStyle.AutoSize());
        table.Controls.Add(box);

        using var scene = HeadlessScene.Create(table, 200f, 300f);

        Assert.AreEqual(
            20f,
            table.Measure(new SKSize(200f, 300f)).Height,
            0.01f,
            "the child asked for 20 px and clips its 60 px of content to it, so the row holds the 20");
    }

    // ---- StackPanel ----

    /// <summary>
    /// A vertical stack used to answer with the rectangle it had arranged its child into, so a child
    /// that asked for <c>auto</c> height was reported as tall as the run was, and the run could only
    /// follow the arrangement it had already made.
    /// </summary>
    [TestMethod]
    public void AVerticalStackMeasuresAnAutoHeightChildAtItsContentNotItsArrangement()
    {
        var box = new Panel { Height = ControlLength.Auto, Padding = Thickness.Empty };
        var content = new Panel { Width = 10f, Height = Tall, Padding = Thickness.Empty };
        box.Controls.Add(content);

        var stack = new StackPanel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        stack.Controls.Add(box);

        // The run is arranged at the content's own height to start with.
        using var scene = HeadlessScene.Create(stack, 400f, 600f);
        Assert.AreEqual(Tall, box.Bounds.Height, 0.5f, "the child was arranged at the height it measured");

        // The content shrinks, and the offered size is not the one the arrangement was measured at, so
        // the measurement has to be taken again rather than read off the arranged rectangle.
        content.Height = Content;

        Assert.AreEqual(
            Content,
            stack.Measure(new SKSize(400f, 300f)).Height,
            0.01f,
            "the run is as tall as its child's content, not as tall as the child was arranged");

        Assert.AreEqual(
            Content,
            stack.Measure(new SKSize(400f, 100f)).Height,
            0.01f,
            "and it stays content-sized when the room offered is smaller");
    }

    /// <summary>
    /// The mirror along the other axis: a horizontal run answered with the width it had arranged its
    /// child at rather than with the width the child asks for.
    /// </summary>
    [TestMethod]
    public void AHorizontalStackMeasuresAnAutoWidthChildAtItsContentNotItsArrangement()
    {
        var box = new Panel { Width = ControlLength.Auto, Padding = Thickness.Empty };
        var content = new Panel { Width = Tall, Height = 10f, Padding = Thickness.Empty };
        box.Controls.Add(content);

        var stack = new StackPanel
        {
            Dock = DockStyle.Fill,
            Padding = Thickness.Empty,
            Orientation = StackOrientation.Horizontal,
        };
        stack.Controls.Add(box);

        using var scene = HeadlessScene.Create(stack, 600f, 400f);
        Assert.AreEqual(Tall, box.Bounds.Width, 0.5f, "the child was arranged at the width it measured");

        content.Width = 60f;

        Assert.AreEqual(
            60f,
            stack.Measure(new SKSize(400f, 400f)).Width,
            0.01f,
            "the run is as wide as its child's content, not as wide as the child was arranged");

        Assert.AreEqual(
            60f,
            stack.Measure(new SKSize(200f, 400f)).Width,
            0.01f,
            "and it stays content-sized when the room offered is smaller");
    }

    /// <summary>
    /// The user's structure: a table that is as tall as its content, inside a vertical stack. The table
    /// was reported - and so the stack held it - at the height it had been arranged at, which is why
    /// the box could grow and never come back down.
    /// </summary>
    [TestMethod]
    public void AVerticalStackMeasuresAnAutoHeightTableAtWhatItMeasuresNotAtItsArrangement()
    {
        var table = Table();
        table.Dock = DockStyle.None;
        table.Height = ControlLength.Auto;
        var box = Docked(Tall);
        table.RowStyles.Add(RowStyle.Percent(100f));
        table.Controls.Add(box);

        var stack = new StackPanel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        stack.Controls.Add(table);

        using var scene = HeadlessScene.Create(stack, 400f, 600f);
        Assert.AreEqual(Tall, table.Bounds.Height, 0.5f, "the percent row filled the table at the height it measured");

        box.Controls[0].Height = Content;

        Assert.AreEqual(
            Content,
            stack.Measure(new SKSize(400f, 300f)).Height,
            0.01f,
            "the stack is as tall as the table measures, not as tall as the table was arranged");
    }

    private static TableLayoutPanel Table() => new()
    {
        Dock = DockStyle.Fill,
        Padding = Thickness.Empty,
        CellPadding = Thickness.Empty,
    };

    /// <summary>A cell-filling child that asked for <c>auto</c> height, holding one fixed-size child.</summary>
    private static Panel Docked(float height)
    {
        var box = new Panel { Dock = DockStyle.Fill, Height = ControlLength.Auto, Padding = Thickness.Empty };
        box.Controls.Add(new Panel { Width = 10f, Height = height, Padding = Thickness.Empty });
        return box;
    }
}
