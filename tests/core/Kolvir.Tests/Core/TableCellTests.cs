using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// Cell positions, spans and padding are attached to the control rather than held by the table,
/// which is what lets them be set in the initializer that creates the control.
/// </summary>
[TestClass]
[TestCategory("Core")]
public sealed class TableCellTests
{
    [TestMethod]
    public void ACellSetInTheInitializerPlacesTheControl()
    {
        using var table = Grid();
        using var header = Filling(column: 0, row: 0);
        using var body = Filling(column: 0, row: 1);

        table.Controls.Add(header);
        table.Controls.Add(body);

        using var scene = HeadlessScene.Create(table, 200f, 130f);

        Assert.AreEqual(new SKRect(0f, 0f, 60f, 30f), header.Bounds, "the absolute row, in the absolute column");
        Assert.AreEqual(new SKRect(0f, 30f, 60f, 130f), body.Bounds, "the percent row takes the rest");
    }

    [TestMethod]
    public void ACellSetInTheInitializerReachesTheRightColumn()
    {
        using var table = Grid();
        using var left = Filling(column: 0, row: 1);
        using var right = Filling(column: 1, row: 1);

        table.Controls.Add(left);
        table.Controls.Add(right);

        using var scene = HeadlessScene.Create(table, 210f, 130f);

        Assert.AreEqual(new SKRect(0f, 30f, 60f, 130f), left.Bounds, "the absolute column keeps its pixels");
        Assert.AreEqual(new SKRect(60f, 30f, 210f, 130f), right.Bounds, "the percent column takes the rest");
    }

    [TestMethod]
    public void AnUnsetCellIsTheFirstOne()
    {
        using var table = Grid();
        using var child = new Panel();

        table.Controls.Add(child);

        Assert.AreEqual((0, 0), table.GetCellPosition(child));
        Assert.AreEqual(TableRowOrColumnSpec.At(0), child.TableColumn);
        Assert.AreEqual(TableRowOrColumnSpec.At(0), child.TableRow);
    }

    [TestMethod]
    public void SettingTheCellOfAChildAlreadyInTheTableMovesIt()
    {
        using var table = Grid();
        using var child = Filling(column: 0, row: 0);
        table.Controls.Add(child);

        using var scene = HeadlessScene.Create(table, 200f, 130f);
        Assert.AreEqual(new SKRect(0f, 0f, 60f, 30f), child.Bounds, "the first cell to start with");

        // No PerformLayout here: the property is the whole of the API, so it has to be the thing that
        // lays the table out again.
        child.TableRow = 1;

        Assert.AreEqual(new SKRect(0f, 30f, 60f, 130f), child.Bounds);
    }

    [TestMethod]
    public void SettingTheCellBeforeTheAddLaysOutTheSameAsSettingItAfter()
    {
        // One scene per test, so both tables are laid out in the same one, side by side.
        using var host = new Panel
        {
            Padding = Thickness.Empty,
        };
        using var early = Placed(0f);
        using var late = Placed(210f);

        using var earlyChild = Filling(column: 1, row: 1);
        early.Controls.Add(earlyChild);

        // The same child added first and moved afterwards: the order a caller writes by hand when the
        // position has to be set from outside the initializer. Both orders have to land in one place,
        // so that moving a cell into the initializer changes nothing a render can see.
        using var lateChild = Filling(column: 0, row: 0);
        late.Controls.Add(lateChild);
        late.SetCellPosition(lateChild, 1, 1);

        host.Controls.Add(early);
        host.Controls.Add(late);

        using var scene = HeadlessScene.Create(host, 420f, 130f);

        Assert.AreEqual(new SKRect(60f, 30f, 210f, 130f), earlyChild.Bounds, "the cell given in the initializer");
        Assert.AreEqual(earlyChild.Bounds, lateChild.Bounds, "the cell moved after the add");
    }

