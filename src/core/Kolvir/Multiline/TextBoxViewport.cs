using SkiaSharp;

namespace Kolvir.Multiline;

/// <summary>
/// The geometry a text box hands its multi-line feature: the client area it was given, and the
/// padding its content is inset by. Passing both keeps the feature out of the control's fields
/// while still letting it lay text out where a single-line box would have drawn it.
/// </summary>
internal readonly struct TextBoxViewport
{
    public TextBoxViewport(SKRect client, Thickness padding)
    {
        Client = client;
        Padding = padding;
    }

    /// <summary>The control's client area, with its own origin.</summary>
    public SKRect Client { get; }

    /// <summary>The padding the text is inset by.</summary>
    public Thickness Padding { get; }

    /// <summary>The area the text is laid out in.</summary>
    public SKRect Text => Geometry.Deflate(Client, Padding);
}

/// <summary>
/// The whole seam between <see cref="TextBox"/> and multi-line editing.
/// </summary>
/// <remarks>
/// <para>
/// A text box holds one nullable reference to this interface and nothing else. Every multi-line
/// behaviour - measuring, painting, hit testing, the scrollbars, the keys that differ from
/// single-line editing - is reached through it, so the control's own code only ever calls an
/// interface it cannot see an implementation of.
/// </para>
/// <para>
/// That is what keeps FEATURE-COST-POLICY.md §4's first rung reachable: the implementation
/// (<c>TextBoxMultiline</c>) is named only by the extension property that turns the feature
/// on, so an application that never writes <c>using Kolvir.Multiline;</c> and never sets
/// <c>Multiline</c> publishes without it. What such an application does pay for is the null
/// reference every text box carries - eight bytes and a null check - which is the accepted cost of
/// a seam that lets every line behind it go away.
/// </para>
/// </remarks>
internal interface ITextBoxMultiline
{
    /// <summary>Whether long lines wrap, or stay on one visual line and scroll sideways.</summary>
    bool WordWrap { get; set; }

    /// <summary>
    /// The theme the field's scrollbars paint with: a <see cref="ScrollbarTheme"/>, or
    /// <see cref="PropertyValue.Inherited"/> to take the field's place in the tree.
    /// </summary>
    Union<ScrollbarTheme, InheritedValue> ScrollbarTheme { get; set; }

    /// <summary>The theme the field's scrollbars actually paint with, after inheritance.</summary>
    ScrollbarTheme EffectiveScrollbarTheme { get; }

    /// <summary>
    /// Drops what the field's ancestors answered for the scrollbar theme and re-reads it on the bars.
    /// </summary>
    /// <remarks>
    /// The control calls this when its appearance is invalidated. The feature is not a control, so
    /// the walk that invalidates the tree cannot reach either its cache or its bars.
    /// </remarks>
    void InvalidateScrollbarTheme();

    /// <summary>Normalises line breaks and expands tabs, without touching anything else.</summary>
    string SanitizeText(string text);

    /// <summary>The preferred size of a multi-line box: a capped width, and the height of every wrapped line at that width; an explicit size on the control still wins over it.</summary>
    SKSize Measure(TextBox textBox, TextBoxViewport viewport, SKSize availableSize);

    /// <summary>Positions the scrollbars and rebuilds the visual lines for the current width.</summary>
    void Layout(TextBox textBox, TextBoxViewport viewport);

    /// <summary>
    /// Paints the text. The control paints the selection and any squiggles before this and the
    /// caret after it, so the order is the same on a one-line field.
    /// </summary>
    void Paint(TextBox textBox, SKCanvas canvas, TextBoxViewport viewport, string placeholderText);

    /// <summary>Where the caret is drawn, in the control's client coordinates.</summary>
    SKRect GetCaretBounds(TextBox textBox, TextBoxViewport viewport);

    /// <summary>The character index nearest a point in the control's client coordinates.</summary>
    int GetIndexFromPoint(TextBox textBox, TextBoxViewport viewport, SKPoint point);

    /// <summary>Adds one rectangle per visual line the selection covers.</summary>
    void GetSelectionRects(
        TextBox textBox,
        TextBoxViewport viewport,
        int start,
        int length,
        List<SKRect> output);

