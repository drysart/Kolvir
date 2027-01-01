using SkiaSharp;

namespace Kolvir;

/// <summary>
/// Vertical placement of an inline control relative to the line of text it appears on,
/// mirroring CSS <c>vertical-align: top | middle | bottom</c> for inline-blocks.
/// </summary>
public enum InlineAlignment
{
    /// <summary>The control's top edge lines up with the top of the line's text.</summary>
    Top = 0,

    /// <summary>The control is vertically centred on the line's text.</summary>
    Center = 1,

    /// <summary>The control's bottom edge lines up with the bottom of the line's text.</summary>
    Bottom = 2,
}

/// <summary>Event data for the mouse events an <see cref="TextSpan"/> raises.</summary>
public class SpanEventArgs : MouseEventArgs
{
    /// <summary>
    /// Creates event data for <paramref name="span"/> at <paramref name="location"/>.
    /// </summary>
    /// <param name="span">The span the event belongs to.</param>
    /// <param name="location">The pointer's position, in the event's own coordinates.</param>
    /// <param name="button">The mouse button involved, if any.</param>
    /// <param name="modifiers">The modifiers held at the time of the event.</param>
    /// <param name="clickCount">How many clicks the press completes.</param>
    /// <param name="buttons">The set of buttons held at the time of the event.</param>
    public SpanEventArgs(
        TextSpan span,
        SKPoint location,
        MouseButtons button = MouseButtons.None,
        Modifiers modifiers = Modifiers.None,
        int clickCount = 1,
        MouseButtons? buttons = null)
        : base(location, button, modifiers, clickCount, buttons: buttons)
    {
        Span = span;
    }

    /// <summary>The span that raised the event.</summary>
    public TextSpan Span { get; }
}

/// <summary>
/// One run of content inside an <see cref="RichLabel"/>: either formatted text, or -
/// when <see cref="Control"/> is set - an inline control that takes part in the text flow.
/// </summary>
/// <remarks>
/// A span can raise mouse events, which is what makes links possible: give it a
/// <see cref="Cursor"/> and handle <see cref="AddClickHandler"/>. Spans are not controls; they are
/// lightweight value holders owned by the rich label they are added to.
/// </remarks>
[VirtualizableElement]
public sealed class TextSpan
{
    private Action<object, SpanEventArgs>? _click;
    private Action<object, SpanEventArgs>? _mouseDown;
    private Action<object, SpanEventArgs>? _mouseUp;
    private Action<object, SpanEventArgs>? _mouseMove;
    private Action<object>? _mouseEnter;
    private Action<object>? _mouseLeave;
    private const byte HoverBackAlpha = 0x1A;

    private string _text = string.Empty;
    private bool _bold;
    private bool _italic;
    private bool _underline;
    private bool _strikethrough;
    private Union<SKColor, ThemeColor, InheritedValue> _foreColor = PropertyValue.Inherited;
    private Union<SKColor, ThemeColor, InheritedValue> _hoverBackColor = PropertyValue.Inherited;
    private float? _fontSize;
    private string? _fontFamily;
    private VerticalShift? _verticalShift;
    private Font? _font;
    private Control? _control;
    private InlineAlignment _inlineAlignment = InlineAlignment.Bottom;
    private Cursor? _cursor;

    /// <summary>
    /// Creates an empty span. Assign <see cref="Text"/> or <see cref="Control"/> afterwards.
    /// </summary>
    public TextSpan()
    {
    }

    /// <summary>
    /// Creates a span that carries <paramref name="text"/>; null is read as empty text.
    /// </summary>
    /// <param name="text">The text of the span.</param>
    public TextSpan(string? text) => _text = text ?? string.Empty;

