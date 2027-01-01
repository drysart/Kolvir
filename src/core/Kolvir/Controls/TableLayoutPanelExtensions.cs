using System.Runtime.CompilerServices;

namespace Kolvir;

/// <summary>
/// The cell a control occupies in a <see cref="TableLayoutPanel"/>, as state attached to the control
/// rather than held by the table.
/// </summary>
/// <remarks>
/// A control has one parent, so its cell is a property of the control: it can be set in the
/// initializer that creates it, before the table it will belong to exists as a variable, and it stays
/// with the control if the control moves to another table. The table reads it while it arranges its
/// children and keeps no copy of its own - the division WPF draws between an attached property and
/// the panel that reads it.
///
/// The state lives in a <see cref="ConditionalWeakTable{TKey,TValue}"/>, so nothing is added to
/// <see cref="Control"/>'s own surface and the entry goes away with the control. The properties below
/// are extension members, which a consumer needs C# 14 to use;
/// <see cref="TableLayoutPanel.SetCellPosition(Control, int, int)"/> and
/// <see cref="TableLayoutPanel.GetCellPosition"/> reach the same state from any language version,
/// <see cref="TableLayoutPanel.GetCellColumn"/> and <see cref="TableLayoutPanel.GetCellRow"/> read the
/// <see cref="TableRowOrColumnSpec"/> back the way the two position properties write it, and
/// <see cref="TableLayoutPanel.SetCellPadding"/> and <see cref="TableLayoutPanel.GetCellPadding"/>
/// reach the padding the same way, and <see cref="TableLayoutPanel.SetCellContentAlignment"/> and
/// <see cref="TableLayoutPanel.GetCellContentAlignment"/> reach the content alignment.
/// </remarks>
public static class TableLayoutPanelExtensions
{
    private static readonly ConditionalWeakTable<Control, TableCellInfo> Cells = new();

    /// <summary>The cell a control occupies, or the first track each way where it has never been given one.</summary>
    /// <remarks>
    /// This is the spec that was assigned, not the track it resolves to: a name is answered against
    /// the table's current styles on every layout pass, so nothing here remembers where it landed.
    /// </remarks>
    internal static (TableRowOrColumnSpec Column, TableRowOrColumnSpec Row) GetCell(Control control) =>
        Cells.TryGetValue(control, out var cell)
            ? (cell.Column, cell.Row)
            : (TableRowOrColumnSpec.At(0), TableRowOrColumnSpec.At(0));

    /// <summary>The cell a control covers, or one track each way where it has never been given one.</summary>
    internal static (int ColumnSpan, int RowSpan) GetSpan(Control control) =>
        Cells.TryGetValue(control, out var cell) ? (cell.ColumnSpan, cell.RowSpan) : (1, 1);

    /// <summary>The padding a control asked for in its cell, or null where it never asked for one.</summary>
    internal static Thickness? GetCellPadding(Control control) =>
        Cells.TryGetValue(control, out var cell) ? cell.Padding : null;

    /// <summary>
    /// Where a control asks to sit inside its cell, or <see cref="ContentAlignment.TopLeft"/> where it
    /// never asked.
    /// </summary>
    internal static ContentAlignment GetCellContentAlignment(Control control) =>
        Cells.TryGetValue(control, out var cell) ? cell.ContentAlignment : ContentAlignment.TopLeft;

    /// <summary>Sets where a control sits inside its cell when the cell is larger than the control.</summary>
    internal static void SetCellContentAlignment(Control control, ContentAlignment alignment)
    {
        if (GetCellContentAlignment(control) == alignment)
        {
            return;
        }

        Cells.GetOrCreateValue(control).ContentAlignment = alignment;
        InvalidateParent(control);
    }

    /// <summary>
    /// Sets the padding a control keeps inside its cell, or clears it with null so the table's
    /// <see cref="TableLayoutPanel.CellPadding"/> applies again.
    /// </summary>
    /// <remarks>
    /// Clearing an entry that was never created does nothing at all rather than creating one, so a
    /// control that only ever inherits the table's padding is still not in the table.
    /// </remarks>
    internal static void SetCellPadding(Control control, Thickness? padding)
    {
        if (padding is not { } value)
        {
            if (Cells.TryGetValue(control, out var existing) && existing.Padding is not null)
            {
                existing.Padding = null;
                InvalidateParent(control);
            }

            return;
        }

        Cells.GetOrCreateValue(control).Padding = value;
        InvalidateParent(control);
    }