    /// <summary>Handles the keys that mean something else once text spans lines. False leaves the key alone.</summary>
    bool OnKeyDown(TextBox textBox, TextBoxViewport viewport, KeyEventArgs e);

    /// <summary>Turns the wheel over the text. False leaves the turn for the container above.</summary>
    bool OnMouseWheel(TextBox textBox, MouseEventArgs e);

    /// <summary>Called after the text changed, so the view can follow it.</summary>
    void OnTextChanged(TextBox textBox, TextBoxViewport viewport);

    /// <summary>Scrolls so the caret is inside the text area.</summary>
    void EnsureCaretVisible(TextBox textBox, TextBoxViewport viewport);

    /// <summary>Clamps the scroll offsets to the range the content now has.</summary>
    void ClampScroll(TextBox textBox, TextBoxViewport viewport);

    /// <summary>
    /// Moves the view to the given offsets, clamped to what the content allows, and says why. The
    /// undo history uses it to put the view back where an edit was made, which is
    /// <see cref="ScrollCause.Programmatic"/>; a single-line box scrolls itself from the caret
    /// instead and has no equivalent.
    /// </summary>
    /// <param name="textBox">The control the view belongs to.</param>
    /// <param name="viewport">Its client area and padding.</param>
    /// <param name="horizontal">The horizontal offset to move to, in pixels.</param>
    /// <param name="vertical">The vertical offset to move to, in pixels.</param>
    /// <param name="cause">What prompted the scroll.</param>
    void ScrollTo(
        TextBox textBox,
        TextBoxViewport viewport,
        float horizontal,
        float vertical,
        ScrollCause cause);

    /// <summary>The causes this feature treats as its user scrolling: the wheel, and nothing else.</summary>
    /// <remarks>
    /// Every other scroll it makes is the caret's or the text's, and it says so with
    /// <see cref="ScrollCause.Caret"/> or <see cref="ScrollCause.Programmatic"/>. Its keyboard
    /// scrolling therefore stays instant, which is true of the view and honest about the input: a
    /// key moved the caret, and the view followed it.
    /// </remarks>
    ScrollCause UserScrollCauses { get; }

    /// <summary>Gives the displayed position back to the container, which snaps it onto the assigned one.</summary>
    void ReleaseDisplay();

    /// <summary>Registers the one handler every scroll is raised to; the last one installed wins.</summary>
    /// <param name="handler">The handler, which returns true when it has taken the display.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    IDisposable AddScrollRequestedHandler(Func<ScrollRequest, bool> handler);

    /// <summary>Removes a handler that <see cref="AddScrollRequestedHandler"/> added.</summary>
    /// <param name="handler">The handler to remove.</param>
    void RemoveScrollRequestedHandler(Func<ScrollRequest, bool> handler);

    /// <summary>The vertical scrollbar, or null until the content first needs one.</summary>
    ScrollBar? VerticalScrollBar { get; }

    /// <summary>The horizontal scrollbar, or null until an unwrapped field first needs one.</summary>
    ScrollBar? HorizontalScrollBar { get; }

    /// <summary>How far the text is scrolled vertically, in pixels.</summary>
    float VerticalOffset { get; }

    /// <summary>How far the text is scrolled horizontally, in pixels.</summary>
    float HorizontalOffset { get; }

    /// <summary>How far the text is painted vertically, in pixels, which can lag the assigned one.</summary>
    float DisplayVerticalOffset { get; }

    /// <summary>How far the text is painted horizontally, in pixels, which can lag the assigned one.</summary>
    float DisplayHorizontalOffset { get; }

    /// <summary>Moves the position the text is painted at, leaving the assigned one where it is.</summary>
    void SetDisplayOffset(float horizontal, float vertical);

    /// <summary>Paints the scrollbars over the text, after the children so they are never clipped away.</summary>
    void RenderBars(SKCanvas canvas);

    /// <summary>The scrollbar containing a point in the control's client coordinates, or null.</summary>
    Control? HitTestBar(SKPoint pointInLocal);

    /// <summary>Releases what the feature owns. The control stays single-line afterwards.</summary>
    void Dispose();
}