    /// <summary>Adds a handler that runs on mouse release over the span, after a press that started on it.</summary>
    public IDisposable AddClickHandler(Action<object, SpanEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _click += handler;
        return new HandlerToken<Action<object, SpanEventArgs>>(RemoveClickHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddClickHandler"/> added.</summary>
    public void RemoveClickHandler(Action<object, SpanEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _click -= handler;
    }

    /// <summary>Adds a handler that runs when a mouse button is pressed over the span.</summary>
    /// <param name="handler">The handler to add.</param>
    /// <returns>A token that removes the handler when it is disposed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    public IDisposable AddMouseDownHandler(Action<object, SpanEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseDown += handler;
        return new HandlerToken<Action<object, SpanEventArgs>>(RemoveMouseDownHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddMouseDownHandler"/> added.</summary>
    public void RemoveMouseDownHandler(Action<object, SpanEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseDown -= handler;
    }

    /// <summary>Adds a handler that runs when a mouse button is released over the span.</summary>
    /// <param name="handler">The handler to add.</param>
    /// <returns>A token that removes the handler when it is disposed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    public IDisposable AddMouseUpHandler(Action<object, SpanEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseUp += handler;
        return new HandlerToken<Action<object, SpanEventArgs>>(RemoveMouseUpHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddMouseUpHandler"/> added.</summary>
    public void RemoveMouseUpHandler(Action<object, SpanEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseUp -= handler;
    }

    /// <summary>Adds a handler that runs when the pointer moves while it is over the span.</summary>
    /// <param name="handler">The handler to add.</param>
    /// <returns>A token that removes the handler when it is disposed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    public IDisposable AddMouseMoveHandler(Action<object, SpanEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseMove += handler;
        return new HandlerToken<Action<object, SpanEventArgs>>(RemoveMouseMoveHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddMouseMoveHandler"/> added.</summary>
    public void RemoveMouseMoveHandler(Action<object, SpanEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseMove -= handler;
    }

    /// <summary>Adds a handler that runs when the pointer enters the span.</summary>
    /// <param name="handler">The handler to add, called with the span as its argument.</param>
    /// <returns>A token that removes the handler when it is disposed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    public IDisposable AddMouseEnterHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseEnter += handler;
        return new HandlerToken<Action<object>>(RemoveMouseEnterHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddMouseEnterHandler"/> added.</summary>
    public void RemoveMouseEnterHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseEnter -= handler;
    }

    /// <summary>Adds a handler that runs when the pointer leaves the span.</summary>
    /// <param name="handler">The handler to add, called with the span as its argument.</param>
    /// <returns>A token that removes the handler when it is disposed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    public IDisposable AddMouseLeaveHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseLeave += handler;
        return new HandlerToken<Action<object>>(RemoveMouseLeaveHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddMouseLeaveHandler"/> added.</summary>
    public void RemoveMouseLeaveHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseLeave -= handler;
    }

    /// <summary>Creates a span that places <paramref name="control"/> in the text flow.</summary>
    public static TextSpan ForControl(Control control, InlineAlignment alignment = InlineAlignment.Bottom)
    {
        ArgumentNullException.ThrowIfNull(control);
        return new TextSpan { Control = control, InlineAlignment = alignment };
    }

    /// <summary>
    /// The text of the span. Line breaks (<c>\n</c>) start a new line; runs of whitespace
    /// collapse to a single break opportunity (<c>\u00A0</c> is not a break opportunity).
    /// Ignored when <see cref="Control"/> is set.
    /// </summary>
    public string Text
    {
        get => _text;
        set
        {
            value ??= string.Empty;
            if (_text == value)
            {
                return;
            }

            _text = value;
            NotifyChanged();
        }
    }

    /// <summary>
    /// When true the span is painted in a bold face derived from the label's font. Ignored when
    /// <see cref="Font"/> is set.
    /// </summary>
    public bool Bold
    {
        get => _bold;
        set => Set(ref _bold, value);
    }

    /// <summary>
    /// When true the span is painted in an italic face derived from the label's font. Ignored when
    /// <see cref="Font"/> is set.
    /// </summary>
    public bool Italic
    {
        get => _italic;
        set => Set(ref _italic, value);
    }

    /// <summary>
    /// When true a line is drawn under the span's text, continuing across the spaces between its
    /// words.
    /// </summary>
    public bool Underline
    {
        get => _underline;
        set => Set(ref _underline, value);
    }

    /// <summary>
    /// When true a line is drawn through the span's text, continuing across the spaces between
    /// its words.
    /// </summary>
    public bool Strikethrough
    {
        get => _strikethrough;
        set => Set(ref _strikethrough, value);
    }

    /// <summary>
    /// The colour this span is painted in: a literal <see cref="SKColor"/>, a
    /// <see cref="ThemeColor"/> role, or <see cref="PropertyValue.Inherited"/> to take the label's
    /// <see cref="Control.EffectiveForeColor"/>.
    /// </summary>
    /// <remarks>
    /// The property reports what was assigned. Read <see cref="EffectiveForeColor"/> for the colour
    /// the span is actually painted in; a role is resolved when it is read, so a palette swap
    /// recolours the span with no rebuild. The initial value is
    /// <see cref="PropertyValue.Inherited"/>.
    /// </remarks>
    public Union<SKColor, ThemeColor, InheritedValue> ForeColor
    {
        get => _foreColor;
        set
        {
            if (_foreColor.Equals(value))
            {
                return;
            }

            _foreColor = value;
            NotifyChanged();
        }
    }

    /// <summary>
    /// The colour this span actually resolves to: its own assignment, else the label's
    /// <see cref="Control.EffectiveForeColor"/>, else - for a span that has no label - the base
    /// control default.
    /// </summary>
    /// <remarks>
    /// A literal is returned as it is and a role is resolved through <see cref="Theme.ColorOf"/> on
    /// every read. An unowned span resolves to <see cref="ThemeColor.Foreground"/>, which is what a
    /// label with no parent paints its text in. A disabled label greys every span at paint time;
    /// that is the label's decision rather than the span's, so it is not part of this value.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// <see cref="ForeColor"/> was assigned <c>default</c>, so it holds no case.
    /// </exception>
    public SKColor EffectiveForeColor
    {
        get
        {
            _foreColor.ThrowIfUnspecified();

            if (_foreColor.TryGetValue<SKColor>(out var literal))
            {
                return literal;
            }

            if (_foreColor.TryGetValue<ThemeColor>(out var role))
            {
                return Theme.ColorOf(role);
            }

            return Owner is { } owner
                ? owner.EffectiveForeColor
                : Theme.ColorOf(ThemeColor.Foreground);
        }
    }

    /// <summary>
    /// The fill painted behind the span while the pointer is over it: a literal
    /// <see cref="SKColor"/>, a <see cref="ThemeColor"/> role that is tinted, or
    /// <see cref="PropertyValue.Inherited"/> for no fill at all.
    /// </summary>
    /// <remarks>
    /// The property reports what was assigned. Read <see cref="EffectiveHoverBackColor"/> for the
    /// fill the span is actually painted with. The initial value is
    /// <see cref="PropertyValue.Inherited"/>, which is how a span that never asked for a highlight
    /// gets none.
    /// </remarks>
    public Union<SKColor, ThemeColor, InheritedValue> HoverBackColor
    {
        get => _hoverBackColor;
        set
        {
            if (_hoverBackColor.Equals(value))
            {
                return;
            }

            _hoverBackColor = value;
            NotifyChanged();
        }
    }

    /// <summary>
    /// The fill this span actually paints while it is hovered or pressed: its own colour, or a
    /// light tint of the palette entry it names, or <see cref="SKColors.Transparent"/> for none.
    /// </summary>
    /// <remarks>
    /// A role is resolved through <see cref="Theme.ColorOf"/> on every read and tinted to
    /// <c>0x1A</c>, so a link's highlight follows a palette swap. Transparent means nothing is
    /// painted, the same convention <see cref="Control.EffectiveBackColor"/> uses.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// <see cref="HoverBackColor"/> was assigned <c>default</c>, so it holds no case.
    /// </exception>
    public SKColor EffectiveHoverBackColor
    {
        get
        {
            _hoverBackColor.ThrowIfUnspecified();

            if (_hoverBackColor.TryGetValue<SKColor>(out var literal))
            {
                return literal;
            }

            if (_hoverBackColor.TryGetValue<ThemeColor>(out var role))
            {
                return Theme.ColorOf(role).WithAlpha(HoverBackAlpha);
            }

            return SKColors.Transparent;
        }
    }

    /// <summary>Overrides the label's base font size for this span.</summary>
    public float? FontSize
    {
        get => _fontSize;
        set
        {
            if (_fontSize == value)
            {
                return;
            }

            _fontSize = value;
            NotifyChanged();
        }
    }

    /// <summary>
    /// Moves the span off the line's natural baseline, in a unit that follows the span's own font.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Positive raises the run and negative lowers it.</b> The distance resolves against the font
    /// the run is actually painted with, so a run carrying its own <see cref="FontSize"/> is moved by
    /// that size's x-height or cap height rather than the label's. Resolution happens while the line
    /// is measured, which is what lets the line box grow to contain the moved run; the label clips, so
    /// a run that was not measured would be cut off.
    /// </para>
    /// <para>
    /// A shift changes position only. To reproduce a conventional superscript, write the smaller size
    /// alongside it: <c>VerticalShift = VerticalShift.Ex(0.6f), FontSize = 8f</c>. The default is
    /// <c>null</c>, which is exactly zero: a span without one measures and paints as it always has.
    /// </para>
    /// </remarks>
    public VerticalShift? VerticalShift
    {
        get => _verticalShift;
        set
        {
            if (Nullable.Equals(_verticalShift, value))
            {
                return;
            }

            _verticalShift = value;
            NotifyChanged();
        }
    }

    /// <summary>Overrides the label's base font family for this span.</summary>
    public string? FontFamily
    {
        get => _fontFamily;
        set
        {
            if (_fontFamily == value)
            {
                return;
            }

            _fontFamily = value;
            NotifyChanged();
        }
    }

    /// <summary>
    /// A fully specified font for this span. When set, <see cref="Bold"/>, <see cref="Italic"/>,
    /// <see cref="FontSize"/> and <see cref="FontFamily"/> are ignored. The span does not own the font.
    /// </summary>
    public Font? Font
    {
        get => _font;
        set
        {
            if (ReferenceEquals(_font, value))
            {
                return;
            }

            _font = value;
            NotifyChanged();
        }
    }

    /// <summary>
    /// A control rendered in the text flow instead of text. The rich label adds it to its own
    /// child collection and positions it as part of the layout, so it paints, hit-tests and
    /// receives input like any other control.
    /// </summary>
    public Control? Control
    {
        get => _control;
        set
        {
            if (ReferenceEquals(_control, value))
            {
                return;
            }

            _control = value;
            NotifyChanged();
        }
    }

    /// <summary>How the inline <see cref="Control"/> lines up with the text of its line.</summary>
    public InlineAlignment InlineAlignment
    {
        get => _inlineAlignment;
        set
        {
            if (_inlineAlignment == value)
            {
                return;
            }

            _inlineAlignment = value;
            NotifyChanged();
        }
    }

    /// <summary>
    /// Cursor the host shows while the pointer is over the span. Unless set explicitly it is
    /// <see cref="Cursor.Hand"/> for interactive spans and <see cref="Cursor.Default"/>
    /// (i.e. inherit the label's cursor) otherwise.
    /// </summary>
    public Cursor Cursor
    {
        get => _cursor ?? (IsInteractive ? Cursor.Hand : Cursor.Default);
        set => _cursor = value;
    }

    /// <summary>True when the span handles mouse input and should therefore advertise itself as clickable.</summary>
    public bool IsInteractive => _click is not null || _mouseDown is not null || _mouseUp is not null;

    /// <summary>Arbitrary user data associated with the span.</summary>
    public object? Tag { get; set; }

    /// <summary>True while the pointer is over the span.</summary>
    public bool IsMouseOver { get; internal set; }

    /// <summary>True while a mouse button is held down on the span.</summary>
    public bool IsPressed { get; internal set; }

    /// <summary>The label this span belongs to, if any.</summary>
    public RichLabel? Owner { get; internal set; }

    internal void RaiseClick(SpanEventArgs e) => _click?.Invoke(this, e);

    internal void RaiseMouseDown(SpanEventArgs e) => _mouseDown?.Invoke(this, e);

    internal void RaiseMouseUp(SpanEventArgs e) => _mouseUp?.Invoke(this, e);

    internal void RaiseMouseMove(SpanEventArgs e) => _mouseMove?.Invoke(this, e);

    internal void RaiseMouseEnter() => _mouseEnter?.Invoke(this);

    internal void RaiseMouseLeave() => _mouseLeave?.Invoke(this);

    private void Set(ref bool field, bool value)
    {
        if (field == value)
        {
            return;
        }

        field = value;
        NotifyChanged();
    }

    private void NotifyChanged() => Owner?.OnSpanChanged(this);
}