    /// <summary>
    /// Moves a control to a cell. Nothing here looks for the table: the state goes on the control,
    /// and the parent is needed only for the layout the move invalidates - the counterpart of the
    /// <c>AffectsParentArrange</c> flag WPF puts on such a property. The parent is null while a
    /// control is still being initialized, which is the common case and costs nothing.
    /// </summary>
    /// <remarks>
    /// A spec is stored as it is given. A name in it is not looked up here, because the table that
    /// has the styles is the one that can answer it, and it asks again on every pass.
    /// </remarks>
    internal static void SetCell(Control control, TableRowOrColumnSpec column, TableRowOrColumnSpec row)
    {
        var cell = Cells.GetOrCreateValue(control);
        cell.Column = column;
        cell.Row = row;
        InvalidateParent(control);
    }

    /// <summary>
    /// Sets how many tracks a control covers on both axes, replacing whatever a range in its cell
    /// said - which is what <see cref="TableLayoutPanel.SetCellSpan"/> does, because it assigns both
    /// extents.
    /// </summary>
    /// <remarks>
    /// Both range ends are dropped rather than left beside the new spans, so the two cannot disagree:
    /// a cell is spanned by a range until a span is assigned, and by the span from then on. Assigning
    /// a range after this puts the extent back in the range. A caller that is setting one axis uses
    /// <see cref="SetColumnSpan"/> or <see cref="SetRowSpan"/>, which leave the other axis alone.
    /// </remarks>
    internal static void SetSpan(Control control, int columnSpan, int rowSpan)
    {
        var cell = Cells.GetOrCreateValue(control);
        cell.ColumnSpan = Math.Max(1, columnSpan);
        cell.RowSpan = Math.Max(1, rowSpan);
        cell.Column = cell.Column.WithoutEnd();
        cell.Row = cell.Row.WithoutEnd();
        InvalidateParent(control);
    }

    /// <summary>
    /// Sets how many columns a control covers, replacing only the column range's extent.
    /// </summary>
    /// <remarks>
    /// The row is not touched at all, range end included: a row span is about rows, and a call that
    /// never mentioned rows must not be able to lose the extent a row named.
    /// </remarks>
    internal static void SetColumnSpan(Control control, int columnSpan)
    {
        var cell = Cells.GetOrCreateValue(control);
        cell.ColumnSpan = Math.Max(1, columnSpan);
        cell.Column = cell.Column.WithoutEnd();
        InvalidateParent(control);
    }

    /// <summary>
    /// Sets how many rows a control covers, replacing only the row range's extent.
    /// </summary>
    /// <remarks>
    /// The column is left alone for the reason <see cref="SetColumnSpan"/> gives, the other way round.
    /// </remarks>
    internal static void SetRowSpan(Control control, int rowSpan)
    {
        var cell = Cells.GetOrCreateValue(control);
        cell.RowSpan = Math.Max(1, rowSpan);
        cell.Row = cell.Row.WithoutEnd();
        InvalidateParent(control);
    }

    private static void InvalidateParent(Control control)
    {
        if (control.Parent is { } parent)
        {
            parent.PerformLayout();
            parent.Invalidate();
        }
    }

    extension(Control control)
    {
        /// <summary>
        /// The column this control occupies in its <see cref="TableLayoutPanel"/>: a position, the
        /// name of a column, or two names meaning the run between them. Setting it while the control
        /// is in a table moves the control and lays the table out again.
        /// </summary>
        /// <remarks>
        /// A name is resolved when the table lays out, against the <see cref="ColumnStyle"/>s it has
        /// at that moment - so reordering them or inserting one above the named column moves this
        /// control too, and a name that does not exist yet resolves to the first column until a style
        /// with that name is added. Reading this back gives what was assigned rather than where it
        /// landed; <see cref="TableLayoutPanel.GetCellPosition"/> answers the track.
        /// </remarks>
        public TableRowOrColumnSpec TableColumn
        {
            get => GetCell(control).Column;
            set => SetCell(control, value, GetCell(control).Row);
        }

