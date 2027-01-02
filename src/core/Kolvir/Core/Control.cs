using System.Diagnostics.CodeAnalysis;
using SkiaSharp;

namespace Kolvir;

/// <summary>
/// Base class for every Kolvir element. It fills the same role as
/// <c>System.Windows.Forms.Control</c> - bounds, parent/child relationships, layout,
/// painting, hit testing, focus and input - but it has no platform dependency:
/// it paints into an <see cref="SKCanvas"/> and receives input from an <see cref="UiHost"/>.
/// </summary>
/// <remarks>
/// All coordinates are logical pixels (96 DPI). The host adapter is responsible for
/// scaling the canvas and input coordinates to the device DPI.
/// </remarks>
public class Control : IDisposable
{
    private Action<object, MouseEventArgs>? _click;
    private Action<object, MouseEventArgs>? _doubleClick;
    private Action<object, MouseEventArgs>? _mouseDown;
    private Action<object, MouseEventArgs>? _mouseUp;
    private Action<object, MouseEventArgs>? _mouseMove;
    private Action<object, MouseEventArgs>? _mouseWheel;
    private Action<object, MouseEventArgs>? _mouseEnter;
    private Action<object, MouseEventArgs>? _mouseLeave;
    private Action<object, InputEventArgs>? _inputCapture;
    private Action<object, InputEventArgs>? _inputBubble;
    private Action<object, KeyEventArgs>? _keyDown;
    private Action<object, KeyEventArgs>? _keyUp;
    private Action<object, TextInputEventArgs>? _textInput;
    private Action<object>? _gotFocus;
    private Action<object>? _lostFocus;
    private Action<object>? _boundsChanged;
    private Action<object>? _textChanged;
    private Action<object>? _visibleChanged;
    private Action<object>? _enabledChanged;
    private Action<object>? _inertChanged;
    private Action<object>? _addedToTree;
    private Action<object>? _removedFromTree;
    private Action<object>? _hostChanged;
    private Action<object>? _disposing;
    private Action<ContextMenuEventArgs>? _contextMenuOpening;
    private Action<object, SelectionTextEventArgs>? _selectionText;
    private SKRect _bounds;

    // The top-left the caller last asked for, kept apart from _bounds because a container that
    // arranges this control into a different rectangle - a padded panel shifting a free child into
    // its content area, for one - leaves the request alone, just as requesting a percentage or
    // auto leaves the bounds for the layout to answer.
    private SKPoint _requestedLocation;
    private SKSize _desiredSize;
    private SKSize _minimumSize;
    private SKSize _maximumSize = new(float.PositiveInfinity, float.PositiveInfinity);
    private Thickness _margin;
    private Thickness _padding;
    private Border _border = Border.None;
    private string _text = string.Empty;
    private bool _visible = true;
    private Union<bool, InheritedValue> _enabled = PropertyValue.Inherited;

    // The answer last announced through OnEnabledChanged. EffectiveEnabled walks the tree on every
    // read; this field exists only to decide whether a handler has to run.
    private bool _effectiveEnabled = true;

    // The same pair for Inert, which is about being reachable rather than about function: disabled
    // is a kind of inert, so this answer is the wider one.
    private Union<bool, InheritedValue> _inert = PropertyValue.Inherited;
    private bool _effectiveInert;
    private bool _effectiveVisible;
    private bool _displayed;
    private Action<object>? _displayedChanged;
    private Control? _parent;
    private float _opacity = 1f;
    private ControlFilter? _filter;
    private BackdropFilter? _backdropFilter;

    // What _backdropFilter realized for this control, owned by this control. Null when no filter is
    // assigned; BackdropFilterRealization.None when one is assigned that draws nothing.
    private BackdropFilterRealization? _backdrop;

    // What was asked for, when it was not a number of pixels: a percentage or "auto" can only be
    // resolved by a parent, so it is kept until the parent's next layout pass answers it. Null is
    // the ordinary case - a control with no request follows its bounds.
    private ControlLength? _leftRequest;
    private ControlLength? _topRequest;
    private ControlLength? _widthRequest;
    private ControlLength? _heightRequest;

    // The box a number of pixels gave this control, when one did. A control given a size draws in that
    // box and clips its content to it, so it is also the size it reports to a measure - which is why
    // the request is kept even though it is applied to the bounds at once, and why it is a separate
    // reading from _widthRequest, which holds only what a parent still has to answer.
    private ControlLength? _givenWidth;
    private ControlLength? _givenHeight;
    private bool _autoSize;
    private bool _focusable = true;
    private bool _selectable;
    private SelectionStyle _selectionStyle = SelectionStyle.Whole;
    private int _layoutSuspends;
    private bool _layoutPending;
    private int _layoutPasses;
    private bool _invalidateDeferred;

    // The damage a running pass has produced so far, in this control's client coordinates. It is a
    // single union rather than a region: a container arranging thousands of unchanged children must
    // not allocate anything per child, and a union of integer rectangles is the cheapest form the
    // accumulated request can take. Null means the pass has produced no damage.
    private SKRectI? _layoutDamage;
    private bool _disposed;
    private UiHost? _host;
    private ControlCollection? _controls;
    private List<IDisposable>? _resources;
    private List<SKRect>? _selectionRects;

    // Appearance set on this control. InheritedValue means "not set here".
    private Union<Font, FontOverride, InheritedValue> _font = PropertyValue.Inherited;
    private Union<SKColor, ThemeColor, InheritedValue> _backColor = PropertyValue.Inherited;
    private Union<SKColor, ThemeColor, InheritedValue> _foreColor = PropertyValue.Inherited;

    // Not part of the appearance cache below: what a control shows depends on where the pointer is,
    // not on the tree alone, so the walk that resolves it runs per pointer move and nothing caches it.
    private Union<Cursor, InheritedValue> _cursor = PropertyValue.Inherited;

    // Text-layout set on this control. Deliberately not inherited - unlike _font - because a trim is
    // a decision about one control's box, not a property of the type in it.
    private TextBoxSpec _textBoxSpec = TextBoxSpec.Normal;
    private float? _lineHeight;

    // What the parent chain contributes. Resolved in one walk, then reused until something that
    // can change the answer - a value set on an ancestor, or a new parent - drops it.
    private bool _inheritedResolved;
    private Font? _inheritedFont;

    // _font's override composed onto _inheritedFont, when there is an inherited font to compose it
    // onto. Null when _font holds no override or when the base is the class default, which is read
    // live so a class that varies it or a theme change is picked up without an invalidation.
    private Font? _overrideFont;
    private Union<SKColor, ThemeColor>? _inheritedBackColor;
    private Union<SKColor, ThemeColor>? _inheritedForeColor;

    // Where the press that may become a click landed, in this control's coordinates, and which
    // button made it; both null when this control is not the one the press landed on.
    private SKPoint? _pressPoint;
    private MouseButtons _pressButton;

    /// <summary>
    /// Creates a control named after its own type, which is what <see cref="Name"/> starts as.
    /// </summary>
    public Control()
    {
        Name = GetType().Name;
    }

