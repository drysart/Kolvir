using XDock = Kolvir.DockStyle;

namespace Kolvir.Demo;

/// <summary>
/// The table layout page: fixed, percentage and auto columns with spans.
/// </summary>
internal sealed class TableLayoutPage : DemoPage
{
    /// <summary>Builds the page, once, for the life of the window.</summary>
    /// <param name="shell">The window the page is shown in.</param>
    public TableLayoutPage(DemoUi shell) : base(shell) => Initialize(Build());

    /// <summary>
    /// One of each sizing style, with every track named, so the difference between them is visible
    /// rather than described: column 0 is a fixed width, column 1 takes a percentage and column 2
    /// sizes to its content, and the rows do the same. Every cell is placed by the name of the track
    /// it belongs to rather than by its number, so reordering the columns or rows above would move
    /// the cells with them, and the two bottom cells span a range of names instead of being given a
    /// span. The cells are outlined so the tracks can be read off. The spanned cell keeps its own
    /// padding rather than the table's, so the two are side by side.
    /// </summary>
    private Panel Build()
    {
        // Every child names its own cell, so the whole grid - tracks, cells and their contents - is
        // one initializer. The position is attached to the control rather than handed to the table
        // afterwards; see "Using it" in dev-docs/DEVELOPER-GUIDE.md.
        return new TableLayoutPanel
        {
            Dock = XDock.Fill,
            Padding = new Thickness(0f),
            CellPadding = new Thickness(8f),
            ColumnStyles =
                {
                    ColumnStyle.Absolute(160f, "fixed"),
                    ColumnStyle.Percent(100f, "flex"),
                    ColumnStyle.AutoSize("content"),
                },
            RowStyles =
                {
                    RowStyle.AutoSize("header"),
                    RowStyle.Percent(100f, "body"),
                    RowStyle.Absolute(90f, "fixed"),
                    RowStyle.Absolute(58f, "spanned"),
                    RowStyle.Absolute(62f, "note"),
                },
            Controls =
                {
                    Cell("Absolute column\n160 px, named fixed", "fixed", "header"),
                    Cell("Percent column\nall the space the other two leave", "flex", "header"),
                    Cell("AutoSize column\nfollows its content", "content", "header"),
                    Cell("AutoSize row\nfollows its content", "fixed", "body"),
                    Cell("The percent row and the percent column absorb whatever the fixed and AutoSize tracks leave over, which is why this cell is the one that grows and shrinks with the window.", "flex", "body"),
                    Cell("Drag the splitter, or resize the window, and only this column keeps its width.", "content", "body"),
                    Cell("Absolute row\n90 px", "fixed", "fixed"),
                    Cell("Percent row, percent column", "flex", "fixed"),
                    Cell("AutoSize\nboth ways", "content", "fixed"),
                    Cell(
                        "One cell over all three columns, by the range of names \"fixed content\": no span is assigned, and this cell keeps its own TableCellPadding = 2 instead of the table's 8",
                        "fixed content",
                        "spanned",
                        cellPadding: new Thickness(2f)),
                    Cell(
                        "A fifth row, named note. This cell names it the same way, and the range above it grew by a name rather than by a number.",
                        "fixed content",
                        "note"),
                },
        };
    }

    private static Panel Cell(
        string caption,
        TableRowOrColumnSpec column,
        TableRowOrColumnSpec row,
        int columnSpan = 1,
        Thickness? cellPadding = null)
    {
        var cell = new SurfacePanel
        {
            Dock = XDock.Fill,
            Border = Framed(8f),
            Padding = new Thickness(10f),

            // The span is written before the cell on purpose: assigning TableColumnSpan is the later
            // instruction for the extent, so a range in TableColumn written after it is the one that
            // decides how far the cell reaches. For these cells the span is 1 and the range wins.
            TableColumnSpan = columnSpan,
            TableColumn = column,
            TableRow = row,

            // Unset is the table's 8 px; the one cell that sets it is the page's example of the
            // override, and its caption says so.
            TableCellPadding = cellPadding,
        };

        cell.Controls.Add(new Label(caption)
        {
            Dock = XDock.Fill,
            AutoSize = false,
            WrapText = true,
            Font = Theme.CaptionFont,
            ForeColor = ThemeColor.MutedForeground,
            TextAlign = ContentAlignment.TopLeft,
        });

        return cell;
    }

    /// <summary>
    /// One control along one axis: children stretched across the stack by default, the three
    /// alignments that opt out of it, the same control turned sideways, and a stack that scrolls
    /// its own run with a docked header that stays put.
    /// </summary>
}
