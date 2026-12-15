namespace Kolvir;

/// <summary>
/// Describes how a selectable control takes part in a selection: whether it selects as a whole or
/// partially, and whether its copied text is separated from neighbouring controls as a block or
/// joins them inline.
/// </summary>
/// <remarks>
/// <para>
/// The values are flags. The granularity flags choose whole (<see cref="Whole"/>) or partial
/// (<see cref="Partial"/>) selection; the layout flags choose inline (<see cref="Inline"/>, the
/// default) or block (<see cref="Block"/>) separation. Because inline is the default, a control
/// selects as a whole and copies inline unless it says otherwise; a partial block control uses
/// <c>SelectionStyle.Partial | SelectionStyle.Block</c>.
/// </para>
/// <para>
/// A block control's copied piece is separated from an adjacent selected control's piece by the
/// selection separator, while inline controls concatenate. When two block controls are adjacent
/// there is only one separator between them, not one from each side.
/// </para>
/// </remarks>
[Flags]
public enum SelectionStyle
{
    /// <summary>
    /// The control is selected as a single unit: its whole bounds light up and it contributes
    /// all of its <see cref="Control.Text"/> to the clipboard. This is also inline by default.
    /// </summary>
    Whole = 0,

    /// <summary>
    /// The control maps pointer positions to offsets inside its own content, so a selection can
    /// start or end in the middle of it - inside text, for example.
    /// </summary>
    Partial = 1,

    /// <summary>
    /// Inline: the control's copied text joins an inline neighbour's text with no separator. This is
    /// the default layout.
    /// </summary>
    Inline = 0,

    /// <summary>
    /// Block: the control's copied text is separated from an adjacent selected control's text by the
    /// selection separator (a newline by default).
    /// </summary>
    Block = 2,
}