    [TestMethod]
    public void TheCellGoesWithTheControlWhenItMovesToAnotherTable()
    {
        using var first = Grid();
        using var second = Grid();
        using var child = Filling(column: 1, row: 1);

        first.Controls.Add(child);
        Assert.AreEqual((1, 1), first.GetCellPosition(child));

        first.Controls.Remove(child);
        second.Controls.Add(child);

        Assert.AreEqual((1, 1), second.GetCellPosition(child), "the second table reads the same attached cell");
    }

    [TestMethod]
    public void APositionPastTheLastTrackClampsToIt()
    {
        using var table = Grid();
        using var child = Filling(column: 9, row: 9);
        table.Controls.Add(child);

        using var scene = HeadlessScene.Create(table, 210f, 130f);

        Assert.AreEqual(new SKRect(60f, 30f, 210f, 130f), child.Bounds, "the last cell, not an exception");
    }

    [TestMethod]
    public void TheTableKeepsNoStateOfItsOwnForAChild()
    {
        using var table = Grid();
        using var child = Filling(column: 1, row: 0);

        table.Controls.Add(child);
        table.Controls.Remove(child);

        // A table that had a map of children would still answer here, and would hold the child
        // alive for as long as it existed. The position is the control's, so it answers itself.
        Assert.AreEqual((1, 0), table.GetCellPosition(child));
        Assert.AreEqual(TableRowOrColumnSpec.At(1), child.TableColumn);
    }

    [TestMethod]
    public void ASpanCoversTheTracksBesideItsCell()
    {
        using var table = Grid();
        using var child = Filling(column: 0, row: 0, columnSpan: 2, rowSpan: 2);
        table.Controls.Add(child);

        using var scene = HeadlessScene.Create(table, 200f, 130f);

        Assert.AreEqual(new SKRect(0f, 0f, 200f, 130f), child.Bounds, "both columns and both rows");
        Assert.AreEqual((2, 2), table.GetCellSpan(child));
    }

    [TestMethod]
    public void ASpanStopsAtTheLastTrack()
    {
        using var table = Grid();
        using var child = Filling(column: 1, row: 1, columnSpan: 9, rowSpan: 9);
        table.Controls.Add(child);

        using var scene = HeadlessScene.Create(table, 200f, 130f);

        Assert.AreEqual(new SKRect(60f, 30f, 200f, 130f), child.Bounds, "the last cell, however far it asked to go");
    }

    [TestMethod]
    public void ASpanBelowOneTakesOneTrack()
    {
        using var table = Grid();
        using var child = Filling(column: 0, row: 0, columnSpan: 0, rowSpan: -4);
        table.Controls.Add(child);

        using var scene = HeadlessScene.Create(table, 200f, 130f);

        Assert.AreEqual(new SKRect(0f, 0f, 60f, 30f), child.Bounds);
        Assert.AreEqual((1, 1), table.GetCellSpan(child));
    }

