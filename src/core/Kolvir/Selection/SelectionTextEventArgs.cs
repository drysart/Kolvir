namespace Kolvir;

/// <summary>
/// Handed to the handlers added with <see cref="Control.AddSelectionTextHandler"/> to choose what a
/// control contributes to the clipboard for a selection slice.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Text"/> starts as the text the control would contribute on its own - its
/// <see cref="Control.Text"/>, sliced according to its <see cref="Control.SelectionStyle"/> - so a
/// handler can replace that answer or transform what it was given. Assigning
/// <see cref="string.Empty"/> contributes nothing from the control.
/// </para>
/// <para>
/// Several handlers run in registration order, each seeing the <see cref="Text"/> the previous one
/// left, so a later handler can adjust an earlier one's answer.
/// </para>
/// </remarks>
public sealed class SelectionTextEventArgs
{
    private string _text;

    internal SelectionTextEventArgs(int start, int length, string text)
    {
        Start = start;
        Length = length;
        _text = text;
    }

    /// <summary>
    /// The first selected unit, relative to the start of the control's content, as passed to
    /// <see cref="Control.GetSelectionText"/>.
    /// </summary>
    public int Start { get; }

    /// <summary>
    /// The number of selected units, as passed to <see cref="Control.GetSelectionText"/>.
    /// </summary>
    public int Length { get; }

    /// <summary>
    /// The text the control contributes to the clipboard for the selected slice. Initialised to the
    /// control's own answer; assign it to replace what the copy places on the clipboard.
    /// </summary>
    /// <exception cref="ArgumentNullException">The assigned value is null.</exception>
    public string Text
    {
        get => _text;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _text = value;
        }
    }
}