    /// <summary>
    /// Adds a handler that runs when the control is activated, which for most controls is a click
    /// and for a derived control is whatever it treats as one. A right click is a click too; its
    /// event data names <see cref="MouseButtons.Right"/>, and the context menu is its default
    /// action, which a handler can suppress with <see cref="InputEventArgs.PreventDefault"/>.
    /// </summary>
    /// <param name="handler">The handler, which receives the control and the event data.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddClickHandler(Action<object, MouseEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _click += handler;
        return new HandlerToken<Action<object, MouseEventArgs>>(RemoveClickHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddClickHandler"/> added.</summary>
    public void RemoveClickHandler(Action<object, MouseEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _click -= handler;
    }

    /// <summary>
    /// Adds a handler that runs when the control is clicked twice in the platform's double-click
    /// time, which is also a click: the second press raises this *and* <see cref="AddClickHandler"/>.
    /// </summary>
    /// <param name="handler">The handler, which receives the control and the event data.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddDoubleClickHandler(Action<object, MouseEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _doubleClick += handler;
        return new HandlerToken<Action<object, MouseEventArgs>>(RemoveDoubleClickHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddDoubleClickHandler"/> added.</summary>
    public void RemoveDoubleClickHandler(Action<object, MouseEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _doubleClick -= handler;
    }

    /// <summary>Adds a handler that runs when a mouse button goes down on the control.</summary>
    /// <param name="handler">The handler, which receives the control and the event data.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddMouseDownHandler(Action<object, MouseEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseDown += handler;
        return new HandlerToken<Action<object, MouseEventArgs>>(RemoveMouseDownHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddMouseDownHandler"/> added.</summary>
    public void RemoveMouseDownHandler(Action<object, MouseEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseDown -= handler;
    }

    /// <summary>Adds a handler that runs when a mouse button is released over the control.</summary>
    /// <param name="handler">The handler, which receives the control and the event data.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddMouseUpHandler(Action<object, MouseEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseUp += handler;
        return new HandlerToken<Action<object, MouseEventArgs>>(RemoveMouseUpHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddMouseUpHandler"/> added.</summary>
    public void RemoveMouseUpHandler(Action<object, MouseEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseUp -= handler;
    }

    /// <summary>
    /// Adds a handler that runs when the pointer moves over the control, including while a button
    /// is held and the control has captured the mouse.
    /// </summary>
    /// <param name="handler">The handler, which receives the control and the event data.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddMouseMoveHandler(Action<object, MouseEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseMove += handler;
        return new HandlerToken<Action<object, MouseEventArgs>>(RemoveMouseMoveHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddMouseMoveHandler"/> added.</summary>
    public void RemoveMouseMoveHandler(Action<object, MouseEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseMove -= handler;
    }

    /// <summary>Adds a handler that runs when the wheel turns over the control.</summary>
    /// <remarks>
    /// Set <see cref="InputEventArgs.Handled"/> to keep the turn from travelling on to the
    /// container above the control, which is what a control that scrolls its own content does.
    /// </remarks>
    public IDisposable AddMouseWheelHandler(Action<object, MouseEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseWheel += handler;
        return new HandlerToken<Action<object, MouseEventArgs>>(RemoveMouseWheelHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddMouseWheelHandler"/> added.</summary>
    public void RemoveMouseWheelHandler(Action<object, MouseEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseWheel -= handler;
    }

    /// <summary>Adds a handler that runs when the pointer enters the control.</summary>
    /// <param name="handler">The handler, which receives the control and the event data.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddMouseEnterHandler(Action<object, MouseEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseEnter += handler;
        return new HandlerToken<Action<object, MouseEventArgs>>(RemoveMouseEnterHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddMouseEnterHandler"/> added.</summary>
    public void RemoveMouseEnterHandler(Action<object, MouseEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseEnter -= handler;
    }

    /// <summary>Adds a handler that runs when the pointer leaves the control.</summary>
    /// <param name="handler">The handler, which receives the control and the event data.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddMouseLeaveHandler(Action<object, MouseEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseLeave += handler;
        return new HandlerToken<Action<object, MouseEventArgs>>(RemoveMouseLeaveHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddMouseLeaveHandler"/> added.</summary>
    public void RemoveMouseLeaveHandler(Action<object, MouseEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _mouseLeave -= handler;
    }

    /// <summary>
    /// Adds a handler that runs when a routed input event travels the capture pass over the
    /// control: from the root of the tree down to the target, before the target's own handling runs.
    /// A handler on a container hears the key its focused child is about to receive, and may stop it
    /// there.
    /// </summary>
    /// <param name="handler">The handler, which receives the control and the event data.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddInputCaptureHandler(Action<object, InputEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _inputCapture += handler;
        return new HandlerToken<Action<object, InputEventArgs>>(RemoveInputCaptureHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddInputCaptureHandler"/> added.</summary>
    public void RemoveInputCaptureHandler(Action<object, InputEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _inputCapture -= handler;
    }

    /// <summary>
    /// Adds a handler that runs when a routed input event travels the bubble pass over the control:
    /// from the target up to the root of the tree. A handler on a container hears every key its
    /// focused child received, without taking the focus from it.
    /// </summary>
    /// <param name="handler">
    /// The handler, which receives the control and the event data. Setting
    /// <see cref="InputEventArgs.Handled"/> claims the event; at the target it also skips the
    /// control's own handling, and further up the path it stops the event travelling on.
    /// </param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddInputBubbleHandler(Action<object, InputEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _inputBubble += handler;
        return new HandlerToken<Action<object, InputEventArgs>>(RemoveInputBubbleHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddInputBubbleHandler"/> added.</summary>
    public void RemoveInputBubbleHandler(Action<object, InputEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _inputBubble -= handler;
    }

    /// <summary>
    /// Adds a handler that runs when a key goes down while the control has the focus.
    /// </summary>
    /// <param name="handler">
    /// The handler, which receives the control and the event data. Setting
    /// <see cref="InputEventArgs.Handled"/> marks the key consumed.
    /// </param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddKeyDownHandler(Action<object, KeyEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _keyDown += handler;
        return new HandlerToken<Action<object, KeyEventArgs>>(RemoveKeyDownHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddKeyDownHandler"/> added.</summary>
    public void RemoveKeyDownHandler(Action<object, KeyEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _keyDown -= handler;
    }

    /// <summary>
    /// Adds a handler that runs when a key is released while the control has the focus.
    /// </summary>
    /// <param name="handler">The handler, which receives the control and the event data.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddKeyUpHandler(Action<object, KeyEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _keyUp += handler;
        return new HandlerToken<Action<object, KeyEventArgs>>(RemoveKeyUpHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddKeyUpHandler"/> added.</summary>
    public void RemoveKeyUpHandler(Action<object, KeyEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _keyUp -= handler;
    }

    /// <summary>
    /// Adds a handler that runs when text is typed into the focused control, after the key that
    /// produced it has been pressed.
    /// </summary>
    /// <param name="handler">The handler, which receives the control and the typed text.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddTextInputHandler(Action<object, TextInputEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _textInput += handler;
        return new HandlerToken<Action<object, TextInputEventArgs>>(RemoveTextInputHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddTextInputHandler"/> added.</summary>
    public void RemoveTextInputHandler(Action<object, TextInputEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _textInput -= handler;
    }

    /// <summary>Adds a handler that runs when the control receives the keyboard focus.</summary>
    /// <param name="handler">The handler, which receives the control.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddGotFocusHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _gotFocus += handler;
        return new HandlerToken<Action<object>>(RemoveGotFocusHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddGotFocusHandler"/> added.</summary>
    public void RemoveGotFocusHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _gotFocus -= handler;
    }

    /// <summary>Adds a handler that runs when the control loses the keyboard focus.</summary>
    /// <param name="handler">The handler, which receives the control.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddLostFocusHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _lostFocus += handler;
        return new HandlerToken<Action<object>>(RemoveLostFocusHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddLostFocusHandler"/> added.</summary>
    public void RemoveLostFocusHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _lostFocus -= handler;
    }

    /// <summary>Adds a handler that runs when <see cref="Bounds"/> changes.</summary>
    /// <param name="handler">The handler, which receives the control.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddBoundsChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _boundsChanged += handler;
        return new HandlerToken<Action<object>>(RemoveBoundsChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddBoundsChangedHandler"/> added.</summary>
    public void RemoveBoundsChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _boundsChanged -= handler;
    }

    /// <summary>Adds a handler that runs when <see cref="Text"/> changes.</summary>
    /// <param name="handler">The handler, which receives the control.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddTextChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _textChanged += handler;
        return new HandlerToken<Action<object>>(RemoveTextChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddTextChangedHandler"/> added.</summary>
    public void RemoveTextChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _textChanged -= handler;
    }

    /// <summary>
    /// Adds a handler that runs when the control's own <see cref="Visible"/> flag changes. To hear
    /// about a container above the control being hidden, use
    /// <see cref="AddDisplayedChangedHandler"/>.
    /// </summary>
    /// <param name="handler">The handler, which receives the control.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddVisibleChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _visibleChanged += handler;
        return new HandlerToken<Action<object>>(RemoveVisibleChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddVisibleChangedHandler"/> added.</summary>
    public void RemoveVisibleChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _visibleChanged -= handler;
    }

    /// <summary>
    /// Adds a handler that runs when the control's <see cref="EffectiveEnabled"/> answer changes,
    /// which includes a container above it being disabled or enabled.
    /// </summary>
    /// <param name="handler">The handler, which receives the control.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddEnabledChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _enabledChanged += handler;
        return new HandlerToken<Action<object>>(RemoveEnabledChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddEnabledChangedHandler"/> added.</summary>
    public void RemoveEnabledChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _enabledChanged -= handler;
    }

    /// <summary>
    /// Adds a handler that runs when the control's <see cref="EffectiveInert"/> answer changes,
    /// which includes a container above it becoming inert or disabled.
    /// </summary>
    /// <param name="handler">The handler, which receives the control.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddInertChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _inertChanged += handler;
        return new HandlerToken<Action<object>>(RemoveInertChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddInertChangedHandler"/> added.</summary>
    public void RemoveInertChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _inertChanged -= handler;
    }

    /// <summary>
    /// Adds a handler that runs when the control joins a tree, which is the moment
    /// <see cref="Parent"/> goes from null to a control. Work that was started for a control and
    /// outlives the render that created it - an asset load, for one - starts here.
    /// </summary>
    /// <param name="handler">The handler, which receives the control.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    /// <remarks>
    /// <para>
    /// A move from one parent to another is a removal and then an addition, and this pair raises
    /// both: <see cref="ControlCollection"/> clears the old parent before it sets the new one, so a
    /// reparent is two notifications rather than one. A consumer is expected to cancel its work on
    /// <see cref="AddRemovedFromTreeHandler"/> and start again here, rather than treat the two as
    /// a single "parent changed" notification.
    /// </para>
    /// <para>
    /// Assigning the same parent again raises nothing, because the setter returns without doing
    /// anything when the reference has not changed.
    /// </para>
    /// <para>
    /// The handler runs inside the assignment that caused it and may re-enter the tree - adding or
    /// removing controls, including this one - so it must not assume a quiescent tree. An
    /// exception it throws propagates to whatever changed the tree, exactly as every other handler
    /// pair on this class does.
    /// </para>
    /// <para>
    /// This says the control joined a tree, not that it reached a window: attaching a tree to a
    /// <see cref="UiHost"/> changes <see cref="Host"/> for the whole subtree without raising this
    /// notification or <see cref="AddRemovedFromTreeHandler"/>.
    /// </para>
    /// </remarks>
    public IDisposable AddAddedToTreeHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _addedToTree += handler;
        return new HandlerToken<Action<object>>(RemoveAddedToTreeHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddAddedToTreeHandler"/> added.</summary>
    public void RemoveAddedToTreeHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _addedToTree -= handler;
    }

    /// <summary>
    /// Adds a handler that runs when the control leaves its tree, which is the moment
    /// <see cref="Parent"/> goes from a control to null. It is the signal to cancel work that was
    /// started for a control the user can no longer see.
    /// </summary>
    /// <param name="handler">The handler, which receives the control.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    /// <remarks>
    /// <para>
    /// Removal is not disposal: the virtual DOM's reconciler detaches what it unmounts and leaves
    /// the control alive and reusable, so for a control that is out of the UI but not finished this
    /// is the only notification there is.
    /// </para>
    /// <para>
    /// A reparent raises this and then <see cref="AddAddedToTreeHandler"/>, in that order, because
    /// <see cref="ControlCollection"/> clears the old parent before setting the new one. Assigning
    /// the same parent again raises nothing. The handler runs inside the assignment and may
    /// re-enter the tree, so it must not assume a quiescent tree; an exception it throws propagates
    /// to whatever changed the tree.
    /// </para>
    /// <para>
    /// Disposing a parent removes each child before it disposes it, so a child sees this
    /// notification before <see cref="AddDisposingHandler"/>'s.
    /// </para>
    /// <para>
    /// This is not "out of the UI" in the window sense. <see cref="Host"/> is resolved through the
    /// parent chain, and <see cref="UiHost"/> attachment touches only the root, so a subtree's
    /// <see cref="Host"/> starts and stops answering without either tree notification. A control
    /// that has to know about window attachment watches <see cref="Host"/> itself.
    /// </para>
    /// </remarks>
    public IDisposable AddRemovedFromTreeHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _removedFromTree += handler;
        return new HandlerToken<Action<object>>(RemoveRemovedFromTreeHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddRemovedFromTreeHandler"/> added.</summary>
    public void RemoveRemovedFromTreeHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _removedFromTree -= handler;
    }

    /// <summary>
    /// Adds an internal handler that runs when this control's resolved <see cref="Host"/> changes,
    /// including when the tree it is in is attached to or detached from a host above it.
    /// </summary>
    internal IDisposable AddHostChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _hostChanged += handler;
        return new HandlerToken<Action<object>>(RemoveHostChangedHandler, handler);
    }

    internal void RemoveHostChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _hostChanged -= handler;
    }

    /// <summary>
    /// Adds a handler that runs once when the control is disposed, before the resources it owns
    /// are released, so that it can still cancel outstanding work and read the control.
    /// </summary>
    /// <param name="handler">The handler, which receives the control.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    /// <remarks>
    /// <para>
    /// Raised from <see cref="Dispose()"/>. A control disposed twice raises it once, because the
    /// disposal guard is what stops the second call. A parent's disposal detaches and then disposes
    /// each child, so a child sees <see cref="AddRemovedFromTreeHandler"/> before this.
    /// </para>
    /// <para>
    /// The control is still usable while the handler runs, but only until it returns: the resources
    /// registered with <see cref="Own{T}"/> are released immediately afterwards. An exception it
    /// throws propagates to the caller of <see cref="Dispose()"/>.
    /// </para>
    /// </remarks>
    public IDisposable AddDisposingHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _disposing += handler;
        return new HandlerToken<Action<object>>(RemoveDisposingHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddDisposingHandler"/> added.</summary>
    public void RemoveDisposingHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _disposing -= handler;
    }

    /// <summary>Diagnostic name; defaults to the type name.</summary>
    public string Name { get; set; }

    /// <summary>
    /// An optional identifier for this control, so code that did not create it can find it again -
    /// the counterpart of a name in a hand-written view, for an application that builds a window from
    /// a designer, a configuration file or a data template and then has to reach one control in it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Null by default, and nothing in the library reads it. It is a key for
    /// <see cref="TryGetControlById"/>, not a diagnostic: <see cref="Name"/> is what a debugger and a
    /// tree dump show, while this never appears in either.
    /// </para>
    /// <para>
    /// <b>Uniqueness is not enforced.</b> It is expected to be unique within a window, because that is
    /// the only way a lookup means anything, and <see cref="TryGetControlById"/> in a tree that breaks
    /// that expectation finds one of the matching controls and does not tell you which. Nothing
    /// allocates a registry or compares ids as controls are added, so a duplicate costs nothing until
    /// something looks one up.
    /// </para>
    /// </remarks>
    public string? Id { get; set; }

    /// <summary>Arbitrary user data associated with the control.</summary>
    public object? Tag { get; set; }

    /// <summary>
    /// Adds a handler that runs before this control's context menu is shown, so a control's own
    /// right-click behaviour - the menu it offers, and what it can say about where the pointer
    /// landed - is attached to the control rather than to the window.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The host raises the event for the control under the pointer, or for its nearest ancestor that
    /// has a handler, so nothing outside the control has to know which control was clicked. An
    /// ancestor can therefore give every child the same handler without repeating itself, the way
    /// <see cref="ContextMenu"/> already works.
    /// </para>
    /// <para>
    /// The handler receives the menu the control contributed in
    /// <see cref="ContextMenuEventArgs.Menu"/> and adds to it - its own items in front with
    /// <see cref="ContextMenu.Insert"/>, or after them with
    /// <see cref="ContextMenu.Add(MenuItem)"/> -
    /// so a spell-checking menu sits beside a text box's Cut/Copy/Paste rather than replacing it.
    /// Assigning a different menu, or clearing the one it was given, is how a handler suppresses what
    /// the control would have offered. The host's own
    /// <see cref="UiHost.AddContextMenuOpeningHandler"/> is the application-wide fallback and
    /// runs only when no control ran a handler or supplied a menu.
    /// </para>
    /// </remarks>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    public IDisposable AddContextMenuOpeningHandler(Action<ContextMenuEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _contextMenuOpening += handler;
        return new HandlerToken<Action<ContextMenuEventArgs>>(RemoveContextMenuOpeningHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddContextMenuOpeningHandler"/> added.</summary>
    public void RemoveContextMenuOpeningHandler(Action<ContextMenuEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _contextMenuOpening -= handler;
    }

    /// <summary>
    /// Raises the context-menu event on this control, or on the nearest ancestor that has a handler,
    /// and reports whether one ran. A control that has no handler of its own passes the event up, so
    /// a container answers for its children.
    /// </summary>
    protected internal virtual bool RaiseContextMenuOpening(ContextMenuEventArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (_contextMenuOpening is { } handlers)
        {
            handlers(args);
            return true;
        }

        return Parent?.RaiseContextMenuOpening(args) ?? false;
    }

    /// <summary>
    /// Menu shown when the control is right-clicked. When null the nearest ancestor's menu is
    /// used, so a container can give every child the same menu without repeating itself.
    /// </summary>
    public ContextMenu? ContextMenu { get; set; }

    /// <summary>
    /// The menu to show when this control is right-clicked. The default returns
    /// <see cref="ContextMenu"/>, falling back to the parent's menu; controls that build their
    /// menu from their own state (an editable text box, say) override it.
    /// </summary>
    protected internal virtual ContextMenu? BuildContextMenu() => ContextMenu ?? Parent?.BuildContextMenu();

    /// <summary>
    /// Child controls in z-order. Containers such as <see cref="Panel"/> arrange
    /// them; leaf controls leave the collection empty.
    /// </summary>
    public ControlCollection Controls => _controls ??= new ControlCollection(this);

    /// <summary>True when at least one child is attached. Avoids creating the collection for leaves.</summary>
    internal bool HasChildren => _controls is { Count: > 0 };

    /// <summary>
    /// Finds a control in this control's own subtree - this control and every descendant - whose
    /// <see cref="Id"/> is <paramref name="id"/>.
    /// </summary>
    /// <param name="id">The identifier to look for. Compared ordinally, so case matters.</param>
    /// <param name="control">The control found, or null when there is none.</param>
    /// <returns>True when a control was found.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is null.</exception>
    /// <remarks>
    /// <para>
    /// The tree is walked depth first, in z-order, so the first match in tree order wins. Ids are not
    /// required to be unique - see <see cref="Id"/> - so when two controls share one this returns
    /// whichever the walk reaches first, which is a detail of the walk rather than a promise.
    /// </para>
    /// <para>
    /// Every control is searched, including the ones inside a collapsed panel, an unselected tab or a
    /// scrolled-out list: this answers "is it in the tree", not "is it on screen", which is the
    /// question a lookup by id is asked.
    /// </para>
    /// </remarks>
    public bool TryGetControlById(string id, [NotNullWhen(true)] out Control? control)
    {
        ArgumentNullException.ThrowIfNull(id);

        // Iterative rather than recursive: a control tree is as deep as the application makes it, and
        // a lookup that overflows the stack on a pathological one would be a hard bug to attribute.
        var pending = new Stack<Control>();
        pending.Push(this);

        while (pending.Count > 0)
        {
            var current = pending.Pop();

            if (string.Equals(current.Id, id, StringComparison.Ordinal))
            {
                control = current;
                return true;
            }

            if (!current.HasChildren)
            {
                continue;
            }

            // Pushed in reverse so the first child is popped first, which keeps the walk in z-order.
            var children = current.Controls;
            for (int index = children.Count - 1; index >= 0; index--)
            {
                pending.Push(children[index]);
            }
        }

        control = null;
        return false;
    }

    /// <summary>
    /// The extra translation this control applies to one of its children when painting and hit
    /// testing it, on top of the child's <see cref="Bounds"/>. A scrolling container returns the
    /// negative scroll offset here; every other control returns <see cref="SKPoint.Empty"/>.
    /// </summary>
    /// <param name="child">The child about to be painted or hit tested.</param>
    protected internal virtual SKPoint GetChildOffset(Control child) => SKPoint.Empty;

    /// <summary>
    /// The zoom multiplier this control applies to its children's coordinate space when it paints,
    /// hit tests and maps them. One for every control except a zoomed <see cref="Panel"/>.
    /// </summary>
    /// <remarks>
    /// This is a container-local multiplier, not the device pixel ratio: it says how much bigger
    /// the subtree is drawn inside this control, not how many physical pixels a logical pixel is.
    /// </remarks>
    protected internal virtual float ChildScaleMultiplier => 1f;

    /// <summary>
    /// The zoom multiplier between this control and one of its children, which is
    /// <see cref="ChildScaleMultiplier"/> unless the container lays some children out in its own
    /// space instead of the zoomed space of its subtree.
    /// </summary>
    /// <remarks>
    /// An <see cref="Panel"/> overrides this to report 1 for its scrollbars: the bars are
    /// panel-space chrome, like the border and the padding, so they are neither painted nor hit
    /// tested under the zoom. A control that is a <see cref="Parent"/> without being in
    /// <see cref="Controls"/> - which is how the bars are attached - gets its coordinates mapped by
    /// this rather than by <see cref="ChildScaleMultiplier"/>, so the paint translation and the
    /// input translation cannot disagree.
    /// </remarks>
    /// <param name="child">The child whose coordinate space is being mapped.</param>
    protected internal virtual float GetChildScaleFactor(Control child) => ChildScaleMultiplier;

    /// <summary>
    /// The translation and zoom this control applies to <paramref name="child"/>'s coordinates when
    /// painting, hit testing and mapping it: the pair <see cref="GetChildOffset"/> and
    /// <see cref="GetChildScaleFactor"/> report for that child.
    /// </summary>
    /// <remarks>
    /// A walk that runs top-down accumulating the host transform - the paint walk, and the
    /// effective-in-view snapshot - applies this pair once per edge instead of folding the whole
    /// ancestor chain again for every control. Internal so that the public geometry surface keeps
    /// the folded conversions (<see cref="GetPositionInHost"/>, <see cref="EffectiveScaleMultiplier"/>)
    /// and nothing here invites an application to reimplement them half-way.
    /// </remarks>
    /// <param name="child">The child whose transform is asked for.</param>
    internal (SKPoint Offset, float ScaleFactor) GetChildTransform(Control child) =>
        (GetChildOffset(child), GetChildScaleFactor(child));

    /// <summary>
    /// The product of <see cref="Panel.ScaleFactor"/> for every zoomed container above this
    /// control: the multiplier between this control's own coordinate space and the host's.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A control inside a panel at 2.0 reports 2.0, and one inside that panel at 0.5 reports 1.0.
    /// Every conversion from control coordinates to host or screen coordinates multiplies by it:
    /// <see cref="GetPositionInHost"/> and <see cref="ClientToHost"/> do, and a popup anchored to a
    /// control inside a zoomed panel has to as well.
    /// </para>
    /// <para>
    /// It is deliberately not the absolute device scale factor. <see cref="Window.ScaleFactor"/>
    /// and <see cref="IWindowBackend.ScaleFactor"/> answer how many physical pixels the display
    /// packs into a logical pixel; this answers how far the subtree has been zoomed inside the
    /// window. The two multiply together only when a point finally reaches the platform.
    /// </para>
    /// </remarks>
    public float EffectiveScaleMultiplier
    {
        get
        {
            float multiplier = 1f;

            for (var current = this; current.Parent is { } parent; current = parent)
            {
                multiplier *= parent.GetChildScaleFactor(current);
            }

            return multiplier;
        }
    }

    /// <summary>
    /// Maps a point from this control's client coordinates to the host's, including the zoom of
    /// every container above it. The inverse of <see cref="UiHost"/>'s own conversion.
    /// </summary>
    /// <param name="point">A point in this control's client space.</param>
    public SKPoint ClientToHost(SKPoint point)
    {
        var origin = GetPositionInHost();
        var scale = EffectiveScaleMultiplier;

        return scale == 1f
            ? new SKPoint(origin.X + point.X, origin.Y + point.Y)
            : new SKPoint(origin.X + (point.X * scale), origin.Y + (point.Y * scale));
    }

    /// <summary>
    /// Maps a point from the host's coordinates into this control's client coordinates, undoing
    /// the zoom of every container above it. The inverse of <see cref="ClientToHost"/>.
    /// </summary>
    /// <param name="point">A point in host coordinates.</param>
    public SKPoint HostToClient(SKPoint point)
    {
        var origin = GetPositionInHost();
        var scale = EffectiveScaleMultiplier;

        return scale == 1f
            ? new SKPoint(point.X - origin.X, point.Y - origin.Y)
            : new SKPoint((point.X - origin.X) / scale, (point.Y - origin.Y) / scale);
    }

    /// <summary>
    /// The control this one is attached to, or null when this control is the root of a tree. It is
    /// maintained by the parent's <see cref="Controls"/> collection: adding a control to a
    /// container, or removing it, is what sets it, and the change re-reads the inherited enabled,
    /// displayed and appearance state for the whole subtree.
    /// </summary>
    /// <remarks>
    /// Every change from null to a control raises <see cref="AddAddedToTreeHandler"/>, and every
    /// change from a control to null raises <see cref="AddRemovedFromTreeHandler"/>, after the
    /// inherited state has been re-read. Assigning the reference that is already there raises
    /// neither.
    /// </remarks>
    public Control? Parent
    {
        get => _parent;
        internal set
        {
            if (ReferenceEquals(_parent, value))
            {
                return;
            }

            var wasAttached = _parent is not null;
            var previousHost = Host;

            _parent = value;

            // Moving a subtree under a disabled container (or out of one) changes whether it is
            // enabled without touching a single Enabled flag, so re-read it here. The same goes
            // for a hidden container, and for a host that belongs to a different window.
            UpdateEffectiveEnabled();

            // An inert container is the same kind of move: the answer is inherited, so where the
            // control sits decides it.
            UpdateEffectiveInert();
            UpdateDisplayed();

            // A frosted control's membership of a host's frosted list follows where it sits, so
            // both ends of a move have to drop what they cached.
            previousHost?.InvalidateBackdropCache();
            Host?.InvalidateBackdropCache();

            // The same for appearance: the effective font and colours come from wherever the
            // control now sits, so what the old chain contributed is no longer the answer. The
            // layout follows from the add or remove that moved it.
            InvalidateAppearanceTree();

            // A host is resolved through the parent chain, so joining or leaving a hosted tree moves
            // every host-dependent answer for the subtree, even where the tree notifications below
            // have nothing to say.
            NotifyHostChanged(previousHost);

            // Announced last, so a handler that asks Parent, Host or Services sees the tree it is
            // being told about rather than the one it is leaving. The guard above is what makes a
            // reassignment of the same parent raise nothing.
            if (value is null)
            {
                _removedFromTree?.Invoke(this);
            }
            else if (!wasAttached)
            {
                _addedToTree?.Invoke(this);
            }
        }
    }

    /// <summary>The host this control is attached to, if any (resolved through the parent chain).</summary>
    public UiHost? Host => _host ?? Parent?.Host;

    /// <summary>
    /// The window-scoped service provider, or null when this control is not in a window. Resolved
    /// through <see cref="Host"/>, so it is only available once the control is attached.
    /// </summary>
    public IServiceProvider? Services => Host?.Services;

    /// <summary>Resolves <typeparamref name="TService"/> from <see cref="Services"/>, or null when there is none.</summary>
    /// <typeparam name="TService">The service to resolve.</typeparam>
    public TService? GetService<TService>() where TService : class => Host?.GetService<TService>();

    /// <summary>
    /// The window this control is shown in, or null when it is not in one. Resolved through
    /// <see cref="Host"/>, like <see cref="Services"/>.
    /// </summary>
    /// <remarks>Useful for parenting a dialog on the window the user is looking at.</remarks>
    public Window? Window => Host?.Window;

    /// <summary>
    /// The top-left corner of this control in host coordinates, walking the parent chain so that
    /// scroll offsets and container padding are included.
    /// </summary>
    /// <remarks>
    /// The value is only meaningful while the control is attached to a host. A window popup
    /// needs it because it is positioned outside the host's coordinate space entirely.
    /// </remarks>
    public SKPoint GetPositionInHost()
    {
        WalkTo(null, out var position);
        return position;
    }

    /// <summary>
    /// This control's bounds in host coordinates, with every container's scroll offset, padding and
    /// zoom applied - the rectangle the host's damage rules work in.
    /// </summary>
    /// <remarks>
    /// It is <see cref="GetPositionInHost"/> for the corners and the scale multiplier for the size,
    /// which is the same fold the invalidation path performs on a region: a control reports where it
    /// paints, and the surface applies nothing further.
    /// </remarks>
    internal SKRect BoundsInHost()
    {
        var origin = GetPositionInHost();
        var scale = EffectiveScaleMultiplier;

        return new SKRect(
            origin.X,
            origin.Y,
            origin.X + (Width * scale),
            origin.Y + (Height * scale));
    }

    /// <summary>
    /// Where a platform input method should anchor its candidate window for this control, in host
    /// coordinates. A control with no insertion point of its own answers its own bounds, so a
    /// backend always has a rectangle to hang the window under.
    /// </summary>
    /// <remarks>
    /// Internal because it exists for the host and the backends behind it, not for applications:
    /// the host answers the same question with <see cref="UiHost.TryGetCaretBounds"/>, and a text
    /// box overrides this with its caret.
    /// </remarks>
    internal virtual bool TryGetCaretBounds(out SKRect bounds)
    {
        var origin = GetPositionInHost();
        var scale = EffectiveScaleMultiplier;

        bounds = new SKRect(
            origin.X,
            origin.Y,
            origin.X + (Width * scale),
            origin.Y + (Height * scale));

        return true;
    }

    /// <summary>
    /// The top-left corner of this control in <paramref name="ancestor"/>'s client coordinates,
    /// including the scroll offsets and zoom of the containers in between.
    /// </summary>
    /// <remarks>
    /// <see cref="GetPositionInHost"/> with the walk stopped early, which is how a container
    /// answers "where is this child on screen" without needing a host. The ancestor's own scroll
    /// offset is applied, so the result is the place the ancestor draws the control in, and a
    /// difference taken either side of an arrange says how far it moved.
    /// </remarks>
    /// <param name="ancestor">A container above this control, or this control itself.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="ancestor"/> is neither this control nor one of its parents.
    /// </exception>
    public SKPoint GetPositionIn(Control ancestor)
    {
        ArgumentNullException.ThrowIfNull(ancestor);

        return WalkTo(ancestor, out var position)
            ? position
            : throw new ArgumentException($"{nameof(ancestor)} is not an ancestor of this control.", nameof(ancestor));
    }

    /// <summary>
    /// Accumulates up the parent chain until <paramref name="ancestor"/> is reached, or the chain
    /// runs out when that is null.
    /// </summary>
    /// <returns>False when <paramref name="ancestor"/> was never reached.</returns>
    private bool WalkTo(Control? ancestor, out SKPoint position)
    {
        float x = 0f;
        float y = 0f;

        for (Control? current = this; current is not null; current = current.Parent)
        {
            if (ReferenceEquals(current, ancestor))
            {
                position = new SKPoint(x, y);
                return true;
            }

            x += current.Left;
            y += current.Top;

            if (current.Parent is { } parent)
            {
                var offset = parent.GetChildOffset(current);
                var multiplier = parent.GetChildScaleFactor(current);

                // The parent's zoom applies to the child's position as well as its size: a child
                // laid out at x = 30 inside a panel at 2.0 sits 60 px into that panel.
                x = (x + offset.X) * multiplier;
                y = (y + offset.Y) * multiplier;
            }
        }

        position = new SKPoint(x, y);
        return ancestor is null;
    }

    /// <summary>Text shown by the control. Simple controls use it directly.</summary>
    public virtual string Text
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
            OnTextChanged();
            Invalidate();

            // The repaint above is this control's own; the layout pass it also needs is the tree's,
            // and only a request can bring that about. Text decides the size of every control that
            // sizes itself to its content, so a longer string is a wider control - and one that was
            // never asked to measure again would go on clipping it.
            //
            // A control that sizes itself to its content - AutoSize, or an auto length answered by a
            // measure - can still be widened by new text, and so can one that has no size of its own
            // and is left to whatever its container gives it; those keep asking. A control that was
            // given its size - a number, a share, a percentage - measures at that size whatever its
            // text says, so new text cannot move anything around it. Asking anyway made every
            // fixed-size readout update a whole-window frame: a page printing a number twenty times a
            // second laid the tree out and repainted the window that often for a label that never
            // changed size.
            if (AutoSize
                || !HasOwnSize
                || LengthIsMeasured(vertical: true)
                || LengthIsMeasured(vertical: false))
            {
                RequestLayout();
            }
        }
    }

    /// <summary>Bounds relative to the parent control's client area.</summary>
    public SKRect Bounds
    {
        get => _bounds;
        set
        {
            // A rectangle says where and how big in pixels, so it answers all four requests at once
            // and no percentage or auto is left behind to fight it at the next layout.
            _leftRequest = null;
            _topRequest = null;
            _widthRequest = null;
            _heightRequest = null;
            _givenWidth = null;
            _givenHeight = null;
            HasOwnWidth = true;
            HasOwnHeight = true;
            InvalidateMeasure();
            _requestedLocation = Geometry.Normalize(value).Location;
            ApplyBounds(value);
        }
    }

    /// <summary>
    /// The top-left corner of <see cref="Bounds"/>, in the parent's client coordinates. Assigning
    /// it moves the control and keeps its size.
    /// </summary>
    public SKPoint Location
    {
        get => new(_bounds.Left, _bounds.Top);
        set
        {
            _leftRequest = null;
            _topRequest = null;
            _requestedLocation = value;
            ApplyBounds(new SKRect(value.X, value.Y, value.X + _bounds.Width, value.Y + _bounds.Height));
        }
    }

    /// <summary>
    /// The size of <see cref="Bounds"/>. Assigning it goes through the bounds, which normalizes the
    /// rectangle, so a negative extent ends up as a positive one rather than flipping the control
    /// inside out.
    /// </summary>
    public SKSize Size
    {
        get => new(_bounds.Width, _bounds.Height);
        set
        {
            // The rectangle below is the answer to the width and height, so a number recorded from an
            // explicit Width or Height no longer describes what is drawn: exactly as the requests are
            // dropped here, so is what a measure would otherwise report.
            _widthRequest = null;
            _heightRequest = null;
            _givenWidth = null;
            _givenHeight = null;
            HasOwnWidth = true;
            HasOwnHeight = true;
            InvalidateMeasure();
            ApplyBounds(new SKRect(_bounds.Left, _bounds.Top, _bounds.Left + value.Width, _bounds.Top + value.Height));
        }
    }

    /// <summary>
    /// Distance from the parent's left edge to this control's left edge: a number of pixels, a
    /// percentage of the parent's content width, or <c>auto</c>.
    /// </summary>
    /// <remarks>
    /// A percentage is resolved by the parent's next layout pass, against its content area, so it
    /// follows the parent as it resizes; <c>auto</c> - and an invalid value, which behaves as
    /// <c>auto</c> - puts the control at the start of that area, because a position has no size of
    /// its own to measure. A parent that arranges its children itself is free to read
    /// <see cref="Left"/> and decide otherwise; nothing here enforces it.
    /// </remarks>
    public ControlLength Left
    {
        get => _leftRequest ?? ControlLength.Absolute(_bounds.Left);
        set => RequestOffset(ref _leftRequest, value, horizontal: true);
    }

    /// <summary>
    /// Distance from the parent's top edge to this control's top edge: a number of pixels, a
    /// percentage of the parent's content height, or <c>auto</c>.
    /// </summary>
    public ControlLength Top
    {
        get => _topRequest ?? ControlLength.Absolute(_bounds.Top);
        set => RequestOffset(ref _topRequest, value, horizontal: false);
    }

    /// <summary>
    /// The width of the control: a number of pixels, a percentage of the parent's content width, or
    /// <c>auto</c> for the width it measures at.
    /// </summary>
    /// <remarks>
    /// A number is applied straight away, exactly as it always was, and it is the box the control
    /// draws in: the control clips its content to it, so it is also the width a measure reports. A
    /// percentage or <c>auto</c> is a request: it is resolved by the parent's next layout pass,
    /// against the parent's content area, so it keeps its share as the parent resizes. A container
    /// that decides a child's rectangle itself - <see cref="Dock"/> on a <see cref="Panel"/>, a table
    /// cell, a splitter panel - wins, the way an explicit width already did. Negative values are read
    /// as zero.
    /// </remarks>
    public ControlLength Width
    {
        get => _widthRequest ?? ControlLength.Absolute(_bounds.Width);
        set => RequestLength(ref _widthRequest, ref _givenWidth, value, horizontal: true);
    }

    /// <summary>
    /// The height of the control: a number of pixels, a percentage of the parent's content height,
    /// or <c>auto</c> for the height it measures at. Negative values are read as zero.
    /// </summary>
    /// <remarks>
    /// A number is the box the control draws in, so it is also the height a measure reports; a
    /// percentage or <c>auto</c> is answered by the layout or by the measurement, and never produces
    /// a number of its own. See <see cref="Width"/> for the whole of the rule.
    /// </remarks>
    public ControlLength Height
    {
        get => _heightRequest ?? ControlLength.Absolute(_bounds.Height);
        set => RequestLength(ref _heightRequest, ref _givenHeight, value, horizontal: false);
    }

    /// <summary>
    /// True once a caller has decided how big this control is, by assigning <see cref="Bounds"/>,
    /// <see cref="Size"/>, <see cref="Width"/> or <see cref="Height"/>.
    /// </summary>
    /// <remarks>
    /// A container that hands a child a rectangle can tell the two cases apart with this: a child that
    /// chose a size keeps it, and one that never did is free to be fitted to the room it is given.
    /// </remarks>
    internal bool HasOwnSize => HasOwnWidth || HasOwnHeight;

    /// <summary>
    /// True once a caller has decided this control's width, by assigning <see cref="Bounds"/>,
    /// <see cref="Size"/> or <see cref="Width"/>. Deciding the width says nothing about the height:
    /// a field given only a width is still as tall as it measures, which is exactly the case
    /// <see cref="HasOwnHeight"/> exists to tell apart.
    /// </summary>
    internal bool HasOwnWidth { get; private set; }

    /// <summary>
    /// True once a caller has decided this control's height, by assigning <see cref="Bounds"/>,
    /// <see cref="Size"/> or <see cref="Height"/>. Deciding the height says nothing about the width.
    /// </summary>
    internal bool HasOwnHeight { get; private set; }

    /// <summary>
    /// True when a container should take this control's length along one axis from the control
    /// itself rather than from a measurement: the control was given that length in pixels and has
    /// not opted into auto-sizing. The other axis is a separate question - a field given only a
    /// width still measures its height - so a container measuring one axis and placing the other
    /// asks per axis.
    /// </summary>
    /// <param name="vertical">True to ask about the height, false about the width.</param>
    internal bool SizeOwnsAxis(bool vertical) =>
        !AutoSize
        && (vertical ? HasOwnHeight && Height.IsAbsolute : HasOwnWidth && Width.IsAbsolute);

    /// <summary>
    /// Applies a rectangle somebody decided on - a layout pass, or a caller assigning
    /// <see cref="Bounds"/> - and leaves the requests exactly as they are.
    /// </summary>
    private void ApplyBounds(SKRect value)
    {
        var normalized = Geometry.Normalize(value);
        if (_bounds.Equals(normalized))
        {
            // The box it already has, but the box is the room and not the answer: a container arranges
            // its children in it, and a child that asked for more room because its text got longer does
            // not move the container's box. Skipping the arrangement is what left the label at its old
            // width.
            //
            // Not while this control is arranging, though: a control that assigns its own bounds from
            // inside OnLayout would otherwise start the pass it is already in, and hand itself the same
            // box again, for as long as the stack lasted. That pass is the one arranging it.
            if (_layoutPasses == 0)
            {
                PerformLayout();
            }

            return;
        }

        // A control paints nothing outside its own bounds, so whatever it covers now is not
        // what it covered a moment ago: the area it is leaving has to be repainted as well, or
        // a control that moved or shrank leaves a copy of itself behind. The area is worked out
        // in the parent's coordinates and handed to the parent like any other repaint request,
        // so that a container which clips its children clips this too. Asking the host for it
        // directly would reach past a scrolling container, and the area a control scrolled out
        // of sight left behind is the whole content extent - far larger than the surface.
        var previous = ClientRectInParent(_bounds);

        _bounds = normalized;
        OnBoundsChanged();
        InvalidateAreaInParent(previous);
    }

    /// <summary>
    /// Sets the rectangle a container arranged this control into. Unlike <see cref="Bounds"/> it
    /// leaves the length requests alone: arranging a child answers what it asked for rather than
    /// replacing the request with the answer.
    /// </summary>
    /// <param name="value">The rectangle, in the parent's client coordinates.</param>
    /// <remarks>
    /// The new position is remembered as where the control now asks to be, which is what lets a
    /// container that moves a child itself - a custom <see cref="Panel"/> arranging a free child in
    /// <see cref="Control.OnLayout"/> - keep that position through the next pass. A container whose
    /// children keep their own request and only get inset by its chrome calls
    /// <see cref="SetArrangedBoundsPreservingRequest"/> instead.
    /// </remarks>
    internal void SetArrangedBounds(SKRect value)
    {
        _requestedLocation = Geometry.Normalize(value).Location;
        ApplyBounds(value);
    }

    /// <summary>
    /// Sets the rectangle a container arranged this control into without changing the position it
    /// asks to be at.
    /// </summary>
    /// <param name="value">The rectangle, in the parent's client coordinates.</param>
    internal void SetArrangedBoundsPreservingRequest(SKRect value) => ApplyBounds(value);

    /// <summary>The top-left corner the caller last asked for, in the parent's content space.</summary>
    /// <remarks>
    /// A container whose content starts away from its client origin - a <see cref="Panel"/> with a
    /// border or padding - reads this so the position the caller assigned stays relative to the
    /// content area across passes. Arranging a child with
    /// <see cref="SetArrangedBoundsPreservingRequest"/> leaves it alone.
    /// </remarks>
    internal SKPoint RequestedLocation => _requestedLocation;

    /// <summary>
    /// A distance from the parent's edge: applied now when it is a number of pixels, and kept as a
    /// request for the parent's next layout pass when it is a percentage or <c>auto</c>.
    /// </summary>
    private void RequestOffset(ref ControlLength? request, ControlLength value, bool horizontal)
    {
        if (value.Kind != ControlLengthKind.Absolute)
        {
            Request(ref request, value);
            return;
        }

        request = null;
        _requestedLocation = horizontal
            ? new SKPoint(value.Value, _requestedLocation.Y)
            : new SKPoint(_requestedLocation.X, value.Value);

        var bounds = _bounds;
        ApplyBounds(horizontal
            ? new SKRect(value.Value, bounds.Top, value.Value + bounds.Width, bounds.Bottom)
            : new SKRect(bounds.Left, value.Value, bounds.Right, value.Value + bounds.Height));
    }

    /// <summary>
    /// A length along one axis: applied now when it is a number of pixels, and kept as a request for
    /// the parent's next layout pass when it is a percentage or <c>auto</c>.
    /// </summary>
    /// <param name="request">What the parent still has to answer, if anything.</param>
    /// <param name="given">
    /// The box a number of pixels gave this control, which a measure reports as its size.
    /// </param>
    /// <param name="value">The length that was assigned.</param>
    /// <param name="horizontal">True for the width, false for the height.</param>
    private void RequestLength(ref ControlLength? request, ref ControlLength? given, ControlLength value, bool horizontal)
    {
        // Asking for a size of your own - a number, a share or auto - is a decision about how this
        // control is sized, so a container that would otherwise fit it to the room it has leaves it be.
        // The decision is per axis: asking for a width says nothing about the height, and a container
        // that treated the other axis as decided too would read the other axis's bounds - still
        // whatever the control started at - as the size it was given, and never measure it.
        if (horizontal)
        {
            HasOwnWidth = true;
        }
        else
        {
            HasOwnHeight = true;
        }

        // What this control reports to a measure is part of what just changed.
        InvalidateMeasure();

        if (value.Kind != ControlLengthKind.Absolute)
        {
            // A percentage and auto leave the size to the parent, which is why they produce no number
            // of their own for a measure to report: auto is answered by the measurement itself, and a
            // share is answered by the layout.
            given = null;
            Request(ref request, value);
            return;
        }

        request = null;

        var length = MathF.Max(0f, value.Value);

        // A number is the box this control draws in - it clips its content to it - so it is also the
        // size it reports when it is measured. Kept after the bounds are applied, because a container
        // is free to arrange the control into a different rectangle later.
        given = ControlLength.Absolute(length);

        var bounds = _bounds;
        ApplyBounds(horizontal
            ? new SKRect(bounds.Left, bounds.Top, bounds.Left + length, bounds.Bottom)
            : new SKRect(bounds.Left, bounds.Top, bounds.Right, bounds.Top + length));

        // The number is what the containers above are measured against as well - an AutoSize panel or
        // a table's AutoSize track holds this control at it - so the tree has to look again, exactly
        // as it does for every other setter that changes what a control measures at.
        RequestLayout();
    }

    /// <summary>Keeps a request and asks the parent to answer it.</summary>
    private void Request(ref ControlLength? request, ControlLength value)
    {
        if (request == value)
        {
            return;
        }

        request = value;

        // The parent's layout pass is where a percentage is resolved, so the request does not take
        // effect until it has run one. Without a parent there is nothing to measure against yet;
        // the request stands and is answered when the control is attached.
        Parent?.PerformLayout();
        Invalidate();
    }

    /// <summary>
    /// The right edge of the control, in the parent's coordinates. Read-only: assign
    /// <see cref="Width"/> or <see cref="Bounds"/> to move it.
    /// </summary>
    public float Right => _bounds.Right;

    /// <summary>
    /// The bottom edge of the control, in the parent's coordinates. Read-only: assign
    /// <see cref="Height"/> or <see cref="Bounds"/> to move it.
    /// </summary>
    public float Bottom => _bounds.Bottom;

    /// <summary>The control's own coordinate space: (0, 0, Width, Height).</summary>
    public SKRect ClientRect => new(0f, 0f, _bounds.Width, _bounds.Height);
    /// <summary>
    /// The area available to content: <see cref="ClientRect"/> less the border's insets and the
    /// padding.
    /// </summary>
    /// <remarks>
    /// The border comes first, so padding is the space between the frame and the content. A control
    /// whose border takes a band of its own - a group box caption - removes it here rather than in its
    /// padding, which is why the insets are asked for <c>this</c>.
    /// </remarks>
    public SKRect ContentRect => Geometry.Deflate(ClientRect, Border.Insets(this) + Padding);

    /// <summary>
    /// Space the containers above this control leave around it, outside <see cref="Bounds"/>. A
    /// <see cref="Panel"/> or a <see cref="StackPanel"/> subtracts it from the room it gives the
    /// control, and a container that scrolls includes it in what has to be scrolled into view.
    /// Assigning it repaints, since what it affects is decided by the parent's next layout pass.
    /// </summary>
    public Thickness Margin
    {
        get => _margin;
        set
        {
            if (_margin == value)
            {
                return;
            }

            _margin = value;
            Invalidate();
        }
    }

    /// <summary>
    /// Space between the border and the control's content: <see cref="ContentRect"/> is
    /// <see cref="ClientRect"/> deflated by the border's insets and then by this, and
    /// <see cref="Measure"/> adds both back to the measured content size, so padding enlarges the
    /// control without shrinking what it draws.
    /// Assigning it repaints and lays out, because the space the content has just changed.
    /// </summary>
    public Thickness Padding
    {
        get => _padding;
        set
        {
            if (_padding == value)
            {
                return;
            }

            _padding = value;
            Invalidate();

            // The content has just been given more or less room inside the same box, so the size this
            // control measures at changed with it and the container above has to look again.
            RequestLayout();
        }
    }

    /// <summary>
    /// Whether this control is drawn. Hiding it also clears the keyboard focus if the control had
    /// it, and hides everything inside it as far as <see cref="EffectiveVisible"/> is concerned.
    /// Every container leaves an invisible child out of its measurement and arrangement, so a change
    /// of this flag asks for a layout pass; the pass is deferred to the next frame, so until then the
    /// control keeps the bounds the last pass gave it.
    /// </summary>
    public bool Visible
    {
        get => _visible;
        set
        {
            if (_visible == value)
            {
                return;
            }

            _visible = value;
            if (!value && IsFocused)
            {
                Host?.SetFocus(null);
            }

            // The host's list of frosted controls holds only the visible ones, so hiding or
            // showing this subtree changes which controls are in it.
            Host?.InvalidateBackdropCache();

            OnVisibleChanged();
            UpdateDisplayed();

            // Showing a control puts it back into the containers' measurement and arrangement, and
            // hiding it takes it out again - which changes what those containers hold and where
            // their other children sit. Without the pass a control shown after the window was
            // resized keeps the bounds it had while it was visible before, and a hidden sibling
            // keeps the room it no longer takes.
            RequestLayout();
        }
    }

    /// <summary>
    /// Whether the control and every container above it are <see cref="Visible"/>. Hiding a
    /// container hides everything inside it, so this is the flag a control that does work on a
    /// timer asks about rather than the one it owns.
    /// </summary>
    /// <remarks>
    /// The getter walks the parent chain rather than caching, so a subtree moved under a hidden
    /// container answers correctly the moment it is attached. Setting <see cref="Visible"/> only
    /// records the control's own flag; <see cref="UpdateDisplayed"/> is what notices that the
    /// answer for the subtree changed and fires <see cref="OnDisplayedChanged"/> down it.
    /// </remarks>
    public bool EffectiveVisible => _visible && (Parent?.EffectiveVisible ?? true);

    /// <summary>
    /// Whether the controls inside this one can be reached - by Tab, by focus, by anything that
    /// walks the tree. True for every control that shows its children; a container that keeps them
    /// in the tree while showing nothing of them reports false.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A collapsed <see cref="Expander"/> is the case this exists for. It cannot hide its
    /// content - the section is still there, and folding is a matter of how much of it is drawn -
    /// so hiding is not available to it, and without this a Tab walk would happily enter a section
    /// that is showing nothing. Reporting it here instead means the rules that already step over an
    /// invisible or disabled subtree step over a folded section too, without knowing what a folded
    /// section is.
    /// </para>
    /// <para>
    /// Containers that hide their children outright - the pages of an
    /// <see cref="TabControl"/>, say - do not need to override it: they set
    /// <see cref="Visible"/>, which <see cref="EffectiveVisible"/> already accounts for.
    /// </para>
    /// </remarks>
    protected internal virtual bool IsContentReachable => true;

    /// <summary>
    /// Whether the user can actually see this control: it is <see cref="EffectiveVisible"/>,
    /// attached to a host, and in a window that has been shown and has not closed.
    /// </summary>
    /// <remarks>
    /// A control in a window that has never been shown is not displayed even though its own
    /// <see cref="Visible"/> is true, and neither is one whose root has been taken off a host. A
    /// host with no window of its own - the harnesses draw through one - has nothing that could
    /// hide it, so controls attached to it count as displayed.
    /// </remarks>
    public bool IsDisplayed =>
        EffectiveVisible
        && Host is not null
        && (Window is not { } window || (window.IsShown && !window.IsClosed));

    /// <summary>
    /// Whether the control can be reached right now: it is <see cref="EffectiveVisible"/> and not
    /// <see cref="EffectiveInert"/>, and no container above it has stopped showing its content.
    /// </summary>
    /// <remarks>
    /// This is the tree walk the Tab order and <see cref="UiHost.SetFocus"/> both ask, so a
    /// control inside a collapsed section is left out of the order and cannot be focused by
    /// anything else either, and so is a control that is inert or inside an inert or disabled
    /// subtree. It is answered from the tree every time rather than cached, because a section can be
    /// folded while a control inside it holds the focus.
    /// </remarks>
    internal bool IsReachable =>
        EffectiveVisible
        && !EffectiveInert
        && (Parent is not { } parent || (parent.IsReachable && parent.IsContentReachable));

    /// <summary>
    /// Moves the focus out of this control's subtree when a control inside it holds the focus and
    /// the subtree has just stopped being reachable - the case this is for is a container that has
    /// stopped showing its content, such as an expander that was just folded.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The focus goes to the nearest control from here upwards that can still take it, which is
    /// this control itself when only its content went away - the header of a folded section - and
    /// an ancestor when this control is the one that went away. With nothing above it to take the
    /// focus it is cleared.
    /// </para>
    /// <para>
    /// Hiding or disabling a container is deliberately not one of the callers. A hidden container
    /// keeps the focus its child held, which is documented behaviour with a test behind it - a
    /// field inside a hidden panel keeps the caret so that showing the panel again resumes it - and
    /// this change does not revisit that. A collapsed expander is a different thing: the section is
    /// still there and the rest of the page is still usable, so the focus belongs somewhere the
    /// user can see.
    /// </para>
    /// </remarks>
    internal void ReleaseFocusFromSubtree()
    {
        if (Host is not { } host || host.FocusedControl is not { } focused)
        {
            return;
        }

        if (ReferenceEquals(focused, this) || !IsAncestorOf(focused))
        {
            return;
        }

        for (var candidate = this; candidate is not null; candidate = candidate.Parent)
        {
            if (candidate.Focusable && candidate.IsReachable)
            {
                host.SetFocus(candidate);
                return;
            }
        }

        host.SetFocus(null);
    }

    /// <summary>Whether <paramref name="control"/> is somewhere below this one in the tree.</summary>
    private bool IsAncestorOf(Control control)
    {
        for (var current = control.Parent; current is not null; current = current.Parent)
        {
            if (ReferenceEquals(current, this))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The enabled state assigned to this control: <c>true</c>, <c>false</c>, or
    /// <see cref="PropertyValue.Inherited"/> to take the parent's answer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The property reports what was assigned, not what the tree resolves. Read
    /// <see cref="EffectiveEnabled"/> for that. The initial value is
    /// <see cref="PropertyValue.Inherited"/>, which is how a control that never assigns a value
    /// inherits one.
    /// </para>
    /// <para>
    /// <see cref="PropertyValue.Inherited"/> and an explicit <c>true</c> resolve identically; see
    /// <see cref="EffectiveEnabled"/>. The difference is only what this property reports, and it
    /// is the reason the inherit arm exists: code that saves and restores an enabled state can put
    /// back "nothing was assigned here" rather than pinning a literal.
    /// </para>
    /// <para>
    /// Assigning a value only records it; <see cref="UpdateEffectiveEnabled"/> is what notices
    /// that the answer for the subtree changed and fires <see cref="OnEnabledChanged"/> down it.
    /// A change that leaves the effective answer alone - between
    /// <see cref="PropertyValue.Inherited"/> and <c>true</c>, or a local assignment under an
    /// already-disabled ancestor - fires nothing.
    /// </para>
    /// </remarks>
    public Union<bool, InheritedValue> Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled.Equals(value))
            {
                return;
            }

            _enabled = value;

            // A union with no case is stored so the refusal comes from the getter, matching
            // ForeColor and the other inherited appearance properties.
            if (!value.IsUnspecified)
            {
                UpdateEffectiveEnabled();
            }
        }
    }

    /// <summary>
    /// Whether this control and every container above it are enabled: the local assignment -
    /// <c>true</c> when <see cref="Enabled"/> holds <see cref="PropertyValue.Inherited"/> - AND the
    /// parent's answer, with an unparented control treating the parent as enabled.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An explicit <c>true</c> does not override a disabled ancestor. Disabling a container
    /// disables everything inside it, and that holds however the child is assigned. This is why
    /// <see cref="PropertyValue.Inherited"/> and <c>true</c> resolve identically; the raw/effective
    /// split is about what was assigned, not about an override.
    /// </para>
    /// <para>
    /// The getter walks the parent chain rather than caching, exactly as the resolved getter it
    /// replaces did, so a subtree moved under a disabled container answers correctly the moment it
    /// is attached. <see cref="UpdateEffectiveEnabled"/> is what notices that the answer for a
    /// subtree changed and fires <see cref="OnEnabledChanged"/> down it.
    /// </para>
    /// <para>
    /// This walk is authoritative. The private field <c>_effectiveEnabled</c> only records the
    /// answer last announced to the handlers, so the two can disagree until the next update; a
    /// reader asking what the tree resolves must use this property, never the field.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// <see cref="Enabled"/> was assigned <c>default</c>, so it holds no case.
    /// </exception>
    public bool EffectiveEnabled
    {
        get
        {
            _enabled.ThrowIfUnspecified();

            bool local = !_enabled.TryGetValue<bool>(out var assigned) || assigned;
            return local && (Parent?.EffectiveEnabled ?? true);
        }
    }

    /// <summary>
    /// The inert state assigned to this control: <c>true</c>, <c>false</c>, or
    /// <see cref="PropertyValue.Inherited"/> to take the parent's answer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An inert control is transparent to interaction and nothing more: it paints exactly as it
    /// would, it is laid out and measured as usual, and it still takes part in the render walk. What
    /// it does not do is take part in input or in anything that reaches a control through the
    /// pointer - it is not hit tested, it cannot take the focus, the hover chain steps over it, and
    /// the routed passes stop at it, so it and its subtree receive no routed event at all.
    /// </para>
    /// <para>
    /// This is the state for a control that mirrors something else rather than waiting to be
    /// used: a preview, an overlay's own decoration, a read-only projection of the tree. A disabled
    /// control is a different statement - it says "this cannot act", and painting itself differently
    /// is how it says so - which is why <see cref="EffectiveInert"/> implies nothing about
    /// <see cref="EffectiveEnabled"/>, while a disabled control is always inert too.
    /// </para>
    /// <para>
    /// The property reports what was assigned, not what the tree resolves. Read
    /// <see cref="EffectiveInert"/> for that. The initial value is
    /// <see cref="PropertyValue.Inherited"/>, so a control is inert exactly when it or a container
    /// above it was made inert.
    /// </para>
    /// </remarks>
    public Union<bool, InheritedValue> Inert
    {
        get => _inert;
        set
        {
            if (_inert == value)
            {
                return;
            }

            _inert = value;

            // A union with no case is stored so the refusal comes from the getter, matching the
            // other inherited properties.
            if (!value.IsUnspecified)
            {
                UpdateEffectiveInert();
            }
        }
    }

    /// <summary>
    /// Whether nothing can reach this control: it or a container above it is <see cref="Inert"/>,
    /// or it is <see cref="EffectiveEnabled">not effectively enabled</see>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The implication runs one way. Disabling a control makes it inert, because a control that
    /// cannot act is not something the pointer or the keyboard should be offered; making a control
    /// inert leaves <see cref="EffectiveEnabled"/> alone, because it says nothing about what the
    /// control can do - only that nothing may ask it.
    /// </para>
    /// <para>
    /// This is the answer every interaction path asks: <see cref="HitTest"/>, <see cref="IsReachable"/>
    /// and so the focus and the Tab order, the hover chain, and the routed input passes, which stop
    /// at the first node that answers true. Inheritance is the same shape as
    /// <see cref="EffectiveEnabled"/>'s - a walk up the parent chain on every read, with
    /// <see cref="UpdateEffectiveInert"/> firing <see cref="AddInertChangedHandler"/> down the
    /// subtree when the answer changes - so a subtree moved under an inert container answers
    /// correctly the moment it is attached, without its own flag being touched.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// <see cref="Inert"/> or <see cref="Enabled"/> was assigned <c>default</c>, so it holds no case.
    /// </exception>
    public bool EffectiveInert
    {
        get
        {
            _inert.ThrowIfUnspecified();
            _enabled.ThrowIfUnspecified();

            bool local = _inert.TryGetValue<bool>(out var assigned) && assigned;
            return local || !EffectiveEnabled || (Parent?.EffectiveInert ?? false);
        }
    }

    /// <summary>When true, containers size the control to its <see cref="DesiredSize"/>.</summary>
    /// <remarks>
    /// Assigning it asks for a layout pass: whether the control is fitted to what it measures changed,
    /// which is a decision only the container above can carry out.
    /// </remarks>
    public bool AutoSize
    {
        get => _autoSize;
        set
        {
            if (_autoSize == value)
            {
                return;
            }

            _autoSize = value;
            Invalidate();
            RequestLayout();
        }
    }

    /// <summary>Size computed by the last call to <see cref="Measure"/>.</summary>
    public SKSize DesiredSize
    {
        get => _desiredSize;
        protected set => _desiredSize = value;
    }

    /// <summary>
    /// The smallest size <see cref="Measure"/> will report. Negative values are read as zero, and
    /// the default is empty, so there is no floor until one is assigned.
    /// </summary>
    /// <remarks>
    /// The value is normalized on the way in, so negative and zero are the same assignment. A
    /// normalized value equal to the current one is not a change and asks for nothing; any other
    /// changes what <see cref="Measure"/> answers, so assigning it repaints and asks for a layout
    /// pass. A NaN is not a value worth passing: it compares unequal to itself, so it would repaint
    /// and ask for a pass on every assignment.
    /// </remarks>
    public SKSize MinimumSize
    {
        get => _minimumSize;
        set
        {
            var normalized = new SKSize(MathF.Max(0f, value.Width), MathF.Max(0f, value.Height));
            if (_minimumSize.Equals(normalized))
            {
                return;
            }

            _minimumSize = normalized;
            Invalidate();
            RequestLayout();
        }
    }

    /// <summary>
    /// The largest size <see cref="Measure"/> will report. A width or height of zero or less means
    /// "no limit" rather than zero, which is why the default is an unlimited size.
    /// </summary>
    /// <remarks>
    /// The value is normalized on the way in, so a width of zero or less is "unlimited" and assigning
    /// 0 after 100 is 100 to unlimited - a change, not a repeat. The comparison is against the
    /// normalized value, so -1 over 0 is not a change either. A value that differs changes what
    /// <see cref="Measure"/> answers, so assigning it repaints and asks for a layout pass. A NaN is
    /// not a value worth passing: it compares unequal to itself, so it would repaint and ask for a
    /// pass on every assignment.
    /// </remarks>
    public SKSize MaximumSize
    {
        get => _maximumSize;
        set
        {
            var normalized = new SKSize(
                value.Width <= 0f ? float.PositiveInfinity : value.Width,
                value.Height <= 0f ? float.PositiveInfinity : value.Height);

            if (_maximumSize.Equals(normalized))
            {
                return;
            }

            _maximumSize = normalized;
            Invalidate();
            RequestLayout();
        }
    }

    /// <summary>
    /// Which edge of its container the control is docked to. <see cref="DockStyle.None"/> - the
    /// default - leaves the control to the container's ordinary arrangement, and
    /// <see cref="DockStyle.Fill"/> makes it take whatever room is left over. Only containers that
    /// implement docking read it; controls that lay their children out some other way ignore it.
    /// </summary>
    public DockStyle Dock { get; set; }

    /// <summary>
    /// How an <see cref="StackPanel"/> places this control across the axis it does not stack
    /// along. Defaults to <see cref="Alignment.Stretch"/>, so a child spans the panel unless it
    /// asks for its own size.
    /// </summary>
    /// <remarks>
    /// Only the stack panel reads it. The other containers size their children themselves - a
    /// docked child fills its edge, a table cell fills its cell - so the value is ignored there
    /// rather than being a second opinion on a decision that has already been made.
    /// </remarks>
    public Alignment HorizontalAlignment { get; set; }

    /// <inheritdoc cref="HorizontalAlignment"/>
    public Alignment VerticalAlignment { get; set; }

    /// <summary>
    /// The cursor assigned to this control: a <see cref="Cursor"/>, or
    /// <see cref="PropertyValue.Inherited"/> to take the nearest ancestor's.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The property reports what was assigned, not what the control shows. Read
    /// <see cref="EffectiveCursor"/> for the cursor that resolves through the parent chain, and
    /// <see cref="GetCursorAt"/> for the one a point inside the control asks for.
    /// </para>
    /// <para>
    /// A cursor assigned to a container answers for everything inside it, the way its background
    /// does: a panel that is dragged as a whole says <see cref="Cursor.SizeAll"/> once instead of
    /// each of its children repeating it. Assigning <see cref="Cursor.Default"/> is an ordinary
    /// assignment and stops the walk there, so a child can opt out of an ancestor's hand pointer.
    /// </para>
    /// </remarks>
    public Union<Cursor, InheritedValue> Cursor
    {
        get => _cursor;
        set
        {
            if (_cursor.Equals(value))
            {
                return;
            }

            _cursor = value;

            // The pointer is not moving, so nothing will ask again on its own: a control that
            // changes what it shows under a still pointer has to say so.
            Host?.RefreshCursor();
        }
    }

    /// <summary>
    /// The cursor this control actually shows: its own assignment, else the nearest ancestor's, else
    /// the arrow.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The walk runs on demand rather than being cached like the inherited colours, because what a
    /// control shows depends on where the pointer is as well as on the tree: a label answers
    /// differently over a link and over the text beside it. Nothing has to run down the tree when an
    /// ancestor assigns one - the next pointer move reads it - and nothing can go stale when one
    /// clears it.
    /// </para>
    /// <para>
    /// <b>The root of a control tree acts as an assignment of <see cref="Cursor.Default"/>.</b> A
    /// control with no parent has nothing above it to ask, so a tree that names no cursor anywhere -
    /// the ordinary case - ends the walk at the arrow rather than leaving the question open. That is
    /// what the top of the walk is, not a class default: unlike a font or a colour, there is no
    /// per-type cursor to fall back to, because the type that would want one assigns it in its own
    /// constructor and that assignment answers for it.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// <see cref="Cursor"/> was assigned <c>default</c> somewhere in the chain, so it holds no case.
    /// </exception>
    public Cursor EffectiveCursor
    {
        get
        {
            for (var control = this; control is not null; control = control._parent)
            {
                control._cursor.ThrowIfUnspecified();

                if (control._cursor.TryGetValue<Cursor>(out var cursor))
                {
                    return cursor;
                }
            }

            // The root acts as an assignment of the arrow: a tree that names no cursor anywhere ends
            // here, and this is that end rather than a class default.
            return Kolvir.Cursor.Default;
        }
    }

    /// <summary>
    /// Returns the cursor to show while the pointer is at <paramref name="pointInLocal"/>
    /// (a point in this control's coordinate space, the same space as
    /// <see cref="MouseEventArgs.Location"/>). Controls with sub-elements - such as the
    /// links inside an <see cref="RichLabel"/> - override this to vary the cursor, and answer with
    /// <see cref="EffectiveCursor"/> everywhere they have nothing of their own to show.
    /// </summary>
    public virtual Cursor GetCursorAt(SKPoint pointInLocal) => EffectiveCursor;

    /// <summary>True when the control participates in Tab navigation. Defaults to false.</summary>
    /// <remarks>
    /// A control is a tab stop only when this and <see cref="Focusable"/> are both true; see
    /// <see cref="TabIndex"/> for the order the stops are visited in.
    /// </remarks>
    public bool TabStop { get; set; }

    /// <summary>True when the control may hold keyboard focus. Defaults to true.</summary>
    /// <remarks>
    /// A control that sets this to false is still an ordinary mouse target - it takes clicks,
    /// drags and wheel turns, and it can capture the mouse - it simply never becomes the focused
    /// control: pressing it does not focus it, <see cref="Focus"/> does nothing, and Tab skips it.
    /// That is what the scrollbars an <see cref="Panel"/> creates for itself need, because the
    /// focus belongs to whatever the user is actually working in and a scrollbar must not take it
    /// away. A standalone <see cref="ScrollBar"/> leaves this alone so it can be driven from
    /// the keyboard like any other slider.
    /// </remarks>
    public bool Focusable
    {
        get => _focusable;
        set
        {
            if (_focusable == value)
            {
                return;
            }

            _focusable = value;
            if (!value && IsFocused)
            {
                Host?.SetFocus(null);
            }
        }
    }

    /// <summary>
    /// Where this control sits in the Tab order of its container. Lower values come first; the
    /// default, 0, leaves every control in the order it was added.
    /// </summary>
    /// <remarks>
    /// The index orders a control against its siblings only, the way WinForms nests tab order: each
    /// container sorts its own children by this value, so a control inside a nested panel does not
    /// sort against controls outside it. A container that is itself a <see cref="TabStop"/> takes
    /// its own place among its siblings and its children are visited straight after it, which is
    /// what makes a focusable container - a split container, say - one step in the order rather
    /// than something its children are interleaved with. Controls with equal indices keep the order
    /// they were added in, so the walk is deterministic.
    /// </remarks>
    public int TabIndex { get; set; }

    /// <summary>
    /// True while this control holds the keyboard focus. Maintained by the <see cref="UiHost"/>
    /// that gives and takes the focus; there is no setter, because the host is the one authority.
    /// </summary>
    public bool IsFocused { get; private set; }

    /// <summary>
    /// True while the pointer is over this control, as last decided by the host's hit testing. A
    /// control that sets <see cref="HoverIncludesChildren"/> also counts a pointer over any of its
    /// descendants.
    /// </summary>
    /// <remarks>Maintained by the host along with the enter and leave events.</remarks>
    public bool IsMouseOver { get; private set; }

    /// <summary>
    /// Whether a pointer over a descendant of this control counts as a pointer over this control.
    /// </summary>
    /// <remarks>
    /// <para>
    /// False by default, which is the platform's own rule: the deepest enabled control under the
    /// pointer is the one that is hovered, so moving onto a label inside a card leaves the card.
    /// That is right for a control whose hover only means "the pointer is on me".
    /// </para>
    /// <para>
    /// A container that paints itself by hover - a card whose border takes the accent colour while
    /// the pointer is anywhere in it - wants the other meaning, and says so. The host then raises
    /// <see cref="OnMouseEnter"/> and <see cref="OnMouseLeave"/> on the container too, so
    /// <see cref="IsMouseOver"/> and <see cref="State"/> follow the whole of it.
    /// </para>
    /// </remarks>
    public bool HoverIncludesChildren { get; set; }

    /// <summary>True while a mouse button is held down on the control.</summary>
    public bool IsPressed { get; internal set; }

    /// <summary>
    /// True when the control takes part in pointer-driven selections: pressing on it and
    /// dragging selects it, and it contributes its text to the clipboard. Controls opt in, so
    /// the default is false.
    /// </summary>
    public bool Selectable
    {
        get => _selectable;
        set
        {
            if (_selectable == value)
            {
                return;
            }

            _selectable = value;
            if (!value)
            {
                Host?.Selection.Refresh();
            }

            Invalidate();
        }
    }

    /// <summary>
    /// How the control takes part in a selection. Only meaningful when <see cref="Selectable"/> is
    /// true; the default, <see cref="SelectionStyle.Whole"/>, selects the control as a unit and
    /// joins it inline with neighbouring controls.
    /// </summary>
    /// <remarks>
    /// The values are flags: combine <see cref="SelectionStyle.Partial"/> with
    /// <see cref="SelectionStyle.Block"/> to make a partially selectable control separate its
    /// copied text with the selection separator. Without <see cref="SelectionStyle.Block"/> a
    /// control is <see cref="SelectionStyle.Inline"/> and adds no separator of its own.
    /// </remarks>
    public SelectionStyle SelectionStyle
    {
        get => _selectionStyle;
        set
        {
            if (_selectionStyle == value)
            {
                return;
            }

            _selectionStyle = value;
            Host?.Selection.Refresh();
            Invalidate();
        }
    }

    /// <summary>True when the control selects its content partially rather than as a whole.</summary>
    internal bool IsPartialSelection => (_selectionStyle & SelectionStyle.Partial) != 0;

    /// <summary>
    /// True when the control separates its copied text from adjacent selected controls with the
    /// selection separator.
    /// </summary>
    internal bool IsBlockSelection => (_selectionStyle & SelectionStyle.Block) != 0;

    /// <summary>
    /// Number of selectable units in the control: 0 when it is not selectable, 1 for a whole
    /// control and the content length for a partial one.
    /// </summary>
    public virtual int SelectionUnitCount => !_selectable
        ? 0
        : IsPartialSelection ? Text.Length : 1;

    /// <summary>The slice of this control covered by the host's selection, or an empty range.</summary>
    public SelectionRange SelectionRange => Host?.Selection.RangeOf(this) ?? default;

    /// <summary>True when at least part of the control is selected.</summary>
    public bool IsSelected => !SelectionRange.IsEmpty;

    /// <summary>
    /// Maps a point in this control's coordinate space to the nearest selection offset, in the
    /// range 0..<see cref="SelectionUnitCount"/>. A whole control returns the middle of its single
    /// unit (0.5) for any point inside it. Controls with internal content override this.
    /// </summary>
    public virtual float GetSelectionOffset(SKPoint pointInLocal)
    {
        int units = SelectionUnitCount;
        if (units == 0)
        {
            return 0f;
        }

        if (!IsPartialSelection)
        {
            return 0.5f;
        }

        // Fallback for partial controls that do not map their own content: proportional.
        var content = ContentRect;
        if (content.Width <= 0f)
        {
            return 0f;
        }

        var ratio = (pointInLocal.X - content.Left) / content.Width;
        return Math.Clamp(ratio * units, 0f, units);
    }

    /// <summary>
    /// Adds the rectangles (in this control's coordinate space) that cover the given selection
    /// slice. Multi-line controls add one rectangle per line.
    /// </summary>
    public virtual void GetSelectionRects(int start, int length, List<SKRect> output)
    {
        ArgumentNullException.ThrowIfNull(output);

        if (length <= 0)
        {
            return;
        }

        if (!IsPartialSelection || (start <= 0 && length >= SelectionUnitCount))
        {
            output.Add(ClientRect);
        }
    }

    /// <summary>
    /// Adds a handler that chooses what this control contributes to the clipboard when a selection
    /// covering it is copied, without subclassing the control to override
    /// <see cref="GetSelectionText"/>.
    /// </summary>
    /// <param name="handler">The handler, which receives the control and the selection slice.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    /// <remarks>
    /// <para>
    /// The event data starts with the text the control would contribute on its own - its
    /// <see cref="Text"/>, sliced for <see cref="SelectionStyle"/> - so a handler can replace that
    /// answer or transform it. Assigning <see cref="SelectionTextEventArgs.Text"/> to
    /// <see cref="string.Empty"/> contributes nothing from this control.
    /// </para>
    /// <para>
    /// Handlers run in registration order, each seeing the text the previous one left. The event is
    /// raised by <see cref="GetSelectionText"/>; a subclass that overrides it without calling the
    /// base implementation bypasses these handlers, just as it bypasses the built-in answer.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    public IDisposable AddSelectionTextHandler(Action<object, SelectionTextEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _selectionText += handler;
        return new HandlerToken<Action<object, SelectionTextEventArgs>>(RemoveSelectionTextHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddSelectionTextHandler"/> added.</summary>
    /// <param name="handler">The handler to remove.</param>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    public void RemoveSelectionTextHandler(Action<object, SelectionTextEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _selectionText -= handler;
    }

    /// <summary>
    /// The text this control contributes to the clipboard for the given selection slice.
    /// </summary>
    /// <remarks>
    /// When no handler added with <see cref="AddSelectionTextHandler"/> is installed the answer is
    /// the control's <see cref="Text"/> - whole for <see cref="SelectionStyle.Whole"/>, or the
    /// requested slice for <see cref="SelectionStyle.Partial"/>. With a handler installed, the event
    /// data is seeded with that answer and the handler's <see cref="SelectionTextEventArgs.Text"/>
    /// is what this method returns, so a control with no <see cref="Text"/> of its own can still
    /// supply a copy string.
    /// </remarks>
    public virtual string GetSelectionText(int start, int length)
    {
        if (length <= 0)
        {
            return string.Empty;
        }

        var args = new SelectionTextEventArgs(start, length, DefaultSelectionText(start, length));
        OnSelectionText(args);
        return args.Text;
    }

    /// <summary>
    /// Raises the selection-text event, allowing a handler to choose what this control contributes
    /// to the clipboard.
    /// </summary>
    /// <param name="e">The event data carrying the selection slice and the text being chosen.</param>
    protected virtual void OnSelectionText(SelectionTextEventArgs e) => _selectionText?.Invoke(this, e);

    private string DefaultSelectionText(int start, int length)
    {
        var text = Text;
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        if (!IsPartialSelection)
        {
            return text;
        }

        start = Math.Clamp(start, 0, text.Length);
        length = Math.Clamp(length, 0, text.Length - start);
        return length <= 0 ? string.Empty : text.Substring(start, length);
    }

    /// <summary>
    /// The HTML this control contributes to the clipboard for the given selection slice, so that
    /// formatted text survives a copy into a rich target. Returning null - the default - means
    /// this control has nothing richer to say than <see cref="GetSelectionText"/> and the plain
    /// text is used instead, escaped.
    /// </summary>
    public virtual string? GetSelectionHtml(int start, int length) => null;

    /// <summary>
    /// Declares that this control is starting a selection of its own - a caret or an internal
    /// text selection, for example. Only one selection may exist at a time, so this clears the
    /// host's control-level selection and tells any other control to drop its internal selection
    /// before the caller proceeds.
    /// </summary>
    public void ClaimSelection() => Host?.ClaimSelection(this);

    /// <summary>
    /// Called when another control (or the host) takes over the selection, so this control can
    /// drop whatever selection state it keeps to itself. The host's selection is already cleared
    /// by the time this runs.
    /// </summary>
    protected virtual void OnSelectionCleared(EventArgs e)
    {
    }

    internal void RaiseSelectionCleared()
    {
        OnSelectionCleared(EventArgs.Empty);
        Invalidate();
    }

    /// <summary>
    /// The font assigned to this control: a <see cref="Font"/>, a <see cref="FontOverride"/> that
    /// changes part of the inherited font, or <see cref="PropertyValue.Inherited"/> to take the
    /// nearest ancestor's font instead.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The property reports what was assigned, not what the control draws with. Read
    /// <see cref="EffectiveFont"/> for the font that resolves through the parent chain and the
    /// class default. The initial value is <see cref="PropertyValue.Inherited"/>, which is how a
    /// control that never assigns a font inherits one.
    /// </para>
    /// <para>
    /// Assigning a font overrides it for this control and for every control under it, the way
    /// WinForms' <c>Font</c> does. The change resolves when text is measured or painted, not when
    /// the control is built, so a theme font can be changed - or a font assigned to a control in a
    /// live tree - without rebuilding anything, and a control created before the theme was
    /// configured still adopts it.
    /// </para>
    /// <para>
    /// An override names only the members it changes, so a control can keep the family it inherits
    /// and draw larger: <c>label.Font = InheritedFont.WithSize(14f)</c>. Overrides compose down the
    /// tree, so an override on a parent answers for its children's base, and
    /// <see cref="EffectiveFont"/> is where the composition happens. An override that names nothing
    /// resolves to the inherited font itself, which makes it the same in effect as
    /// <see cref="PropertyValue.Inherited"/> even though it is a different case.
    /// </para>
    /// <para>
    /// Assigning a font compares by value: a font - or an override - that describes the same thing
    /// is the same value, even if it is a different object, so re-rendering does not invalidate the
    /// subtree. What an application cannot do as a result is force a re-measure by assigning an
    /// equal font; registering or unregistering a family is the way to make text resolve differently.
    /// </para>
    /// <para>
    /// Nothing is owned: there is no disposable font, and a font assigned here may be a new object on
    /// every render. A <see cref="FontOverride"/> is a description rather than a font, and never
    /// measures or draws: it is composed into a complete <see cref="Font"/> when the control's
    /// effective font is read.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">A null <see cref="Font"/> or <see cref="FontOverride"/> was assigned.</exception>
    public Union<Font, FontOverride, InheritedValue> Font
    {
        get => _font;
        set
        {
            if (value.TryGetValue<Font>(out var font))
            {
                ArgumentNullException.ThrowIfNull(font);
            }
            else if (value.TryGetValue<FontOverride>(out var fontOverride))
            {
                ArgumentNullException.ThrowIfNull(fontOverride);
            }

            // One comparison for all three cases: the union compares by case and then by value, so
            // an equal-but-new font or override assigns nothing and invalidates nothing.
            if (_font.Equals(value))
            {
                return;
            }

            _font = value;

            // Text is the size of the font, so this is a layout invalidation, not only a repaint.
            InvalidateAppearanceTree();
            UpdateLayoutAfterAppearanceChange();
        }
    }

    /// <summary>
    /// How this control's block of text is trimmed at its outer edges, the CSS <c>text-box</c>
    /// shorthand. The default, <see cref="TextBoxSpec.Normal"/>, trims nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A font's line box runs from its ascender to its descender, and most fonts reserve room above
    /// the capitals that empty or Latin text never uses. Trimming takes that room out of the height
    /// a control asks for, so the spacing between controls can be the spacing a reader sees. Use
    /// <see cref="LineHeight"/> beside it to set the distance between baselines independently of the
    /// outer edges.
    /// </para>
    /// <para>
    /// <b>Honoured by <see cref="Label"/>, <see cref="Button"/> and its subclasses, and
    /// <see cref="ToggleControl"/> and its subclasses.</b> A control that draws its own text with the
    /// shared renderer and does not read this property is unaffected: <see cref="RichLabel"/> does
    /// not honour it yet, because a mixed-font label needs a per-run rule - the top edge would be the
    /// maximum across the first line's runs and the bottom edge the maximum across the last line's -
    /// rather than one font's metrics; and <see cref="Kolvir.TextBox"/> does not, because it is not
    /// auto-sized, so trimming would move its ink without changing its box, which is a separate
    /// decision. Menus, tooltips, list rows and every other control that draws text through
    /// <see cref="TextRenderer"/> keep the full line box.
    /// </para>
    /// <para>
    /// <b>Assigning <c>auto</c> is not the same as assigning <c>normal</c>.</b> <c>normal</c> - the
    /// default - trims nothing, while <c>auto</c> names a trimmed edge, which implies
    /// <c>trim-both</c>: <c>label.TextBoxSpec = "auto"</c> drops the leading below the block, and
    /// <c>label.TextBoxSpec = TextBoxSpec.Normal</c> puts the full line box back. A string that
    /// cannot be read becomes <see cref="TextBoxSpec.Normal"/> rather than throwing, because the
    /// strings come from a render that may be wrong.
    /// </para>
    /// <para>
    /// The value is not inherited: a child does not trim because its parent does. Assigning a value
    /// equal to the current one invalidates nothing, which is what a Virtual DOM render that rebuilds
    /// the same description every pass relies on. An assignment that changes the value invalidates
    /// the measure as well as the paint, because a trimmed box is a different height.
    /// </para>
    /// </remarks>
    public TextBoxSpec TextBoxSpec
    {
        get => _textBoxSpec;
        set
        {
            if (_textBoxSpec.Equals(value))
            {
                return;
            }

            _textBoxSpec = value;

            // A trimmed box is a different height, so this is a layout change and not only a repaint:
            // the control repaints, and asks for the pass that can give it the room the new box needs.
            Invalidate();
            RequestLayout();
        }
    }

    /// <summary>
    /// The distance between two baselines of this control's text, in logical pixels, or null - the
    /// default - for the font's own.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the step between baselines and never the outer edges of the block. Untrimmed, the
    /// outer edges come from the font's ascent, descent and leading regardless of this value;
    /// trimmed, from <see cref="TextBoxSpec"/>. That is a deliberate difference from CSS, where
    /// <c>line-height</c> is split as half-leading above and below the text: splitting it here would
    /// move the ink of every label already on screen, so the leading stays entirely below the
    /// baseline, which is where it was before this property existed.
    /// </para>
    /// <para>
    /// Honoured by the same controls as <see cref="TextBoxSpec"/> - <see cref="Label"/>, <see cref="Button"/>
    /// and <see cref="ToggleControl"/> with their subclasses - and ignored by the same ones.
    /// </para>
    /// </remarks>
    public float? LineHeight
    {
        get => _lineHeight;
        set
        {
            if (_lineHeight == value)
            {
                return;
            }

            _lineHeight = value;
            Invalidate();
        }
    }

    /// <summary>
    /// The distance between two baselines of this control's text: <see cref="LineHeight"/> when one is
    /// set, otherwise the effective font's own line height.
    /// </summary>
    /// <remarks>
    /// The step between lines, never the outer edges of the block. <see cref="Label"/> walks its
    /// selection rows with this, and the controls that report a baseline to a parent take the same
    /// number rather than reading the font themselves, so none of them can disagree with what
    /// <see cref="DrawText"/> paints.
    /// </remarks>
    protected float TextLineHeight => LineHeight ?? EffectiveFont.LineHeight;

    /// <summary>
    /// Measures text the way this control paints it, with this control's
    /// <see cref="TextBoxSpec"/> and <see cref="LineHeight"/>.
    /// </summary>
    /// <param name="text">The text to measure; null or empty measures zero.</param>
    /// <param name="maxWidth">The width available, which only matters when wrapping.</param>
    /// <param name="wrap">True to break lines that do not fit <paramref name="maxWidth"/>.</param>
    /// <returns>The size the same text occupies when <see cref="DrawText"/> paints it.</returns>
    /// <remarks>
    /// The pair exists so a control cannot measure with one trim and paint with another: the two
    /// properties are read in one place, which is the difference between a rule and a thing somebody
    /// remembered. A control that wants the box a plain renderer gives keeps calling
    /// <see cref="TextRenderer"/> directly, which is what every control that does not honour
    /// <see cref="TextBoxSpec"/> does.
    /// </remarks>
    protected SKSize MeasureText(string? text, float maxWidth, bool wrap) =>
        TextRenderer.Measure(text, EffectiveFont, maxWidth, wrap, TextBoxSpec, LineHeight);

    /// <summary>
    /// Paints text with this control's <see cref="TextBoxSpec"/> and <see cref="LineHeight"/>,
    /// aligned inside <paramref name="bounds"/>.
    /// </summary>
    /// <param name="canvas">The canvas to draw into.</param>
    /// <param name="text">The text to draw, which may contain CR, LF or CRLF line breaks.</param>
    /// <param name="color">The colour of the text.</param>
    /// <param name="bounds">The box the text is laid out and aligned in.</param>
    /// <param name="alignment">Where the text sits in the box.</param>
    /// <param name="wrap">True to break lines that do not fit the width of the box.</param>
    protected void DrawText(
        SKCanvas canvas,
        string? text,
        SKColor color,
        SKRect bounds,
        ContentAlignment alignment,
        bool wrap = false) =>
        TextRenderer.Draw(canvas, text, EffectiveFont, color, bounds, alignment, wrap, TextBoxSpec, LineHeight);

    /// <summary>
    /// The top of this control's text block inside <paramref name="bounds"/>, which is where
    /// <see cref="DrawText"/> starts from.
    /// </summary>
    /// <param name="bounds">The box the text is laid out and aligned in.</param>
    /// <param name="lineCount">How many lines the text laid out into.</param>
    /// <param name="alignment">Where the text sits in the box.</param>
    /// <returns>The top of the block, in the coordinates of <paramref name="bounds"/>.</returns>
    protected float GetTextTop(SKRect bounds, int lineCount, ContentAlignment alignment) =>
        TextRenderer.GetBlockTop(bounds, EffectiveFont, lineCount, alignment, TextBoxSpec, LineHeight);

    /// <summary>
    /// The baseline of this control's first line inside <paramref name="bounds"/>, which is where
    /// <see cref="DrawText"/> paints it.
    /// </summary>
    /// <param name="bounds">The box the text is laid out and aligned in.</param>
    /// <param name="lineCount">How many lines the text laid out into.</param>
    /// <param name="alignment">Where the text sits in the box.</param>
    /// <returns>The first line's baseline, in the coordinates of <paramref name="bounds"/>.</returns>
    protected float GetTextBaseline(SKRect bounds, int lineCount, ContentAlignment alignment) =>
        TextRenderer.GetBlockBaseline(bounds, EffectiveFont, lineCount, alignment, TextBoxSpec, LineHeight);

    /// <summary>
    /// The font this control actually draws with: its own assignment, else the nearest ancestor's,
    /// else <see cref="DefaultFont"/> - with an override composed onto whichever of those it
    /// inherits.
    /// </summary>
    /// <remarks>
    /// <para>
    /// What the parent chain contributes is cached: one walk up the chain the first time the font is
    /// needed, dropped when an ancestor assigns a font or the control changes parent. That keeps a
    /// glyph measurement to a field read plus one virtual call on the class default. The class
    /// default is read every time, so a theme font change needs no rebuild.
    /// </para>
    /// <para>
    /// An override answers for the control it is assigned to and, through this property, for
    /// everything under it: a child that assigns nothing inherits the composed font, and a child
    /// that assigns its own override composes onto it, so overrides apply in order down the tree.
    /// The composition is cached with the inherited font, and only when the base is that inherited
    /// font - an override whose base is the class default is composed when it is read, so a class
    /// that varies its default is still picked up immediately.
    /// </para>
    /// <para>
    /// What this returns is a complete <see cref="Font"/>, and
    /// <c>control.EffectiveFont.WithSize(...)</c> remains the way to derive from a font that is in
    /// hand - including with no parent to inherit from.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// <see cref="Font"/> was assigned <c>default</c>, so it holds no case.
    /// </exception>
    public Font EffectiveFont
    {
        get
        {
            _font.ThrowIfUnspecified();

            if (_font.TryGetValue<Font>(out var local))
            {
                return local;
            }

            ResolveInheritedAppearance();

            if (_overrideFont is { } composed)
            {
                return composed;
            }

            return _font.TryGetValue<FontOverride>(out var fontOverride)
                ? fontOverride.Compose(_inheritedFont ?? DefaultFont)
                : _inheritedFont ?? DefaultFont;
        }
    }

    /// <summary>
    /// The font a control of this class draws with when no font has been assigned to it and no
    /// ancestor sets one: the last step of the walk up the tree.
    /// </summary>
    /// <remarks>
    /// The theme supplies the roles, so this is what keeps today's look - a label is
    /// <see cref="Theme.DefaultFont"/>, a button is <see cref="Theme.EmphasizedFont"/> -
    /// without any control capturing a font at construction. It is read on every resolution, so a
    /// class is free to vary it (a compact mode, say) and a theme change is picked up immediately.
    /// </remarks>
    protected virtual Font DefaultFont => Theme.DefaultFont;

    /// <summary>
    /// The background assigned to this control: a literal <see cref="SKColor"/>, a palette
    /// <see cref="ThemeColor"/> role, or <see cref="PropertyValue.Inherited"/> to take the nearest
    /// ancestor's background.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The property reports what was assigned, not what the control paints with. Read
    /// <see cref="EffectiveBackColor"/> for the colour that resolves through the parent chain and
    /// <see cref="DefaultBackColor"/>. The initial value is <see cref="PropertyValue.Inherited"/>,
    /// which is how a control that never assigns one inherits its background.
    /// </para>
    /// <para>
    /// A colour assigned to a container answers for everything inside it, the way WinForms'
    /// <c>BackColor</c> does, and a palette role is resolved when it is read so a palette swap
    /// recolours a live tree with no rebuild. Assigning <see cref="SKColors.Transparent"/> paints
    /// nothing here and is inherited like any other colour, so descendants that resolve to it paint
    /// nothing too.
    /// </para>
    /// <para>
    /// The class default is the other half: <see cref="DefaultBackColor"/>, which is what a control
    /// with nothing assigned and no parent paints. A class default that is transparent short-circuits
    /// inheritance - a label keeps painting nothing wherever it sits, so it never gains a box of its
    /// own inside a filled panel.
    /// </para>
    /// </remarks>
    public Union<SKColor, ThemeColor, InheritedValue> BackColor
    {
        get => _backColor;
        set
        {
            if (_backColor.Equals(value))
            {
                return;
            }

            _backColor = value;
            InvalidateAppearanceTree();
        }
    }

    /// <summary>
    /// The colour this control's background actually resolves to: its own assignment, else the
    /// nearest ancestor's, else <see cref="DefaultBackColor"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A literal colour is returned as it is and a role is resolved through
    /// <see cref="Theme.ColorOf"/> on every read. <see cref="SKColors.Transparent"/> means nothing is
    /// painted. What the parent chain assigned is cached until
    /// <see cref="InvalidateAppearanceTree"/> drops it.
    /// </para>
    /// <para>
    /// A class default that is transparent is not inherited: the control paints nothing and the walk
    /// stops there, which is what keeps a label transparent over a filled panel. An assigned
    /// transparent, by contrast, is an ordinary colour and answers for descendants.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// <see cref="BackColor"/> was assigned <c>default</c>, so it holds no case.
    /// </exception>
    public SKColor EffectiveBackColor
    {
        get
        {
            _backColor.ThrowIfUnspecified();

            if (_backColor.TryGetValue<SKColor>(out var literal))
            {
                return literal;
            }

            if (_backColor.TryGetValue<ThemeColor>(out var role))
            {
                return Theme.ColorOf(role);
            }

            var own = DefaultBackColor;
            if (own.TryGetValue<SKColor>(out var ownColor) && ownColor.Alpha == 0)
            {
                return SKColors.Transparent;
            }

            ResolveInheritedAppearance();

            return _inheritedBackColor is { } inherited
                ? ResolveBackColor(inherited)
                : ResolveBackColor(own);
        }
    }

    /// <summary>
    /// The background a control of this class paints when nothing has been assigned to it and no
    /// ancestor sets one. The base control paints nothing; controls whose look is a filled surface -
    /// a field, a tab control, an expander - default to a theme role.
    /// </summary>
    /// <remarks>
    /// A theme role rather than a colour on purpose: the role is resolved when it is read, so a
    /// palette swap recolours every control that never overrode it. <see cref="SKColors.Transparent"/>
    /// - the base answer - means this class paints nothing, wherever it sits; that default is not
    /// inherited.
    /// </remarks>
    protected virtual Union<SKColor, ThemeColor> DefaultBackColor => SKColors.Transparent;

    /// <summary>Resolves a literal colour or a palette role, with transparent as the neutral fallback.</summary>
    private static SKColor ResolveBackColor(Union<SKColor, ThemeColor> value)
    {
        if (value.TryGetValue<SKColor>(out var literal))
        {
            return literal;
        }

        return value.TryGetValue<ThemeColor>(out var role) ? Theme.ColorOf(role) : SKColors.Transparent;
    }

    /// <summary>
    /// How opaque the control and everything inside it is: 0 is invisible, 1 is fully opaque.
    /// </summary>
    /// <remarks>
    /// Below 1 the control paints into a layer of its own, which is what makes the whole subtree
    /// fade as one: two children that overlap at half opacity do not darken where they meet, the
    /// way they would if each were faded on its own. The layer is an offscreen surface per paint,
    /// so leave this at 1 unless the control really is translucent. Unlike <see cref="EffectiveBackColor"/>,
    /// which only blends the control's own background, this fades its content and children too.
    /// </remarks>
    public float Opacity
    {
        get => _opacity;
        set
        {
            var opacity = float.IsNaN(value) ? 1f : Math.Clamp(value, 0f, 1f);
            if (MathF.Abs(opacity - _opacity) < 0.001f)
            {
                return;
            }

            _opacity = opacity;
            Invalidate();
        }
    }

    /// <summary>
    /// The filter painted over this control and everything inside it, or null for none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The control paints into a layer of its own and the filter runs when that layer is composited,
    /// so a blur takes the whole subtree as one picture and a child cannot escape it. It shares the
    /// layer <see cref="Opacity"/> uses, so assigning both costs one offscreen surface, not two.
    /// </para>
    /// <para>
    /// Whether the filter is free to repaint in small pieces is <see cref="ControlFilter.Margin"/>'s
    /// answer. A filter that changes pixels in place - a tint, a colour matrix - leaves the control
    /// repainting the same small areas as anything else. One that reaches past the pixels it is given
    /// repaints the whole control whenever anything inside it changes, because a layer built over
    /// only the damaged area has no real content around it for the blur to pull in.
    /// </para>
    /// <para>
    /// The control does not own the filter: disposing it while it is still assigned leaves a control
    /// that cannot paint.
    /// </para>
    /// </remarks>
    public ControlFilter? Filter
    {
        get => _filter;
        set
        {
            if (ReferenceEquals(value, _filter))
            {
                return;
            }

            _filter = value;
            Invalidate();
        }
    }

    /// <summary>Blurs what is behind the control, clipped to the control's own bounds.</summary>
    /// <remarks>
    /// <para>
    /// The control's own content - its text, its children, its border - is painted over the frost and
    /// is not blurred. A backdrop filter and <see cref="Filter"/> are different things that can be
    /// set on one control at the same time: this property blurs the surface the control is painted
    /// onto, while <see cref="Filter"/> filters the control and its subtree.
    /// </para>
    /// <para>
    /// <b>Use sparingly.</b> Assign one only where the design genuinely needs it, and keep the
    /// number of controls carrying one small on any one screen. A single frosted control is
    /// inexpensive; the cost is structural and compounds badly. A frosted control repaints its whole
    /// bounds whenever anything is repainted within reach of it - including damage outside its own
    /// bounds - so a screen full of them effectively disables partial repaint, and one over
    /// animating content costs its own area on every frame however small the damaged rectangle is.
    /// The layer is allocated for the control's own area rather than the part of it that is visible,
    /// so put the frost on the smallest control that can carry the look. The blur radius is not a
    /// cost lever: the cost is flat in radius.
    /// </para>
    /// <para>
    /// Assigning a filter equal to the current one does nothing - no repaint and no allocation - so
    /// a render pass that rebuilds the description every time costs nothing.
    /// </para>
    /// <para>
    /// <see cref="Opacity"/> on this control fades its own content and not the frost: the glass is
    /// drawn at full strength from the first frame. A control that fades itself in - a toast - shows
    /// the frost immediately and fades its message over it, so do not animate the opacity of a
    /// frosted control.
    /// </para>
    /// <para>
    /// The control must not be painted inside a layer, which means no ancestor may have an
    /// <see cref="Opacity"/> below one or a <see cref="Filter"/>. Inside a layer the filter samples
    /// that layer instead of the surface behind the control and renders as if it were not set. This
    /// is the rule CSS calls a backdrop root, and a debug build throws rather than drawing it wrong.
    /// </para>
    /// </remarks>
    public BackdropFilter? BackdropFilter
    {
        get => _backdropFilter;
        set
        {
            if (Equals(value, _backdropFilter))
            {
                return;
            }

            // Realized before the previous handle is released, so a throw from here leaves the
            // control exactly as it was rather than holding a description whose realization belongs
            // to the filter it replaced.
            var realized = value?.Realize();
            var previous = _backdrop;

            _backdropFilter = value;
            _backdrop = realized;

            // This control's own realization, not the description's: see BackdropFilterRealization.
            previous?.Dispose();

            // The host's list of frosted controls is a cache, and this control just joined or left
            // it. Assigning a filter at all also tells the host that frost is in use, so it stops
            // taking the path where it never looks.
            if (value is null)
            {
                Host?.InvalidateBackdropCache();
            }
            else
            {
                Host?.NoteBackdropAssigned();
            }

            // A frost cannot change any size, so the paint is invalidated without a measure.
            InvalidatePaint(ClientRect, invalidateChildren: true);
        }
    }

    /// <summary>
    /// What this control's <see cref="BackdropFilter"/> realized, or null when none is assigned. The
    /// render seam and the host's damage rule read this, so neither names a filter subclass.
    /// </summary>
    internal BackdropFilterRealization? RealizedBackdrop => _backdrop;

    /// <summary>
    /// Whether the control paints every pixel inside its own bounds, so that nothing behind it can
    /// show through and whatever it covers does not have to be repainted for its sake.
    /// </summary>
    /// <remarks>
    /// It is an observation about what the control paints, not a switch: it follows
    /// <see cref="EffectiveBackColor"/>, <see cref="Border"/>, <see cref="Opacity"/> and <see cref="Filter"/>,
    /// so a control whose background is transparent, whose border rounds its corners, which is faded
    /// or which is filtered is reported as not opaque without anything having to be told. A filter is
    /// in that list because even one that only recolours can leave a pixel translucent, and a blur
    /// certainly does. <see cref="BackdropFilter"/> deliberately is not: it changes what the control
    /// paints, not whether the control covers, so a frosted control with an opaque background still
    /// covers everything behind it. Override it when a control paints over its whole bounds by other
    /// means - an <see cref="Image"/> showing an opaque picture - or when it punches a hole in a
    /// background that is otherwise solid.
    /// </remarks>
    public virtual bool Opaque =>
        _filter is null && _opacity >= 1f && Border.IsRectangular && EffectiveBackColor.Alpha == 255;

    /// <summary>
    /// The text colour assigned to this control: a literal <see cref="SKColor"/>, a palette
    /// <see cref="ThemeColor"/> role, or <see cref="PropertyValue.Inherited"/> to take the nearest
    /// ancestor's colour.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The property reports what was assigned, not what the control draws with. Read
    /// <see cref="EffectiveForeColor"/> for the colour that resolves through the parent chain and
    /// <see cref="DefaultForeColor"/>. The initial value is <see cref="PropertyValue.Inherited"/>,
    /// which is how a control that never assigns a colour inherits one.
    /// </para>
    /// <para>
    /// A colour assigned to a container answers for the text of everything inside it, whether it is
    /// a literal or a role - this is the WinForms <c>ForeColor</c> behaviour. A role is resolved
    /// when it is read, so a palette swap recolours a live tree with no rebuild. A role assigned to
    /// a container inherits the same way a literal does; <see cref="DefaultForeColor"/> is where a
    /// control class says what its own text uses when nothing else answers, and that default is not
    /// inherited.
    /// </para>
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
            InvalidateAppearanceTree();
        }
    }

    /// <summary>
    /// The text colour this control actually draws with: its own assignment, else the nearest
    /// ancestor's, else <see cref="DefaultForeColor"/>.
    /// </summary>
    /// <remarks>
    /// A literal colour is returned as it is and a role is resolved through
    /// <see cref="Theme.ColorOf"/> on every read, so a palette swap is a repaint rather than a
    /// rebuild. What the parent chain assigned is cached until <see cref="InvalidateAppearanceTree"/>
    /// drops it. An unparented control that never assigns a colour gets the class default, which is
    /// the theme's foreground for the base control.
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

            ResolveInheritedAppearance();

            return _inheritedForeColor is { } inherited
                ? ResolveForeColor(inherited)
                : ResolveForeColor(DefaultForeColor);
        }
    }

    /// <summary>
    /// The text colour a control of this class uses when none has been assigned to it and no
    /// ancestor sets one: the last step of the walk up the tree.
    /// </summary>
    /// <remarks>
    /// A role rather than a colour on purpose, so a palette swap recolours every control that never
    /// overrode it. The base returns <see cref="ThemeColor.Foreground"/>; a group box returns
    /// <see cref="ThemeColor.MutedForeground"/> for its caption while its children keep the
    /// foreground. It is read on every resolution, so a class is free to vary it.
    /// </remarks>
    protected virtual Union<SKColor, ThemeColor> DefaultForeColor => ThemeColor.Foreground;

    /// <summary>Resolves a literal colour or a palette role, with the theme foreground as the fallback.</summary>
    private static SKColor ResolveForeColor(Union<SKColor, ThemeColor> value)
    {
        if (value.TryGetValue<SKColor>(out var literal))
        {
            return literal;
        }

        return value.TryGetValue<ThemeColor>(out var role) ? Theme.ColorOf(role) : Theme.Foreground;
    }

    /// <summary>
    /// Collects what the parent chain contributes to the three inherited properties in one walk,
    /// and caches it. Each property takes the nearest ancestor that assigns it, which is what makes
    /// an assignment on one control answer for everything under it.
    /// </summary>
    /// <remarks>
    /// The walk stops as soon as all three have an answer, and the result is reused until
    /// <see cref="InvalidateAppearanceTree"/> drops it, so measuring a glyph costs a field read
    /// rather than a trip to the root. What is cached is only what an ancestor assigned; class
    /// defaults and palette roles are resolved when they are read, so a theme change never leaves a
    /// stale answer here. The one composed value cached here is this control's own override when it
    /// composes onto an inherited font - the same value the walk caches - and it is dropped with it.
    /// </remarks>
    private void ResolveInheritedAppearance()
    {
        if (_inheritedResolved)
        {
            return;
        }

        Font? font = null;
        Union<SKColor, ThemeColor>? background = null;
        Union<SKColor, ThemeColor>? foreground = null;

        for (var ancestor = _parent; ancestor is not null; ancestor = ancestor._parent)
        {
            if (font is null)
            {
                if (ancestor._font.TryGetValue<Font>(out var ancestorFont))
                {
                    font = ancestorFont;
                }
                else if (ancestor._font.TryGetValue<FontOverride>(out _))
                {
                    // The ancestor's own override composes onto what it inherits; its effective font
                    // is therefore the complete description everything below it inherits, and the
                    // stack of overrides composes in order down the tree.
                    font = ancestor.EffectiveFont;
                }
            }

            // An assigned colour answers for descendants, transparent included; an unassigned one
            // does not. A class default that is transparent is not part of the walk at all.
            if (background is null && ancestor._backColor.TryGetValue<SKColor>(out var ancestorBackColor))
            {
                background = ancestorBackColor;
            }
            else if (background is null && ancestor._backColor.TryGetValue<ThemeColor>(out var ancestorBackRole))
            {
                background = ancestorBackRole;
            }

            if (foreground is null && ancestor._foreColor.TryGetValue<SKColor>(out var ancestorColor))
            {
                foreground = ancestorColor;
            }
            else if (foreground is null && ancestor._foreColor.TryGetValue<ThemeColor>(out var ancestorRole))
            {
                foreground = ancestorRole;
            }

            if (font is not null && background is not null && foreground is not null)
            {
                break;
            }
        }

        _inheritedFont = font;

        // Composed here rather than on every read, but only when the base is the inherited font:
        // that is exactly what the invalidation below drops, so the cache cannot outlive its base.
        _overrideFont = font is not null && _font.TryGetValue<FontOverride>(out var fontOverride)
            ? fontOverride.Compose(font)
            : null;

        _inheritedBackColor = background;
        _inheritedForeColor = foreground;
        _inheritedResolved = true;
    }

    /// <summary>
    /// Drops the cached inherited appearance of this control and everything under it, and repaints
    /// them. Called whenever a value that can answer for a descendant changes - one assigned here,
    /// or a new parent - so no descendant ever has to watch its ancestors.
    /// </summary>
    internal void InvalidateAppearanceTree()
    {
        _inheritedResolved = false;
        _inheritedFont = null;
        _overrideFont = null;
        _inheritedBackColor = null;
        _inheritedForeColor = null;

        OnAppearanceChanged();
        Invalidate();

        if (_controls is { Count: > 0 } children)
        {
            for (int i = 0; i < children.Count; i++)
            {
                children[i].InvalidateAppearanceTree();
            }
        }
    }

    /// <summary>
    /// Called when the effective appearance of this control may have changed: its own value was
    /// assigned or cleared, an ancestor's was, or it moved. A control that caches something derived
    /// from the effective font or colour - a measured row height, a set of derived fonts - drops it
    /// here rather than comparing on every read.
    /// </summary>
    protected virtual void OnAppearanceChanged()
    {
    }

    /// <summary>
    /// Says that something about this control's size may have changed, so the tree is laid out again
    /// before the next frame is painted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Every setter that can change what its control measures at has to call this.</b> There is no
    /// property-metadata system here - nothing like WPF's <c>AffectsMeasure</c> flag - so no property
    /// can be declared as one whose change invalidates a measurement; the setter is where the
    /// knowledge lives and the setter has to remember it. <see cref="Invalidate()"/> is not enough on
    /// its own: it drops this control's remembered measurement and repaints it, but it asks nothing
    /// above it to look at the control again. A whole-tree pass runs only when the host has one
    /// pending, so a label whose text grew keeps the bounds the last pass gave it and clips.
    /// </para>
    /// <para>
    /// The request is deferred rather than run here, and coalesced: <see cref="UiHost.RequestLayout()"/>
    /// marks the next frame as needing the pass, so a stream of changes between two paints costs one
    /// pass, for the tree that is actually drawn. Text is exactly that shape - a <see cref="TextBox"/>
    /// assigns one per keystroke.
    /// </para>
    /// <para>
    /// A tree with no host does nothing, and that is deliberate rather than a gap. Nothing is on
    /// screen, so there is no frame to be laid out for, and there is no pass to defer to that would
    /// not be a synchronous layout at a moment nothing asks for one. Attaching the tree lays it out -
    /// the window assigns <see cref="UiHost.Root"/>, which runs a pass before the first frame - so a
    /// request made in between is answered by the pass that arriving produces anyway.
    /// </para>
    /// </remarks>
    internal void RequestLayout()
    {
        var root = this;
        while (root._parent is { } parent)
        {
            root = parent;
        }

        root._host?.RequestLayout();
    }

    /// <summary>
    /// Re-runs layout from the top, because a font is the size of the text and a text-sized control
    /// has just changed its mind.
    /// </summary>
    internal void UpdateLayoutAfterAppearanceChange()
    {
        var root = this;
        while (root._parent is { } parent)
        {
            root = parent;
        }

        // In a window the host owns the root's own bounds; a detached tree is its own root.
        if (root._host is { } host)
        {
            host.PerformLayout();
        }

        root.PerformLayoutTree();
    }

    /// <summary>
    /// Lays this control out and then every control under it, whatever their bounds say.
    /// </summary>
    /// <remarks>
    /// A layout pass arranges a child and stops there unless the child's bounds changed, which is
    /// what keeps adding one control to a big tree cheap. A font that changed inside a box that did
    /// not move is exactly the case that rule misses: the text needs other room while the control
    /// still has the same bounds, so every container between it and the root is laid out again here.
    /// This runs when the appearance changes, not on every pass.
    /// </remarks>
    internal void PerformLayoutTree()
    {
        BeginLayoutEpoch();
        PerformLayout();

        if (_controls is { Count: > 0 } children)
        {
            for (int i = 0; i < children.Count; i++)
            {
                if (!DefersChild(children[i]))
                {
                    children[i].PerformLayoutTree();
                }
            }
        }
    }

    /// <summary>
    /// True for a child this control is deliberately leaving unmeasured and unarranged for now - the
    /// lazy-layout wrapper holds its child out of layout until the wrapper is first in view. The pass
    /// asks before walking into a child's own layout or resolving its length requests, so a deferred
    /// child keeps whatever state it has without being measured or laid out.
    /// </summary>
    /// <param name="child">The child about to be measured or arranged.</param>
    internal virtual bool DefersChild(Control child) => false;

    /// <summary>
    /// The frame drawn around this control, and the space it takes out of the control's content.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Never null: <see cref="Border.None"/> is the absence, and it is the initial value, so a control
    /// that assigns nothing draws nothing. Assigning <see cref="Border.None"/> is how an application
    /// takes away a frame a control class gave itself.
    /// </para>
    /// <para>
    /// <b>A control class declares its frame by assigning it in its constructor</b>, from a
    /// <c>private static readonly</c> field so every instance shares the one instance. A derived class
    /// that wants different chrome assigns in its own constructor, which runs after the base's and
    /// therefore wins.
    /// </para>
    /// <para>
    /// Assigning repaints, and lays out as well when the new border takes a different amount of room -
    /// which is what makes swapping one border for another across a state change free when their
    /// insets are the same, and correct when they are not.
    /// </para>
    /// </remarks>
    public Border Border
    {
        get => _border;
        set
        {
            if (ReferenceEquals(_border, value))
            {
                return;
            }

            var relayout = !_border.Insets(this).Equals(value.Insets(this));
            _border = value;
            Invalidate();

            if (relayout)
            {
                PerformLayout();
            }
        }
    }

    /// <summary>
    /// The transient conditions this control is in, as flags: enabled, hovered, focused and pressed,
    /// plus whatever <see cref="ControlState.Active"/> bit a control class adds for a state of its
    /// own.
    /// </summary>
    /// <remarks>
    /// It is what a <see cref="Kolvir.Border"/> reads to colour itself, and it is a value rather than a
    /// set of properties on <see cref="Control"/> so a border does not have to know which control it is
    /// painting: a combo box's open list and a split button's are the same bit. Override it to add
    /// <see cref="ControlState.Active"/> - and, if hover or press matters to the override, keep the
    /// base's bits by calling it.
    /// </remarks>
    public virtual ControlState State =>
        (EffectiveEnabled ? ControlState.None : ControlState.Disabled)
        | (IsFocused ? ControlState.Focused : ControlState.None)
        | (IsMouseOver ? ControlState.Hovered : ControlState.None)
        | (IsPressed ? ControlState.Pressed : ControlState.None);

    /// <summary>
    /// Computes the preferred size of the control for the given available space.
    /// The result includes the border's insets and the padding, and excludes <see cref="Margin"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The insets are added back along with the padding, so a border makes a control larger rather
    /// than shrinking the content inside it.
    /// </para>
    /// <para>
    /// <b>A control that has been given a size draws in that box and clips its content to it</b>, so
    /// the size it reports on that axis is that box rather than its content: an explicit
    /// <see cref="Width"/> or <see cref="Height"/> in pixels is the answer, whether it is larger than
    /// the content or smaller. <see cref="MinimumSize"/> and <see cref="MaximumSize"/> still clamp it
    /// last, so a floor or a ceiling beats an explicit size exactly as it always did.
    /// </para>
    /// <para>
    /// <c>auto</c> - and a percentage - is a request only the layout can answer: it produces no
    /// number of its own, so the content plus the chrome is what is reported, as it always was. A
    /// control that was given no size at all behaves the same way.
    /// </para>
    /// </remarks>
    public virtual SKSize Measure(SKSize availableSize)
    {
        // A pass asks the same question more than once: a table sizes its tracks twice, a row that an
        // autosize track and a parent both want is measured twice, and on a control that lays text out
        // every one of those is another layout of the same words. The answer cannot differ inside one
        // pass, because nothing has been arranged differently yet, so it is remembered for that pass
        // and dropped when the next one starts.
        if (_measureEpoch == LayoutEpoch &&
            _measureFontVersion == Theme.FontVersion &&
            (MeasureIgnoresHeight
                ? MathF.Abs(_measureAvailable.Width - availableSize.Width) < 0.01f
                : _measureAvailable.Equals(availableSize)))
        {
            DesiredSize = _measureResult;
            return _measureResult;
        }

        var chrome = Border.Insets(this) + Padding;
        var contentAvailable = new SKSize(
            MathF.Max(0f, availableSize.Width - chrome.Horizontal),
            MathF.Max(0f, availableSize.Height - chrome.Vertical));

        var content = MeasureContent(contentAvailable);
        var size = new SKSize(
            Clamp(Given(content.Width + chrome.Horizontal, _givenWidth), MinimumSize.Width, MaximumSize.Width),
            Clamp(Given(content.Height + chrome.Vertical, _givenHeight), MinimumSize.Height, MaximumSize.Height));

        DesiredSize = size;
        _measureEpoch = LayoutEpoch;
        _measureFontVersion = Theme.FontVersion;
        _measureAvailable = availableSize;
        _measureResult = size;
        return size;
    }

    /// <summary>
    /// What a measure answers with along one axis: the box this control was given in pixels, or the
    /// size its content came to when it was given no number.
    /// </summary>
    private static float Given(float content, ControlLength? given) =>
        given is { IsAbsolute: true } box ? box.Value : content;

    /// <summary>
    /// The pass whose measurements are being remembered, raised once per frame so a remembered size
    /// cannot outlive the layout that produced it.
    /// </summary>
    internal static int LayoutEpoch { get; private set; }

    /// <summary>Starts a new pass: every remembered measurement is dropped.</summary>
    internal static void BeginLayoutEpoch() => LayoutEpoch++;

    /// <summary>
    /// True when the length along the given axis is <c>auto</c> - or an invalid value, which behaves as
    /// one - so the control's content decides it and only a measurement can say how big it is.
    /// </summary>
    /// <param name="vertical">True to ask about the height, false about the width.</param>
    internal bool LengthIsMeasured(bool vertical) =>
        (vertical ? _heightRequest : _widthRequest)?.NeedsMeasure ?? false;
    /// <summary>Forgets the size this control measured at, so the next question is answered afresh.</summary>
    internal void InvalidateMeasure() => _measureEpoch = -1;

    /// <summary>
    /// True while this control is waiting to lay its own children out again at the next frame.
    /// </summary>
    /// <remarks>
    /// Only the host moves this, and only to keep the same control out of the queue twice: a drag
    /// asks on every pointer move and each of those would otherwise be one more entry to arrange.
    /// </remarks>
    internal bool ArrangeRequested { get; set; }

    /// <summary>
    /// The area this pass arranged its children in, when that is not the same as
    /// <see cref="ContentRect"/> - a scrolling panel arranges the viewport, which a scrollbar narrows.
    /// </summary>
    private SKRect? _resolveArea;

    /// <summary>Records the area the children of this container were arranged in this pass.</summary>
    /// <param name="area">The area, in this control's content coordinates.</param>
    /// <remarks>
    /// Lengths this container did not settle are resolved against the same area it arranged them in, so
    /// a percentage or an <c>auto</c> is answered on the width the child was actually given. It is
    /// cleared at the start of every pass, so a pass that arranges nothing falls back to
    /// <see cref="ContentRect"/> rather than reusing the last one's area.
    /// </remarks>
    protected void SetResolveArea(SKRect area) => _resolveArea = area;

    private int _measureEpoch = -1;
    private int _measureFontVersion = -1;

    // The part of this control its scroll ancestors can show, in the control's own coordinates, or
    // null when nothing above it clips it. A run that leaves a child unarranged because its slot is
    // off the viewport sets this on the child, so a run nested inside that child knows which of its
    // own children are worth placing: a list of sections inside one scroller is culled twice, once
    // for the section and once for the rows inside it.
    private SKRect? _visibleBand;

    /// <summary>
    /// Logically outside the viewport of a scrolling ancestor, so it arranges nothing.
    /// </summary>
    internal bool IsOutsideVisibleBand => _visibleBand is { Width: <= 0f } or { Height: <= 0f };

    /// <summary>The band a scrolling ancestor can show, in this control's coordinates, if any.</summary>
    internal SKRect? VisibleBand => _visibleBand;

    /// <summary>Records the band a scrolling ancestor can show, or null when nothing clips it.</summary>
    internal void SetVisibleBand(SKRect? band) => _visibleBand = band;
    private SKSize _measureAvailable;
    private SKSize _measureResult;

    /// <summary>
    /// Measures the content area (padding already removed). Override in derived controls.
    /// </summary>
    protected virtual SKSize MeasureContent(SKSize availableSize) => SKSize.Empty;

    /// <summary>
    /// True when what this control measures does not depend on the height it is offered, only on the
    /// width.
    /// </summary>
    /// <remarks>
    /// A container that wraps and breaks its content is like this: text needs as many lines as the width
    /// allows and the height it was offered changes nothing. Saying so lets a pass answer the same width
    /// once however many heights it is asked with - and a pass asks a lot, because the table a row lives
    /// in measures its tracks twice and arranges once.
    /// </remarks>
    protected virtual bool MeasureIgnoresHeight => false;

    /// <summary>
    /// True when this control wraps its content to whatever width it is given, so its height depends
    /// on that width and it has to be arranged at the width it was measured at.
    /// </summary>
    /// <remarks>
    /// A container that offers a child a cell measures it at the cell's width and then decides how
    /// much of that width the child occupies. For a control that does not wrap, the second step is
    /// a choice about the box; for one that does, drawing the box narrower than it was measured at
    /// wraps the content again and the height it reported was computed for a different width -
    /// usually too short, cutting off the last line.
    /// </remarks>
    internal virtual bool WrapsToItsWidth => false;

    /// <summary>
    /// Answers where this control's first text baseline would sit if it were arranged at
    /// <paramref name="size"/>, measured from the top of its border, so that a container can line
    /// several controls up along their text.
    /// </summary>
    /// <param name="size">The size this control is about to be arranged at.</param>
    /// <param name="baseline">
    /// The distance from the control's top edge to the baseline of its first line of text. Zero when
    /// the control declares no baseline.
    /// </param>
    /// <returns>
    /// True when the control has a text baseline at that size; false when it has none, which is the
    /// default because a control that draws no text has nothing to line up.
    /// </returns>
    /// <remarks>
    /// <para>
    /// This is a question about a size rather than about the control's current bounds: a container
    /// asks before it arranges anything, so the answer has to be about the rectangle the control is
    /// going to get. It is what lets a stretched or centred control answer correctly - the same
    /// control at another height has its text somewhere else - instead of reporting a fixed number.
    /// </para>
    /// <para>
    /// The answer is in the control's own coordinates and excludes <see cref="Margin"/>: the
    /// container adds the margin itself when it positions the control. An override must agree with
    /// where the control actually paints the text, which is why a control that lays text out through
    /// <see cref="TextRenderer"/> should ask <see cref="TextRenderer.GetBlockBaseline"/>.
    /// </para>
    /// <para>
    /// Only a baseline that is real is declared. Empty text answers false rather than zero, so a
    /// blank label does not drag a row around; a control with several lines answers for its first.
    /// A container that forms one baseline row of its own - a horizontal <c>StackPanel</c> with
    /// baseline alignment on - declares the line it puts that row on instead, so a row shown inside
    /// a row lines up with the siblings beside it; asking it plans its run at <paramref name="size"/>
    /// without arranging anything.
    /// </para>
    /// </remarks>
    internal virtual bool TryGetBaseline(SKSize size, out float baseline)
    {
        baseline = 0f;
        return false;
    }

    /// <summary>Arranges this control's children, unless layout is suspended.</summary>
    /// <remarks>
    /// Suspending is what makes adding many children at once affordable: every child added lays its
    /// parent out again and asks for a repaint, so filling a panel one control at a time costs a
    /// pass over a growing child list and a walk up the parent chain each time.
    /// <see cref="SuspendLayout"/> folds those into the one pass and the one repaint that
    /// <see cref="ResumeLayout()"/> does at the end.
    /// <para>
    /// A control with no width or no height does not arrange anything: it is clipped to a rectangle
    /// that cannot show it or its children, and the pass that a container's arrangement runs once it
    /// has been given a rectangle is the one that matters. The request is left standing, so that
    /// pass happens.
    /// </para>
    /// </remarks>
    public void PerformLayout()
    {
        if (_layoutSuspends > 0)
        {
            _layoutPending = true;
            return;
        }

        RunLayout();
    }

    /// <summary>
    /// Runs one layout pass, collecting the repaints it causes and invalidating their union at the
    /// end of it.
    /// </summary>
    /// <remarks>
    /// Arranging a child moves it, and a child that moves asks for the area it left to be
    /// repainted, so a pass over many children would otherwise walk up the parent chain once per
    /// child - which is what made a scrolling container with a large content extent slow to scroll.
    /// No frame can be painted while the pass is running anyway, so the requests are collected into
    /// <see cref="_layoutDamage"/> and sent once, for the union, when the pass ends. A control whose
    /// bounds did not change makes no request at all, so a pass that moves nothing invalidates
    /// nothing.
    /// </remarks>
    private void RunLayout()
    {
        // A control with no area has nothing to arrange, and it cannot make itself visible by
        // arranging: it is clipped to a rectangle with no width or no height, so neither it nor
        // anything below it can be seen. Everything a pass decided here would be discarded by the
        // pass that runs when a container gives this control a real rectangle (Bounds' setter asks
        // for one), so the pass is skipped and the request left standing for that pass.
        //
        // This is what a subtree built before it is attached looks like: the reconciler creates a
        // whole tree with no bounds, and every container in it would otherwise arrange its children
        // against an empty rectangle - measuring nothing, placing everything at zero, and damaging
        // areas that are not on screen. In a user list of a few thousand rows that was the larger
        // half of the cost of building the tree.
        if (_bounds.Width <= 0f || _bounds.Height <= 0f || IsOutsideVisibleBand)
        {
            _layoutPending = true;
            return;
        }

        _layoutPasses++;
        try
        {
            // A pass that arranges nothing resolves against the content area, not the last pass's.
            _resolveArea = null;

            OnLayout();

            // The container has had its say about where its children go; what is left is the ones
            // that asked for a share of it - a percentage, or auto. A docked child was decided by
            // the container's own arrangement, which wins, the way an explicit width already did.
            ResolveRequests();
        }
        finally
        {
            _layoutPasses--;

            if (_layoutPasses == 0 && _layoutDamage is { } damage)
            {
                _layoutDamage = null;

                if (damage.Width > 0 && damage.Height > 0)
                {
                    InvalidatePaint(
                        new SKRect(damage.Left, damage.Top, damage.Right, damage.Bottom),
                        invalidateChildren: true);
                }
            }
        }
    }

    /// <summary>
    /// Answers the percentage and <c>auto</c> requests of this control's children against its
    /// content area.
    /// </summary>
    private void ResolveRequests()
    {
        if (_controls is not { Count: > 0 } children)
        {
            return;
        }

        // The area the container arranged its children in, which is not always its content area: a
        // panel that scrolls arranges the viewport, which the scrollbar makes narrower. Resolving
        // against the wider content area instead measures a wrapping child at a width it does not
        // have, so it reports fewer lines than it draws and its height comes out short.
        var content = _resolveArea ?? ContentRect;

        for (int i = 0; i < children.Count; i++)
        {
            var child = children[i];

            if (!child.Visible || child.Dock != DockStyle.None || DefersChild(child))
            {
                continue;
            }

            // A request that changes the child's bounds already damages its old and new areas in
            // ApplyBounds. Invalidating this whole container for every pass that resolved anything
            // was what made a pass with no movement damage the container anyway.
            child.ResolveRequest(content);
        }
    }

    /// <summary>
    /// Resolves this control's own requests against the parent's content area, if it has any.
    /// </summary>
    /// <param name="parentContent">The parent's content area, in the parent's coordinates.</param>
    /// <returns>True when the bounds changed.</returns>
    private bool ResolveRequest(SKRect parentContent)
    {
        if (_leftRequest is null && _topRequest is null && _widthRequest is null && _heightRequest is null)
        {
            return false;
        }

        // Only asked for when something actually needs it: measuring is the expensive half of a
        // layout pass, and only an auto length is answered by it. A pixel value or a percentage is
        // settled by the parent alone, and a control that lays text out pays for a measurement with
        // a full text layout, so asking for one it does not use is the difference between a resize
        // that keeps up and one that does not.
        var measured = false;
        var desired = SKSize.Empty;

        float Measured(bool width)
        {
            if (!measured)
            {
                desired = Measure(new SKSize(parentContent.Width, parentContent.Height));
                measured = true;
            }

            return width ? desired.Width : desired.Height;
        }

        var bounds = _bounds;

        var left = _leftRequest is { } leftRequest
            ? ResolveOffset(leftRequest, parentContent.Left, parentContent.Width)
            : bounds.Left;

        var top = _topRequest is { } topRequest
            ? ResolveOffset(topRequest, parentContent.Top, parentContent.Height)
            : bounds.Top;

        var width = _widthRequest is { } widthRequest
            ? MathF.Max(0f, widthRequest.Resolve(
                parentContent.Width,
                widthRequest.NeedsMeasure ? Measured(width: true) : 0f))
            : bounds.Width;

        var height = _heightRequest is { } heightRequest
            ? MathF.Max(0f, heightRequest.Resolve(
                parentContent.Height,
                heightRequest.NeedsMeasure ? Measured(width: false) : 0f))
            : bounds.Height;

        ApplyBounds(new SKRect(left, top, left + width, top + height));
        return true;
    }

    /// <summary>What <c>auto</c> means for a distance: the start of the parent's content area.</summary>
    private static float ResolveOffset(ControlLength request, float origin, float basis) =>
        request.Kind == ControlLengthKind.Percent
            ? origin + (basis * request.Value / 100f)
            : origin;

    /// <summary>Arranges this control's children. Containers override this.</summary>
    protected virtual void OnLayout()
    {
    }

    /// <summary>Defers layout and repainting until <see cref="ResumeLayout()"/>, nesting with every call.</summary>
    /// <remarks>
    /// Both are deferred because a batch that adds or removes many children asks for both per
    /// child, and neither can take effect before the batch ends. What the batch asked for is
    /// dropped or done once, when the outermost <see cref="ResumeLayout()"/> runs.
    /// </remarks>
    public void SuspendLayout() => _layoutSuspends++;

    /// <summary>Ends a <see cref="SuspendLayout"/> and lays the control out if anything asked it to.</summary>
    public void ResumeLayout() => ResumeLayout(true);

    /// <summary>Ends a <see cref="SuspendLayout"/>.</summary>
    /// <param name="performLayout">
    /// False to drop the layout that was deferred, which is what a caller that is about to arrange
    /// the control itself wants.
    /// </param>
    public void ResumeLayout(bool performLayout)
    {
        if (_layoutSuspends == 0)
        {
            throw new InvalidOperationException("ResumeLayout was called without a matching SuspendLayout.");
        }

        _layoutSuspends--;

        if (_layoutSuspends > 0)
        {
            return;
        }

        bool pending = _layoutPending;
        _layoutPending = false;

        if (performLayout && pending)
        {
            RunLayout();
        }

        // The repaints the batch deferred happen after the layout, because arranging the children
        // is what decides where they are.
        if (_invalidateDeferred)
        {
            _invalidateDeferred = false;
            Invalidate();
        }
    }

    /// <summary>
    /// True for an invisible layer that still takes presses but must not take the pointer's hover
    /// away from what it covers. The catcher behind an open popup is one: it has to see the press
    /// that dismisses the popup, while the control underneath keeps tracking the pointer.
    /// </summary>
    internal virtual bool PassesHoverThrough => false;

    /// <summary>
    /// True for a modal layer that holds a press against a popup above it as well.
    /// </summary>
    /// <remarks>
    /// A key reaches a modal through the window's input sinks, but a press cannot: the sink chain
    /// carries keys and typed text and nothing else. So the host asks the owner's own tree at its
    /// capture tier - is a modal layer covering this point - and a press that a popup would
    /// otherwise receive stops there instead (**D25**). <see cref="Overlay"/> is the base case;
    /// the virtual is what lets another modal layer claim the same position without the host having
    /// to know its type.
    /// </remarks>
    internal virtual bool HoldsPressesAgainstPopups => false;

    /// <summary>Returns the deepest visible, reachable control containing the point.</summary>
    /// <remarks>
    /// A control that is <see cref="EffectiveInert"/> answers null for itself and for everything
    /// inside it, so the pointer reaches whatever is behind it rather than stopping on a control
    /// that paints but cannot be used. That is what makes an inert overlay - a busy indicator, a
    /// preview pane - transparent to the mouse without being hidden.
    /// </remarks>
    /// <param name="pointInParent">Point expressed in the parent's coordinate space.</param>
    public virtual Control? HitTest(SKPoint pointInParent)
    {
        if (!Visible || EffectiveInert)
        {
            return null;
        }

        var local = new SKPoint(pointInParent.X - _bounds.Left, pointInParent.Y - _bounds.Top);
        if (!Geometry.Contains(ClientRect, local))
        {
            return null;
        }

        return HitTestChildren(local) ?? this;
    }

    /// <summary>
    /// Returns the child containing a point, given in this control's client coordinates, or null
    /// when no child does. Children are tested in reverse z-order.
    /// </summary>
    /// <remarks>
    /// A container whose children are laid out in a known order can override this to find the one
    /// candidate instead of walking all of them, which is what makes a container with a very large
    /// number of children cheap to hit test.
    /// </remarks>
    protected virtual Control? HitTestChildren(SKPoint local)
    {
        if (_controls is null)
        {
            return null;
        }

        for (int i = _controls.Count - 1; i >= 0; i--)
        {
            var child = _controls[i];
            var offset = GetChildOffset(child);
            var childPoint = offset.X == 0f && offset.Y == 0f
                ? local
                : new SKPoint(local.X - offset.X, local.Y - offset.Y);

            var hit = child.HitTest(childPoint);
            if (hit is not null)
            {
                return hit;
            }
        }

        return null;
    }

    /// <summary>Paints the control and, for containers, its children.</summary>
    public void Render(SKCanvas canvas)
    {
        ArgumentNullException.ThrowIfNull(canvas);

        var fadeAlpha = OpacityAlpha(_opacity);

        if (!Visible || fadeAlpha == 0 || _bounds.Width <= 0f || _bounds.Height <= 0f)
        {
            return;
        }

        // Nothing this control or anything inside it paints can leave its own bounds - the clip
        // below takes care of that - so a control that does not reach the clip is a whole subtree
        // that does not have to be walked.
        if (canvas.QuickReject(_bounds))
        {
            return;
        }

        canvas.Save();
        canvas.Translate(_bounds.Left, _bounds.Top);

        var local = ClientRect;
        if (Border.NarrowsClip)
        {
            Border.ClipTo(canvas, local);
        }
        else
        {
            canvas.ClipRect(local);
        }

        // A backdrop filter samples the surface this control is drawn onto, so it goes on before
        // anything the control paints. It is confined by the clip above, not by Bounds: Bounds is
        // an allocation hint and setting it alone blurs the whole canvas. The realization belongs
        // to this control, not to the shared BackdropFilter that produced it.
        var frost = _backdrop?.ImageFilter;

        if (frost is not null)
        {
#if DEBUG
            ThrowIfFrostedInsideLayer();
#endif
            canvas.SaveLayer(new SKCanvasSaveLayerRec { Bounds = local, Backdrop = frost });
        }

        // A faded control paints into a layer so the whole subtree is composited once, at
        // Opacity, rather than every fill and every child blending with what is already under it.
        // A filter needs the same layer for the same reason: its input is the subtree, not the
        // surface beneath it, so the two share one layer and one offscreen.
        using var layer = fadeAlpha < 255 || _filter?.ImageFilter is not null
            ? new SKPaint
            {
                Color = SKColors.White.WithAlpha(fadeAlpha),
                ImageFilter = _filter?.ImageFilter,
            }
            : null;

        if (layer is not null)
        {
            canvas.SaveLayer(layer);
        }

        OnPaintBackground(canvas, local);
        PaintSelection(canvas);
        OnPaint(canvas, local);
        RenderChildren(canvas);
        OnPaintBorder(canvas, local);

        if (layer is not null)
        {
            canvas.Restore();
        }

        if (frost is not null)
        {
            canvas.Restore();
        }

        canvas.Restore();
    }

#if DEBUG
    /// <summary>How many ancestors the backdrop-root check walks before giving up.</summary>
    private const int MaxLayerAncestorDepth = 256;

    /// <summary>
    /// Throws when this control's frost is painted inside a layer, where it samples that layer
    /// instead of the surface behind the control and renders as if no backdrop filter were set.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An ancestor creates such a layer when its <see cref="Opacity"/> is below one or its
    /// <see cref="Filter"/> is set, so either is what this looks for, and the exception names both
    /// the frosted control and the ancestor responsible.
    /// </para>
    /// <para>
    /// Only a paint sees the whole chain at once - the layer may be created long after the frosted
    /// control was configured or reparented in - which is why the check is here rather than in the
    /// setters, and why every other control pays nothing for it. A release build paints what it can
    /// and says nothing: a library that throws in the middle of a frame is worse than one that looks
    /// unfrosted.
    /// </para>
    /// </remarks>
    private void ThrowIfFrostedInsideLayer()
    {
        Control? ancestor = Parent;

        for (int depth = 0; ancestor is not null && depth < MaxLayerAncestorDepth; depth++)
        {
            var faded = OpacityAlpha(ancestor._opacity) < 255;
            var filtered = ancestor._filter is not null;

            if (faded || filtered)
            {
                var reason = faded && filtered
                    ? $"Opacity {ancestor._opacity:0.##} and a Filter"
                    : faded
                        ? $"Opacity {ancestor._opacity:0.##}"
                        : "a Filter";

                throw new InvalidOperationException(
                    $"The control '{Name}' has a BackdropFilter but is painted inside a layer created by its " +
                    $"ancestor '{ancestor.Name}', which has {reason}. Inside a layer a backdrop filter samples " +
                    "that layer instead of the surface behind the control and renders as if it were not set. " +
                    "Move the control out of the faded or filtered ancestor, or remove the filter from it.");
            }

            ancestor = ancestor.Parent;
        }
    }
#endif

    /// <summary>Moves keyboard focus to this control, unless it is not <see cref="Focusable"/>.</summary>
    public void Focus()
    {
        if (Focusable)
        {
            Host?.SetFocus(this);
        }
    }

    /// <summary>
    /// Routes all mouse input to this control until the capture is released, and answers the pointer's
    /// cursor from this control while it is held.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The capture is what makes a drag work when the thing being dragged is a frame behind the
    /// pointer: input keeps arriving here wherever the pointer has gone, and
    /// <see cref="GetCursorAt"/> is asked for the pointer's real position rather than for whatever
    /// control the pointer has reached. A control that shows something of its own while it holds the
    /// pointer - the resize a splitter takes on a press - says so by returning it from
    /// <see cref="GetCursorAt"/> while it is dragging, not by assigning <see cref="Cursor"/>.
    /// </para>
    /// <para>
    /// The answer is asked for the pointer's position in this control's coordinates, which may be
    /// outside its bounds by then, so an override that looks for a sub-element has to fall through to
    /// the inherited cursor when the point misses.
    /// </para>
    /// </remarks>
    public void CaptureMouse() => Host?.CaptureMouse(this);

    /// <summary>
    /// Stops routing mouse input to this control, ending a capture taken with
    /// <see cref="CaptureMouse"/>. Releasing a capture this control does not hold does nothing.
    /// </summary>
    public void ReleaseMouseCapture() => Host?.ReleaseMouseCapture(this);

    /// <summary>
    /// Registers a disposable that belongs to this control, so it is disposed with the control and
    /// nothing has to override <see cref="Dispose(bool)"/> just to release what it built.
    /// </summary>
    /// <param name="resource">The resource to take ownership of.</param>
    /// <returns>The same resource, so a call can wrap a construction.</returns>
    protected internal T Own<T>(T resource)
        where T : IDisposable
    {
        ArgumentNullException.ThrowIfNull(resource);

        (_resources ??= []).Add(resource);
        return resource;
    }

    /// <summary>
    /// Creates a timer owned by this control: it is disposed with the control, so a control that
    /// animates never has to override <see cref="Dispose(bool)"/> just to release its clock.
    /// </summary>
    /// <param name="interval">The interval between ticks; must be positive.</param>
    /// <param name="handler">The handler for the timer's <see cref="Timer.AddTickHandler"/> event.</param>
    /// <returns>The new timer, which starts out stopped.</returns>
    /// <remarks>
    /// Only run it while it is actually needed. A timer that keeps ticking for a control nobody is
    /// looking at is exactly the cost that makes a single application-wide tick a bad fit.
    /// </remarks>
    protected internal Timer CreateTimer(TimeSpan interval, Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        var timer = new Timer(interval);
        timer.AddTickHandler(handler);
        return Own(timer);
    }

    /// <summary>Requests a repaint of this control and everything it contains.</summary>
    public void Invalidate() => Invalidate(ClientRect, true);

    /// <summary>Requests a repaint of this control.</summary>
    /// <param name="invalidateChildren">
    /// True to repaint the controls inside it as well. False repaints only this control, which is
    /// what a control that changed its own appearance but not its layout wants: the children are
    /// left out of the area, so the paint does not have to visit them.
    /// </param>
    public void Invalidate(bool invalidateChildren) => Invalidate(ClientRect, invalidateChildren);

    /// <summary>Requests a repaint of an area of this control, in its own coordinates.</summary>
    /// <param name="rect">The area to repaint. Anything outside the client area is dropped.</param>
    public void Invalidate(SKRect rect) => Invalidate(rect, true);

    /// <summary>Requests a repaint of an area of this control, in its own coordinates.</summary>
    /// <param name="rect">The area to repaint. Anything outside the client area is dropped.</param>
    /// <param name="invalidateChildren">True to repaint the controls inside the area as well.</param>
    public void Invalidate(SKRect rect, bool invalidateChildren)
    {
        // Whatever changed might change how big this control wants to be, and a remembered
        // measurement is only good until then.
        InvalidateMeasure();
        InvalidatePaint(rect, invalidateChildren);
    }

    /// <summary>Requests a repaint of a region of this control, in its own coordinates.</summary>
    /// <param name="region">The area to repaint. Anything outside the client area is dropped.</param>
    public void Invalidate(SKRegion region) => Invalidate(region, true);

    /// <summary>Requests a repaint of a region of this control, in its own coordinates.</summary>
    /// <param name="region">The area to repaint. Anything outside the client area is dropped.</param>
    /// <param name="invalidateChildren">True to repaint the controls inside the area as well.</param>
    public void Invalidate(SKRegion region, bool invalidateChildren)
    {
        InvalidateMeasure();
        InvalidatePaint(region, invalidateChildren);
    }

    /// <summary>
    /// Requests a repaint of this control and everything it contains, without assuming its size
    /// may have changed.
    /// </summary>
    /// <remarks>
    /// For a caller whose change provably cannot alter any measurement - the host's selection
    /// highlight is painted inside the control and decides no size - which keeps a running drag
    /// from dropping the remembered measurement of the two controls it crosses on every pointer
    /// move.
    /// </remarks>
    internal void InvalidatePaintOnly() => InvalidatePaint(ClientRect, invalidateChildren: true);

    /// <summary>
    /// The paint half of <see cref="Invalidate(SKRect, bool)"/> and of
    /// <see cref="InvalidatePaintOnly"/>, for a caller whose change provably cannot alter any size
    /// and which therefore does not clear the measure epoch.
    /// </summary>
    /// <param name="rect">The area to repaint, in this control's coordinates.</param>
    /// <param name="invalidateChildren">True to repaint the controls inside the area as well.</param>
    private void InvalidatePaint(SKRect rect, bool invalidateChildren)
    {
        var area = ToRectI(Geometry.Normalize(rect));
        if (area.Width <= 0 || area.Height <= 0)
        {
            return;
        }

        // A batch that is changing the tree in bulk asks for a repaint per child it touches, and
        // no frame can be painted until the batch is done, so the requests are folded into the one
        // ResumeLayout makes rather than walked up the parent chain one at a time.
        if (_layoutSuspends > 0)
        {
            _invalidateDeferred = true;
            return;
        }

        // A request that arrives while this control is arranging its children belongs to that
        // pass: it is collected and sent once, for the union, when the pass ends. Checking it here,
        // before a region is built, is what keeps a container arranging thousands of children from
        // allocating a native region per child per pass - the request costs one integer-rectangle
        // union and nothing else. LayoutDamageFor applies the filter and backdrop rules that the
        // region path below would otherwise apply.
        if (_layoutPasses > 0)
        {
            AccumulateLayoutDamage(LayoutDamageFor(area));
            return;
        }

        using var region = new SKRegion(area);
        InvalidatePaint(region, invalidateChildren);
    }

    /// <summary>
    /// The paint half of <see cref="Invalidate(SKRegion, bool)"/>: everything that turns an area into
    /// a request for the parent, and nothing that assumes the control's size may have changed.
    /// </summary>
    /// <param name="region">The area to repaint, in this control's coordinates.</param>
    /// <param name="invalidateChildren">True to repaint the controls inside the area as well.</param>
    private void InvalidatePaint(SKRegion region, bool invalidateChildren)
    {
        ArgumentNullException.ThrowIfNull(region);

        if (region.IsEmpty)
        {
            return;
        }

        if (_layoutSuspends > 0)
        {
            _invalidateDeferred = true;
            return;
        }

        // A control paints nothing outside its own client area, so nothing it can ask for lies
        // outside it either. Clipping here is what stops a child from reaching past itself, and
        // every level of the chain applies its own on the way up.
        using var area = new SKRegion(region);
        area.Op(ToRectI(ClientRect), SKRegionOperation.Intersect);

        // A filter that reaches past the pixel it is given cannot be repainted in pieces. Its layer
        // is built from whatever this paint draws, so a layer covering only the damaged area has no
        // real content around it: the blur pulls its own transparent edge in and writes that over
        // pixels that were right. Until the paint can hand a filter a wider input than the area it
        // writes back, such a control repaints whole, and asks for its children with it because the
        // layer is the subtree.
        if (_filter is { HasMargin: true })
        {
            area.Op(ToRectI(ClientRect), SKRegionOperation.Replace);
            invalidateChildren = true;
        }

        // A backdrop filter cannot be repainted in pieces either, for the mirror-image reason: the
        // blur inside a small damaged area samples pixels just outside it, which still hold the old
        // backdrop, so the seam would be drawn inside the control rather than at its edge. The
        // condition reads the realization's reach rather than testing the filter's type, so a
        // future subclass with no inward dependence keeps the small repaints.
        if (_backdrop is { Reach: > 0f })
        {
            area.Op(ToRectI(ClientRect), SKRegionOperation.Replace);
            invalidateChildren = true;
        }

        // A hidden control is not painted, but the area it covers still belongs to the parent's
        // background, so it has to be repainted both when a control disappears and when one comes
        // back - which is why visibility does not take part in this. A child that does not cover
        // its own bounds is left in: its background, corners or content let the parent's fresh
        // background through, so repainting the parent without it would leave the child missing.
        if (!invalidateChildren && _controls is not null)
        {
            foreach (var child in _controls)
            {
                if (child.Visible && child.Opaque)
                {
                    area.Op(ToRectI(child.Bounds), SKRegionOperation.Difference);
                }
            }
        }

        if (area.IsEmpty)
        {
            return;
        }

        // This control is arranging, so the request is part of its pass: collect the prepared area
        // and let RunLayout send the union when the pass ends. Nothing goes up the parent chain per
        // child, which is the cost this accumulation exists to avoid.
        if (_layoutPasses > 0)
        {
            AccumulateLayoutDamage(area.Bounds);
            return;
        }

        // The control does not talk to the host. It asks its parent, which decides what a repaint
        // of this child means and passes the answer on up; only the root of the tree, which has no
        // parent, hands the area to the host.
        using var parentArea = TranslateToParent(area);

        if (Parent is { } parent)
        {
            parent.ChildInvalidate(this, parentArea);
        }
        else
        {
            Host?.Invalidate(parentArea);
        }
    }

    /// <summary>
    /// Called by a child when part of it needs repainting, so this control can decide what that
    /// means before the area goes any further up the tree.
    /// </summary>
    /// <param name="child">The child the area came from.</param>
    /// <param name="region">
    /// The area to repaint, in this control's coordinates. It has already been clipped to the
    /// child's own bounds; the callee may narrow it in place.
    /// </param>
    /// <remarks>
    /// The default narrows the area to this control's client area and passes it on, which is what
    /// every container that merely contains its children wants. A container that arranges or clips
    /// them itself overrides this: <see cref="Panel"/> clips the area to the viewport, so
    /// content scrolled out of sight asks for nothing, and anything else the container knows - a
    /// border it draws around the child, a sibling that covers it - can be taken into account the
    /// same way before calling the base method. Widening the area is allowed too, and is how a
    /// container that decorates a child asks for the decoration to be repainted with it.
    /// </remarks>
    protected internal virtual void ChildInvalidate(Control child, SKRegion region) =>
        Invalidate(region, invalidateChildren: true);

    /// <summary>
    /// Maps a region from this control's coordinate space into its parent's, rounding each
    /// rectangle out to the whole pixels that cover it.
    /// </summary>
    private SKRegion TranslateToParent(SKRegion region)
    {
        var offset = Parent is { } parent ? parent.GetChildOffset(this) : SKPoint.Empty;
        var dx = _bounds.Left + offset.X;
        var dy = _bounds.Top + offset.Y;

        // Each rectangle is mapped and rounded out on its own rather than translating the region
        // by a rounded origin, which would lose a pixel off an edge whenever the control sits at a
        // fractional offset.
        var mapped = new SKRegion();
        using var rects = region.CreateRectIterator();

        while (rects.Next(out var rect))
        {
            mapped.Op(
                new SKRectI(
                    (int)MathF.Floor(rect.Left + dx),
                    (int)MathF.Floor(rect.Top + dy),
                    (int)MathF.Ceiling(rect.Right + dx),
                    (int)MathF.Ceiling(rect.Bottom + dy)),
                SKRegionOperation.Union);
        }

        return mapped;
    }

    /// <summary>
    /// Maps this control's client area, at <paramref name="bounds"/>, into the parent's
    /// coordinates. A control with no parent is its own root, so the two spaces are the same.
    /// </summary>
    private SKRect ClientRectInParent(SKRect bounds)
    {
        var offset = Parent is { } parent ? parent.GetChildOffset(this) : SKPoint.Empty;

        return new SKRect(
            bounds.Left + offset.X,
            bounds.Top + offset.Y,
            bounds.Right + offset.X,
            bounds.Bottom + offset.Y);
    }

    /// <summary>Asks for an area of the parent that this control has left to be repainted.</summary>
    /// <param name="area">The area, in the parent's coordinates.</param>
    /// <remarks>
    /// The area is no longer part of this control, so it cannot go through
    /// <see cref="Invalidate(SKRegion, bool)"/>: that clips to the client area the control has now.
    /// It is offered to the parent as if the child were asking for a repaint there, which is what
    /// lets a container that clips its children drop the part that was never on screen.
    /// </remarks>
    private void InvalidateAreaInParent(SKRect area)
    {
        if (area.Width <= 0f || area.Height <= 0f)
        {
            return;
        }

        // Deliberately not deferred while this control's own layout is suspended: the deferral
        // repaints the client area it ends up with, and the whole point of this call is the area
        // the control has left. A control being arranged is its parent's business anyway: the
        // parent collects this request into its running pass like any other it receives.
        using var region = new SKRegion(ToRectI(area));

        if (Parent is { } parent)
        {
            parent.ChildInvalidate(this, region);
        }
        else
        {
            Host?.Invalidate(region);
        }
    }

    /// <summary>
    /// Records an area this control's running layout pass has to repaint, in this control's client
    /// coordinates.
    /// </summary>
    /// <remarks>
    /// A union of integer rectangles rather than a region on purpose: a pass that arranges ten
    /// thousand unchanged children adds nothing here, and one native region per child would be the
    /// cost this accumulation exists to avoid. Over-damage is safe; under-damage is a smear.
    /// </remarks>
    private void AccumulateLayoutDamage(SKRectI area)
    {
        if (area.Width <= 0 || area.Height <= 0)
        {
            return;
        }

        _layoutDamage = _layoutDamage is { } existing
            ? SKRectI.Union(existing, area)
            : area;
    }

    /// <summary>
    /// The area of this control that a request has to repaint while its layout pass is running.
    /// </summary>
    /// <remarks>
    /// Clipped to the client area, and widened to all of it when this control carries a filter or a
    /// backdrop filter whose output reaches past the pixel it is given - the same two rules the
    /// region path applies, and for the same reason: such a control cannot be repainted in pieces.
    /// A request with <c>invalidateChildren: false</c> is not narrowed around opaque children here;
    /// the whole rectangle is kept, which costs a repaint of those children rather than a pixel.
    /// </remarks>
    private SKRectI LayoutDamageFor(SKRectI area)
    {
        var client = ToRectI(ClientRect);

        int left = Math.Max(area.Left, client.Left);
        int top = Math.Max(area.Top, client.Top);
        int right = Math.Min(area.Right, client.Right);
        int bottom = Math.Min(area.Bottom, client.Bottom);

        if (right <= left || bottom <= top)
        {
            return SKRectI.Empty;
        }

        if (_filter is { HasMargin: true } || _backdrop is { Reach: > 0f })
        {
            return client;
        }

        return new SKRectI(left, top, right, bottom);
    }

    /// <summary>Rounds a rectangle out to the whole pixels that cover it.</summary>
    protected internal static SKRectI ToRectI(SKRect rect) => new(
        (int)MathF.Floor(rect.Left),
        (int)MathF.Floor(rect.Top),
        (int)MathF.Ceiling(rect.Right),
        (int)MathF.Ceiling(rect.Bottom));

    /// <summary>Converts a 0..1 opacity to the alpha a paint layer composites with.</summary>
    private static byte OpacityAlpha(float opacity) =>
        (byte)Math.Clamp(MathF.Round(opacity * 255f), 0f, 255f);

    internal void AttachHost(UiHost? host)
    {
        var previousHost = Host;
        var previous = _host;

        // Only a change of host can change which host's frost bookkeeping this subtree belongs to,
        // so attaching to the host that is already there writes nothing.
        if (!ReferenceEquals(previous, host))
        {
            previous?.InvalidateBackdropCache();

            if (host is not null)
            {
                host.InvalidateBackdropCache();
                host.NoteBackdropAttached(this);
            }
        }

        _host = host;
        UpdateDisplayed();
        NotifyHostChanged(previousHost);
    }

    /// <summary>
    /// Tells the subtree that its resolved host moved. A control with a host of its own is the top
    /// of its own host chain, so neither it nor its descendants changed when the tree around it did.
    /// </summary>
    private void NotifyHostChanged(UiHost? previousHost)
    {
        var host = Host;

        if (ReferenceEquals(previousHost, host))
        {
            return;
        }

        _hostChanged?.Invoke(this);

        if (_controls is not { Count: > 0 } children)
        {
            return;
        }

        for (int i = 0; i < children.Count; i++)
        {
            var child = children[i];
            child.NotifyHostChanged(child._host ?? previousHost);
        }
    }

    /// <summary>Called after a child is added. Re-runs layout and repaints.</summary>
    internal virtual void OnControlAdded(Control control)
    {
        PerformLayout();
        Invalidate();
    }

    /// <summary>Called after a child is removed. Re-runs layout and repaints.</summary>
    internal virtual void OnControlRemoved(Control control)
    {
        PerformLayout();
        Invalidate();
    }

    /// <summary>
    /// Called after a child moves within this control's collection. Re-runs layout and repaints.
    /// </summary>
    /// <remarks>
    /// Deliberately separate from <see cref="OnControlAdded"/> and <see cref="OnControlRemoved"/>:
    /// the child was neither attached nor detached, so a container that hangs work off those two
    /// must not run it again here. A container whose arrangement depends on the order of its
    /// children only has to drop whatever it cached against that order.
    /// </remarks>
    internal virtual void OnChildMoved(Control control)
    {
        PerformLayout();
        Invalidate();
    }

    internal void RaiseMouseDown(MouseEventArgs e)
    {
        if (EffectiveInert)
        {
            return;
        }

        // The control the press landed on remembers where it landed: a click is a press and a release
        // in the same part of the same control, and only this control can say what its own parts are.
        if (ReferenceEquals(e.Target, this) && e.Button != MouseButtons.None)
        {
            _pressPoint = e.Location;
            _pressButton = e.Button;
        }
        else
        {
            _pressPoint = null;
            _pressButton = MouseButtons.None;
        }

        OnMouseDown(e);
    }

    internal void RaiseMouseUp(MouseEventArgs e)
    {
        if (EffectiveInert)
        {
            return;
        }

        OnMouseUp(e);

        // Only the target raises the gesture: the event bubbles to the ancestors as well, and a
        // container is not clicked by a click on its child. The host has already decided that the
        // press and the release make a click - the release came back to the same control and the
        // pointer did not travel past the drag threshold - so what is left is this control saying
        // whether the two points were in the part of it that acts.
        if (ReferenceEquals(e.Target, this)
            && e.ClickCount > 0
            && e.Button == _pressButton
            && _pressPoint is { } press
            && IsClickPoint(press)
            && IsClickPoint(e.Location))
        {
            RaiseClick(e);
        }

        _pressPoint = null;
        _pressButton = MouseButtons.None;
    }

    /// <summary>
    /// Abandons the click an open press would otherwise complete. A control that decides the press
    /// no longer means anything - the pointer left it, it lost the focus, it was disabled - calls
    /// this, so the release that follows raises nothing.
    /// </summary>
    protected void CancelClick()
    {
        _pressPoint = null;
        _pressButton = MouseButtons.None;
    }

    /// <summary>
    /// Raises the click for a gesture that qualifies, and the double click when the press was the
    /// second of a pair.
    /// </summary>
    /// <param name="e">The event data for the release that completed the gesture.</param>
    protected void RaiseClick(MouseEventArgs e)
    {
        OnClick(e);

        if (e.ClickCount >= 2)
        {
            OnDoubleClick(e);
        }
    }

    /// <summary>
    /// Raises the click for a gesture that qualifies, and the double click when the press was the
    /// second of a pair, from a count alone.
    /// </summary>
    /// <param name="clickCount">How many consecutive clicks the release represents, from the platform.</param>
    protected void RaiseClick(int clickCount) =>
        RaiseClick(new MouseEventArgs(SKPoint.Empty, clickCount: clickCount) { Target = this });

    /// <summary>
    /// Raises a click that did not come from the pointer - a keyboard activation - carrying empty
    /// pointer data aimed at this control.
    /// </summary>
    protected void RaiseClick() =>
        RaiseClick(new MouseEventArgs(SKPoint.Empty) { Target = this });

    /// <summary>
    /// Whether a press or release at this point is part of a click, which is what a control with
    /// regions of its own overrides - a split button whose arrow opens a menu rather than running
    /// the action.
    /// </summary>
    /// <param name="pointInLocal">The point, in this control's coordinates.</param>
    /// <returns>True when a gesture at this point counts as a click on the control.</returns>
    /// <remarks>
    /// A click asks this twice, for the press and for the release, so a press in one region and a
    /// release in another is no click at all: that is how a gesture that started on a split button's
    /// arrow and ended on its body does nothing, without either half tracking the other.
    /// </remarks>
    protected virtual bool IsClickPoint(SKPoint pointInLocal) => Geometry.Contains(ClientRect, pointInLocal);

    internal void RaiseMouseMove(MouseEventArgs e)
    {
        if (!EffectiveInert)
        {
            OnMouseMove(e);
        }
    }

    /// <summary>Delivers a wheel turn to the control. The args carry whether it was consumed.</summary>
    internal void RaiseMouseWheel(MouseEventArgs e)
    {
        if (!EffectiveInert)
        {
            OnMouseWheel(e);
        }
    }

    internal void RaiseMouseEnter(MouseEventArgs e)
    {
        if (IsMouseOver)
        {
            return;
        }

        IsMouseOver = true;

        // Hover is only worth a repaint for a control whose appearance depends on it, so the
        // repaint belongs to the control rather than here: a label, a panel or a table looks the
        // same whether or not the pointer is over it, and repainting one anyway widens the next
        // frame by its whole bounds - a title label invalidated on its way past would take in
        // everything between it and whatever else changed. Controls with a hover look override
        // OnMouseEnter/OnMouseLeave and invalidate what they draw; a border that has a hover colour
        // has no override to do that in, so it declares itself on Border.VariesByState.
        if (Border.VariesByState)
        {
            Invalidate();
        }

        OnMouseEnter(e);
    }

    internal void RaiseMouseLeave(MouseEventArgs e)
    {
        if (!IsMouseOver)
        {
            return;
        }

        IsMouseOver = false;

        if (Border.VariesByState)
        {
            Invalidate();
        }

        OnMouseLeave(e);
    }

    /// <summary>Delivers a key press to the control. The args carry whether it was consumed.</summary>
    internal void RaiseKeyDown(KeyEventArgs e)
    {
        if (!EffectiveInert)
        {
            OnKeyDown(e);
        }
    }

    /// <summary>Delivers a key release to the control. The args carry whether it was consumed.</summary>
    internal void RaiseKeyUp(KeyEventArgs e)
    {
        if (!EffectiveInert)
        {
            OnKeyUp(e);
        }
    }

    /// <summary>
    /// Offers a routed input event to the control on the bubble pass: its bubble handlers, and at
    /// the target the legacy virtual they sit in front of. The route calls this for the target and
    /// then for every ancestor, target first.
    /// </summary>
    /// <remarks>
    /// This is the dispatcher, so it is deliberately not gated on the control being reachable. The
    /// route is what leaves an inert subtree out - it stops its capture walk at the first inert node
    /// and starts the bubble walk after it - and the gate that stops a control acting lives inside
    /// <see cref="RaiseKeyDown"/> and its siblings.
    /// </remarks>
    internal void RaiseInputBubble(InputEventArgs e) => OnInputBubble(e);

    /// <summary>
    /// Offers a routed input event to the control on the capture pass: its capture handlers, before
    /// the target's own handling and before any node of the bubble pass. The route calls this from
    /// the root down to the target, inclusive.
    /// </summary>
    /// <remarks>
    /// Like <see cref="RaiseInputBubble"/> this is the dispatcher, so it is not gated on the control
    /// being reachable; the route stops its capture walk before reaching an inert node, which is
    /// what keeps that node and its subtree off the event, and the gate that stops a control acting
    /// lives inside <see cref="RaiseKeyDown"/> and its siblings.
    /// </remarks>
    internal void RaiseInputCapture(InputEventArgs e) => OnInputCapture(e);

    internal void RaiseTextInput(TextInputEventArgs e)
    {
        if (!EffectiveInert)
        {
            OnTextInput(e);
        }
    }

    /// <summary>Asks the control to take a composition. Returns true when it does.</summary>
    internal bool RaiseCompositionStarted() =>
        !EffectiveInert && OnCompositionStarted();

    /// <summary>Offers the control the preedit of a composition. Returns true when it is composing.</summary>
    internal bool RaiseCompositionUpdated(string text, int caretIndex) =>
        !EffectiveInert && OnCompositionUpdated(text, caretIndex);

    /// <summary>
    /// Drops any composition the control holds. It runs even on a disabled control, so a field that
    /// is disabled mid-composition cannot keep a preedit alive.
    /// </summary>
    internal void RaiseCompositionCancelled() => OnCompositionCancelled();

    internal void RaiseGotFocus()
    {
        IsFocused = true;
        OnGotFocus();
        Invalidate();
    }

    internal void RaiseLostFocus()
    {
        IsFocused = false;
        IsPressed = false;
        OnLostFocus();
        Invalidate();
    }

    /// <summary>
    /// Paints the control's background into <paramref name="rect"/>, the client area in the
    /// control's own coordinates. The default fills it with <see cref="EffectiveBackColor"/>, rounded by the
    /// border's corner radius, and paints nothing when no background is resolved.
    /// </summary>
    /// <param name="canvas">The canvas, already translated to the control's origin and clipped.</param>
    /// <param name="rect">The area to paint, in the control's own coordinates.</param>
    /// <remarks>
    /// It runs first in <see cref="Render"/>, before the selection and the content, so a control
    /// that paints a surface of its own overrides this rather than <see cref="OnPaint"/>.
    /// </remarks>
    protected virtual void OnPaintBackground(SKCanvas canvas, SKRect rect)
    {
        var backColor = EffectiveBackColor;
        if (backColor.Alpha != 0)
        {
            Painter.Fill(canvas, rect, backColor, Border.Corners);
        }
    }

    /// <summary>
    /// Paints the control's content into <paramref name="rect"/>, the client area in its own
    /// coordinates. The base paints nothing, so every control that draws something overrides it.
    /// </summary>
    /// <param name="canvas">The canvas, already translated to the control's origin and clipped.</param>
    /// <param name="rect">The area to paint, in the control's own coordinates.</param>
    /// <remarks>
    /// It runs after the background and the selection and before the children and the border, so
    /// what it paints sits over its own background and under anything the control contains.
    /// </remarks>
    protected virtual void OnPaint(SKCanvas canvas, SKRect rect)
    {
    }

    /// <summary>
    /// Paints the control's border, by handing the canvas to <see cref="Border"/>.
    /// </summary>
    /// <param name="canvas">The canvas, already translated to the control's origin and clipped.</param>
    /// <param name="rect">The area to paint, in the control's own coordinates.</param>
    /// <remarks>
    /// It runs last in <see cref="Render"/>, after the children, so the border covers the edges of
    /// whatever the content ran into.
    /// </remarks>
    protected virtual void OnPaintBorder(SKCanvas canvas, SKRect rect) => Border.Paint(canvas, rect, this);

    /// <summary>
    /// Fills the part of the host selection that covers this control, between the background and
    /// the content, so selected text stays readable.
    /// </summary>
    private void PaintSelection(SKCanvas canvas)
    {
        var range = SelectionRange;
        if (range.IsEmpty)
        {
            return;
        }

        var rects = _selectionRects ??= new List<SKRect>(4);
        rects.Clear();
        GetSelectionRects(range.Start, range.Length, rects);

        foreach (var rect in rects)
        {
            Painter.Fill(canvas, rect, Theme.Selection);
        }
    }

    /// <summary>Paints child controls in z-order.</summary>
    protected virtual void RenderChildren(SKCanvas canvas)
    {
        if (_controls is null)
        {
            return;
        }

        foreach (var child in _controls)
        {
            child.Render(canvas);
        }
    }

    /// <summary>
    /// Called when a mouse button goes down on the control, whether the host routed it because the
    /// control is under the pointer or because the control captured the mouse. The default raises
    /// <see cref="AddMouseDownHandler"/>.
    /// </summary>
    protected virtual void OnMouseDown(MouseEventArgs e) => _mouseDown?.Invoke(this, e);

    /// <summary>
    /// Called when a mouse button is released, whether it was released over the control or the
    /// control had captured the mouse. The default raises <see cref="AddMouseUpHandler"/>.
    /// </summary>
    protected virtual void OnMouseUp(MouseEventArgs e) => _mouseUp?.Invoke(this, e);

    /// <summary>
    /// Called when the pointer moves over the control, or anywhere while the control has captured
    /// the mouse. The default raises <see cref="AddMouseMoveHandler"/>.
    /// </summary>
    protected virtual void OnMouseMove(MouseEventArgs e) => _mouseMove?.Invoke(this, e);

    /// <summary>
    /// Called when the wheel turns over the control. The default raises
    /// <see cref="AddMouseWheelHandler"/>. A control that scrolls content of its own overrides
    /// this, moves, and leaves <see cref="InputEventArgs.Handled"/> set - and leaves it clear
    /// when it has nothing left to give, so the turn can travel to the container above it.
    /// </summary>
    protected virtual void OnMouseWheel(MouseEventArgs e) => _mouseWheel?.Invoke(this, e);

    /// <summary>
    /// Called when the pointer enters the control. The default raises
    /// <see cref="AddMouseEnterHandler"/> and does not repaint: hover is only worth a repaint for a
    /// control whose appearance depends on it, so such a control overrides this and invalidates
    /// what it draws.
    /// </summary>
    protected virtual void OnMouseEnter(MouseEventArgs e) => _mouseEnter?.Invoke(this, e);

    /// <summary>
    /// Called when the pointer leaves the control. The default raises
    /// <see cref="AddMouseLeaveHandler"/>; like <see cref="OnMouseEnter"/> it does not repaint, so a
    /// control with a hover look invalidates what it draws itself.
    /// </summary>
    protected virtual void OnMouseLeave(MouseEventArgs e) => _mouseLeave?.Invoke(this, e);

    /// <summary>
    /// Called when the control has been clicked, or activated from the keyboard. The base raises the
    /// handlers added with <see cref="AddClickHandler"/>.
    /// </summary>
    /// <remarks>
    /// A pointer click reaches this from the gesture every control gets - a press and a release that
    /// stay inside <see cref="UiHost.DragThreshold"/> and in the same <see cref="IsClickPoint"/> of
    /// this control - so a control does not work out for itself whether it was clicked. The keyboard
    /// calls it directly, because a key activation has no pointer gesture to speak for it: Space and
    /// Enter on a <see cref="Button"/>, Space on a <see cref="ToggleControl"/>. A control that wants
    /// both roads to agree overrides this, as <see cref="ToggleControl"/> does to apply
    /// <see cref="ToggleControl.AutoCheck"/> once per activation.
    /// </remarks>
    protected virtual void OnClick(MouseEventArgs e) => _click?.Invoke(this, e);

    /// <summary>
    /// Called when the control is clicked twice within the platform's double-click time, after
    /// <see cref="OnClick"/>. The default raises <see cref="AddDoubleClickHandler"/>.
    /// </summary>
    protected virtual void OnDoubleClick(MouseEventArgs e) => _doubleClick?.Invoke(this, e);

    /// <summary>
    /// Called when a key goes down while the control has the focus. The default raises
    /// <see cref="AddKeyDownHandler"/>; setting <see cref="InputEventArgs.Handled"/> keeps the key
    /// from travelling on.
    /// </summary>
    protected virtual void OnKeyDown(KeyEventArgs e) => _keyDown?.Invoke(this, e);

    /// <summary>
    /// Called on the capture pass of a routed input event, from the root of the tree down to the
    /// target: a container is offered the event before the control it was aimed at. The default
    /// raises <see cref="AddInputCaptureHandler"/> and claims nothing, so a control that does not
    /// override this leaves every key to the bubble pass.
    /// </summary>
    /// <remarks>
    /// The target is on this pass as well as on the bubble pass, and
    /// <see cref="InputEventArgs.IsCapturing"/> tells the two visits apart. Calling
    /// <see cref="InputEventArgs.StopPropagation"/> here ends the dispatch, which means the target's
    /// own handling never runs - the way a focused control says "nothing in here acts on this key".
    /// </remarks>
    protected virtual void OnInputCapture(InputEventArgs e) => _inputCapture?.Invoke(this, e);

    /// <summary>
    /// Called on the bubble pass of a routed input event, from the target up to the root of the
    /// tree. The default raises <see cref="AddInputBubbleHandler"/> and, at the target,
    /// dispatches the control's own handling after those handlers have run: <see cref="OnKeyDown"/>
    /// for a key press and <see cref="OnKeyUp"/> for a key release, and the matching pointer pair -
    /// <see cref="OnMouseDown"/>, <see cref="OnMouseUp"/>, <see cref="OnMouseMove"/> or
    /// <see cref="OnMouseWheel"/> - for a pointer event. A wheel turn is the one exception: its own
    /// handling is dispatched at every node on the pass, because the turn is what a container acts
    /// on for the control it holds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Handlers run before the control's built-in handling, so a handler that sets
    /// <see cref="InputEventArgs.Handled"/> suppresses it, which is the order every key override
    /// already documents. An ancestor reaches the handlers and, except for a wheel turn, nothing
    /// else: the legacy virtual is dispatched only where <see cref="InputEventArgs.Target"/> is this
    /// control, so a container is never handed an event aimed at one of its descendants. The wheel
    /// is the exception because a turn is a request that travels up the container chain until one
    /// container can act on it - the shape that keeps a wheel over a label inside a scrolling panel
    /// scrolling the panel (**D19**, and §9 of the plan).
    /// </para>
    /// <para>
    /// The dispatch goes through the Raise method rather than the virtual, because that is where the
    /// inert gate lives: a control that is inert, or that is reached after a handler made it inert,
    /// raises its handlers and does not act. A control that was already inert when the event began
    /// is normally not reached at all, because the route stops at the first inert node; the gate is
    /// what covers a dispatcher called directly, and a node made inert by a handler earlier in the
    /// same walk. An override that does not call base suppresses the handlers and that dispatch
    /// together, the way every other override on this class hides what the default does.
    /// </para>
    /// </remarks>
    protected virtual void OnInputBubble(InputEventArgs e)
    {
        _inputBubble?.Invoke(this, e);

        // The wheel is the one kind whose own handling is dispatched at every node on the bubble
        // pass, not only at the target: a turn is a request that travels up the container chain
        // until one container can act on it, which is how a wheel over a label inside a scrolling
        // panel scrolls the panel. That shape predates the route and is the wheel's documented one;
        // for every other kind an ancestor reaches the handlers and nothing else (**D13**).
        if (!ReferenceEquals(e.Target, this) && e.Kind != InputEventKind.PointerWheel)
        {
            return;
        }

        // A handler that set Handled at the target means "skip the control's own handling", which
        // is DefaultPrevented here: the flag keeps the meaning every override already gives it.
        if (e.Handled)
        {
            e.PreventDefault();
        }

        if (e.DefaultPrevented)
        {
            return;
        }

        switch (e.Kind)
        {
            case InputEventKind.KeyPress when e is KeyEventArgs key:
                RaiseKeyDown(key);
                break;

            case InputEventKind.KeyRelease when e is KeyEventArgs key:
                RaiseKeyUp(key);
                break;

            case InputEventKind.PointerPress when e is MouseEventArgs pointer:
                RaiseMouseDown(pointer);
                break;

            case InputEventKind.PointerRelease when e is MouseEventArgs pointer:
                RaiseMouseUp(pointer);
                break;

            case InputEventKind.PointerMove when e is MouseEventArgs pointer:
                RaiseMouseMove(pointer);
                break;

            case InputEventKind.PointerWheel when e is MouseEventArgs pointer:
                RaiseMouseWheel(pointer);
                break;
        }
    }

    /// <summary>
    /// Called when a key is released while the control has the focus. The default raises
    /// <see cref="AddKeyUpHandler"/>.
    /// </summary>
    protected virtual void OnKeyUp(KeyEventArgs e) => _keyUp?.Invoke(this, e);

    /// <summary>
    /// Called when text is typed into the focused control. The default raises
    /// <see cref="AddTextInputHandler"/>.
    /// </summary>
    protected virtual void OnTextInput(TextInputEventArgs e) => _textInput?.Invoke(this, e);

    /// <summary>
    /// Called when a platform input method begins a composition on this control. Returning true
    /// takes it, which is what lets later updates draw a preedit here; the default declines, so a
    /// control with no text of its own ignores composition entirely.
    /// </summary>
    /// <remarks>
    /// A commit does not need this: it arrives through <see cref="OnTextInput"/> as ordinary text
    /// whether the control took the composition or not.
    /// </remarks>
    protected virtual bool OnCompositionStarted() => false;

    /// <summary>
    /// Called with the uncommitted text of a composition and the position of the platform's caret
    /// inside it. Returning true keeps the composition; the default declines.
    /// </summary>
    /// <param name="text">The preedit string, which is not part of <see cref="Text"/>.</param>
    /// <param name="caretIndex">Where the platform's caret sits inside <paramref name="text"/>.</param>
    protected virtual bool OnCompositionUpdated(string text, int caretIndex) => false;

    /// <summary>
    /// Called when a composition ends without a commit, or when the focus moves away. A control
    /// that took a composition drops its preedit here; the default does nothing.
    /// </summary>
    protected virtual void OnCompositionCancelled() { }

    /// <summary>
    /// Called when the control receives the keyboard focus. The default raises
    /// <see cref="AddGotFocusHandler"/>.
    /// </summary>
    protected virtual void OnGotFocus() => _gotFocus?.Invoke(this);

    /// <summary>
    /// Called when the control loses the keyboard focus. The default raises
    /// <see cref="AddLostFocusHandler"/>; the host also clears <see cref="IsPressed"/> with it, so a
    /// control does not stay looking pressed when the focus is taken away mid-drag.
    /// </summary>
    protected virtual void OnLostFocus() => _lostFocus?.Invoke(this);

    /// <summary>
    /// Called after <see cref="Text"/> changed. The default raises
    /// <see cref="AddTextChangedHandler"/>, tells the host's selection to re-read its range and lays
    /// this control's own children out again.
    /// </summary>
    /// <remarks>
    /// The size the new text asks for is not settled here: this control measures itself, so a
    /// container above it is what has to look at it again, and <see cref="RequestLayout()"/> is what
    /// <see cref="Text"/> calls for that. Laying the children out is the half that belongs to this
    /// control - a text box that wrapped one word fewer has to re-place what is inside it.
    /// </remarks>
    protected virtual void OnTextChanged()
    {
        _textChanged?.Invoke(this);
        Host?.Selection.Refresh();
        PerformLayout();
    }

    /// <summary>
    /// Called after <see cref="Visible"/> changed. The default raises
    /// <see cref="AddVisibleChangedHandler"/>, tells the parent through
    /// <see cref="OnChildVisibleChanged"/> and repaints the control.
    /// </summary>
    protected virtual void OnVisibleChanged()
    {
        _visibleChanged?.Invoke(this);
        Parent?.OnChildVisibleChanged(this);
        Invalidate();
    }

    /// <summary>
    /// Called on a parent when one of its children changed visibility. The layout pass a visibility
    /// change asks for is deferred to the next frame, so a container that caches where it placed its
    /// children uses this to drop the cache rather than go on painting or hit testing a child that is
    /// no longer there.
    /// </summary>
    internal virtual void OnChildVisibleChanged(Control child)
    {
    }

    /// <summary>
    /// Called when the control's <see cref="EffectiveEnabled"/> answer changed, which includes a
    /// container above it being disabled while its own flag stayed as it was. The default raises
    /// <see cref="AddEnabledChangedHandler"/> and repaints.
    /// </summary>
    /// <remarks>
    /// A change to <see cref="Enabled"/> that leaves this answer alone - between
    /// <see cref="PropertyValue.Inherited"/> and <c>true</c>, or a local assignment under an
    /// already-disabled ancestor - does not call it.
    /// </remarks>
    protected virtual void OnEnabledChanged()
    {
        _enabledChanged?.Invoke(this);
        Invalidate();
    }

    /// <summary>
    /// Called when the control's <see cref="EffectiveInert"/> answer changed, which includes a
    /// container above it being made inert or disabled while its own flag stayed as it was. The
    /// default raises <see cref="AddInertChangedHandler"/>.
    /// </summary>
    /// <remarks>
    /// Nothing is invalidated: inertness is not a matter of appearance, and a control that becomes
    /// inert paints exactly as it did before. A change that leaves this answer alone - a local
    /// assignment under an already-inert or already-disabled ancestor, or between
    /// <see cref="PropertyValue.Inherited"/> and <c>false</c> - does not call it.
    /// </remarks>
    protected virtual void OnInertChanged() => _inertChanged?.Invoke(this);

    /// <summary>
    /// Adds a handler that runs when <see cref="EffectiveVisible"/> or <see cref="IsDisplayed"/>
    /// changed, for a collaborator that is not a control and cannot override the method.
    /// </summary>
    /// <remarks>
    /// The library uses it for the tool tip, which is not a control and has to take a bubble down
    /// when the control it belongs to is hidden. It is public for the same reason and for the same
    /// kind of caller: a feature package in its own assembly gets no friend access, so a feature
    /// that starts on a control becoming visible - a layer fading in, say - needs this rather than
    /// an override it cannot write.
    /// </remarks>
    public IDisposable AddDisplayedChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _displayedChanged += handler;
        return new HandlerToken<Action<object>>(RemoveDisplayedChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddDisplayedChangedHandler"/> added.</summary>
    public void RemoveDisplayedChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _displayedChanged -= handler;
    }

    /// <summary>
    /// Called when this control started or stopped being visible to the user, either because of
    /// its own flag or because of a container or a window above it. Controls that animate override
    /// this to start and stop their clock.
    /// </summary>
    /// <remarks>
    /// The call is how a control learns about a hidden ancestor, or about the window closing,
    /// without watching them itself: <see cref="UpdateDisplayed"/> walks the subtree from whatever
    /// changed.
    /// </remarks>
    protected virtual void OnDisplayedChanged() => _displayedChanged?.Invoke(this);

    /// <summary>
    /// Re-reads <see cref="EffectiveVisible"/> and <see cref="IsDisplayed"/> and, when either
    /// changed, tells this control and then its whole subtree. Every path that can change the
    /// answer - a visibility flag, a new parent, a new host, the window being shown or closed -
    /// ends here.
    /// </summary>
    internal void UpdateDisplayed()
    {
        bool effective = EffectiveVisible;
        bool displayed = IsDisplayed;
        if (effective == _effectiveVisible && displayed == _displayed)
        {
            return;
        }

        _effectiveVisible = effective;
        _displayed = displayed;
        OnDisplayedChanged();

        if (_controls is not { Count: > 0 } children)
        {
            return;
        }

        for (int i = 0; i < children.Count; i++)
        {
            children[i].UpdateDisplayed();
        }
    }

    /// <summary>
    /// Re-reads <see cref="EffectiveEnabled"/> and, when it changed, tells this control and then
    /// its whole subtree. Every path that can change the answer - the local value and the parent
    /// link - ends here, so a child never has to watch its ancestors. A raw change that resolves
    /// to the same answer returns before notifying or recursing.
    /// </summary>
    private void UpdateEffectiveEnabled()
    {
        bool enabled = EffectiveEnabled;
        if (enabled == _effectiveEnabled)
        {
            return;
        }

        _effectiveEnabled = enabled;
        if (!enabled && IsFocused)
        {
            Host?.SetFocus(null);
        }

        OnEnabledChanged();

        // Disabled is a kind of inert, so this answer moved with it and the subtree has to hear
        // about that as well. The walk down is the inert update's own, so it is run once here rather
        // than repeated for each child below.
        UpdateEffectiveInert();

        if (_controls is not { Count: > 0 } children)
        {
            return;
        }

        for (int i = 0; i < children.Count; i++)
        {
            children[i].UpdateEffectiveEnabled();
        }
    }

    /// <summary>
    /// Re-reads <see cref="EffectiveInert"/> and, when it changed, tells this control and then its
    /// whole subtree - and gives up the focus if this control held it, because a control nothing
    /// can reach must not keep it.
    /// </summary>
    /// <remarks>
    /// Every path that can change the answer - the local <see cref="Inert"/> value, the parent link,
    /// and <see cref="EffectiveEnabled"/> moving with it - ends here, so a child never has to watch
    /// its ancestors. A change that resolves to the same answer returns before notifying or
    /// recursing, which is why a disabled container's own cascade does not walk its subtree twice.
    /// </remarks>
    private void UpdateEffectiveInert()
    {
        bool inert = EffectiveInert;
        if (inert == _effectiveInert)
        {
            return;
        }

        _effectiveInert = inert;
        if (inert && IsFocused)
        {
            Host?.SetFocus(null);
        }

        OnInertChanged();

        if (_controls is not { Count: > 0 } children)
        {
            return;
        }

        for (int i = 0; i < children.Count; i++)
        {
            children[i].UpdateEffectiveInert();
        }
    }

    /// <summary>
    /// Called after <see cref="Bounds"/> changed, with the new rectangle already in place and before
    /// the area the control used to cover is queued for repaint. The default raises
    /// <see cref="AddBoundsChangedHandler"/>, re-runs layout and repaints.
    /// </summary>
    protected virtual void OnBoundsChanged()
    {
        _boundsChanged?.Invoke(this);
        PerformLayout();
        Invalidate();
    }

    private static float Clamp(float value, float min, float max)
    {
        if (max < min)
        {
            max = min;
        }

        return MathF.Min(MathF.Max(value, min), max);
    }

    /// <summary>
    /// Releases everything the control owns: the resources registered with <see cref="Own{T}"/>, in
    /// reverse order of registration, and then each child, which is detached from this control and
    /// disposed in turn.
    /// </summary>
    /// <remarks>
    /// The control is not taken out of its own parent's <see cref="Controls"/>, so disposing part of
    /// a tree leaves the parent holding a disposed child: remove it as well. Disposing twice does
    /// nothing the second time, which is what makes it safe for a container to dispose a child that
    /// the application also disposes.
    /// </remarks>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// The extensible half of <see cref="Dispose()"/>: releases the control's children and owned
    /// resources when <paramref name="disposing"/> is true, and marks it disposed either way.
    /// </summary>
    /// <param name="disposing">
    /// True when called from <see cref="Dispose()"/>; false would be a finalizer, which this class
    /// does not have.
    /// </param>
    /// <remarks>
    /// A derived control that holds state of its own releases it here and calls the base
    /// implementation, rather than overriding <see cref="Dispose()"/>.
    /// </remarks>
    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (disposing)
        {
            // Before the resources go, so a handler can still cancel its work and read the
            // control. The guard above is what limits this to one call for a control disposed
            // twice.
            _disposing?.Invoke(this);

            // This control's own realization, never the description that produced it: a
            // BackdropFilter may be shared with controls that are still painting.
            _backdrop?.Dispose();
            _backdrop = null;
            _backdropFilter = null;
            Host?.InvalidateBackdropCache();

            if (_resources is not null)
            {
                // Reverse order, so whatever was built on top of something else goes first.
                for (int i = _resources.Count - 1; i >= 0; i--)
                {
                    _resources[i].Dispose();
                }

                _resources = null;
            }

            if (_controls is not null)
            {
                var children = _controls.ToArray();
                _controls.Clear();
                foreach (var child in children)
                {
                    child.Parent = null;
                    child.Dispose();
                }

                _controls = null;
            }
        }
    }
}