    [TestMethod]
    public void TwoAutoSizeTracksShareTheWidthASpanningChildNeeds()
    {
        using var table = PlainGrid();
        using var wide = Sized(column: 0, row: 0, columnSpan: 2, width: 120f);
        using var right = Sized(column: 1, row: 0, columnSpan: 1, width: 10f);

        table.Controls.Add(wide);
        table.Controls.Add(right);

        using var scene = HeadlessScene.Create(table, 200f, 20f);

        Assert.AreEqual(new SKRect(0f, 0f, 120f, 20f), wide.Bounds, "the span is what has to fit");
        Assert.AreEqual(60f, right.Bounds.Left, "so each AutoSize column took half of it");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ASpanningChildAcrossAPercentColumnDoesNotWidenTheAutoSizeColumns(bool spanningFirst)
    {
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = Thickness.Empty,
            CellPadding = Thickness.Empty,
            ColumnStyles =
            {
                ColumnStyle.AutoSize(),
                ColumnStyle.Percent(100f),
                ColumnStyle.AutoSize(),
            },
            RowStyles =
            {
                RowStyle.AutoSize(),
                RowStyle.AutoSize(),
            },
        };

        using var left = Fixed(column: 0, row: 0, width: 32f, height: 32f);
        using var middle = Fixed(column: 1, row: 0, width: 40f, height: 20f);
        using var right = Fixed(column: 2, row: 0, width: 28f, height: 28f);
        using var spanning = Fixed(column: 0, row: 1, width: 200f, height: 20f);
        spanning.TableColumnSpan = 3;

        if (spanningFirst)
        {
            table.Controls.Add(spanning);
        }

        table.Controls.Add(left);
        table.Controls.Add(middle);
        table.Controls.Add(right);

        if (!spanningFirst)
        {
            table.Controls.Add(spanning);
        }

        using var scene = HeadlessScene.Create(table, 300f, 100f);

        Assert.AreEqual(new SKRect(0f, 0f, 32f, 32f), left.Bounds, "the first AutoSize column stays 32 wide");
        Assert.AreEqual(
            new SKRect(272f, 0f, 300f, 28f),
            right.Bounds,
            "the last AutoSize column stays 28 wide and the percent column takes the rest");
        Assert.AreEqual(
            new SKRect(0f, 32f, 200f, 52f),
            spanning.Bounds,
            "the spanning child fits inside the whole spanned cell without growing its neighbours");

        Assert.AreEqual(
            200f,
            table.Measure(new SKSize(1000f, 1000f)).Width,
            0.01f,
            "the measurement asks for the outer columns plus what the spanning cell needs beyond them");
    }

    [TestMethod]
    public void SettingTheSpanOfAChildAlreadyInTheTableWidensIt()
    {
        using var table = Grid();
        using var child = Filling(column: 0, row: 0);
        table.Controls.Add(child);

        using var scene = HeadlessScene.Create(table, 200f, 130f);
        Assert.AreEqual(new SKRect(0f, 0f, 60f, 30f), child.Bounds, "the one column to start with");

        // No PerformLayout here, for the same reason as the cell: the property is the whole API.
        child.TableColumnSpan = 2;

        Assert.AreEqual(new SKRect(0f, 0f, 200f, 30f), child.Bounds);
    }

    [TestMethod]
    public void ACellWithNoPaddingOfItsOwnTakesTheTables()
    {
        using var table = Filled(new Thickness(7f, 3f, 11f, 5f));
        using var child = Filling(column: 0, row: 0);
        table.Controls.Add(child);

        using var scene = HeadlessScene.Create(table, 200f, 100f);

        // 7/3/11/5 is nothing like the four-pixel default, so this is the table's number being read
        // rather than a copy of it that happens to agree.
        Assert.AreEqual(new SKRect(7f, 3f, 189f, 95f), child.Bounds);
        Assert.IsNull(child.TableCellPadding);
    }

    [TestMethod]
    public void AnOverrideChangesTheMeasuredSizeAndTheArrangedBounds()
    {
        using var table = AutoSizedGrid();
        using var child = Filling(column: 0, row: 0);
        child.MinimumSize = new SKSize(40f, 10f);
        child.TableCellPadding = new Thickness(12f, 2f, 12f, 2f);

        table.Controls.Add(child);

        using var scene = HeadlessScene.Create(table, 200f, 100f);

        var measured = table.Measure(new SKSize(float.PositiveInfinity, float.PositiveInfinity));

        Assert.AreEqual(64f, measured.Width, 0.01f, "40 px of content and 12 px either side of it");
        Assert.AreEqual(14f, measured.Height, 0.01f, "10 px of content and 2 px above and below it");
        Assert.AreEqual(new SKRect(12f, 2f, 52f, 12f), child.Bounds, "and the same box the measurement described");
    }

