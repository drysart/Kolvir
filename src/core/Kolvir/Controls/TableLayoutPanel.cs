using System.Collections;
using System.Collections.Generic;
using SkiaSharp;

namespace Kolvir;

/// <summary>
/// Arranges children on a grid of rows and columns. Sizing follows WinForms:
/// <see cref="SizeType.Absolute"/> rows/columns take a fixed size,
/// <see cref="SizeType.Percent"/> ones share the leftover space and
/// <see cref="SizeType.AutoSize"/> ones fit their content.
/// </summary>
/// <remarks>
/// <para>
/// A <see cref="SizeType.Percent"/> track is a share of the room the other tracks leave when the
/// table is laid out, and only the content it holds when the table is asked how big it is. The size
/// the table reports is the sum of its tracks' minimums - an Absolute track's value, an AutoSize
/// track's content, and a Percent track's content minimum, which is zero for a track with nothing in
/// it. So a table of empty Percent rows above and below two content rows measures as tall as the two
/// content rows and no taller, however much room it was offered, and the same table still splits a
/// size it has been given into those rows as shares. A Percent track whose content is taller than
/// its eventual share overflows it, exactly as it always has: the share is what the track is given,
/// not a floor it can push past.
/// </para>
/// </remarks>
public class TableLayoutPanel : Panel
{
    private readonly List<RowStyle> _rowStyles = new();
    private readonly List<ColumnStyle> _columnStyles = new();
    private readonly IList<RowStyle> _rowStyleView;
    private readonly IList<ColumnStyle> _columnStyleView;

    // What each cell that takes part in a row's baseline reported, and where it is going, kept between
    // passes so an aligned table does not allocate once per child. Only a table with a flagged row
    // touches either array.
    private PendingBound[] _pendingBounds = [];
    private BaselineCell[] _baselineCells = [];

    /// <summary>Creates a table with no rows or columns and four pixels of space around each cell.</summary>
    public TableLayoutPanel()
    {
        Padding = new Thickness(0f);
        CellPadding = new Thickness(4f);

        // One view per collection for the life of the table, so a caller that kept the reference
        // from the getter still writes to the table's current styles after the setter replaced them.
        _rowStyleView = new StyleView<RowStyle>(this, _rowStyles);
        _columnStyleView = new StyleView<ColumnStyle>(this, _columnStyles);
    }

    /// <summary>The row definitions, in the order they were added.</summary>
    /// <remarks>
    /// <para>
    /// The getter hands out the live list: <c>Add</c>, <c>Insert</c>, <c>Remove</c>, <c>Clear</c> and
    /// assigning to an index all lay the table out again, so a row added here takes effect without a
    /// second call. Each mutation is one layout pass, so filling a table row by row is cheaper inside
    /// <see cref="Control.SuspendLayout"/> and <see cref="Control.ResumeLayout()"/>, which fold them
    /// into one.
    /// </para>
    /// <para>
    /// The setter replaces the whole sequence at once. It compares the new sequence with the current
    /// one by value, in order, using <see cref="RowOrColumnStyle.Equals(RowOrColumnStyle)"/>; when the
    /// two say the same thing it does nothing at all - the styles already on the table stay, so the
    /// table is not rebuilt for a render that produced the same rows again. When they differ it
    /// replaces the contents and runs exactly one layout pass.
    /// </para>
    /// <para>
    /// The elements are copied, so changing the sequence after assigning it does not affect the
    /// table. A style cannot be changed in place at all; a different size is a different style.
    /// </para>
    /// </remarks>
    public IList<RowStyle> RowStyles
    {
        get => _rowStyleView;
        set => Replace(_rowStyles, _rowStyleView, value);
    }

    /// <summary>The column definitions, in the order they were added.</summary>
    /// <remarks>
    /// The getter hands out the live list and the setter replaces the whole sequence, with the
    /// behaviour <see cref="RowStyles"/> documents for rows: a mutation lays the table out once, and
    /// an assignment that says the same thing as the current columns does nothing.
    /// </remarks>
    public IList<ColumnStyle> ColumnStyles
    {
        get => _columnStyleView;
        set => Replace(_columnStyles, _columnStyleView, value);
    }

    /// <summary>How many rows the table has, which is the number of row definitions.</summary>
    public int RowCount => _rowStyles.Count;

    /// <summary>How many columns the table has, which is the number of column definitions.</summary>
    public int ColumnCount => _columnStyles.Count;

    /// <summary>Space inserted around every cell.</summary>
    /// <remarks>
    /// A child can keep its own spacing instead, for its own cell, with
    /// <see cref="SetCellPadding"/>; a cell that never asked for one gets this. The default is four
    /// pixels.
    /// </remarks>
    public Thickness CellPadding { get; set; }

    /// <summary>Sets the row and column a child occupies.</summary>
    /// <remarks>
    /// The position is attached to the control, not stored here (see
    /// <see cref="TableLayoutPanelExtensions"/>), so it survives the control being moved to another
    /// table and a child that leaves this one leaves nothing behind.
    /// </remarks>
    public void SetCellPosition(Control control, int column, int row)
    {
        ArgumentNullException.ThrowIfNull(control);
        TableLayoutPanelExtensions.SetCell(control, column, row);
    }

    /// <summary>
    /// Sets the row and column a child occupies, each of them a position, a track name, or two names
    /// meaning the run between them.
    /// </summary>
    /// <remarks>
    /// The same call as the other overload, for a cell that names its tracks, and the one to use from
    /// a language version that cannot see the extension properties. A name is resolved against the
    /// styles this table has when it lays out, so it is not looked up here - see
    /// <see cref="GetCellPosition"/> for the track it lands in.
    /// </remarks>
    /// <param name="control">The child.</param>
    /// <param name="column">The column, by position, name, or range of names.</param>
    /// <param name="row">The row, by position, name, or range of names.</param>
    public void SetCellPosition(Control control, TableRowOrColumnSpec column, TableRowOrColumnSpec row)
    {
        ArgumentNullException.ThrowIfNull(control);
        TableLayoutPanelExtensions.SetCell(control, column, row);
    }