        /// <summary>
        /// The row this control occupies in its <see cref="TableLayoutPanel"/>: a position, the name
        /// of a row, or two names meaning the run between them. Setting it while the control is in a
        /// table moves the control and lays the table out again.
        /// </summary>
        /// <remarks>
        /// It resolves exactly as <c>TableColumn</c> does, against the table's <see cref="RowStyle"/>s.
        /// </remarks>
        public TableRowOrColumnSpec TableRow
        {
            get => GetCell(control).Row;
            set => SetCell(control, GetCell(control).Column, value);
        }

        /// <summary>
        /// How many columns the control was given, counting the one its <c>TableColumn</c> names -
        /// one unless set. A span that would run past the last column stops at it.
        /// </summary>
        /// <remarks>
        /// <para>
        /// This is the span that was assigned, not the extent the cell reaches: a range in
        /// <c>TableColumn</c> answers here as one, and works out its own extent in
        /// <see cref="TableLayoutPanel.GetCellSpan"/>, which is the number the table arranges. The
        /// same rule as the position properties, which read back the spec rather than the track.
        /// </para>
        /// <para>
        /// Setting this replaces the column extent a range in <c>TableColumn</c> asked for -
        /// whichever of the two was assigned most recently defines how far the cell reaches - and
        /// leaves the row, its range included, exactly as it was. Assigning a column range
        /// afterwards puts the extent back in the range.
        /// </para>
        /// </remarks>
        public int TableColumnSpan
        {
            get => GetSpan(control).ColumnSpan;
            set => SetColumnSpan(control, value);
        }

        /// <summary>
        /// How many rows the control was given, counting the one its <c>TableRow</c> names - one
        /// unless set. A span that would run past the last row stops at it.
        /// </summary>
        /// <remarks>
        /// The stored span, not the extent: a range in <c>TableRow</c> answers one here and its own
        /// count in <see cref="TableLayoutPanel.GetCellSpan"/>. Setting this replaces the row extent
        /// a range asked for and leaves the column untouched, for the reasons
        /// <c>TableColumnSpan</c> gives.
        /// </remarks>
        public int TableRowSpan
        {
            get => GetSpan(control).RowSpan;
            set => SetRowSpan(control, value);
        }

        /// <summary>
        /// The space this control keeps inside its cell, overriding the table's
        /// <see cref="TableLayoutPanel.CellPadding"/> for this cell alone. Unset - the default -
        /// means the table's value, so a control that never sets it is laid out exactly as before.
        /// Setting it while the control is in a table lays the table out again, and setting it back
        /// to null restores the table's padding.
        /// </summary>
        public Thickness? TableCellPadding
        {
            get => GetCellPadding(control);
            set => SetCellPadding(control, value);
        }

        /// <summary>
        /// Where this control sits inside its cell when the cell is larger than it: its horizontal and
        /// vertical alignment within the space the cell's padding leaves. Defaults to
        /// <see cref="ContentAlignment.TopLeft"/>.
        /// </summary>
        /// <remarks>
        /// A <see cref="DockStyle.Fill"/>, <see cref="DockStyle.Right"/> or
        /// <see cref="DockStyle.Bottom"/> child is placed by its docking rather than by this value.
        /// Setting it while the control is in a table lays the table out again.
        /// </remarks>
        public ContentAlignment TableCellContentAlignment
        {
            get => GetCellContentAlignment(control);
            set => SetCellContentAlignment(control, value);
        }
    }

    /// <summary>What is attached to a control that has been given a cell or a span.</summary>
    private sealed class TableCellInfo
    {
        public TableRowOrColumnSpec Column;

        public TableRowOrColumnSpec Row;

        public int ColumnSpan = 1;

        public int RowSpan = 1;

        public Thickness? Padding;

        public ContentAlignment ContentAlignment = ContentAlignment.TopLeft;
    }
}