    [TestMethod]
    public void ARowIsTallEnoughForTheLargestPaddingInIt()
    {
        using var table = AutoSizedGrid(columns: 2);

        using var tight = Filling(column: 0, row: 0);
        tight.MinimumSize = new SKSize(20f, 20f);
        tight.TableCellPadding = new Thickness(2f);

        using var loose = Filling(column: 1, row: 0);
        loose.MinimumSize = new SKSize(20f, 30f);
        loose.TableCellPadding = new Thickness(10f);

        table.Controls.Add(tight);
        table.Controls.Add(loose);

        using var scene = HeadlessScene.Create(table, 400f, 200f);

        var measured = table.Measure(new SKSize(float.PositiveInfinity, float.PositiveInfinity));

        // One number for the whole row, so it is the taller of the two cells rather than either child's
        // own answer: 30 px of content plus 10 px twice, and not 20 plus 2 twice.
        Assert.AreEqual(50f, measured.Height, 0.01f);

        // And the row it measured is the row it arranges, so the child that asked for the most keeps
        // its whole box and leaves its bottom padding below it.
        Assert.AreEqual(30f, loose.Height, 0.01f, "the child whose cell is the taller one");
        Assert.AreEqual(40f, loose.Bounds.Bottom, 0.01f);
        Assert.AreEqual(46f, tight.Height, 0.01f, "the other fills the rest of the taller row");
        Assert.AreEqual(50f, tight.Bounds.Bottom + 2f, 0.01f, "and stops its own padding short of the row's bottom");
    }

    [TestMethod]
    public void SettingThePaddingOfAChildAlreadyInTheTableLaysItOutAgain()
    {
        using var table = Filled(new Thickness(4f));
        using var child = Filling(column: 0, row: 0);
        table.Controls.Add(child);

        using var scene = HeadlessScene.Create(table, 200f, 100f);
        Assert.AreEqual(new SKRect(4f, 4f, 196f, 96f), child.Bounds, "the table's padding to start with");

        // No PerformLayout here, for the same reason as the cell: the property is the whole API.
        child.TableCellPadding = new Thickness(1f);

        Assert.AreEqual(new SKRect(1f, 1f, 199f, 99f), child.Bounds);
    }

    [TestMethod]
    public void ClearingThePaddingGivesTheCellTheTablesBack()
    {
        using var table = Filled(new Thickness(4f));
        using var child = Filling(column: 0, row: 0);
        child.TableCellPadding = new Thickness(1f);
        table.Controls.Add(child);

        using var scene = HeadlessScene.Create(table, 200f, 100f);
        Assert.AreEqual(new SKRect(1f, 1f, 199f, 99f), child.Bounds);

        // The method pair, for the caller below C# 14 that the position pair exists for.
        table.SetCellPadding(child, null);

        Assert.IsNull(table.GetCellPadding(child));
        Assert.IsNull(child.TableCellPadding);
        Assert.AreEqual(new SKRect(4f, 4f, 196f, 96f), child.Bounds, "laid out again with the table's padding");
    }

    [TestMethod]
    public void APaddingSetOutsideATableIsKeptAndChangesNothing()
    {
        using var host = new Panel { Padding = Thickness.Empty };
        using var loose = new Panel { Dock = DockStyle.Fill, TableCellPadding = new Thickness(3f) };

        host.Controls.Add(loose);

        using var scene = HeadlessScene.Create(host, 100f, 60f);

        Assert.AreEqual(new Thickness(3f), loose.TableCellPadding, "the value goes with the control");
        Assert.AreEqual(new SKRect(0f, 0f, 100f, 60f), loose.Bounds, "a panel that lays nothing out per cell has no use for it");
    }

    [TestMethod]
    public void ASpanPadsTheSpannedBoxOnce()
    {
        using var table = Grid();
        using var child = Filling(column: 0, row: 0, columnSpan: 2, rowSpan: 2);
        child.TableCellPadding = new Thickness(5f, 5f, 7f, 3f);
        table.Controls.Add(child);

        using var scene = HeadlessScene.Create(table, 200f, 130f);

        // The whole four-cell box, deflated once - not each track in it, which would take 5 off
        // both columns and squeeze the child into the middle of its own cell.
        Assert.AreEqual(new SKRect(5f, 5f, 193f, 127f), child.Bounds);
    }