    /// <summary>
    /// The column a child was given, as the spec it was given rather than the track it lands in.
    /// </summary>
    /// <remarks>
    /// A name is answered by <see cref="GetCellPosition"/> against the current styles, because that
    /// is the answer that moves when they change; this is the request itself, for a caller that has
    /// to hand it back or compare it.
    /// </remarks>
    /// <param name="control">The child.</param>
    /// <returns>The column spec, or the first column where the child has never been given one.</returns>
    public TableRowOrColumnSpec GetCellColumn(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);
        return TableLayoutPanelExtensions.GetCell(control).Column;
    }

    /// <summary>
    /// The row a child was given, as the spec it was given rather than the track it lands in.
    /// </summary>
    /// <param name="control">The child.</param>
    /// <returns>The row spec, or the first row where the child has never been given one.</returns>
    public TableRowOrColumnSpec GetCellRow(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);
        return TableLayoutPanelExtensions.GetCell(control).Row;
    }

    /// <summary>
    /// The cell a child occupies now, or (0, 0) where it has never been given one.
    /// </summary>
    /// <remarks>
    /// A fresh answer every time it is asked: a name in the child's cell is looked up in this table's
    /// current styles, so reordering them, inserting a track above a named one, or adding the track
    /// the name refers to moves the child on the next pass. A name no style has, and an unreadable
    /// spec, answer track 0 - which is the first track the table has, and is what lets a name that is
    /// added later start working without the assignment being repeated. A position past the last
    /// track is clamped into the table when the child is arranged.
    /// </remarks>
    /// <param name="control">The child.</param>
    /// <returns>The column and row the child's cell resolves to.</returns>
    public (int Column, int Row) GetCellPosition(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);

        var (column, row) = TableLayoutPanelExtensions.GetCell(control);

        return (column.Resolve(_columnStyles).Index, row.Resolve(_rowStyles).Index);
    }

    /// <summary>
    /// Sets how many columns and rows a child covers, counting the cell its position names.
    /// </summary>
    /// <remarks>
    /// Attached to the control for the same reason the position is: it is a fact about the child, and
    /// a span that would run past the last track stops at it rather than throwing. Setting this
    /// replaces the extent a range in the child's cell asked for, and assigning a range afterwards
    /// replaces it back - whichever was assigned most recently is the one the table arranges.
    /// </remarks>
    public void SetCellSpan(Control control, int columnSpan, int rowSpan)
    {
        ArgumentNullException.ThrowIfNull(control);
        TableLayoutPanelExtensions.SetSpan(control, columnSpan, rowSpan);
    }

    /// <summary>
    /// The span a child was given, one track each way where it has never been given one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A range in the child's cell is answered here rather than read as a stored number: the run from
    /// the start track through the end track is the span, worked out against the current styles, so
    /// it follows a reorder exactly as the position does. Assigning
    /// <c>TableColumnSpan</c>/<c>TableRowSpan</c> - or <see cref="SetCellSpan"/> - replaces it, and
    /// assigning a range afterwards replaces that back, which is what makes the more recent of the
    /// two the extent.
    /// </para>
    /// <para>
    /// A range whose end resolves to the start track or before it is one track, never a negative
    /// span, and a range with an end that does not exist is the whole cell resolving to track 0 for
    /// that pass.
    /// </para>
    /// </remarks>
    /// <param name="control">The child.</param>
    /// <returns>The number of columns and rows the child's cell covers.</returns>
    public (int ColumnSpan, int RowSpan) GetCellSpan(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);

        var (column, row) = TableLayoutPanelExtensions.GetCell(control);
        var (columnSpan, rowSpan) = TableLayoutPanelExtensions.GetSpan(control);

        return (
            column.IsRange ? column.Resolve(_columnStyles).Count : columnSpan,
            row.IsRange ? row.Resolve(_rowStyles).Count : rowSpan);
    }

    /// <summary>
    /// Sets the padding a child keeps inside its cell, or clears it with null so this table's
    /// <see cref="CellPadding"/> applies to that cell again.
    /// </summary>
    /// <remarks>
    /// Attached to the control for the same reason the position is, and reachable without C# 14 for
    /// the same reason <see cref="SetCellPosition(Control, int, int)"/> is.
    /// </remarks>
    public void SetCellPadding(Control control, Thickness? padding)
    {
        ArgumentNullException.ThrowIfNull(control);
        TableLayoutPanelExtensions.SetCellPadding(control, padding);
    }

    /// <summary>
    /// The padding a child asked for in its cell, or null where it never asked for one and so takes
    /// this table's <see cref="CellPadding"/>.
    /// </summary>
    public Thickness? GetCellPadding(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);
        return TableLayoutPanelExtensions.GetCellPadding(control);
    }

    /// <summary>
    /// Sets where a control sits inside its cell when the cell is larger than it, or restores
    /// <see cref="ContentAlignment.TopLeft"/> with that value.
    /// </summary>
    /// <remarks>
    /// Attached to the control for the same reason the position is, and reachable without C# 14 for
    /// the same reason <see cref="SetCellPosition(Control, int, int)"/> is.
    /// </remarks>
    public void SetCellContentAlignment(Control control, ContentAlignment alignment)
    {
        ArgumentNullException.ThrowIfNull(control);
        TableLayoutPanelExtensions.SetCellContentAlignment(control, alignment);
    }

    /// <summary>
    /// Where a control sits inside its cell when the cell is larger than it. Defaults to
    /// <see cref="ContentAlignment.TopLeft"/>.
    /// </summary>
    public ContentAlignment GetCellContentAlignment(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);
        return TableLayoutPanelExtensions.GetCellContentAlignment(control);
    }

    /// <summary>Adds a child at a specific cell.</summary>
    public void Add(Control control, int column, int row)
    {
        ArgumentNullException.ThrowIfNull(control);

        // The cell is set before the control is added so the layout that adding triggers is already
        // the right one. The other order lays the child out at (0, 0) and then again at its cell.
        TableLayoutPanelExtensions.SetCell(control, column, row);
        Controls.Add(control);
    }

    /// <summary>Adds a column sized as <paramref name="sizeType"/> says and lays the table out again.</summary>
    public void AddColumn(SizeType sizeType, float value) => AddColumn(new ColumnStyle(sizeType, value));

    /// <summary>Adds a row sized as <paramref name="sizeType"/> says and lays the table out again.</summary>
    public void AddRow(SizeType sizeType, float value) => AddRow(new RowStyle(sizeType, value));

    /// <summary>Adds a column definition and lays the table out again.</summary>
    /// <remarks>
    /// The same thing as <see cref="ColumnStyles"/>'s <c>Add</c>, and it goes through it so the two
    /// cannot come to differ: one call is one layout pass.
    /// </remarks>
    public void AddColumn(ColumnStyle style) => _columnStyleView.Add(style);

    /// <summary>Adds a row definition and lays the table out again.</summary>
    /// <remarks>
    /// The same thing as <see cref="RowStyles"/>'s <c>Add</c>, through the same path: one call is one
    /// layout pass.
    /// </remarks>
    public void AddRow(RowStyle style) => _rowStyleView.Add(style);

    /// <summary>Lays the table out after its styles changed, once, however many changed.</summary>
    private void OnStylesChanged()
    {
        PerformLayout();
        Invalidate();
    }

    /// <summary>
    /// Replaces a whole sequence of styles, doing nothing at all when it says what the current one
    /// already says.
    /// </summary>
    /// <remarks>
    /// The comparison is by value and in order, which is what makes an assignment from a render that
    /// rebuilt the same styles free: nothing is touched, so the styles on the table - and the layout
    /// they describe - stay as they were. A sequence that differs replaces the contents and runs one
    /// pass, not one per element.
    /// </remarks>
    private void Replace<T>(List<T> styles, IList<T> view, IList<T> value)
        where T : RowOrColumnStyle
    {
        ArgumentNullException.ThrowIfNull(value);

        // The live view is the one sequence whose contents are the current ones, so reading it while
        // replacing would read what the replacement had already written. It is also the only way a
        // caller can name the current sequence, and that case is always a no-op.
        if (ReferenceEquals(value, view) || Same(styles, value))
        {
            return;
        }

        styles.Clear();

        foreach (var style in value)
        {
            if (style is null)
            {
                throw new ArgumentException("A table's styles cannot contain null.", nameof(value));
            }

            styles.Add(style);
        }

        OnStylesChanged();
    }

    /// <summary>Whether <paramref name="other"/> holds the same styles, by value and in order.</summary>
    private static bool Same<T>(List<T> styles, IList<T> other)
        where T : RowOrColumnStyle
    {
        if (styles.Count != other.Count)
        {
            return false;
        }

        var comparer = EqualityComparer<T>.Default;

        for (int i = 0; i < styles.Count; i++)
        {
            if (!comparer.Equals(styles[i], other[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    protected override SKSize MeasureContent(SKSize availableSize)
    {
        // Sized to its content, so a percent track answers with what is in it rather than with a
        // share of the room this measure was handed. The shares are still worked out, because a child
        // in a percent cell has to be measured at the width it is about to be given.
        var (columns, rows) = ComputeTrackSizes(availableSize, forMeasure: true);

        float width = 0f;
        float height = 0f;
        foreach (var size in columns)
        {
            width += size;
        }

        foreach (var size in rows)
        {
            height += size;
        }

        return new SKSize(width, height);
    }

    /// <inheritdoc />
    protected override void OnLayout()
    {
        // Laying out, not measuring: the content rect is the size the table has, so a percent track
        // takes its share of what the other tracks leave.
        var content = ContentRect;
        var (columns, rows) = ComputeTrackSizes(new SKSize(content.Width, content.Height), forMeasure: false);

        var columnOffsets = new float[columns.Length + 1];
        for (int i = 0; i < columns.Length; i++)
        {
            columnOffsets[i + 1] = columnOffsets[i] + columns[i];
        }

        var rowOffsets = new float[rows.Length + 1];
        for (int i = 0; i < rows.Length; i++)
        {
            rowOffsets[i + 1] = rowOffsets[i] + rows[i];
        }

        // A table with no baseline-aligned row lays out in one pass, exactly as it always did. The
        // aligned path is a second walk because a row's shared baseline is only known once every cell
        // in it has answered, so it takes the cells that take part and comes back for them.
        if (HasBaselineRows())
        {
            ArrangeOnBaselines(content, columns, rows, columnOffsets, rowOffsets);
            return;
        }

        foreach (var child in Controls)
        {
            if (!child.Visible)
            {
                continue;
            }

            var slot = SlotOf(child, content, columns, rows, columnOffsets, rowOffsets);
            child.SetArrangedBounds(PlaceInCell(child, slot.Inner));
        }
    }

    /// <summary>
    /// Arranges the table when at least one row aligns its cells on a baseline: the cells that do not
    /// take part are placed at once, and the ones that do are placed once their row's shared baseline
    /// is known.
    /// </summary>
    /// <remarks>
    /// The cells that take part are the ones whose box is their own size at the top of their cell -
    /// not docked, which would tie their height or their top to the row's - and that span a single
    /// row, because a cell across several rows has no one row to be aligned in. Everything else is
    /// placed by the ordinary rule and is not moved.
    /// </remarks>
    /// <param name="content">The table's content area.</param>
    /// <param name="columns">The column sizes, already distributed.</param>
    /// <param name="rows">The row sizes, already grown for their baselines.</param>
    /// <param name="columnOffsets">The left edge of each column, and the right edge of the last.</param>
    /// <param name="rowOffsets">The top edge of each row, and the bottom edge of the last.</param>
    private void ArrangeOnBaselines(
        SKRect content,
        float[] columns,
        float[] rows,
        float[] columnOffsets,
        float[] rowOffsets)
    {
        var rowBaselines = new BaselineRow[rows.Length];
        Array.Fill(rowBaselines, new BaselineRow(0f));

        if (_pendingBounds.Length < Controls.Count)
        {
            Array.Resize(ref _pendingBounds, Math.Max(Controls.Count, 4));
        }

        int pending = 0;

        foreach (var child in Controls)
        {
            if (!child.Visible)
            {
                continue;
            }

            var slot = SlotOf(child, content, columns, rows, columnOffsets, rowOffsets);
            var bounds = PlaceInCell(child, slot.Inner);

            if (TakesPartInBaseline(child, slot) &&
                child.TryGetBaseline(bounds.Size, out float baseline))
            {
                // Measured from the row's top edge, not from the cell's: two cells in one row line up
                // on a line across the row, and a cell that keeps more space above its content than its
                // neighbour does not get to draw that content lower than everybody else's.
                rowBaselines[slot.Row].Include(bounds.Top - (content.Top + rowOffsets[slot.Row]), baseline);

                _pendingBounds[pending++] = new PendingBound
                {
                    Child = child,
                    Bounds = bounds,
                    Baseline = baseline,
                    Row = slot.Row,
                };

                continue;
            }

            child.SetArrangedBounds(bounds);
        }

        for (int i = 0; i < pending; i++)
        {
            ref var placed = ref _pendingBounds[i];
            float rowTop = content.Top + rowOffsets[placed.Row];
            float shift = rowBaselines[placed.Row].ShiftFor(placed.Bounds.Top - rowTop + placed.Baseline);
            var bounds = placed.Bounds;
            placed.Child.SetArrangedBounds(
                new SKRect(bounds.Left, bounds.Top + shift, bounds.Right, bounds.Bottom + shift));
        }
    }

    /// <summary>
    /// Whether a cell is one a row's baseline can move: it spans one row, its row aligns baselines,
    /// and its box is its own size rather than one the row decides.
    /// </summary>
    /// <remarks>
    /// <see cref="DockStyle.Fill"/> is left out because its height is the row's, so its baseline would
    /// be a function of the height the row is being measured for;
    /// <see cref="DockStyle.Bottom"/> because its top is measured from the bottom of the cell, which is
    /// the same circle. Every other dock value - including <see cref="DockStyle.Top"/> and
    /// <see cref="DockStyle.Left"/>, which this table does not act on and so places exactly as it
    /// places <see cref="DockStyle.None"/> - leaves the box at the top of its cell at its own height,
    /// and takes part.
    /// </remarks>
    /// <param name="child">The cell's child.</param>
    /// <param name="slot">The cell it was given.</param>
    /// <returns>True when the cell can be lined up with the rest of its row.</returns>
    private bool TakesPartInBaseline(Control child, in CellSlot slot) =>
        slot.LastRow == slot.Row &&
        _rowStyles[slot.Row].AlignBaselines &&
        child.Dock is not (DockStyle.Fill or DockStyle.Bottom);

    /// <summary>Where a cell puts its child, before any baseline moves it.</summary>
    /// <param name="child">The child in the cell.</param>
    /// <param name="inner">The cell's box, after its padding.</param>
    /// <returns>The rectangle the child would be arranged at.</returns>
    /// <remarks>
    /// A docked child is placed by its edge; a non-docked one by its
    /// <see cref="TableLayoutPanelExtensions"/> <c>TableCellContentAlignment</c>, which defaults to
    /// the top-left corner.
    /// </remarks>
    private SKRect PlaceInCell(Control child, SKRect inner)
    {
        var childBounds = child.Bounds;
        if (child.AutoSize)
        {
            // A child that wraps is arranged at the cell width it was measured at: drawing it
            // narrower would wrap its content again, and the height it reported was computed for
            // the wider box. One that does not wrap is given only as much of the cell as it asked
            // for, which is what makes an AutoSize track hug its content.
            var desired = child.Measure(new SKSize(inner.Width, inner.Height));
            var width = child.WrapsToItsWidth ? inner.Width : MathF.Min(desired.Width, inner.Width);
            childBounds = new SKRect(
                childBounds.Left,
                childBounds.Top,
                childBounds.Left + width,
                childBounds.Top + MathF.Min(desired.Height, inner.Height));
            child.SetArrangedBounds(childBounds);
        }

        var size = childBounds.Size;
        var bounds = new SKRect(inner.Left, inner.Top, inner.Left + size.Width, inner.Top + size.Height);
        switch (child.Dock)
        {
            case DockStyle.Fill:
                bounds = inner;
                break;
            case DockStyle.Right:
                bounds = new SKRect(inner.Right - size.Width, inner.Top, inner.Right, inner.Top + size.Height);
                break;
            case DockStyle.Bottom:
                bounds = new SKRect(inner.Left, inner.Bottom - size.Height, inner.Left + size.Width, inner.Bottom);
                break;
            case DockStyle.None:
                bounds = Geometry.Align(
                    size,
                    inner,
                    TableLayoutPanelExtensions.GetCellContentAlignment(child));
                break;
        }

        return bounds;
    }

    /// <summary>The cell a child occupies, and the box its padding leaves inside it.</summary>
    /// <param name="child">The child.</param>
    /// <param name="content">The table's content area.</param>
    /// <param name="columns">The column sizes.</param>
    /// <param name="rows">The row sizes.</param>
    /// <param name="columnOffsets">The left edge of each column, and the right edge of the last.</param>
    /// <param name="rowOffsets">The top edge of each row, and the bottom edge of the last.</param>
    /// <returns>The slots the child was given, with the position clamped into the table.</returns>
    private CellSlot SlotOf(
        Control child,
        SKRect content,
        float[] columns,
        float[] rows,
        float[] columnOffsets,
        float[] rowOffsets)
    {
        var (column, row) = GetCellPosition(child);
        column = Math.Clamp(column, 0, columns.Length - 1);
        row = Math.Clamp(row, 0, rows.Length - 1);

        var (columnSpan, rowSpan) = GetCellSpan(child);
        int lastColumn = Math.Min(column + columnSpan, columns.Length) - 1;
        int lastRow = Math.Min(row + rowSpan, rows.Length) - 1;

        var cell = new SKRect(
            content.Left + columnOffsets[column],
            content.Top + rowOffsets[row],
            content.Left + columnOffsets[lastColumn + 1],
            content.Top + rowOffsets[lastRow + 1]);

        // One child's cell, so this is the one place the child's own padding is the answer: the box
        // it draws in is its cell deflated by what it asked for, and a span deflates the whole
        // spanned box rather than each track in it.
        return new CellSlot(row, lastRow, Geometry.Deflate(cell, PaddingOf(child)));
    }

    /// <summary>
    /// The padding a child's cell uses: what the child asked for, or this table's
    /// <see cref="CellPadding"/> where it did not ask.
    /// </summary>
    private Thickness PaddingOf(Control child) => TableLayoutPanelExtensions.GetCellPadding(child) ?? CellPadding;

    /// <summary>Whether any row of this table asks for baseline alignment.</summary>
    /// <remarks>
    /// A table with no declared rows gives every cell an implicit AutoSize row, which cannot be
    /// flagged, so having no styles is enough to answer no.
    /// </remarks>
    private bool HasBaselineRows()
    {
        foreach (var style in _rowStyles)
        {
            if (style.AlignBaselines)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>One child's place in a baseline-aligned row, held until the row's baseline is known.</summary>
    private struct PendingBound
    {
        /// <summary>The child being placed.</summary>
        public Control Child;

        /// <summary>Where it would be without the shift.</summary>
        public SKRect Bounds;

        /// <summary>The baseline it reported, from the top of <see cref="Bounds"/>.</summary>
        public float Baseline;

        /// <summary>The row whose shared baseline it moves to.</summary>
        public int Row;
    }

    /// <summary>What a cell that takes part in a row's baseline reported, for the measure pass.</summary>
    private struct BaselineCell
    {
        /// <summary>The row it takes part in.</summary>
        public int Row;

        /// <summary>The height it will be arranged at.</summary>
        public float Height;

        /// <summary>Its baseline, from the top of that box.</summary>
        public float Baseline;

        /// <summary>The room its cell leaves below it.</summary>
        public float Below;
    }

    /// <summary>A child's cell: the row it starts in, the row it ends in, and its padded box.</summary>
    private readonly struct CellSlot
    {
        /// <summary>Creates a slot.</summary>
        /// <param name="row">The row the cell starts in, clamped into the table.</param>
        /// <param name="lastRow">The row the cell ends in, which differs when it spans rows.</param>
        /// <param name="inner">The box the cell's padding leaves inside the cell.</param>
        public CellSlot(int row, int lastRow, SKRect inner)
        {
            Row = row;
            LastRow = lastRow;
            Inner = inner;
        }

        /// <summary>The row the cell starts in.</summary>
        public int Row { get; }

        /// <summary>The row the cell ends in; the same as <see cref="Row"/> unless it spans rows.</summary>
        public int LastRow { get; }

        /// <summary>The box the cell's child is arranged in.</summary>
        public SKRect Inner { get; }
    }

    /// <summary>
    /// The size of every track, for a measure or for a layout pass.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A layout pass wants the sizes the cells will be arranged in, which is where a percent track's
    /// share comes from: the room the absolute and AutoSize tracks leave, split by the percentages.
    /// A measure wants the least the table has to be, and there a percent track is only what is in
    /// it - a share of the room it was offered is a claim on room it has not been given, and an
    /// offer of infinite room would make that claim infinite.
    /// </para>
    /// <para>
    /// The shares are worked out either way while the children are measured, because a child in a
    /// percent cell is measured at the width it is about to be given: measured any wider, a wrapping
    /// label reports too few lines and its row ends up shorter than the text. Only what is reported
    /// differs - with <paramref name="forMeasure"/> the percent tracks are replaced by their content
    /// minimums once every child has been asked.
    /// </para>
    /// <para>
    /// What a child asks its track to hold is its measurement, or the number of pixels it asked for
    /// when that is larger - and never the rectangle in its <see cref="Control.Bounds"/>, because that
    /// rectangle is this table's answer to the request rather than a fact about the child. A track
    /// measured from its own previous answer can only grow, so a table arranged tall once would report
    /// that height for the rest of its life.
    /// </para>
    /// </remarks>
    /// <param name="availableSize">The room the table was offered; not necessarily finite.</param>
    /// <param name="forMeasure">
    /// True to answer with the content size the table asks for, false to answer with the sizes it
    /// lays out at.
    /// </param>
    /// <returns>Each column's width and each row's height, by index.</returns>
    private (float[] Columns, float[] Rows) ComputeTrackSizes(SKSize availableSize, bool forMeasure)
    {
        // A table can be given children and no styles at all, which is a table whose cells have not
        // been described rather than a table with no cells. Every cell a child asks for gets a track;
        // an undeclared track is AutoSize, the same answer everything else about a cell is given when
        // nobody said otherwise - it is as big as what is in it.
        IList<ColumnStyle> columnStyles = _columnStyles.Count > 0 ? _columnStyles : ImplicitColumns();
        IList<RowStyle> rowStyles = _rowStyles.Count > 0 ? _rowStyles : ImplicitRows();

        var columns = new float[columnStyles.Count];
        var rows = new float[rowStyles.Count];

        // What each percent track needs at least, which is what a measure answers with: Absolute and
        // AutoSize tracks are already sized in columns and rows, and only a measure asks for the
        // arrays - a layout pass has no use for them.
        float[]? columnMinimums = forMeasure ? new float[columnStyles.Count] : null;
        float[]? rowMinimums = forMeasure ? new float[rowStyles.Count] : null;

        for (int i = 0; i < columnStyles.Count; i++)
        {
            var style = columnStyles[i];
            if (style.SizeType == SizeType.Absolute)
            {
                columns[i] = style.Value;
            }
        }

        for (int i = 0; i < rowStyles.Count; i++)
        {
            var style = rowStyles[i];
            if (style.SizeType == SizeType.Absolute)
            {
                rows[i] = style.Value;
            }
        }

        // What each track would be if the table were laid out right now. A percentage column does not
        // get the whole table, and a child that wraps text has to be measured at the width it will be
        // given: measured any wider it reports too few lines, so its row ends up shorter than the text
        // and the text is cut off.
        var known = (float[])columns.Clone();
        DistributePercent(columnStyles, known, availableSize.Width);

        // The minimum a percent track has to hold can only be worked out once the AutoSize tracks
        // alongside it have taken all the room their own content asks for, so these are collected
        // and answered after the walk rather than grown order-dependently inside it.
        List<(int First, int Last, float Required)>? percentColumnNeeds = null;
        List<(int First, int Last, float Required)>? percentRowNeeds = null;

        foreach (var child in Controls)
        {
            if (!child.Visible)
            {
                continue;
            }

            var (column, row) = GetCellPosition(child);
            column = Math.Clamp(column, 0, columns.Length - 1);
            row = Math.Clamp(row, 0, rows.Length - 1);

            var (columnSpan, rowSpan) = GetCellSpan(child);
            int lastColumn = Math.Min(column + columnSpan, columns.Length) - 1;
            int lastRow = Math.Min(row + rowSpan, rows.Length) - 1;

            bool autoColumn = HasSizeType(columnStyles, column, lastColumn, SizeType.AutoSize);
            bool autoRow = HasSizeType(rowStyles, row, lastRow, SizeType.AutoSize);

            // A percent track sizes nothing itself, but a measure has to ask what is in one: the
            // table reports the least a percent track needs instead of a share of the room, and that
            // minimum comes from the same measurement.
            bool percentColumn = forMeasure && HasSizeType(columnStyles, column, lastColumn, SizeType.Percent);
            bool percentRow = forMeasure && HasSizeType(rowStyles, row, lastRow, SizeType.Percent);

            if (!autoColumn && !autoRow && !percentColumn && !percentRow)
            {
                continue;
            }

            // One child, one cell: everything below that this child's own size asks for is asked for
            // with the padding of this child's cell, not the table's. It is the same padding
            // SlotOf will deflate the cell by when the child is arranged, which is what keeps a
            // measured track from coming out a different size than the one arranged in it.
            var padding = PaddingOf(child);

            var desired = child.Measure(MeasureBasis(availableSize, known, columnStyles, column, lastColumn, padding));

            // A child that asked for a size in pixels cannot be made smaller by the track it is in: it
            // draws at the size it asked for, so a track sized to the child's content alone comes out
            // narrower than the child and lets it draw over the next track.
            //
            // The request is what is read, never Bounds: the rectangle in Bounds is this table's
            // answer to the request, and a track measured from its own previous answer can only grow.
            // Only a number of pixels is a size of the child's own here - auto is the request that the
            // measurement answers, and a share is resolved against the layout this pass is computing -
            // so those two contribute what the child measured at and nothing else.
            ControlLength askedWidth = child.HasOwnWidth ? child.Width : ControlLength.Auto;
            ControlLength askedHeight = child.HasOwnHeight ? child.Height : ControlLength.Auto;

            float wantedWidth = askedWidth.IsAbsolute
                ? MathF.Max(desired.Width, askedWidth.Value)
                : desired.Width;

            float wantedHeight = askedHeight.IsAbsolute
                ? MathF.Max(desired.Height, askedHeight.Value)
                : desired.Height;

            var margin = child.Margin;

            if (autoColumn)
            {
                GrowSpannedTracks(
                    columns,
                    columnStyles,
                    column,
                    lastColumn,
                    wantedWidth + margin.Horizontal + padding.Horizontal);

                // The AutoSize column just grew, so the room the percentage columns share is smaller.
                Array.Copy(columns, known, columns.Length);
                DistributePercent(columnStyles, known, availableSize.Width);
            }

            if (autoRow)
            {
                // The row has to hold this child's content plus this child's padding. That is not the
                // aggregate case: a second child in the row makes the same request with its own
                // padding, and the row ends up at whichever is larger - which is the row holding
                // every child rather than this one's answer to all of them.
                GrowSpannedTracks(
                    rows,
                    rowStyles,
                    row,
                    lastRow,
                    wantedHeight + margin.Vertical + padding.Vertical);
            }

            if (percentColumn)
            {
                float required = wantedWidth + margin.Horizontal + padding.Horizontal;
                (percentColumnNeeds ??= []).Add((column, lastColumn, required));
            }

            if (percentRow)
            {
                float required = wantedHeight + margin.Vertical + padding.Vertical;
                (percentRowNeeds ??= []).Add((row, lastRow, required));
            }
        }

        if (percentColumnNeeds is not null)
        {
            foreach (var (first, last, required) in percentColumnNeeds)
            {
                GrowPercentMinimums(columnMinimums!, columnStyles, first, last, required, columns);
            }
        }

        if (percentRowNeeds is not null)
        {
            foreach (var (first, last, required) in percentRowNeeds)
            {
                GrowPercentMinimums(rowMinimums!, rowStyles, first, last, required, rows);
            }
        }

        DistributePercent(columnStyles, columns, availableSize.Width);

        // After the columns are final, so a cell is asked about its baseline at the width it is about
        // to be given; before the percent rows are distributed, so a row grown here is room the
        // percent rows no longer share, exactly as the growth above is.
        GrowRowsForBaselines(rowStyles, columns, rows);

        DistributePercent(rowStyles, rows, availableSize.Height);

        if (forMeasure)
        {
            // A measure answers with the least the table needs, so a percent track's share is not
            // part of it: the share is room the table has not been given. What is in the track is,
            // and an empty track contributes nothing.
            ApplyMinimums(columnStyles, columns, columnMinimums!);
            ApplyMinimums(rowStyles, rows, rowMinimums!);
        }

        return (columns, rows);
    }

    /// <summary>
    /// Grows the rows that align baselines until each is tall enough for the row it will arrange.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the measure half of <see cref="ArrangeOnBaselines"/>: the same rule, asked of the same
    /// cells at the same widths, so an AutoSize row that measured short cannot exist. Only an
    /// <see cref="SizeType.AutoSize"/> row is grown - the height of a fixed row is what its style
    /// says, and a cell that then overflows it is the same overflow a cell taller than the row already
    /// was.
    /// </para>
    /// <para>
    /// The padding a cell is measured at is that cell's own, because a cell is measured on its own
    /// account. The padding the row is grown by is not: a row's height is one number for every child
    /// in it, so each participant contributes the room its own cell keeps above its box and below it,
    /// and the row takes the tallest of those answers. With one padding shared by the table that is the
    /// table's padding above and below the tallest descent, exactly as before; with a padding per cell
    /// it is another aggregate, and the row still holds every cell in it.
    /// </para>
    /// </remarks>
    /// <param name="rowStyles">The row tracks, by index.</param>
    /// <param name="columns">The column sizes, already distributed.</param>
    /// <param name="rows">The row sizes, grown in place.</param>
    private void GrowRowsForBaselines(IList<RowStyle> rowStyles, float[] columns, float[] rows)
    {
        if (!HasBaselineRows())
        {
            return;
        }

        var rowBaselines = new BaselineRow[rows.Length];
        Array.Fill(rowBaselines, new BaselineRow(0f));

        if (_baselineCells.Length < Controls.Count)
        {
            Array.Resize(ref _baselineCells, Math.Max(Controls.Count, 4));
        }

        int planned = 0;

        foreach (var child in Controls)
        {
            if (!child.Visible)
            {
                continue;
            }

            var (column, row) = GetCellPosition(child);
            column = Math.Clamp(column, 0, columns.Length - 1);
            row = Math.Clamp(row, 0, rows.Length - 1);

            var (columnSpan, rowSpan) = GetCellSpan(child);
            int lastColumn = Math.Min(column + columnSpan, columns.Length) - 1;
            int lastRow = Math.Min(row + rowSpan, rows.Length) - 1;

            // Only an AutoSize row can grow, so only its cells are worth asking: a fixed row's cells
            // are shifted when they are arranged and never contribute to its height.
            if (lastRow != row ||
                !rowStyles[row].AlignBaselines ||
                rowStyles[row].SizeType != SizeType.AutoSize ||
                child.Dock is DockStyle.Fill or DockStyle.Bottom)
            {
                continue;
            }

            float span = 0f;
            for (int i = column; i <= lastColumn; i++)
            {
                span += columns[i];
            }

            // This cell's padding: the box the child is asked about is its cell deflated by it, which
            // is the box it will be arranged in.
            var padding = PaddingOf(child);
            float width = MathF.Max(0f, span - padding.Horizontal);
            var available = new SKSize(width, MathF.Max(0f, rows[row] - padding.Vertical));
            var desired = child.Measure(available);

            // The size the cell will be arranged at: a child that chose its own size keeps it, and one
            // that did not is fitted to the cell once the row has grown to hold it.
            float arrangedWidth = child.AutoSize
                ? (child.WrapsToItsWidth ? width : MathF.Min(desired.Width, width))
                : child.SizeOwnsAxis(vertical: false) ? child.Bounds.Width : MathF.Min(desired.Width, width);

            float arrangedHeight = child.AutoSize || !child.SizeOwnsAxis(vertical: true)
                ? desired.Height
                : child.Bounds.Height;

            if (!child.TryGetBaseline(new SKSize(arrangedWidth, arrangedHeight), out float baseline))
            {
                continue;
            }

            rowBaselines[row].Include(padding.Top, baseline);

            _baselineCells[planned++] = new BaselineCell
            {
                Row = row,
                Height = arrangedHeight,
                Baseline = baseline,
                Below = padding.Bottom,
            };
        }

        for (int i = 0; i < planned; i++)
        {
            ref var cell = ref _baselineCells[i];
            rowBaselines[cell.Row].Reserve(cell.Baseline, cell.Height, cell.Below);
        }

        for (int row = 0; row < rows.Length; row++)
        {
            if (rowBaselines[row].IsEmpty)
            {
                continue;
            }

            // Nothing is added here: the participants' own padding went in as the room above their
            // boxes (Include) and below them (Reserve), so the tallest of those answers already reaches
            // from the row's top edge to the deepest bottom padding in it. With one padding shared by
            // the table this is the same number it always was - the table's padding above and below the
            // tallest descent - and with a padding per cell it is still the answer that holds every
            // cell, rather than one arbitrarily chosen cell's answer applied to all of them.
            GrowSpannedTracks(
                rows,
                rowStyles,
                row,
                row,
                rowBaselines[row].NeededHeight);
        }
    }

    /// <summary>A track for every column a visible child asks for, when the table declares none.</summary>
    private ColumnStyle[] ImplicitColumns()
    {
        int count = 0;

        foreach (var child in Controls)
        {
            if (child.Visible)
            {
                var (column, _) = GetCellPosition(child);
                var (columnSpan, _) = GetCellSpan(child);
                count = Math.Max(count, column + columnSpan);
            }
        }

        var tracks = new ColumnStyle[Math.Max(1, count)];

        for (int i = 0; i < tracks.Length; i++)
        {
            tracks[i] = ColumnStyle.AutoSize();
        }

        return tracks;
    }

    /// <summary>A track for every row a visible child asks for, when the table declares none.</summary>
    private RowStyle[] ImplicitRows()
    {
        int count = 0;

        foreach (var child in Controls)
        {
            if (child.Visible)
            {
                var (_, row) = GetCellPosition(child);
                var (_, rowSpan) = GetCellSpan(child);
                count = Math.Max(count, row + rowSpan);
            }
        }

        var tracks = new RowStyle[Math.Max(1, count)];

        for (int i = 0; i < tracks.Length; i++)
        {
            tracks[i] = RowStyle.AutoSize();
        }

        return tracks;
    }

    /// <summary>The size to measure a child at: the tracks it spans, less that child's cell padding.</summary>
    /// <remarks>
    /// <para>
    /// An AutoSize column is sized by the children in it, so measuring one of those against the column
    /// would be a circle: they still see the whole table. Every other child is measured at the width it
    /// is about to be given, which is what keeps its row's height honest and lets the control reuse the
    /// layout its measurement built when it is arranged.
    /// </para>
    /// <para>
    /// The width a percent track contributes here is its provisional share, and it is a basis rather
    /// than an answer: it is the width the child will be arranged at when the table has a size, and a
    /// child measured any wider would report fewer lines than it draws. What the measure reports back
    /// uses the track's content minimum instead - see <see cref="ComputeTrackSizes"/>.
    /// </para>
    /// </remarks>
    /// <param name="availableSize">The size the table was given.</param>
    /// <param name="known">What each column would be if the table were laid out right now.</param>
    /// <param name="columnStyles">The column tracks, by index.</param>
    /// <param name="first">The first column the child spans.</param>
    /// <param name="last">The last column the child spans.</param>
    /// <param name="cellPadding">The padding of this child's cell.</param>
    private SKSize MeasureBasis(
        SKSize availableSize,
        float[] known,
        IList<ColumnStyle> columnStyles,
        int first,
        int last,
        Thickness cellPadding)
    {
        if (HasSizeType(columnStyles, first, last, SizeType.AutoSize) || !float.IsFinite(availableSize.Width))
        {
            return availableSize;
        }

        float width = 0f;
        for (int i = first; i <= last; i++)
        {
            width += known[i];
        }

        // One child's cell again, so its own padding is what the width it is measured at loses.
        return new SKSize(MathF.Max(0f, width - cellPadding.Horizontal), availableSize.Height);
    }

    private static bool HasSizeType<T>(IList<T> styles, int first, int last, SizeType sizeType)
        where T : RowOrColumnStyle
    {
        for (int i = first; i <= last; i++)
        {
            if (styles[i].SizeType == sizeType)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Grows the AutoSize tracks of a span so together they hold <paramref name="required"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A child that spans tracks asks for room over the whole span, so the shortfall is shared equally
    /// between the AutoSize tracks it covers instead of loading the whole of it onto the first. With a
    /// span of one track - the ordinary case - that is the same as sizing that track to the child.
    /// Absolute tracks keep their sizes: content cannot claim them in a layout pass.
    /// </para>
    /// <para>
    /// A span that includes a Percent track grows none of its AutoSize tracks: the flexible track
    /// already takes whatever room the fixed and AutoSize tracks leave, so it is the one that has to
    /// hold the spanning child rather than stretching its neighbours past their own content. This is
    /// what makes an <c>AutoSize, Percent, AutoSize</c> grid keep the outer columns at their content
    /// widths when a cell below spans all three.
    /// </para>
    /// <para>
    /// The room a child asks for is a measurement of what it holds or the number of pixels it asked
    /// for, whichever is larger, so the child's own request is what a track is grown by and not the
    /// rectangle the table arranged it into.
    /// </para>
    /// </remarks>
    private static void GrowSpannedTracks<T>(float[] sizes, IList<T> styles, int first, int last, float required)
        where T : RowOrColumnStyle
    {
        float spanned = 0f;
        int autoTracks = 0;
        for (int i = first; i <= last; i++)
        {
            if (styles[i].SizeType == SizeType.Percent)
            {
                return;
            }

            spanned += sizes[i];
            if (styles[i].SizeType == SizeType.AutoSize)
            {
                autoTracks++;
            }
        }

        float missing = required - spanned;
        if (missing <= 0f || autoTracks == 0)
        {
            return;
        }

        float share = missing / autoTracks;
        for (int i = first; i <= last; i++)
        {
            if (styles[i].SizeType == SizeType.AutoSize)
            {
                sizes[i] += share;
            }
        }
    }

    /// <summary>
    /// Grows the percent tracks of a span so its minimums together hold <paramref name="required"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Called once the AutoSize tracks in <paramref name="sizes"/> are settled. The room a span
    /// already has is what its fixed and AutoSize tracks hold plus what its percent tracks have
    /// already been given; only the shortfall is shared equally between the percent tracks the span
    /// covers. That is what carries a spanning cell's need without attributing any of it to the
    /// AutoSize tracks beside them, so those stay the size of their own content.
    /// </para>
    /// <para>
    /// A percent track with nothing in it stays at zero, which is what makes an empty spacer ask for
    /// no room. An Absolute track takes no part: its pixels are not content's to claim.
    /// </para>
    /// </remarks>
    /// <param name="minimums">The percent minimums being grown, indexed by track.</param>
    /// <param name="styles">The tracks' styles.</param>
    /// <param name="first">The first track the span covers.</param>
    /// <param name="last">The last track the span covers.</param>
    /// <param name="required">The room the spanning child needs across the span.</param>
    /// <param name="sizes">The fixed and AutoSize sizes the other tracks hold.</param>
    private static void GrowPercentMinimums<T>(
        float[] minimums,
        IList<T> styles,
        int first,
        int last,
        float required,
        float[] sizes)
        where T : RowOrColumnStyle
    {
        float spanned = 0f;
        int percentTracks = 0;
        for (int i = first; i <= last; i++)
        {
            if (styles[i].SizeType == SizeType.Percent)
            {
                spanned += minimums[i];
                percentTracks++;
            }
            else
            {
                spanned += sizes[i];
            }
        }

        float missing = required - spanned;
        if (missing <= 0f || percentTracks == 0)
        {
            return;
        }

        float share = missing / percentTracks;
        for (int i = first; i <= last; i++)
        {
            if (styles[i].SizeType == SizeType.Percent)
            {
                minimums[i] += share;
            }
        }
    }

    /// <summary>
    /// Replaces each percent track's size with its content minimum, keeping the fixed and AutoSize
    /// tracks at the sizes their own content gave them.
    /// </summary>
    /// <remarks>
    /// What a measure answers with: the tracks it has already sized - Absolute by its value and
    /// AutoSize by its content - stay, and a percent track becomes the least its content and any
    /// spanning cell need, which is zero for one with nothing in it.
    /// </remarks>
    private static void ApplyMinimums<T>(IList<T> styles, float[] sizes, float[] minimums)
        where T : RowOrColumnStyle
    {
        for (int i = 0; i < styles.Count; i++)
        {
            if (styles[i].SizeType == SizeType.Percent)
            {
                sizes[i] = minimums[i];
            }
        }
    }

    /// <summary>
    /// Splits <paramref name="available"/> between the percent tracks in proportion to their values.
    /// </summary>
    /// <remarks>
    /// A non-finite basis distributes nothing: "the room the other tracks leave" is not a number when
    /// there is no room, and answering infinity - or, for a zero percent, infinity times zero - would
    /// put a size in the layout that nothing can be measured against. The tracks stay at zero, which
    /// is what the child-measuring basis needs from them.
    /// </remarks>
    private static void DistributePercent<T>(IList<T> styles, float[] sizes, float available)
        where T : RowOrColumnStyle
    {
        if (!float.IsFinite(available))
        {
            return;
        }

        float used = 0f;
        float totalPercent = 0f;
        for (int i = 0; i < styles.Count; i++)
        {
            if (styles[i].SizeType == SizeType.Percent)
            {
                totalPercent += styles[i].Value;
            }
            else
            {
                used += sizes[i];
            }
        }

        if (totalPercent <= 0f)
        {
            return;
        }

        float remaining = MathF.Max(0f, available - used);
        for (int i = 0; i < styles.Count; i++)
        {
            if (styles[i].SizeType == SizeType.Percent)
            {
                sizes[i] = remaining * styles[i].Value / totalPercent;
            }
        }
    }

    /// <summary>
    /// The list <see cref="RowStyles"/> and <see cref="ColumnStyles"/> hand out: the table's own
    /// list, with every mutation that changes it followed by one layout pass.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is why a node can assign styles the way it assigns any other property: mutating the live
    /// list used to add the row without laying the table out again, which left a table that had rows
    /// in its list and the old arrangement on screen, with nothing reported anywhere.
    /// </para>
    /// <para>
    /// Nothing that changes nothing notifies: a <c>Remove</c> that found no match, a <c>Clear</c> of an
    /// already empty list and an indexer assignment of an equal style all leave the table alone, which
    /// is what keeps a patch that rewrites the same styles from costing a pass each time.
    /// </para>
    /// </remarks>
    private sealed class StyleView<T> : IList<T>
        where T : RowOrColumnStyle
    {
        private readonly TableLayoutPanel _table;
        private readonly List<T> _styles;

        internal StyleView(TableLayoutPanel table, List<T> styles)
        {
            _table = table;
            _styles = styles;
        }

        public T this[int index]
        {
            get => _styles[index];
            set
            {
                ArgumentNullException.ThrowIfNull(value);

                // Equal styles say the same thing, so the instance already there stays and nothing is
                // laid out again. A style's kind and its value are the whole of it, and both are fixed.
                if (EqualityComparer<T>.Default.Equals(_styles[index], value))
                {
                    return;
                }

                _styles[index] = value;
                _table.OnStylesChanged();
            }
        }

        public int Count => _styles.Count;

        public bool IsReadOnly => false;

        public void Add(T item)
        {
            ArgumentNullException.ThrowIfNull(item);
            _styles.Add(item);
            _table.OnStylesChanged();
        }

        public void Clear()
        {
            if (_styles.Count == 0)
            {
                return;
            }

            _styles.Clear();
            _table.OnStylesChanged();
        }

        public bool Contains(T item) => _styles.Contains(item);

        public void CopyTo(T[] array, int arrayIndex) => _styles.CopyTo(array, arrayIndex);

        public IEnumerator<T> GetEnumerator() => _styles.GetEnumerator();

        public int IndexOf(T item) => _styles.IndexOf(item);

        public void Insert(int index, T item)
        {
            ArgumentNullException.ThrowIfNull(item);
            _styles.Insert(index, item);
            _table.OnStylesChanged();
        }

        public bool Remove(T item)
        {
            // An item that is not there changes nothing, so it does not lay the table out.
            var index = _styles.IndexOf(item);

            if (index < 0)
            {
                return false;
            }

            _styles.RemoveAt(index);
            _table.OnStylesChanged();
            return true;
        }

        public void RemoveAt(int index)
        {
            // RemoveAt throws for an index the list does not have, before anything is notified.
            _styles.RemoveAt(index);
            _table.OnStylesChanged();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
