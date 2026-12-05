namespace Kolvir;

/// <summary>
/// A control whose scrollbars take their theme from it, and whose own theme comes from above it when
/// it does not assign one.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Kolvir.ScrollbarTheme"/> inherits down the control tree the way <see cref="Control.Font"/> and
/// <see cref="Control.ForeColor"/> do. An assignment on a container answers for every bar inside it,
/// so one assignment on a <see cref="Window"/> themes every scrollbar in the window; a control that
/// does not implement this interface is skipped by the walk rather than ending it.
/// <see cref="Kolvir.ScrollbarTheme"/> is what was assigned here and
/// <see cref="EffectiveScrollbarTheme"/> is what will actually be painted, which is the same pair
/// <see cref="Control.ForeColor"/> and <see cref="Control.EffectiveForeColor"/> make.
/// </para>
/// <para>
/// It is an interface rather than two members on <see cref="Control"/> because most controls never
/// carry a scrollbar: a field or a virtual on the base class is paid by every control in every
/// application, while this is retained only by the controls that own bars. That is the same reason
/// <see cref="IScrollHost"/> is an interface, and the same reason a composite that only some
/// controls have is not a member of the base class.
/// </para>
/// <para>
/// A bar is not handed the theme it will paint with when it is made. It reads the answer from the
/// nearest control above it that implements this interface, which is what lets a bar that appears
/// later - when the content finally overflows - paint like the ones that were there all along.
/// </para>
/// </remarks>
public interface IHasScrollbarTheme
{
    /// <summary>
    /// The theme assigned here: a <see cref="Kolvir.ScrollbarTheme"/>, or
    /// <see cref="PropertyValue.Inherited"/> to take the nearest ancestor's.
    /// </summary>
    /// <remarks>
    /// The initial value is <see cref="PropertyValue.Inherited"/>, and assigning that is how an
    /// application gives a control back to the tree. <c>null</c> is not a value here: the built-in
    /// appearance is <see cref="Kolvir.ScrollbarTheme.Default"/>, which is what an unthemed tree resolves
    /// to, and an explicit assignment of it is the same appearance spelled out.
    /// </remarks>
    Union<ScrollbarTheme, InheritedValue> ScrollbarTheme { get; set; }

    /// <summary>
    /// The theme this control's scrollbars actually paint with: its own, else the nearest ancestor's,
    /// else the window's, else <see cref="Kolvir.ScrollbarTheme.Default"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A control that is not in a window, or one whose window never assigns a theme either, resolves
    /// to <see cref="Kolvir.ScrollbarTheme.Default"/>, so a tree nobody themed paints exactly as it did
    /// before the theme could be inherited.
    /// </para>
    /// <para>
    /// What the parent chain answered is cached by the control and dropped when the chain can have
    /// changed, so reading this on the paint path is a field read rather than a walk to the root.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// <see cref="Kolvir.ScrollbarTheme"/> was assigned <c>default</c>, so it holds no case.
    /// </exception>
    ScrollbarTheme EffectiveScrollbarTheme { get; }
}
