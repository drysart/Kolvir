namespace Kolvir.Demo;

/// <summary>
/// The rich text page's two copy flavours: the selected slice as text plus markup, or as text
/// alone.
/// </summary>
/// <remarks>
/// <para>
/// A rich label describes a selection twice: <see cref="RichLabel.GetSelectionHtml"/> returns the
/// tags a rich paste target needs, and <see cref="Control.GetSelectionText"/> the characters without
/// them. The two flavours differ only in what is placed on the clipboard, which is why they are a
/// pair of functions rather than a mode.
/// </para>
/// <para>
/// They live here rather than inline in a menu item so the page's copy actions are one function per
/// flavour and can be tested without a page, a window or a pointer - which is what keeps a stub that
/// only writes to the status bar from passing as a copy.
/// </para>
/// </remarks>
internal static class RichTextCopy
{
    /// <summary>
    /// Puts the label's selected slice on the clipboard with an HTML flavour, so a rich target
    /// pastes the formatting.
    /// </summary>
    /// <param name="label">The label the selection belongs to.</param>
    /// <param name="start">The first selected character.</param>
    /// <param name="length">How many characters are selected.</param>
    /// <returns>True when something was copied; false when the slice is empty.</returns>
    internal static bool Rich(RichLabel label, int start, int length)
    {
        ArgumentNullException.ThrowIfNull(label);

        string text = label.GetSelectionText(start, length);
        if (text.Length == 0)
        {
            return false;
        }

        Clipboard.SetHtml(text, label.GetSelectionHtml(start, length));
        return true;
    }

    /// <summary>Puts the label's selected slice on the clipboard as plain text.</summary>
    /// <param name="label">The label the selection belongs to.</param>
    /// <param name="start">The first selected character.</param>
    /// <param name="length">How many characters are selected.</param>
    /// <returns>True when something was copied; false when the slice is empty.</returns>
    internal static bool Plain(RichLabel label, int start, int length)
    {
        ArgumentNullException.ThrowIfNull(label);

        string text = label.GetSelectionText(start, length);
        if (text.Length == 0)
        {
            return false;
        }

        Clipboard.SetText(text);
        return true;
    }
}