    [TestMethod]
    public void ACellsContentAlignmentDefaultsToTopLeft()
    {
        using var table = Filled(Thickness.Empty);
        using var child = Fixed(column: 0, row: 0, width: 20f, height: 10f);
        table.Controls.Add(child);

        using var scene = HeadlessScene.Create(table, 100f, 50f);

        Assert.AreEqual(ContentAlignment.TopLeft, child.TableCellContentAlignment);
        Assert.AreEqual(ContentAlignment.TopLeft, table.GetCellContentAlignment(child));
        Assert.AreEqual(new SKRect(0f, 0f, 20f, 10f), child.Bounds);
    }

    [TestMethod]
    [DataRow(ContentAlignment.TopLeft, 0f, 0f)]
    [DataRow(ContentAlignment.TopCenter, 40f, 0f)]
    [DataRow(ContentAlignment.TopRight, 80f, 0f)]
    [DataRow(ContentAlignment.MiddleLeft, 0f, 20f)]
    [DataRow(ContentAlignment.MiddleCenter, 40f, 20f)]
    [DataRow(ContentAlignment.MiddleRight, 80f, 20f)]
    [DataRow(ContentAlignment.BottomLeft, 0f, 40f)]
    [DataRow(ContentAlignment.BottomCenter, 40f, 40f)]
    [DataRow(ContentAlignment.BottomRight, 80f, 40f)]
    public void EveryContentAlignmentPlacesANonDockedChildInsideALargerCell(
        ContentAlignment alignment,
        float left,
        float top)
    {
        using var table = Filled(Thickness.Empty);
        using var child = Fixed(column: 0, row: 0, width: 20f, height: 10f);
        child.TableCellContentAlignment = alignment;
        table.Controls.Add(child);

        using var scene = HeadlessScene.Create(table, 100f, 50f);

        Assert.AreEqual(new SKRect(left, top, left + 20f, top + 10f), child.Bounds);
    }

    [TestMethod]
    public void ContentAlignmentUsesTheSpaceInsideTheCellsPadding()
    {
        using var table = Filled(new Thickness(5f));
        using var child = Fixed(column: 0, row: 0, width: 20f, height: 10f);
        child.TableCellContentAlignment = ContentAlignment.BottomCenter;
        table.Controls.Add(child);

        using var scene = HeadlessScene.Create(table, 100f, 50f);

        Assert.AreEqual(
            new SKRect(40f, 35f, 60f, 45f),
            child.Bounds,
            "centred across the padded cell and pinned to its padded bottom");
    }

    [TestMethod]
    public void ADockedChildIgnoresTheCellsContentAlignment()
    {
        using var table = Filled(Thickness.Empty);
        using var fill = Filling(column: 0, row: 0);
        fill.TableCellContentAlignment = ContentAlignment.BottomRight;
        using var right = Fixed(column: 0, row: 0, width: 20f, height: 10f);
        right.Dock = DockStyle.Right;
        right.TableCellContentAlignment = ContentAlignment.BottomRight;
        table.Controls.Add(fill);
        table.Controls.Add(right);

        using var scene = HeadlessScene.Create(table, 100f, 50f);

        Assert.AreEqual(new SKRect(0f, 0f, 100f, 50f), fill.Bounds, "Fill takes the whole cell");
        Assert.AreEqual(new SKRect(80f, 0f, 100f, 10f), right.Bounds, "Right keeps its edge");
    }

