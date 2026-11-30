using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// A cell named rather than numbered: the control lands in the track whose style carries the name,
/// spans from one name through another, and follows both of them when the styles change.
/// </summary>
/// <remarks>
/// <para>
/// Every case arranges through a real hosted scene and asserts the child's bounds, because the claim
/// is about where a cell ends up rather than about what a property stored. A cell that resolved once
/// and then stayed put passes a property assertion and fails every reorder below, which is the whole
/// point of resolving at layout time.
/// </para>
/// <para>
/// The grid is three absolute columns of 40, 60 and 80 and three absolute rows of 20, 30 and 40, so
/// every edge in the assertions is one of the track boundaries and a moved cell shows as a different
/// rectangle.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class TableNamedCellTests : HeadlessTestBase
{
    [TestMethod]
    public void ACellNamedInItsInitializerLandsInTheNamedTrack()
    {
        using var table = NamedGrid();
        using var cell = Cell("content", "bottom");
        table.Controls.Add(cell);

        using var scene = HeadlessScene.Create(table, 180f, 90f);

        Assert.AreEqual(new SKRect(40f, 50f, 100f, 90f), cell.Bounds, "the content column and the bottom row");

        // The request and the answer are different questions, and both are answerable.
        Assert.AreEqual(TableRowOrColumnSpec.Named("content"), table.GetCellColumn(cell));
        Assert.AreEqual((1, 2), table.GetCellPosition(cell));
    }

    /// <summary>
    /// The reason names are resolved per pass: the same cell, the same assignment, and a different
    /// track once the sequence it names is ordered differently.
    /// </summary>
    [TestMethod]
    public void ACellPlacedByNameMovesWhenItsTracksAreReordered()
    {
        using var table = NamedGrid();
        using var cell = Cell("content", "middle");
        table.Controls.Add(cell);

        using var scene = HeadlessScene.Create(table, 180f, 90f);
        Assert.AreEqual(new SKRect(40f, 20f, 100f, 50f), cell.Bounds, "the middle column and the middle row, to start with");

        // The same three tracks of the same sizes, in a different order: content is now last.
        table.ColumnStyles =
        [
            ColumnStyle.Absolute(80f, "right"),
            ColumnStyle.Absolute(40f, "left"),
            ColumnStyle.Absolute(60f, "content"),
        ];

        table.RowStyles =
        [
            RowStyle.Absolute(40f, "bottom"),
            RowStyle.Absolute(20f, "top"),
            RowStyle.Absolute(30f, "middle"),
        ];

        Assert.AreEqual(new SKRect(120f, 60f, 180f, 90f), cell.Bounds, "the cell followed the tracks it named");
        Assert.AreEqual((2, 2), table.GetCellPosition(cell));
    }

    [TestMethod]
    public void ACellPlacedByNameMovesWhenATrackIsInsertedAboveIt()
    {
        using var table = NamedGrid();
        using var cell = Cell("content", "middle");
        table.Controls.Add(cell);

        using var scene = HeadlessScene.Create(table, 180f, 90f);
        Assert.AreEqual(new SKRect(40f, 20f, 100f, 50f), cell.Bounds);

        // Nothing was assigned to the cell: the tracks above it appeared, and it is the layout that
        // notices.
        table.ColumnStyles.Insert(0, ColumnStyle.Absolute(70f, "gutter"));
        Assert.AreEqual(new SKRect(110f, 20f, 170f, 50f), cell.Bounds, "the gutter pushed the content column right");

        table.RowStyles.Insert(0, RowStyle.Absolute(10f, "header"));
        Assert.AreEqual(new SKRect(110f, 30f, 170f, 60f), cell.Bounds, "and the header pushed the middle row down");
    }

    [TestMethod]
    public void ARangeSpansFromItsStartThroughItsEnd()
    {
        using var table = NamedGrid();
        using var cell = Cell("left right", "top");
        table.Controls.Add(cell);

        using var scene = HeadlessScene.Create(table, 180f, 90f);

        Assert.AreEqual(new SKRect(0f, 0f, 180f, 20f), cell.Bounds, "all three columns, from the first through the last");
        Assert.AreEqual((3, 1), table.GetCellSpan(cell), "the span is computed from the two names");

        // Reverse the order and the range reverses with it: its end now comes before its start, which
        // is one track rather than a negative span.
        table.ColumnStyles =
        [
            ColumnStyle.Absolute(80f, "right"),
            ColumnStyle.Absolute(40f, "left"),
            ColumnStyle.Absolute(60f, "content"),
        ];

        Assert.AreEqual(new SKRect(80f, 0f, 120f, 20f), cell.Bounds, "the left column alone");
        Assert.AreEqual((1, 1), table.GetCellSpan(cell));
    }

    [TestMethod]
    public void ADashIsPartOfANameSoHeaderLeftIsATrackOfItsOwn()
    {
        using var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = Thickness.Empty,
            CellPadding = Thickness.Empty,
            ColumnStyles =
            {
                ColumnStyle.Absolute(40f, "header-left"),
                ColumnStyle.Absolute(60f, "header-right"),
            },
            RowStyles =
            {
                RowStyle.Absolute(20f, "top"),
            },
        };

        using var left = Cell("header-left", "top");
        using var both = Cell("header-left header-right", "top");
        table.Controls.Add(left);
        table.Controls.Add(both);

        using var scene = HeadlessScene.Create(table, 100f, 20f);

        // The dash is why whitespace separates a range: with a dash the separator, neither of these
        // could be said, and with whitespace both are.
        Assert.AreEqual(new SKRect(0f, 0f, 40f, 20f), left.Bounds, "the track called header-left");
        Assert.AreEqual(new SKRect(0f, 0f, 100f, 20f), both.Bounds, "and the run from it through header-right");
    }

    [TestMethod]
    public void TextThatIsNotACellLandsInTheFirstTrack()
    {
        using var table = NamedGrid();
        using var cell = Cell("a b c", "   ");
        table.Controls.Add(cell);

        using var scene = HeadlessScene.Create(table, 180f, 90f);

        // Three tokens is not a range, so the cell is an invalid one - and an invalid one is laid out
        // as the first track rather than throwing or making the table refuse the child.
        Assert.AreEqual(TableRowOrColumnSpecKind.Invalid, cell.TableColumn.Kind);
        Assert.AreEqual(TableRowOrColumnSpecKind.Invalid, cell.TableRow.Kind);
        Assert.AreEqual(new SKRect(0f, 0f, 40f, 20f), cell.Bounds);
        Assert.AreEqual((0, 0), table.GetCellPosition(cell));
    }

    [TestMethod]
    public void ANameThatDoesNotExistYetStartsWorkingWhenATrackIsAdded()
    {
        using var table = NamedGrid();
        using var cell = Cell("notes", "top");
        table.Controls.Add(cell);

        using var scene = HeadlessScene.Create(table, 180f, 90f);
        Assert.AreEqual(new SKRect(0f, 0f, 40f, 20f), cell.Bounds, "an unresolved name is the first track");

        // No assignment to the cell: the track it named arrives, and the next pass answers it.
        table.ColumnStyles.Add(ColumnStyle.Absolute(50f, "notes"));

        Assert.AreEqual(new SKRect(180f, 0f, 230f, 20f), cell.Bounds, "the cell is in the track it named all along");
        Assert.AreEqual((3, 0), table.GetCellPosition(cell));
    }

    [TestMethod]
    public void TheFirstTrackWithTheNameWins()
    {
        using var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = Thickness.Empty,
            CellPadding = Thickness.Empty,
            ColumnStyles =
            {
                ColumnStyle.Absolute(30f, "dup"),
                ColumnStyle.Absolute(50f, "dup"),
                ColumnStyle.Absolute(60f, "other"),
            },
            RowStyles =
            {
                RowStyle.Absolute(20f, "top"),
            },
        };

        using var cell = Cell("dup", "top");
        table.Controls.Add(cell);

        using var scene = HeadlessScene.Create(table, 140f, 20f);

        Assert.AreEqual(new SKRect(0f, 0f, 30f, 20f), cell.Bounds, "the first of the two, which is the narrow one");
    }

    [TestMethod]
    public void TheMostRecentlyAssignedOfARangeAndASpanDefinesTheExtent()
    {
        using var table = NamedGrid();
        using var cell = Cell("left right", "top");
        table.Controls.Add(cell);

        using var scene = HeadlessScene.Create(table, 180f, 90f);
        Assert.AreEqual(new SKRect(0f, 0f, 180f, 20f), cell.Bounds, "the range to start with");

        // An explicit span is the later instruction, so it replaces the range's extent...
        cell.TableColumnSpan = 2;

        Assert.AreEqual(new SKRect(0f, 0f, 100f, 20f), cell.Bounds, "the span replaces the range");
        Assert.AreEqual((2, 1), table.GetCellSpan(cell));

        // ...and a range assigned after it replaces the span's.
        cell.TableColumn = "left right";

        Assert.AreEqual(new SKRect(0f, 0f, 180f, 20f), cell.Bounds, "and the range replaces the span");
        Assert.AreEqual((3, 1), table.GetCellSpan(cell));
    }

    /// <summary>
    /// A sequence that differs only in a track's name is a rename, not a repetition: the table's
    /// equality has to see it, or the assignment is dropped as saying nothing new.
    /// </summary>
    [TestMethod]
    public void RenamingATrackRelaysOutAndTheOldNameStopsAnswering()
    {
        using var table = NamedGrid();
        using var content = Cell("content", "top");
        using var middle = Cell("middle", "top");
        table.Controls.Add(content);
        table.Controls.Add(middle);

        using var scene = HeadlessScene.Create(table, 180f, 90f);
        Assert.AreEqual(new SKRect(40f, 0f, 100f, 20f), content.Bounds, "the column named content");
        Assert.AreEqual(new SKRect(0f, 0f, 40f, 20f), middle.Bounds, "and a name nothing has yet");

        // The same three columns, the same sizes, and only the middle name changed.
        table.ColumnStyles =
        [
            ColumnStyle.Absolute(40f, "left"),
            ColumnStyle.Absolute(60f, "middle"),
            ColumnStyle.Absolute(80f, "right"),
        ];

        Assert.AreEqual("middle", table.ColumnStyles[1].Name, "the rename was applied rather than dropped");
        Assert.AreEqual(new SKRect(0f, 0f, 40f, 20f), content.Bounds, "the old name answers nothing now");
        Assert.AreEqual(new SKRect(40f, 0f, 100f, 20f), middle.Bounds, "and the new one is the column it named");
    }

    /// <summary>
    /// A span on one axis says nothing about the other, so it must not take the other axis's range
    /// with it: the extent a cell reaches on each axis is set by that axis alone.
    /// </summary>
    /// <remarks>
    /// Both axes and both orders, because the bug this pins is a shared call that cleared both ends -
    /// and the two properties were the two callers of it.
    /// </remarks>
    [TestMethod]
    public void ASpanOnOneAxisLeavesTheRangeOnTheOtherAxisAlone()
    {
        using var table = NamedGrid();
        using var byColumn = Cell("left right", "top");
        using var byRow = Cell("left", "top bottom");
        table.Controls.Add(byColumn);
        table.Controls.Add(byRow);

        using var scene = HeadlessScene.Create(table, 180f, 90f);
        Assert.AreEqual((3, 1), table.GetCellSpan(byColumn), "three columns of range, one row");
        Assert.AreEqual((1, 3), table.GetCellSpan(byRow), "one column, and the range from top through bottom");

        // A row span is about rows, and a column span about columns: neither may reach the other axis.
        byColumn.TableRowSpan = 2;
        byRow.TableColumnSpan = 2;

        Assert.AreEqual((3, 2), table.GetCellSpan(byColumn), "the row span did not drop the column range");
        Assert.AreEqual(new SKRect(0f, 0f, 180f, 50f), byColumn.Bounds);

        Assert.AreEqual((2, 3), table.GetCellSpan(byRow), "the column span did not drop the row range");
        Assert.AreEqual(new SKRect(0f, 0f, 100f, 90f), byRow.Bounds);

        Assert.AreEqual(
            TableRowOrColumnSpec.Range("left", "right"),
            table.GetCellColumn(byColumn),
            "the column still names its range");
        Assert.AreEqual(
            TableRowOrColumnSpec.Range("top", "bottom"),
            table.GetCellRow(byRow),
            "and so does the row");

        // The stored span and the effective one are different questions: the range answers the cell
        // span, and the property still reports the span it was given.
        Assert.AreEqual(1, byColumn.TableColumnSpan, "the property reads the assigned span, not the range");
        Assert.AreEqual(3, table.GetCellSpan(byColumn).ColumnSpan, "while the table answers the range");
    }

    /// <summary>
    /// The factory's trailing name and the object initialiser are the same instruction, so a cell
    /// placed against one lands where the same cell against the other does.
    /// </summary>
    [TestMethod]
    public void TheFactoryNameAndTheInitializerNamePlaceACellTheSameWay()
    {
        using var host = new Panel { Padding = Thickness.Empty };
        using var byFactory = NamedGrid();
        using var byInitializer = NamedGrid(fromInitializers: true);

        Place(byFactory, 0f);
        Place(byInitializer, 180f);

        using var factoryCell = Cell("content", "middle");
        using var initializerCell = Cell("content", "middle");
        byFactory.Controls.Add(factoryCell);
        byInitializer.Controls.Add(initializerCell);

        host.Controls.Add(byFactory);
        host.Controls.Add(byInitializer);

        using var scene = HeadlessScene.Create(host, 360f, 90f);

        Assert.AreEqual("content", byFactory.ColumnStyles[1].Name);
        Assert.AreEqual("content", byInitializer.ColumnStyles[1].Name);
        Assert.AreEqual(new SKRect(40f, 20f, 100f, 50f), factoryCell.Bounds);
        Assert.AreEqual(factoryCell.Bounds, initializerCell.Bounds, "the two spellings place the cell in one place");
    }

    /// <summary>
    /// Three absolute columns of 40, 60 and 80 and three absolute rows of 20, 30 and 40, each named
    /// after what it holds, so a moved cell is a visible rectangle rather than an index.
    /// </summary>
    /// <param name="fromInitializers">
    /// True to build the same tracks with the object initialiser instead of the factories' name
    /// parameter, which is the other spelling of the same instruction.
    /// </param>
    private static TableLayoutPanel NamedGrid(bool fromInitializers = false)
    {
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = Thickness.Empty,
            CellPadding = Thickness.Empty,
        };

        if (fromInitializers)
        {
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 40f) { Name = "left" });
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 60f) { Name = "content" });
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 80f) { Name = "right" });
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, 20f) { Name = "top" });
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, 30f) { Name = "middle" });
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, 40f) { Name = "bottom" });

            return table;
        }

        table.ColumnStyles.Add(ColumnStyle.Absolute(40f, "left"));
        table.ColumnStyles.Add(ColumnStyle.Absolute(60f, "content"));
        table.ColumnStyles.Add(ColumnStyle.Absolute(80f, "right"));
        table.RowStyles.Add(RowStyle.Absolute(20f, "top"));
        table.RowStyles.Add(RowStyle.Absolute(30f, "middle"));
        table.RowStyles.Add(RowStyle.Absolute(40f, "bottom"));

        return table;
    }

    /// <summary>A table of its own size at <paramref name="x"/>, so two of them can share one scene.</summary>
    private static void Place(TableLayoutPanel table, float x)
    {
        table.Dock = DockStyle.None;
        table.Location = new SKPoint(x, 0f);
        table.Size = new SKSize(180f, 90f);
    }

    private static Panel Cell(TableRowOrColumnSpec column, TableRowOrColumnSpec row) => new()
    {
        Padding = Thickness.Empty,
        Dock = DockStyle.Fill,
        TableColumn = column,
        TableRow = row,
    };
}
