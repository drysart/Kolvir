using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// A percent track is a share of leftover room at arrange time and content at measure time: what the
/// table reports as its size never includes a share of the room it was only offered.
/// </summary>
/// <remarks>
/// The headline case is the one an application hit: spacer rows around two content rows, inside a
/// table that has no size of its own. The spacers have a job - they centre the content in whatever
/// height the table is given - and that job depends on both halves of the rule, so the test asserts
/// the measured size, the arranged size and the arranged positions together.
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class TablePercentMeasureTests : HeadlessTestBase
{
    /// <summary>
    /// A gauge sets the outer row's height, the inner table fills that row, and its two empty percent
    /// rows split the leftover so the content is centred. The whole shape depends on the inner table
    /// measuring as tall as its content rather than as tall as the room it was offered.
    /// </summary>
    [TestMethod]
    public void AGaugeSetsTheRowAndTheEmptyPercentRowsCentreTheContentInIt()
    {
        using (TestFont.Pin())
        {
            const float contentRow = 8f;
            const float content = contentRow * 2f;

            var gauge = new Gauge();
            float gaugeHeight = gauge.Measure(new SKSize(800f, 600f)).Height;
            Assert.IsTrue(
                gaugeHeight > content,
                $"the gauge has to be taller than the inner content for this case: {gaugeHeight} against {content}");

            var first = Fixed(column: 0, row: 1, width: 60f, height: contentRow);
            var second = Fixed(column: 0, row: 2, width: 60f, height: contentRow);

            var inner = Table();
            inner.AutoSize = true;
            inner.ColumnStyles.Add(ColumnStyle.Percent(100f));
            inner.RowStyles.Add(RowStyle.Percent(50f));
            inner.RowStyles.Add(RowStyle.AutoSize());
            inner.RowStyles.Add(RowStyle.AutoSize());
            inner.RowStyles.Add(RowStyle.Percent(50f));
            inner.Controls.Add(first);
            inner.Controls.Add(second);

            var outer = Table();
            outer.ColumnStyles.Add(ColumnStyle.AutoSize());
            outer.ColumnStyles.Add(ColumnStyle.AutoSize());
            outer.ColumnStyles.Add(ColumnStyle.AutoSize());
            outer.RowStyles.Add(RowStyle.AutoSize());
            outer.RowStyles.Add(RowStyle.AutoSize());
            outer.Add(gauge, 0, 1);
            outer.Add(inner, 2, 1);

            using var scene = HeadlessScene.Create(outer, 800f, 600f);

            // 1. The inner table asks for its content, not for the six hundred pixels it was measured
            //    against when the outer table asked how tall its row had to be.
            Assert.AreEqual(
                content,
                inner.DesiredSize.Height,
                0.01f,
                $"the inner table reports its content; it measured against {outer.Height} of available height");

            // 2 and 3. The row is the gauge's height, which the inner table then fills. Before the
            //    fix the inner table's measurement was about the parent's height and it dragged the
            //    row out to that instead.
            Assert.AreEqual(gaugeHeight, gauge.Height, 0.01f, "the row is the gauge's own height");
            Assert.AreEqual(gaugeHeight, inner.Height, 0.01f, "and the docked inner table is arranged at it");

            // 4. The empty percent rows split what the content leaves, which is what centres it.
            float offset = (gaugeHeight - content) / 2f;
            Assert.AreEqual(offset, first.Top, 0.01f, "the first content row is centred");
            Assert.AreEqual(offset + contentRow, second.Top, 0.01f, "and the second follows it");
        }
    }

    /// <summary>
    /// The user's simpler shape: empty percent rows above and below two content rows, measured with a
    /// definite basis. The table reports the content height, not the height it was offered.
    /// </summary>
    [TestMethod]
    public void EmptyPercentRowsAroundContentMeasureAsTheContent()
    {
        var table = AutoSizedTable();
        table.ColumnStyles.Add(ColumnStyle.Percent(100f));
        table.RowStyles.Add(RowStyle.Percent(50f));
        table.RowStyles.Add(RowStyle.AutoSize());
        table.RowStyles.Add(RowStyle.AutoSize());
        table.RowStyles.Add(RowStyle.Percent(50f));
        table.Controls.Add(Fixed(column: 0, row: 1, width: 40f, height: 20f));
        table.Controls.Add(Fixed(column: 0, row: 2, width: 40f, height: 30f));

        using var scene = HeadlessScene.Create(Host(table), 800f, 600f);

        // Fifty, not the six hundred the table was handed: the two percent rows are empty and so ask
        // for nothing, and the size the table reports is its tracks' minimums.
        Assert.AreEqual(50f, table.DesiredSize.Height, 0.01f, "the content height, not the available height");
        Assert.AreEqual(50f, table.Height, 0.01f, "and the AutoSize host arranges it at what it measured");
    }

    /// <summary>The same rule across the other axis: empty percent columns report nothing.</summary>
    [TestMethod]
    public void EmptyPercentColumnsBetweenContentMeasureAsTheContent()
    {
        var table = AutoSizedTable();
        table.RowStyles.Add(RowStyle.AutoSize());
        table.ColumnStyles.Add(ColumnStyle.Percent(50f));
        table.ColumnStyles.Add(ColumnStyle.AutoSize());
        table.ColumnStyles.Add(ColumnStyle.AutoSize());
        table.ColumnStyles.Add(ColumnStyle.Percent(50f));
        table.Controls.Add(Fixed(column: 1, row: 0, width: 40f, height: 20f));
        table.Controls.Add(Fixed(column: 2, row: 0, width: 60f, height: 20f));

        using var scene = HeadlessScene.Create(Host(table), 800f, 600f);

        Assert.AreEqual(100f, table.DesiredSize.Width, 0.01f, "the content width, not the available width");
    }

    /// <summary>
    /// A percent track with something in it reports at least what it holds, including the half of a
    /// cell that spans it and an AutoSize track: the table is never narrower than the cell it has to
    /// hold, whichever of the two tracks a layout pass would have loaded the room onto.
    /// </summary>
    [TestMethod]
    public void APercentTrackHoldingContentMeasuresAtLeastItsContent()
    {
        var table = AutoSizedTable();
        table.ColumnStyles.Add(ColumnStyle.Percent(100f));
        table.RowStyles.Add(RowStyle.Percent(100f));
        table.Controls.Add(Fixed(column: 0, row: 0, width: 70f, height: 30f));

        using (var scene = HeadlessScene.Create(Host(table), 800f, 600f))
        {
            Assert.AreEqual(30f, table.DesiredSize.Height, 0.01f, "the row is what the row holds");
            Assert.AreEqual(70f, table.DesiredSize.Width, 0.01f, "and so is the column");
        }

        var spanning = AutoSizedTable();
        spanning.ColumnStyles.Add(ColumnStyle.AutoSize());
        spanning.ColumnStyles.Add(ColumnStyle.Percent(100f));
        spanning.RowStyles.Add(RowStyle.AutoSize());
        var cell = Fixed(column: 0, row: 0, width: 60f, height: 20f);
        spanning.Controls.Add(cell);
        spanning.SetCellSpan(cell, 2, 1);

        using (var second = HeadlessScene.Create(Host(spanning), 800f, 600f))
        {
            Assert.AreEqual(
                60f,
                spanning.DesiredSize.Width,
                0.01f,
                "a cell across both tracks still asks for what it holds");
        }
    }

    /// <summary>
    /// An unbounded basis has no leftover to share, so it distributes nothing: the answer is the
    /// content, and a zero percent is harmless rather than infinity times zero.
    /// </summary>
    [TestMethod]
    public void AnUnboundedBasisMeasuresTheContentAndPercentZeroIsHarmless()
    {
        var table = AutoSizedTable();
        table.ColumnStyles.Add(ColumnStyle.Percent(100f));
        table.RowStyles.Add(RowStyle.Percent(0f));
        table.RowStyles.Add(RowStyle.AutoSize());
        table.RowStyles.Add(RowStyle.Percent(50f));
        table.Controls.Add(Fixed(column: 0, row: 1, width: 70f, height: 25f));

        using var scene = HeadlessScene.Create(table, 400f, 300f);

        var measured = table.Measure(new SKSize(float.PositiveInfinity, float.PositiveInfinity));

        Assert.IsFalse(float.IsNaN(measured.Width), "a zero percent against no room is not NaN");
        Assert.IsFalse(float.IsNaN(measured.Height), "a zero percent against no room is not NaN");
        Assert.IsTrue(float.IsFinite(measured.Width), $"the width is finite rather than {measured.Width}");
        Assert.IsTrue(float.IsFinite(measured.Height), $"the height is finite rather than {measured.Height}");
        Assert.AreEqual(70f, measured.Width, 0.01f);
        Assert.AreEqual(25f, measured.Height, 0.01f, "the content, with the empty percent rows contributing nothing");
    }

    /// <summary>
    /// A table that has a size arranges its percent tracks as shares of the leftover room, which this
    /// change does not touch: the same cells land on the same pixels as before it.
    /// </summary>
    [TestMethod]
    public void ADefiniteSizeStillArrangesPercentTracksAsShares()
    {
        var table = Table();
        table.ColumnStyles.Add(ColumnStyle.Percent(50f));
        table.ColumnStyles.Add(ColumnStyle.Percent(50f));
        table.RowStyles.Add(RowStyle.Percent(50f));
        table.RowStyles.Add(RowStyle.Percent(50f));

        var topLeft = Filling(column: 0, row: 0);
        var topRight = Filling(column: 1, row: 0);
        var bottomLeft = Filling(column: 0, row: 1);
        var bottomRight = Filling(column: 1, row: 1);
        table.Controls.Add(topLeft);
        table.Controls.Add(topRight);
        table.Controls.Add(bottomLeft);
        table.Controls.Add(bottomRight);

        using var scene = HeadlessScene.Create(table, 200f, 100f);

        Assert.AreEqual(new SKRect(0f, 0f, 100f, 50f), topLeft.Bounds);
        Assert.AreEqual(new SKRect(100f, 0f, 200f, 50f), topRight.Bounds);
        Assert.AreEqual(new SKRect(0f, 50f, 100f, 100f), bottomLeft.Bounds);
        Assert.AreEqual(new SKRect(100f, 50f, 200f, 100f), bottomRight.Bounds);
    }

    /// <summary>
    /// A child in a percent column is measured at its column's share, so a wrapping label reports the
    /// lines it will draw and its row is tall enough for them. This is what the provisional
    /// distribution exists for: without it the label is measured as if it had the whole table.
    /// </summary>
    [TestMethod]
    public void AWrappingChildInAPercentColumnIsMeasuredAtTheColumnsShare()
    {
        using (TestFont.Pin())
        {
            var label = new RichLabel
            {
                Text = "The quick brown fox jumps over the lazy dog and keeps on running until the sentence has wrapped several times over",
                TableColumn = 1,
                TableRow = 0,
            };

            var table = AutoSizedTable();
            table.ColumnStyles.Add(ColumnStyle.Absolute(300f));
            table.ColumnStyles.Add(ColumnStyle.Percent(100f));
            table.RowStyles.Add(RowStyle.AutoSize());
            table.Controls.Add(label);

            using var scene = HeadlessScene.Create(Host(table), 400f, 400f);

            // The percent column is what the fixed column leaves, so the label is measured at 100 px.
            float atShare = label.Measure(new SKSize(100f, 400f)).Height;
            float atWholeTable = label.Measure(new SKSize(400f, 400f)).Height;

            Assert.IsTrue(
                atShare > atWholeTable,
                $"the text has to wrap at the share: {atShare} at 100 against {atWholeTable} at 400");

            Assert.AreEqual(
                atShare,
                table.DesiredSize.Height,
                0.5f,
                "the row is as tall as the wrapped text, not as tall as its single line");
        }
    }

    private static TableLayoutPanel Table() => new()
    {
        Dock = DockStyle.Fill,
        Padding = Thickness.Empty,
        CellPadding = Thickness.Empty,
    };

    /// <summary>A table that reports its own size, with no tracks declared yet.</summary>
    private static TableLayoutPanel AutoSizedTable()
    {
        var table = Table();
        table.Dock = DockStyle.Top;
        table.AutoSize = true;
        return table;
    }

    /// <summary>A host whose only child is the table, so the table is measured and arranged.</summary>
    private static Panel Host(TableLayoutPanel table)
    {
        var host = new Panel { Padding = Thickness.Empty };
        host.Controls.Add(table);
        return host;
    }

    /// <summary>A child at a fixed size, so a track has a known number to hold.</summary>
    private static Panel Fixed(int column, int row, float width, float height) => new()
    {
        Width = width,
        Height = height,
        Padding = Thickness.Empty,
        TableColumn = column,
        TableRow = row,
    };

    private static Panel Filling(int column, int row) => new()
    {
        Padding = Thickness.Empty,
        Dock = DockStyle.Fill,
        TableColumn = column,
        TableRow = row,
    };
}