    [TestMethod]
    public void SettingTheAlignmentOfAChildAlreadyInTheTableLaysItOutAgain()
    {
        using var table = Filled(Thickness.Empty);
        using var child = Fixed(column: 0, row: 0, width: 20f, height: 10f);
        table.Controls.Add(child);

        using var scene = HeadlessScene.Create(table, 100f, 50f);
        Assert.AreEqual(new SKRect(0f, 0f, 20f, 10f), child.Bounds, "the top-left default to start with");

        // No PerformLayout here, for the same reason as the cell: the property is the whole API.
        child.TableCellContentAlignment = ContentAlignment.BottomRight;
        Assert.AreEqual(new SKRect(80f, 40f, 100f, 50f), child.Bounds);

        table.SetCellContentAlignment(child, ContentAlignment.TopLeft);
        Assert.AreEqual(ContentAlignment.TopLeft, table.GetCellContentAlignment(child));
        Assert.AreEqual(ContentAlignment.TopLeft, child.TableCellContentAlignment);
        Assert.AreEqual(new SKRect(0f, 0f, 20f, 10f), child.Bounds, "laid out again with the cleared alignment");
    }

    private static Panel Fixed(int column, int row, float width, float height) => new()
    {
        Padding = Thickness.Empty,
        Dock = DockStyle.None,
        Bounds = new SKRect(0f, 0f, width, height),
        TableColumn = column,
        TableRow = row,
    };

    private static TableLayoutPanel Grid() => new()
    {
        Dock = DockStyle.Fill,
        Padding = Thickness.Empty,
        CellPadding = Thickness.Empty,
        ColumnStyles =
        {
            new ColumnStyle(SizeType.Absolute, 60f),
            new ColumnStyle(SizeType.Percent, 100f),
        },
        RowStyles =
        {
            new RowStyle(SizeType.Absolute, 30f),
            new RowStyle(SizeType.Percent, 100f),
        },
    };

    /// <summary>A table of percent tracks with the padding its cells use, so bounds are the padding.</summary>
    private static TableLayoutPanel Filled(Thickness cellPadding) => new()
    {
        Dock = DockStyle.Fill,
        Padding = Thickness.Empty,
        CellPadding = cellPadding,
        ColumnStyles =
        {
            new ColumnStyle(SizeType.Percent, 100f),
        },
        RowStyles =
        {
            new RowStyle(SizeType.Percent, 100f),
        },
    };

    /// <summary>A table of tracks that size to their content, which is where the padding is counted twice.</summary>
    private static TableLayoutPanel AutoSizedGrid(int columns = 1)
    {
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = Thickness.Empty,
            CellPadding = new Thickness(4f),
            RowStyles =
            {
                new RowStyle(SizeType.AutoSize, 0f),
            },
        };

        for (int i = 0; i < columns; i++)
        {
            table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize, 0f));
        }

        return table;
    }

    private static TableLayoutPanel PlainGrid() => new()
    {
        Dock = DockStyle.Fill,
        Padding = Thickness.Empty,
        CellPadding = Thickness.Empty,
        ColumnStyles =
        {
            new ColumnStyle(SizeType.AutoSize, 0f),
            new ColumnStyle(SizeType.AutoSize, 0f),
        },
        RowStyles =
        {
            new RowStyle(SizeType.Absolute, 20f),
        },
    };

    /// <summary>A control whose measurement is fixed, so an AutoSize track has something known to fit.</summary>
    private static Panel Sized(int column, int row, int columnSpan, float width)
    {
        var panel = Filling(column, row, columnSpan);
        panel.MinimumSize = new SKSize(width, 10f);
        return panel;
    }

    private static TableLayoutPanel Placed(float x)
    {
        var table = Grid();
        table.Dock = DockStyle.None;
        table.Location = new SKPoint(x, 0f);
        table.Size = new SKSize(210f, 130f);
        return table;
    }

    private static Panel Filling(int column, int row, int columnSpan = 1, int rowSpan = 1) => new()
    {
        Padding = Thickness.Empty,
        Dock = DockStyle.Fill,
        TableColumn = column,
        TableRow = row,
        TableColumnSpan = columnSpan,
        TableRowSpan = rowSpan,
    };
}
