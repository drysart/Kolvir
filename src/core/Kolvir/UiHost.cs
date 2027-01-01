using System.Diagnostics;
using Kolvir.Undo;
using SkiaSharp;

namespace Kolvir;

/// <summary>
/// The platform-independent heart of the UI library. A host adapter (WinForms, WPF,
/// Win32, Cocoa, X11, SDL, ...) owns an <see cref="UiHost"/>, forwards input and
/// calls <see cref="Paint"/> whenever <see cref="AddInvalidatedHandler"/> fires.
/// </summary>
public sealed class UiHost
{
    /// <summary>
    /// How far one wheel detent scrolls, in logical pixels. A backend converts its native wheel
    /// units with this, so a detent moves the same distance on every platform.
    /// </summary>
    public const float WheelPixelsPerDetent = 48f;

    private Action<object>? _invalidated;
    private Action<object>? _framePainted;
    private Action<object>? _cursorChanged;

    /// <summary>Handlers that run at the start of every frame any host draws.</summary>
    private static Action<UiHost>? _frameStarting;

    /// <summary>Handlers that run once a host has finished arranging its tree.</summary>
    private static Action<UiHost>? _layoutCompleted;

    /// <summary>Ends the pass that is already completing, so a handler cannot start another one.</summary>
    private static bool _raisingLayoutCompleted;

    /// <summary>True while this host is inside <see cref="PerformLayout"/>.</summary>
    private bool _performingLayout;

    private static int _paintDepth;
    private Window? _window;
    private UiHost? _windowHost;
    private SKPoint _originInWindowHost;
    private IDisposable? _windowShownToken;
    private IDisposable? _windowClosedToken;
    private Action<object, ContextMenuEventArgs>? _contextMenuOpening;
    private readonly Selection _selection;
    private Control? _root;
    private MenuBarView? _menuBar;
    private List<Control>? _overlays;
    private List<IInputSink>? _inputSinks;

    /// <summary>The keys whose press an input sink took, and the sink that took it.</summary>
    private Dictionary<Key, IInputSink>? _keysTakenBySinks;
    private SKSize _clientSize;
    private Control? _hovered;
    private readonly List<Control> _hoverChain = [];
    private readonly List<Control> _previousHoverChain = [];

    /// <summary>
    /// The buffers a routed event's path is built in, one per nesting level of <see cref="Route"/>,
    /// kept between events and grown only when a path is deeper than that level has seen.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="ProcessMouseMove"/> runs at pointer rate and a move is routed like any other event,
    /// so a fresh array per route would be an allocation per pointer move - the cost section 8 of
    /// `dev-docs/INPUT.md` names. The buffers therefore live on the host, the same way the hover
    /// chain above does, and a steady pointer or keyboard stream allocates none of them.
    /// </para>
    /// <para>
    /// They are one per nesting level rather than one, because <see cref="Route"/> is not
    /// reentrancy-free: a key or bubble handler can call <see cref="ProcessKeyDown"/>,
    /// <see cref="ProcessMouseDown"/> or <see cref="ProcessContextMenu"/> again, and the inner walk
    /// must not rewrite the path the outer walk is still reading. That is the same separation the
    /// two hover chains keep between the previous and the current one, extended to as many levels as
    /// handlers actually nest. Each buffer is only overwritten by a walk of its own level, which
    /// starts after the previous walk at that level has finished.
    /// </para>
    /// </remarks>
    private readonly List<Control[]?> _inputPaths = [];

    /// <summary>How many <see cref="Route"/> walks are running on this host, nested ones included.</summary>
    private int _inputPathDepth;
    private Control? _captured;

    /// <summary>
    /// The control the open press landed on, where it landed, and how many clicks the platform
    /// counted it as - everything the release needs to decide whether it completed a click.
    /// </summary>
    private Control? _pressTarget;
    private SKPoint _pressLocation;
    private int _pressClickCount = 1;
    private MouseButtons _pressedButtons;
    private Modifiers _pointerModifiers;
    private bool _contextMenuSuppressed;
    private Control? _focused;
    private SKPoint? _mousePosition;
    private Control? _selectionOwner;
    private Cursor _cursor = Cursor.Default;
    private SKPoint _selectionOrigin;
    private bool _selecting;
    private bool _draggingSelection;
    private Union<SKColor, ThemeColor, InheritedValue> _clearColor = PropertyValue.Inherited;
    private SKRegion _dirty = new();
    private SKRegion _painting = new();
    private bool _dirtyAll = true;

    /// <summary>
    /// The controls in this host's trees that carry a realized frost, in tree order, and whether the
    /// list still describes the tree.
    /// </summary>
    /// <remarks>
    /// Rebuilt when something structural, visible or filter-shaped changes and kept until then, so
    /// the rule below walks the tree once per change rather than once per frame. Each control's
    /// surface rectangle is resolved when the list is used rather than when it is built, because a
    /// scrolled container moves its children without changing their bounds. Nothing is bucketed or
    /// indexed: the expected population is a handful of controls, and section 4.2 of the backdrop
    /// design note records that this is deliberately not engineered around.
    /// </remarks>
    private readonly List<Control> _frosted = [];
    private readonly List<FrostedBounds> _frostedBounds = [];
    private bool _frostedStale = true;

    /// <summary>
    /// True once any control on this host has held a backdrop filter. Monotone: it is set when one
    /// is assigned and when a control carrying one is attached, and never cleared.
    /// </summary>
    /// <remarks>
    /// It is what makes "an application that never uses a backdrop filter pays nothing" literally
    /// true rather than nearly true. The cache above goes stale on every reparent and every
    /// visibility change, and rebuilding it is a walk of the whole tree; an application that has
    /// never assigned a filter would otherwise pay that walk on the first partial frame after
    /// ordinary VDOM activity. This flag is checked before the cache is consulted at all, so it can
    /// only ever over-report - it never suppresses a rebuild that was needed.
    /// </remarks>
    private bool _frostSeen;

    /// <summary>How many times the frosted-control list has been rebuilt from the tree.</summary>
    internal int BackdropCollections { get; private set; }

    /// <summary>One frosted control's repaint rectangle in surface coordinates and its reach.</summary>
    private readonly struct FrostedBounds
    {
        public FrostedBounds(SKRectI bounds, float reach)
        {
            Bounds = bounds;
            Reach = reach;
        }

        /// <summary>The control's bounds in surface coordinates.</summary>
        public SKRectI Bounds { get; }

        /// <summary>How far inside those bounds the control's pixels depend on the surface.</summary>
        public float Reach { get; }
    }

    /// <summary>
    /// The largest reach that is inflated and compared as a finite number. Anything beyond it is
    /// treated as unbounded, which is both safe and necessary: inflating a rectangle by an enormous
    /// float overflows the integer arithmetic it is about to be given to.
    /// </summary>
    private const float MaxFiniteReach = 1 << 20;

    /// <summary>
    /// How many rounds of queued arrangements one frame runs before giving up on a container that
    /// keeps asking for itself.
    /// </summary>
    private const int MaxArrangementPasses = 8;

    private bool _layoutPending;
    private readonly List<Control> _arrangeQueue = new();

    // A frame was asked for since the last paint, even when no damage is known yet. A layout
    // request is exactly that shape: the pass that decides the damage runs inside the frame, so
    // there is nothing to add to the dirty region when the frame is asked for. It is separate from
    // the dirty region because a requested frame whose pass moves nothing must paint nothing, while
    // a frame the backend asks for unprompted must still produce a complete frame.
    private bool _frameRequested;

    // The debug paint's live damage: one entry per invalidation, and the moment its red is due to
    // go. A null region means the whole surface, resolved when it is drawn rather than when it was
    // asked for, so a client resize during a hold never leaves an entry describing the old surface.
    // The list is UI-thread-only, like the dirty region it mirrors.
    private readonly LinkedList<DebugFlash> _debugFlashes = new();

    // The only reference to the expiry wait, and the only value any code may dispose: RetireDebugTimer
    // disposes it and clears the field in that order, so a non-null timer is always live. The list and
    // both fields are UI-thread-only, like the dirty region they mirror.
    private Timer? _debugFlashTimer;

    // Set once the window closes. A closed host has no surface to flash, so it records nothing more;
    // a control invalidating from a closing or disposing handler is a normal shape and must not
    // resurrect the list - or schedule a wait on a backend that is about to be released.
    private bool _debugFlashesStopped;

    // The theme font generation the tree was last laid out for. A control resolves its font when it
    // measures and paints, so a theme font change needs no rebuild - only another layout pass, which
    // this one int compare asks for.
    private int _themeFontVersion = Theme.FontVersion;

    /// <summary>
    /// Creates a host with an empty tree, no window and no services. A backend fills those in as it
    /// attaches the host to a window.
    /// </summary>
    public UiHost() => _selection = new Selection(this);

    /// <summary>Adds a handler that runs when the UI needs to be repainted.</summary>
    public IDisposable AddInvalidatedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _invalidated += handler;
        return new HandlerToken<Action<object>>(RemoveInvalidatedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddInvalidatedHandler"/> added.</summary>
    public void RemoveInvalidatedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _invalidated -= handler;
    }

    /// <summary>Adds a handler that runs once a frame has been painted.</summary>
    /// <remarks>
    /// The handler is told about the frame that has just finished, so it reads
    /// <see cref="LastFrameTime"/>, <see cref="LastFrameArea"/> and <see cref="FrameCount"/> to see
    /// what that frame cost and covered. The paint has already taken the dirty region by then, so
    /// anything the handler invalidates is painted by the next frame rather than lost - which is
    /// what lets a control display the cost of the frame that drew it.
    /// </remarks>
    public IDisposable AddFramePaintedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _framePainted += handler;
        return new HandlerToken<Action<object>>(RemoveFramePaintedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddFramePaintedHandler"/> added.</summary>
    public void RemoveFramePaintedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _framePainted -= handler;
    }

    /// <summary>
    /// Adds a handler that runs at the start of a frame, before that frame is laid out and drawn.
    /// </summary>
    /// <param name="handler">What to run; it is told which host is about to draw.</param>
    /// <returns>A token that removes the handler when disposed.</returns>
    /// <remarks>
    /// <para>
    /// This is the point at which the tree still can change: the layout pass and the dirty region are
    /// both decided after these handlers have run, so a control created here is laid out and drawn by
    /// the frame that is starting rather than the one after it. Work that only wants to know what was
    /// drawn uses <see cref="AddFramePaintedHandler"/> instead.
    /// </para>
    /// <para>
    /// Static because the work that needs it is process-wide rather than per window - a virtual-DOM
    /// mount can exist before any window holds it - and because every handler is told which host is
    /// drawing, so a handler that does care can narrow to one. Handlers run on the UI thread, once per
    /// host per frame; an application with two windows painting runs them twice, which is why they must
    /// be cheap and idempotent.
    /// </para>
    /// </remarks>
    public static IDisposable AddFrameStartingHandler(Action<UiHost> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _frameStarting += handler;
        return new HandlerToken<Action<UiHost>>(RemoveFrameStartingHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddFrameStartingHandler"/> added.</summary>
    /// <param name="handler">The handler to remove.</param>
    public static void RemoveFrameStartingHandler(Action<UiHost> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _frameStarting -= handler;
    }

    /// <summary>
    /// Adds a handler that runs once a host has finished arranging its tree.
    /// </summary>
    /// <param name="handler">What to run; it is told which host completed.</param>
    /// <returns>A token that removes the handler when disposed.</returns>
    /// <remarks>
    /// <para>
    /// It runs after <see cref="PerformLayout"/> has arranged the menu bar, the root and the
    /// overlays, and after the arrangements the last frame queued through
    /// <see cref="RequestLayout(Control)"/> have run, so the tree a handler reads is the one the
    /// next paint will draw. A pass that arranged nothing does not raise it, which is what makes a handler
    /// that only cares about geometry free on a frame that changed nothing.
    /// </para>
    /// <para>
    /// It also runs when a scroll container moves its content without a layout pass. Scrolling
    /// slides content under a viewport that does not move, so a scroll deliberately does not
    /// re-arrange the children - but it does change what the last layout put on screen, and a
    /// handler that answers "what can the user see" has to hear about it. The event therefore means
    /// "the geometry the last layout produced is settled", and both cases settle it.
    /// </para>
    /// <para>
    /// Static because the work that needs it is process-wide: a feature can subscribe before any
    /// window exists, and every handler is told which host completed so a handler that cares can
    /// narrow to one. Handlers run on the UI thread once per pass per host, in subscription order; a
    /// handler that throws stops those after it and the exception reaches
    /// <see cref="Application.AddUnhandledExceptionHandler"/> through the caller's guard, as the other
    /// handler pairs do. A handler cannot start another pass of the same notification: a
    /// <see cref="PerformLayout"/> called from one completes normally but does not raise this event
    /// again, so a handler that moves a control cannot recurse. The next pass reports the change.
    /// </para>
    /// </remarks>
    public static IDisposable AddLayoutCompletedHandler(Action<UiHost> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _layoutCompleted += handler;
        return new HandlerToken<Action<UiHost>>(RemoveLayoutCompletedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddLayoutCompletedHandler"/> added.</summary>
    public static void RemoveLayoutCompletedHandler(Action<UiHost> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _layoutCompleted -= handler;
    }

    /// <summary>
    /// Tells the layout handlers that this host has finished arranging. Called by a completed pass
    /// and by a scroll that changed what the last pass put on screen.
    /// </summary>
    /// <remarks>
    /// The flag is what keeps a handler from starting another pass of the same notification - a
    /// handler is allowed to call <see cref="PerformLayout"/>, and the call completes, it just does
    /// not raise the event again - and it is restored rather than cleared because a layout can run
    /// from inside another one. An exception from a handler is deliberately left to the caller's
    /// guard: the pass is already complete, so nothing is half-arranged.
    /// </remarks>
    internal void NotifyLayoutCompleted()
    {
        if (_layoutCompleted is null || _raisingLayoutCompleted)
        {
            return;
        }

        _raisingLayoutCompleted = true;
        try
        {
            _layoutCompleted(this);
        }
        finally
        {
            _raisingLayoutCompleted = false;
        }
    }

    /// <summary>True while any host is inside <see cref="Paint"/>.</summary>
    /// <remarks>
    /// <para>
    /// A backend owns the surface it hands to <see cref="Paint"/> and keeps using it after the call
    /// returns - it presents or restores the canvas there. Destroying a window during that call
    /// disposes the surface the backend is still holding, which is a native use-after-free rather
    /// than a managed exception. A frame-starting handler is the ordinary way to ask for a close, and
    /// it runs inside the paint, so teardown reads this and defers itself to the next loop turn.
    /// </para>
    /// <para>
    /// Static and counted: a paint is a process-wide UI-thread operation, a nested paint still holds
    /// the outer surface, and a handler that closes a different window must not tear down while any
    /// paint is in flight. It is false outside <see cref="Paint"/>, which is where the deferred work
    /// runs.
    /// </para>
    /// </remarks>
    public static bool IsPainting => Volatile.Read(ref _paintDepth) > 0;

    /// <summary>Adds a handler that runs when the control under the pointer requests a different cursor.</summary>
    public IDisposable AddCursorChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _cursorChanged += handler;
        return new HandlerToken<Action<object>>(RemoveCursorChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddCursorChangedHandler"/> added.</summary>
    public void RemoveCursorChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _cursorChanged -= handler;
    }

    /// <summary>
    /// Adds a handler that runs before a context menu is shown, so an application can supply one
    /// for a control that carries no <see cref="Control.ContextMenu"/> of its own.
    /// </summary>
    public IDisposable AddContextMenuOpeningHandler(Action<object, ContextMenuEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _contextMenuOpening += handler;
        return new HandlerToken<Action<object, ContextMenuEventArgs>>(RemoveContextMenuOpeningHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddContextMenuOpeningHandler"/> added.</summary>
    public void RemoveContextMenuOpeningHandler(Action<object, ContextMenuEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _contextMenuOpening -= handler;
    }

    /// <summary>The root of the control tree.</summary>
    public Control? Root
    {
        get => _root;
        set
        {
            if (ReferenceEquals(_root, value))
            {
                return;
            }

            if (_focused is not null)
            {
                SetFocus(null);
            }

            SetHovered(null);
            _captured = null;
            _pressTarget = null;
            _selecting = false;
            _draggingSelection = false;
            ClearSelection();

            if (_overlays is not null)
            {
                foreach (var overlay in _overlays)
                {
                    overlay.AttachHost(null);
                }

                _overlays.Clear();
            }

            _root?.AttachHost(null);
            _root = value;
            _root?.AttachHost(this);

            PerformLayout();
            Invalidate();
        }
    }

    /// <summary>
    /// The window-scoped service provider, assigned by the <see cref="Window"/> that owns this
    /// host. Null when a host is used standalone, as the harnesses do.
    /// </summary>
    public IServiceProvider? Services { get; set; }

    /// <summary>
    /// The window this host draws, or null when the host is used standalone. Assigned by
    /// <see cref="Window"/> so that code inside a control can parent dialogs on its window.
    /// </summary>
    /// <remarks>
    /// The host follows the window's own lifecycle: the tree is told when the window appears, so a
    /// control that was waiting to be seen (the marquee progress bar, the caret) can start, and
    /// again when it closes, so nothing is left ticking for a window nobody is looking at.
    /// </remarks>
    public Window? Window
    {
        get => _window;
        set
        {
            if (ReferenceEquals(_window, value))
            {
                return;
            }

            DetachWindow();
            _window = value;

            if (value is not null)
            {
                _windowShownToken = value.AddShownHandler(OnWindowDisplayChanged);
                _windowClosedToken = value.AddClosedHandler(OnWindowClosed);
            }

            _root?.UpdateDisplayed();
        }
    }

    private void OnWindowDisplayChanged(object sender) => _root?.UpdateDisplayed();

    private void OnWindowClosed(object sender)
    {
        DetachWindow();

        // The surface is going away with the window, so nothing is left to keep red, and nothing
        // more is recorded: a disposing control invalidating from its own teardown is a normal
        // shape, and it must not rebuild the list or schedule a wait at a window with no surface.
        _debugFlashesStopped = true;
        DrainDebugFlashes(raiseInvalidated: false);

        _root?.UpdateDisplayed();
    }

    private void DetachWindow()
    {
        _windowShownToken?.Dispose();
        _windowClosedToken?.Dispose();
        _windowShownToken = null;
        _windowClosedToken = null;
    }

    /// <summary>
    /// The host of the window this host belongs to: this host for one a window draws into, and the
    /// window's host for one a platform popup window draws into.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A popup is a surface of its own, so its host has no <see cref="Window"/> and is not the
    /// window's client space either. What a platform layer needs is both of the things it lacks:
    /// the window, because that is what owns the surface and what converts to screen pixels, and
    /// where the popup's own top left corner sits inside it, because everything the popup draws and
    /// hit tests is positioned in the popup's coordinates.
    /// </para>
    /// <para>
    /// It is deliberately not <see cref="Window"/> that carries this. A host's <see cref="Window"/>
    /// says which window the host draws, and a popup host draws a popup - so the two facts are
    /// separate rather than one property that would have to mean two things.
    /// </para>
    /// </remarks>
    internal UiHost WindowHost => _windowHost ?? this;

    /// <summary>The origin of this host's client space in <see cref="WindowHost"/>'s client space.</summary>
    internal SKPoint OriginInWindowHost => _originInWindowHost;

    /// <summary>
    /// Records where a popup window's host sits in the window that owns it: the window's host, and
    /// the popup's top left corner in that host's coordinates. Called by the popup layer as it
    /// hands a surface to the platform.
    /// </summary>
    internal void PlaceInWindow(UiHost windowHost, SKPoint origin)
    {
        _windowHost = windowHost;
        _originInWindowHost = origin;
    }

    /// <summary>Resolves <typeparamref name="TService"/> from <see cref="Services"/>, or null when there is none.</summary>
    /// <typeparam name="TService">The service to resolve.</typeparam>
    public TService? GetService<TService>() where TService : class =>
        Services?.GetService(typeof(TService)) as TService;

    /// <summary>Size of the drawable area in logical pixels (96 DPI).</summary>
    public SKSize ClientSize => _clientSize;

    /// <summary>
    /// The colour the host clears the surface with: a literal <see cref="SKColor"/>, a palette
    /// <see cref="ThemeColor"/> role, or <see cref="PropertyValue.Inherited"/> for the theme's
    /// background.
    /// </summary>
    /// <remarks>
    /// The property reports what was assigned, not what is painted. Read
    /// <see cref="EffectiveClearColor"/> for the colour the surface is cleared with. Nothing is
    /// assigned by default, which follows <see cref="ThemeColor.Background"/>, so the window follows
    /// the theme on its own; a role is resolved when it is read, so a palette swap recolours the
    /// next frame.
    /// </remarks>
    public Union<SKColor, ThemeColor, InheritedValue> ClearColor
    {
        get => _clearColor;
        set => _clearColor = value;
    }

    /// <summary>
    /// The colour the surface is cleared with: the assignment, else
    /// <see cref="ThemeColor.Background"/>.
    /// </summary>
    /// <remarks>
    /// A literal colour is returned as it is and a role is resolved through
    /// <see cref="Theme.ColorOf"/> on every read, so a palette swap is a repaint rather than a
    /// rebuild. A backend that erases the window natively asks the same question through this
    /// property, so the platform and the application agree on what the window is cleared with.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// <see cref="ClearColor"/> was assigned <c>default</c>, so it holds no case.
    /// </exception>
    public SKColor EffectiveClearColor
    {
        get
        {
            _clearColor.ThrowIfUnspecified();

            if (_clearColor.TryGetValue<SKColor>(out var literal))
            {
                return literal;
            }

            return _clearColor.TryGetValue<ThemeColor>(out var role)
                ? Theme.ColorOf(role)
                : Theme.ColorOf(ThemeColor.Background);
        }
    }

    /// <summary>The control that holds the keyboard focus, or null when no control does.</summary>
    public Control? FocusedControl => _focused;

    /// <summary>
    /// The control that currently owns a selection of its own, such as a text box with a caret,
    /// or null when the host's own <see cref="Selection"/> is the only selection.
    /// </summary>
    public Control? SelectionOwner => _selectionOwner;

    /// <summary>The control the pointer is over, or null when it is over none.</summary>
    public Control? HoveredControl => _hovered;

    /// <summary>
    /// Where the pointer was the last time it moved over this host, in client coordinates, or null
    /// when it has not moved over it since it last left. A tool tip is placed against this rather
    /// than against the control that owns it, so the tip appears where the user is looking.
    /// </summary>
    public SKPoint? MousePosition => _mousePosition;

    /// <summary>
    /// The control that took the pointer with <see cref="CaptureMouse"/>, or null when nothing has
    /// it. While a control is captured, pointer moves, the button release and wheel turns go to it
    /// wherever the pointer is.
    /// </summary>
    public Control? CapturedControl => _captured;

    /// <summary>The cursor the control under the pointer asked for.</summary>
    /// <remarks>
    /// A control reports the cursor for a point through <see cref="Control.GetCursorAt"/>, and the
    /// backend sets the platform cursor from this when <see cref="AddCursorChangedHandler"/> fires.
    /// </remarks>
    public Cursor Cursor => _cursor;

    /// <summary>
    /// The selection driven by pointer input. It can span several controls, so it lives here
    /// rather than in a control.
    /// </summary>
    public Selection Selection => _selection;

    /// <summary>
    /// Text inserted at a block boundary between pieces that different controls contribute when a
    /// selection is copied. Defaults to a newline. Inline controls contribute no separator; a block
    /// control inserts one separator next to each adjacent selected control, with a single
    /// separator between two adjacent blocks.
    /// </summary>
    public string SelectionTextSeparator { get; set; } = "\n";

    /// <summary>
    /// Distance in logical pixels the pointer must travel after a press before the press turns
    /// into a selection. Keeps plain clicks reaching links, buttons and text boxes.
    /// </summary>
    public float SelectionDragThreshold { get; set; } = 3f;

    /// <summary>
    /// Distance in logical pixels the pointer may travel between a press and its release and still
    /// complete a click. A release further than this from its press is the end of a drag, so the
    /// control under it raises no click for it.
    /// </summary>
    public float DragThreshold { get; set; } = 4f;

    /// <summary>Updates the logical client size and re-runs layout when it changed.</summary>
    /// <remarks>
    /// The layout pass is deferred to the next frame rather than run here, for the reason
    /// <see cref="RequestLayout()"/> gives: a resize arrives as a stream of sizes and the tree needs
    /// one pass for the size that gets painted.
    /// </remarks>
    public void SetClientSize(float width, float height)
    {
        width = MathF.Max(0f, width);
        height = MathF.Max(0f, height);

        if (MathF.Abs(width - _clientSize.Width) < 0.01f && MathF.Abs(height - _clientSize.Height) < 0.01f)
        {
            return;
        }

        _clientSize = new SKSize(width, height);

        // A resize is one of the few changes that really is the whole surface: the root's rectangle
        // and every layout under it changed, and the clear colour now covers pixels that did not
        // exist a moment ago. Layout damage is local, but a resize is not a layout.
        Invalidate();
        RequestLayout();
    }

    /// <summary>
    /// Marks the next frame as needing a whole-tree layout pass, and asks for that frame.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Deferred and coalesced on purpose, because the things that ask are streams rather than
    /// events. A dragged window edge delivers a size every few milliseconds, and a text box assigns
    /// its <see cref="Control.Text"/> once per keystroke; each pass lays the whole tree out again,
    /// so running one per change means the tree is laid out dozens of times for frames nobody ever
    /// sees. Marking the frame dirty instead means every change that arrives before the next paint
    /// costs a flag, and the pass runs once, for the tree that is actually drawn.
    /// </para>
    /// <para>
    /// The request asks for a frame but records no damage: the pass that decides what moved runs
    /// inside that frame, and it accumulates the areas its controls left and now cover. A pass that
    /// moves nothing therefore damages nothing, and a pass that moves three controls damages their
    /// neighbourhoods rather than the window. Only the things that are not layout - a resize, a
    /// theme change, the first paint after a tree arrives - still invalidate the whole surface.
    /// </para>
    /// </remarks>
    internal void RequestLayout()
    {
        _layoutPending = true;
        RequestFrame();
    }

    /// <summary>Asks for a frame without recording any damage, coalescing repeat requests.</summary>
    private void RequestFrame()
    {
        if (_frameRequested)
        {
            return;
        }

        _frameRequested = true;
        _invalidated?.Invoke(this);
    }

    /// <summary>
    /// The menu bar drawn inside the window, or null for a window with no in-window bar.
    /// </summary>
    /// <remarks>
    /// The bar belongs to the window rather than to the tree, so the host arranges it across the top
    /// of the client area and gives the root everything below it. A backend that hands its menus to
    /// the platform instead - macOS, which owns the system-wide bar - leaves this null.
    /// </remarks>
    public MenuBarView? MenuBar
    {
        get => _menuBar;
        set
        {
            if (ReferenceEquals(_menuBar, value))
            {
                return;
            }

            if (_menuBar is { } previous)
            {
                _menuBar = null;
                previous.AttachHost(null);
            }

            _menuBar = value;

            if (_menuBar is { } bar)
            {
                bar.AttachHost(this);
            }

            // A bar arriving or leaving is a structural change, not a layout move: a bar removed
            // from a window with no tree is not arranged again, so nothing else would repaint the
            // area it covered. The pass below then damages only what it actually moved.
            Invalidate();
            RequestLayout();
        }
    }

    /// <summary>
    /// Asks for one control's own layout to run again before the next frame is painted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A splitter being dragged asks for this on every pointer move, and a pointer reports far more
    /// often than a screen refreshes. Laying the container out inside the request would arrange the
    /// subtree in the moving panel once per report, for frames nobody ever sees; queueing it folds
    /// every request between two paints into the one pass that is actually drawn.
    /// </para>
    /// <para>
    /// Only the control that asked is laid out, and only if it is still in this window when the
    /// frame comes. Its own bounds did not change - nothing above it has to look at it again - so
    /// this is not the whole-tree pass <see cref="SetClientSize"/> defers, which is why hit testing
    /// does not wait for it either: the pointer is being captured by the control doing the asking.
    /// </para>
    /// </remarks>
    /// <param name="control">The control that has to arrange its own children again.</param>
    public void RequestLayout(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);

        if (!control.ArrangeRequested)
        {
            control.ArrangeRequested = true;
            _arrangeQueue.Add(control);
        }

        // The pass is what decides which children moved, so asking for a frame is all this can do
        // here; the areas its arrangement leaves and covers are collected by the pass itself.
        RequestFrame();
    }

    /// <summary>Runs the layouts that were asked for since the last frame.</summary>
    /// <remarks>
    /// Arranging a control can ask for another one - the panels inside a splitter, a list that
    /// refilled itself - so this repeats until nothing is left asking. The bound is there because a
    /// container that asked for itself on every pass would otherwise never let a frame happen.
    /// </remarks>
    private void FlushArrangements()
    {
        var arranged = false;

        for (int pass = 0; pass < MaxArrangementPasses && _arrangeQueue.Count > 0; pass++)
        {
            // A pass remembers the sizes it measured, so it has to know it is a new one, exactly as
            // a whole-tree pass does.
            Control.BeginLayoutEpoch();

            var queued = _arrangeQueue.ToArray();
            _arrangeQueue.Clear();

            foreach (var control in queued)
            {
                control.ArrangeRequested = false;

                // The control may have left this window, or been disposed, since it asked.
                if (ReferenceEquals(control.Host, this))
                {
                    control.PerformLayout();
                    arranged = true;
                }
            }
        }

        foreach (var control in _arrangeQueue)
        {
            control.ArrangeRequested = false;
        }

        _arrangeQueue.Clear();

        // This runs from Paint and from a press as well as from the whole-tree pass, and each is a
        // pass that moved controls without one. The whole-tree pass notifies for itself once it
        // returns, so this only speaks for the runs that stand alone.
        if (arranged && !_performingLayout)
        {
            NotifyLayoutCompleted();
        }
    }

    /// <summary>Arranges the menu bar across the top of the client area and the root below it.</summary>
    public void PerformLayout()
    {
        // A pass can run from inside a handler - hit testing asks for one when a size arrived since
        // the last frame - so the flag is saved and restored rather than cleared.
        bool wasPerformingLayout = _performingLayout;
        _performingLayout = true;

        try
        {
            _layoutPending = false;

            // A pass remembers the sizes it measured, so it needs to know when it is a new one.
            Control.BeginLayoutEpoch();

            // A theme font assigned after the controls exist changes how much room their text needs. The
            // controls resolve the font themselves, so all the tree needs is to be told that caches
            // derived from the old one are stale; the pass below re-measures everything anyway.
            if (_themeFontVersion != Theme.FontVersion)
            {
                _themeFontVersion = Theme.FontVersion;
                _root?.InvalidateAppearanceTree();
                _menuBar?.InvalidateAppearanceTree();
                _root?.PerformLayoutTree();
                _menuBar?.PerformLayoutTree();
            }

            var top = 0f;
            var arranged = false;

            if (_menuBar is { } menuBar)
            {
                var size = menuBar.Measure(new SKSize(_clientSize.Width, _clientSize.Height));
                top = MathF.Min(size.Height, _clientSize.Height);

                // Handing a control its rectangle is what arranges it, whether the rectangle is new or
                // the one it already had: a bar whose own box is unchanged still has to arrange its
                // items again when one of them grew. Asking for a second pass here would arrange them
                // twice.
                menuBar.SetArrangedBounds(new SKRect(0f, 0f, _clientSize.Width, top));
                arranged = true;
            }

            if (_root is null)
            {
                // The bar is the only thing this pass can have arranged. A host with neither a bar nor
                // a tree has arranged nothing, and the event promises not to fire for that.
                if (arranged)
                {
                    NotifyLayoutCompleted();
                }

                return;
            }

            _root.SetArrangedBounds(new SKRect(0f, top, _clientSize.Width, _clientSize.Height));

            if (_overlays is not null)
            {
                foreach (var overlay in _overlays)
                {
                    overlay.PerformLayout();
                }
            }

            // Whoever asked for this pass expects the tree to be arranged when it returns, including the
            // controls that asked for their own arrangement since the last frame.
            FlushArrangements();

            NotifyLayoutCompleted();
        }
        finally
        {
            _performingLayout = wasPerformingLayout;
        }
    }

    /// <summary>
    /// Controls painted above the tree and hit tested before it, in the order they were added.
    /// </summary>
    /// <remarks>
    /// An overlay is positioned in host coordinates by whoever owns it rather than by layout, so
    /// this is how a popup gets drawn inside the window when the platform cannot give it a window
    /// of its own. It still belongs to this host, so it resolves services and themes normally.
    /// </remarks>
    public IReadOnlyList<Control> Overlays =>
        _overlays ?? (IReadOnlyList<Control>)Array.Empty<Control>();

    /// <summary>Adds a control to the overlay layer, on top of the ones already there.</summary>
    public void AddOverlay(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);

        if (control.Parent is not null)
        {
            throw new ArgumentException("An overlay cannot be a child of another control.", nameof(control));
        }

        _overlays ??= new List<Control>(2);

        if (_overlays.Contains(control))
        {
            return;
        }

        _overlays.Add(control);
        control.AttachHost(this);
        control.PerformLayout();
        Invalidate();
    }

    /// <summary>Removes a control from the overlay layer.</summary>
    public void RemoveOverlay(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);

        if (_overlays is null || !_overlays.Remove(control))
        {
            return;
        }

        control.AttachHost(null);
        Invalidate();
    }

    /// <summary>
    /// Whether the backend keeps the pixels of the previous frame between paints, so a paint only
    /// has to cover the area that was invalidated. Off by default, because a backend that
    /// rasterizes the whole surface every frame - GTK4's CPU path and the headless renderer both
    /// do - would be left with blank patches where the retained content should be. Turn it on only
    /// when <see cref="Paint"/> draws into a surface that outlives the frame.
    /// </summary>
    public bool PartialUpdates { get; set; }

    /// <summary>The area the next paint will cover, in logical pixels.</summary>
    /// <remarks>
    /// <para>
    /// A backend that can present part of its surface uses this to ask for a repaint of just that
    /// area. It is the dirty region when one is known - a control that moved damages its old and
    /// new rectangles, not the window - and the whole surface while a frame is pending but its
    /// damage is not known yet, which is the state between a layout request and the pass that runs
    /// inside the frame. It is empty when nothing is pending at all.
    /// </para>
    /// <para>
    /// A paint the backend asks for unprompted - no invalidation and no request of ours - still
    /// produces a complete frame, so a caller that paints anyway is never handed stale pixels.
    /// </para>
    /// </remarks>
    public SKRectI PendingUpdateBounds =>
        _dirtyAll
            ? SurfaceBounds
            : !_dirty.IsEmpty
                ? _dirty.Bounds
                : _frameRequested || _layoutPending
                    ? SurfaceBounds
                    : SKRectI.Empty;

    /// <summary>
    /// Whether anything has been invalidated or asked for since the last paint. Lets a backend skip
    /// the work of asking the platform for a repaint when it would only be handed a complete frame
    /// back, and lets a pump paint the frame a deferred layout is waiting for.
    /// </summary>
    public bool IsUpdatePending => _dirtyAll || !_dirty.IsEmpty || _frameRequested || _layoutPending ||
        _arrangeQueue.Count > 0;

    /// <summary>The whole drawable area, rounded out to whole pixels.</summary>
    private SKRectI SurfaceBounds =>
        new(0, 0, (int)MathF.Ceiling(_clientSize.Width), (int)MathF.Ceiling(_clientSize.Height));

    /// <summary>
    /// Marks the collected frosted-control list as no longer describing the tree.
    /// </summary>
    /// <remarks>
    /// Called when a control joins or leaves a tree, is shown or hidden, attaches or detaches, or
    /// has its <see cref="Control.BackdropFilter"/> replaced. It is deliberately not called when a
    /// control moves: the list holds the controls and their surface rectangles are resolved when the
    /// rule runs, which is what a scrolled container's moving children require.
    /// </remarks>
    internal void InvalidateBackdropCache() => _frostedStale = true;

    /// <summary>
    /// Records that a control on this host was just assigned a backdrop filter, which also means the
    /// host now has to look for frosted controls at all.
    /// </summary>
    internal void NoteBackdropAssigned()
    {
        _frostSeen = true;
        _frostedStale = true;
    }

    /// <summary>
    /// Records that a control and its subtree just arrived on this host, so a filter assigned while
    /// the tree was detached is noticed before the first frame that would need it.
    /// </summary>
    /// <param name="control">The control that was attached.</param>
    internal void NoteBackdropAttached(Control control)
    {
        if (!_frostSeen && HoldsFrost(control))
        {
            _frostSeen = true;
        }
    }

    /// <summary>Answers whether this control or anything inside it carries a realized frost.</summary>
    private static bool HoldsFrost(Control control)
    {
        if (control.RealizedBackdrop is { ImageFilter: not null })
        {
            return true;
        }

        int count = control.Controls.Count;

        for (int i = 0; i < count; i++)
        {
            if (HoldsFrost(control.Controls[i]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Grows a damaged region until every frosted control within its reach has also been repainted.
    /// </summary>
    /// <param name="damage">
    /// The region about to be repainted, in surface coordinates. It is grown in place.
    /// </param>
    /// <returns>
    /// How many scans the closure made, which is one more than the number of rounds that grew the
    /// region. Zero when there was nothing to test.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The rule is one condition, over every visible frosted control whose realization reaches
    /// inward: if the damage intersects the control's bounds grown by its reach, the whole control
    /// joins the damage. That is exact because a frosted control's whole bounds is always a superset
    /// of the pixels that changed in it, and it is the cheapest exact answer there is - widening the
    /// damage instead, by the reach or twice the reach, leaves pixels that sampled the old backdrop.
    /// </para>
    /// <para>
    /// The rule has to be closed: a repainted frosted control is itself damage for every other one it
    /// sits within reach of, in either z-order. Each round either adds at least one whole control or
    /// changes nothing, so the loop cannot oscillate and ends in at most one round per frosted
    /// control; in practice it settles in one round per chain of controls that are within reach of
    /// one another.
    /// </para>
    /// </remarks>
    internal int ExpandBackdropDamage(SKRegion damage)
    {
        ArgumentNullException.ThrowIfNull(damage);

        if (damage.IsEmpty)
        {
            return 0;
        }

        // The case every application that never asked for a frost is in, and it is the whole of what
        // this feature costs such a frame: no walk, no matter how stale the cache is.
        if (!_frostSeen)
        {
            return 0;
        }

        if (_frostedStale)
        {
            CollectFrosted();
        }

        if (_frosted.Count == 0)
        {
            return 0;
        }

        ResolveFrostedBounds();

        if (_frostedBounds.Count == 0)
        {
            return 0;
        }

        var passes = 0;
        var grew = true;

        while (grew)
        {
            grew = false;
            passes++;

            foreach (var frosted in _frostedBounds)
            {
                // Already inside the damage, so adding it would say nothing - and asking before the
                // reach test is what keeps the loop from counting its own last round as growth.
                if (damage.Contains(frosted.Bounds) || !ReachesDamage(frosted, damage))
                {
                    continue;
                }

                damage.Op(frosted.Bounds, SKRegionOperation.Union);
                grew = true;
            }
        }

        return passes;
    }

    /// <summary>Answers whether any of <paramref name="damage"/> falls within the control's reach.</summary>
    private static bool ReachesDamage(FrostedBounds frosted, SKRegion damage)
    {
        var reach = frosted.Reach;

        // A reach that cannot be bounded - or one so large that inflating a rectangle by it would
        // overflow - is within reach of any damage at all. This has to be decided before any
        // arithmetic: SKRectI.Inflate(float.PositiveInfinity) is garbage, not a large rectangle.
        if (!float.IsFinite(reach) || reach >= MaxFiniteReach)
        {
            return true;
        }

        var trigger = frosted.Bounds;
        trigger.Inflate((int)MathF.Ceiling(reach), (int)MathF.Ceiling(reach));

        return damage.Intersects(trigger);
    }

    /// <summary>Reads every collected control's surface rectangle and reach for one expansion.</summary>
    private void ResolveFrostedBounds()
    {
        _frostedBounds.Clear();

        foreach (var control in _frosted)
        {
            if (control.RealizedBackdrop is not { ImageFilter: not null } realization)
            {
                continue;
            }

            var bounds = ToRectI(control.BoundsInHost());

            // A control with no area paints nothing, and an empty rectangle never counts as
            // contained, which would leave the closure growing for ever.
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                continue;
            }

            _frostedBounds.Add(new FrostedBounds(bounds, realization.Reach));
        }
    }

    /// <summary>Walks every render root and collects the visible controls that carry a frost.</summary>
    /// <remarks>
    /// The menu bar, the tree and every overlay paint into the same surface, so all three have to be
    /// walked: a frosted control in any of them is affected by damage anywhere and can affect any
    /// other. A hidden subtree cannot paint, so the walk stops at it.
    /// </remarks>
    private void CollectFrosted()
    {
        _frosted.Clear();
        BackdropCollections++;

        CollectFrosted(_menuBar);
        CollectFrosted(_root);

        if (_overlays is not null)
        {
            for (int i = 0; i < _overlays.Count; i++)
            {
                CollectFrosted(_overlays[i]);
            }
        }

        _frostedStale = false;
    }

    private void CollectFrosted(Control? control)
    {
        if (control is null || !control.Visible)
        {
            return;
        }

        if (control.RealizedBackdrop is { ImageFilter: not null, Reach: > 0f })
        {
            _frosted.Add(control);
        }

        int count = control.Controls.Count;

        for (int i = 0; i < count; i++)
        {
            CollectFrosted(control.Controls[i]);
        }
    }

    /// <summary>How long the last painted frame took to draw.</summary>
    /// <remarks>
    /// Measured around the library's own work - clipping, clearing and walking the tree - so it
    /// leaves out whatever the backend spends presenting the frame, which the library cannot see.
    /// The debug paint's red frame is not counted; the content frame that replaces it is.
    /// </remarks>
    public TimeSpan LastFrameTime { get; private set; }

    /// <summary>The area the last painted frame covered, in logical pixels.</summary>
    public SKRectI LastFrameArea { get; private set; }

    /// <summary>How many frames have been painted.</summary>
    public long FrameCount { get; private set; }

    /// <summary>Paints the part of the control tree that was invalidated.</summary>
    /// <param name="canvas">Canvas whose transform maps logical pixels to device pixels.</param>
    /// <param name="full">Paint everything, whatever has been invalidated.</param>
    /// <returns>The area that was painted, in logical pixels.</returns>
    /// <remarks>
    /// <para>
    /// The area is cleared and then repainted, so a backend with a retained surface can present
    /// just that part of it and leave the rest of the frame alone. The tree is still walked from
    /// the root; children that cannot reach the clip are culled as it goes.
    /// </para>
    /// <para>
    /// <see cref="Application.DebugPaint"/> is read on every paint and on every invalidation rather
    /// than cached, so an application can turn the debug paint on or off at any time. Its value is
    /// seeded from <c>KOLVIR_DEBUG_PAINT</c> when the application is constructed. A host painted
    /// without an <see cref="Application.Current"/> has no setting and holds nothing red.
    /// </para>
    /// <para>
    /// The returned area is widened to cover every area the debug paint is still holding red, not
    /// only the part this frame repainted. That is what lets a backend that presents exactly the
    /// area <see cref="Paint"/> reports show red that lies outside the current damage.
    /// </para>
    /// </remarks>
    public SKRectI Paint(SKCanvas canvas, bool full = false)
    {
        ArgumentNullException.ThrowIfNull(canvas);

        // Counted rather than boolean: a backend can paint from inside a paint (a GPU surface that
        // failed and re-enters through the software path), and the outer surface is still held while
        // the inner one runs. IsPainting must stay true for the whole stack.
        Interlocked.Increment(ref _paintDepth);
        try
        {
            return PaintCore(canvas, full);
        }
        finally
        {
            Interlocked.Decrement(ref _paintDepth);
        }
    }

    private SKRectI PaintCore(SKCanvas canvas, bool full)
    {
        // Why this frame is here, captured before the pass runs and before a frame-starting handler
        // can ask for another one. The distinction matters when the pass produces no damage: a frame
        // this host asked for has nothing to show and paints nothing, while a frame the backend
        // asked for unprompted still has to produce a complete picture.
        bool requested = _frameRequested;
        _frameRequested = false;

        // Whatever a frame-starting handler changes is laid out and drawn by this frame: it runs before
        // the layout pass and before the dirty region is taken. That is what makes it the place for
        // work that has been deferred to "the next frame" - a virtual-DOM render, for instance.
        if (_frameStarting is { } frameStarting)
        {
            Guard(frameStarting, this);
        }

        // Sizes and structure that arrived since the last frame are answered here: this is the one
        // point where the tree has to be right, because it is about to be drawn.
        if (_layoutPending)
        {
            PerformLayout();
        }

        // Controls that rearranged their own subtree since the last frame, which the whole-tree
        // pass above does not reach: their bounds are unchanged, so nothing arranged them again.
        FlushArrangements();

        // A font assigned to the theme or to a control after the last frame moved text that is
        // already on screen, so the frame that shows it is laid out first. A repaint covers the
        // whole surface either way: text that grew has taken room from something else.
        if (_themeFontVersion != Theme.FontVersion)
        {
            // The layout pass notices the new generation, re-measures the tree and marks the whole
            // surface dirty, so the frame that shows the new font is painted in one piece.
            PerformLayout();
            Invalidate();
        }

        // Read per paint, not cached: the application owns the switch and may change it at any time.
        TimeSpan? debugHold = DebugPaintHold;

        // Settle the list before the frame decides how much to paint. With the setting off there is
        // no red left to keep, and an entry whose hold has run out is content again; both join the
        // dirty region so this frame is the repaint that shows the result. Neither raises the
        // invalidated event: this frame is already the answer it would ask for.
        if (debugHold is null)
        {
            DrainDebugFlashes(raiseInvalidated: false);
        }
        else
        {
            ExpireDebugFlashes(raiseInvalidated: false);
        }

        // A requested frame with no damage in it is a layout pass that moved nothing: the retained
        // surface is already correct, so the clip is empty and nothing is painted. A frame nobody
        // asked for still covers everything, which is the guarantee an unprompted paint has always
        // made.
        var whole = full || !PartialUpdates || _dirtyAll || (_dirty.IsEmpty && !requested);

        // A frosted control's pixels are a function of the surface behind it, so damage anywhere
        // within its reach changes them even when nothing about the control itself changed - and
        // no part of the tree below the root can see that. This is the only point that sees the
        // whole surface and the finished layout at once, which is why the rule runs here, per
        // frame, rather than when something is invalidated.
        if (!whole)
        {
            ExpandBackdropDamage(_dirty);
        }

        var area = whole ? SurfaceBounds : _dirty.Bounds;

        // The paint takes the dirty region with it. Anything invalidated from inside the paint - a
        // control that repaints itself, a layout that moves something - belongs to the next frame,
        // so it must land in an empty region rather than be cleared along with this one.
        var region = _dirty;
        _dirty = _painting;
        _painting = region;
        _dirty.SetEmpty();
        _dirtyAll = false;

        var started = Stopwatch.GetTimestamp();

        Guard(() =>
        {
            canvas.Save();
            ClipToPaintArea(canvas, region, whole, area);

            // DrawPaint rather than Clear: both fill the clip, but only DrawPaint is documented to
            // fill the clip *region*, and the region the dirty area came from can have holes in it.
            using var clear = new SKPaint { Color = EffectiveClearColor, BlendMode = SKBlendMode.Src };
            canvas.DrawPaint(clear);

            _menuBar?.Render(canvas);
            _root?.Render(canvas);

            if (_overlays is not null)
            {
                foreach (var overlay in _overlays)
                {
                    overlay.Render(canvas);
                }
            }

            canvas.Restore();
        });

        // Red last, and outside the content clip: the debug paint is what the user is meant to see,
        // and an entry can cover damage this frame did not have to repaint.
        OverpaintDebugFlashes(canvas);

        // Published after the tree has drawn rather than before it, so a control that reads these
        // while painting shows the frame before its own. That is what a readout of the last frame
        // has to say, and it keeps the readout from invalidating itself on every frame.
        LastFrameTime = Stopwatch.GetElapsedTime(started);
        LastFrameArea = PresentedArea(area);
        FrameCount++;

        if (_framePainted is { } framePainted)
        {
            Guard(framePainted, this);
        }

        return LastFrameArea;
    }

    /// <summary>
    /// The shortest wait the expiry timer is asked for. A timer's interval has to be positive, and
    /// an entry that is already due is answered by the next tick rather than by a zero interval.
    /// </summary>
    private static readonly TimeSpan MinDebugFlashDelay = TimeSpan.FromMilliseconds(1);

    /// <summary>
    /// The longest wait the expiry timer is asked for. An application may set any positive hold, and
    /// a platform timer takes a finite one; a longer hold simply gets its red renewed by the next
    /// tick, which finds the head still unexpired.
    /// </summary>
    private static readonly TimeSpan MaxDebugFlashDelay = TimeSpan.FromDays(1);

    /// <summary>One invalidation the debug paint is holding flat red, and when its red is due to go.</summary>
    private sealed class DebugFlash
    {
        /// <summary>When this entry stops being red, on <see cref="UndoClock"/>'s timeline.</summary>
        public long ExpiresAt;

        /// <summary>The area held red, or null for the whole surface.</summary>
        public SKRegion? Region;
    }

    /// <summary>How many invalidations the debug paint is holding red right now. A test seam.</summary>
    internal int DebugFlashCount => _debugFlashes.Count;

    /// <summary>
    /// The hold in force, or null when nothing should be recorded.
    /// </summary>
    /// <remarks>
    /// A closed host and an application that has begun tearing down both answer null. The second
    /// matters because teardown disposes windows before the backend: a handler running in between
    /// would otherwise start a wait that the backend is about to release.
    /// </remarks>
    private TimeSpan? DebugPaintHold =>
        !_debugFlashesStopped && Application.Current is { IsTearingDown: false } application
            ? application.DebugPaint
            : null;

    /// <summary>Records one invalidation, taking ownership of <paramref name="region"/>.</summary>
    /// <param name="region">The area to hold red, or null for the whole surface.</param>
    private void RecordDebugFlash(SKRegion? region)
    {
        if (DebugPaintHold is not { } hold)
        {
            // This call owns what it passed in, and nothing is going to keep it.
            region?.Dispose();
            return;
        }

        long now = UndoClock.Current.GetTimestamp();
        long holdTicks = (long)Math.Round(hold.TotalSeconds * UndoClock.Current.TimestampFrequency);

        _debugFlashes.AddLast(new DebugFlash
        {
            ExpiresAt = now > long.MaxValue - holdTicks ? long.MaxValue : now + holdTicks,
            Region = region,
        });

        RescheduleDebugTimer();
    }

    /// <summary>Pops entries whose hold has run out, and repaints what they covered.</summary>
    /// <param name="raiseInvalidated">
    /// True from the timer, where the red has to be replaced by a real repaint this host asks for.
    /// False from inside a paint, which is already that repaint.
    /// </param>
    private void ExpireDebugFlashes(bool raiseInvalidated)
    {
        long now = UndoClock.Current.GetTimestamp();
        bool popped = false;

        while (_debugFlashes.First is { } head && head.Value.ExpiresAt <= now)
        {
            _debugFlashes.RemoveFirst();
            ReleaseDebugFlash(head.Value, raiseInvalidated);
            popped = true;
        }

        if (popped)
        {
            RescheduleDebugTimer();
        }
    }

    /// <summary>Drops every entry, so the red it is holding is replaced by content.</summary>
    /// <param name="raiseInvalidated">
    /// True when the caller is not about to paint, so a frame has to be asked for. False from inside
    /// a paint, which covers the drained areas itself.
    /// </param>
    private void DrainDebugFlashes(bool raiseInvalidated)
    {
        if (_debugFlashes.Count == 0)
        {
            return;
        }

        bool whole = false;
        SKRegion? drained = null;

        while (_debugFlashes.First is { } head)
        {
            DebugFlash flash = head.Value;
            _debugFlashes.RemoveFirst();

            if (flash.Region is { } region)
            {
                (drained ??= new SKRegion()).Op(region, SKRegionOperation.Union);
                region.Dispose();
            }
            else
            {
                whole = true;
            }
        }

        // One request for the whole drain: every listed area is in it, so nothing is stranded, and
        // a setting change does not ask the backend for a frame per damaged control.
        if (whole)
        {
            drained?.Dispose();
            InvalidateCore(whole: true, region: null, recordFlash: false, raiseInvalidated: raiseInvalidated);
        }
        else if (drained is { } area)
        {
            using (area)
            {
                InvalidateCore(whole: false, area, recordFlash: false, raiseInvalidated: raiseInvalidated);
            }
        }

        RetireDebugTimer();
    }

    /// <summary>Removes one entry's red by adding its area back to the dirty region.</summary>
    private void ReleaseDebugFlash(DebugFlash flash, bool raiseInvalidated)
    {
        if (flash.Region is { } region)
        {
            InvalidateCore(whole: false, region, recordFlash: false, raiseInvalidated: raiseInvalidated);
            region.Dispose();
            return;
        }

        InvalidateCore(whole: true, region: null, recordFlash: false, raiseInvalidated: raiseInvalidated);
    }

    /// <summary>Aims the expiry timer at the head of the list, or releases it when the list is empty.</summary>
    private void RescheduleDebugTimer()
    {
        if (_debugFlashesStopped || _debugFlashes.First is not { } head)
        {
            RetireDebugTimer();
            return;
        }

        TimeProvider clock = UndoClock.Current;
        TimeSpan remaining = clock.GetElapsedTime(clock.GetTimestamp(), head.Value.ExpiresAt);

        if (remaining < MinDebugFlashDelay)
        {
            remaining = MinDebugFlashDelay;
        }
        else if (remaining > MaxDebugFlashDelay)
        {
            remaining = MaxDebugFlashDelay;
        }

        // RetireDebugTimer is the only thing that disposes the field and it clears it as it does,
        // so a non-null timer is live. The check is the guard that keeps that invariant honest: a
        // timer disposed by anything else is dropped here rather than started.
        if (_debugFlashTimer is { IsDisposed: true })
        {
            _debugFlashTimer = null;
        }

        _debugFlashTimer ??= CreateDebugFlashTimer();

        try
        {
            _debugFlashTimer.Interval = remaining;
            _debugFlashTimer.Start();
        }
        catch (ObjectDisposedException)
        {
            // Backstop for a wait that went away between the guard above and the start - a backend
            // released by a teardown this host did not hear about first. A diagnostic may lose a
            // flash; it may never take the application down.
            RetireDebugTimer();
        }
    }

    /// <summary>Releases the expiry wait. A host holds one only while something is red.</summary>
    /// <remarks>
    /// Disposing rather than stopping matters on a platform whose timer owns a thread: a short hold
    /// can be waited by one, and a stopped wait would keep that thread for the window's lifetime.
    /// The next entry builds a fresh one.
    /// </remarks>
    private void RetireDebugTimer()
    {
        _debugFlashTimer?.Dispose();
        _debugFlashTimer = null;
    }

    /// <summary>The expiry timer this host owns, ticking on the UI thread through the application.</summary>
    private Timer CreateDebugFlashTimer()
    {
        var timer = new Timer();
        timer.AddTickHandler(_ => ExpireDebugFlashes(raiseInvalidated: true));
        return timer;
    }

    /// <summary>
    /// Paints every area the debug paint is holding flat red, over the finished frame.
    /// </summary>
    /// <remarks>
    /// This runs after the content and the overlay layer, and outside the content clip: an entry can
    /// cover damage this frame did not have to repaint, and it has to be red wherever it is on the
    /// surface. <see cref="PresentedArea"/> is what makes the result reach the screen on a backend
    /// that presents only the area <see cref="Paint"/> reports.
    /// </remarks>
    private void OverpaintDebugFlashes(SKCanvas canvas)
    {
        if (_debugFlashes.Count == 0)
        {
            return;
        }

        Guard(() =>
        {
            using var red = new SKPaint { Color = SKColors.Red, BlendMode = SKBlendMode.Src };

            foreach (DebugFlash flash in _debugFlashes)
            {
                canvas.Save();

                if (flash.Region is { } region)
                {
                    ClipToPaintArea(canvas, region, whole: false, area: region.Bounds);
                }
                else
                {
                    SKRectI surface = SurfaceBounds;
                    canvas.ClipRect(new SKRect(surface.Left, surface.Top, surface.Right, surface.Bottom));
                }

                canvas.DrawPaint(red);
                canvas.Restore();
            }
        });
    }

    /// <summary>Adds every area still held red to the area a frame must present.</summary>
    /// <param name="painted">The area the content paint covered, in logical pixels.</param>
    /// <returns>The area to present, in logical pixels.</returns>
    private SKRectI PresentedArea(SKRectI painted)
    {
        SKRectI surface = SurfaceBounds;

        foreach (DebugFlash flash in _debugFlashes)
        {
            SKRectI bounds = flash.Region?.Bounds ?? surface;

            int left = Math.Max(bounds.Left, surface.Left);
            int top = Math.Max(bounds.Top, surface.Top);
            int right = Math.Min(bounds.Right, surface.Right);
            int bottom = Math.Min(bounds.Bottom, surface.Bottom);

            if (left < right && top < bottom)
            {
                painted = SKRectI.Union(painted, new SKRectI(left, top, right, bottom));
            }
        }

        return painted;
    }

    /// <summary>Drops the red this host is holding, if the application has switched the debug paint off.</summary>
    /// <remarks>
    /// Called by <see cref="Application"/> when its setting changes, so the frame that shows the
    /// switch going off is asked for even if nothing else invalidates.
    /// </remarks>
    internal void DrainDebugFlashesForSetting()
    {
        if (DebugPaintHold is null)
        {
            DrainDebugFlashes(raiseInvalidated: true);
        }
    }

    /// <summary>Clips a canvas to the area a paint covers, in logical pixels.</summary>
    private static void ClipToPaintArea(SKCanvas canvas, SKRegion region, bool whole, SKRectI area)
    {
        // A scaled canvas means the region - which is in logical pixels - cannot be handed to
        // ClipRegion, which ignores the transform and expects device space. The boundary path goes
        // through the transform like every other clip.
        if (whole || region.IsRect)
        {
            var bounds = whole ? area : region.Bounds;
            canvas.ClipRect(new SKRect(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom));
        }
        else if (region.IsEmpty)
        {
            // A requested frame with no damage in it: the retained surface is already correct, so
            // nothing is painted. Skia has no boundary path for an empty region - GetBoundaryPath
            // returns null rather than an empty path - so the empty clip is a zero-size rectangle.
            canvas.ClipRect(SKRect.Empty);
        }
        else
        {
            using var boundary = region.GetBoundaryPath();
            canvas.ClipPath(boundary, SKClipOperation.Intersect, false);
        }
    }

    /// <summary>Requests a repaint of the whole surface.</summary>
    public void Invalidate() =>
        InvalidateCore(whole: true, region: null, recordFlash: true, raiseInvalidated: true);

    /// <summary>Requests a repaint of an area, in logical pixels.</summary>
    /// <param name="rect">The area to repaint.</param>
    public void Invalidate(SKRect rect)
    {
        if (rect.Width > 0f && rect.Height > 0f)
        {
            using var area = new SKRegion(ToRectI(rect));
            InvalidateCore(whole: false, area, recordFlash: true, raiseInvalidated: true);
            return;
        }

        // An area with no pixels still notifies, the way it always has; there is just nothing to
        // add to the dirty region or to hold red.
        InvalidateCore(whole: false, region: null, recordFlash: true, raiseInvalidated: true);
    }

    /// <summary>Requests a repaint of a region, in logical pixels.</summary>
    /// <param name="region">The area to repaint.</param>
    public void Invalidate(SKRegion region)
    {
        ArgumentNullException.ThrowIfNull(region);

        InvalidateCore(whole: false, region, recordFlash: true, raiseInvalidated: true);
    }

    /// <summary>The one place an invalidation reaches the dirty region and the debug paint.</summary>
    /// <param name="whole">True to repaint the whole surface.</param>
    /// <param name="region">
    /// The area to repaint, in logical pixels; borrowed, never retained. Null only when
    /// <paramref name="whole"/> is true.
    /// </param>
    /// <param name="recordFlash">
    /// True for a normal invalidation, which the debug paint holds red. False for the repaint that
    /// replaces an expired entry's red, so that repaint cannot feed itself back into the list.
    /// </param>
    /// <param name="raiseInvalidated">False when the caller is a paint, which needs no frame asked for.</param>
    private void InvalidateCore(
        bool whole,
        SKRegion? region,
        bool recordFlash,
        bool raiseInvalidated)
    {
        if (whole)
        {
            _dirtyAll = true;
            _dirty.SetEmpty();

            if (recordFlash)
            {
                RecordDebugFlash(region: null);
            }
        }
        else if (region is { IsEmpty: false })
        {
            if (!_dirtyAll)
            {
                _dirty.Op(region, SKRegionOperation.Union);
            }

            if (recordFlash)
            {
                // The caller keeps its region, and the entry outlives the call.
                RecordDebugFlash(new SKRegion(region));
            }
        }

        if (raiseInvalidated)
        {
            // Damage is already in the dirty region, so the flag only has to describe the request
            // for IsUpdatePending and for the whole/empty decision a frame makes.
            _frameRequested = true;
            _invalidated?.Invoke(this);
        }
    }

    /// <summary>
    /// Adds an area to the next paint without asking for a frame.
    /// </summary>
    /// <param name="rect">The area to add, in logical pixels.</param>
    /// <remarks>
    /// For a backend that has been told to repaint by the platform rather than by the UI: the
    /// area the platform reports stale is not necessarily one the UI knows about, and it has to be
    /// added to what the paint covers without asking for a frame from inside the frame. It is not
    /// an invalidation the UI asked for, so the debug paint does not hold it red.
    /// </remarks>
    public void IncludeInNextPaint(SKRect rect)
    {
        if (!_dirtyAll && rect.Width > 0f && rect.Height > 0f)
        {
            _dirty.Op(ToRectI(rect), SKRegionOperation.Union);
        }
    }

    /// <summary>Rounds a rectangle out to the whole pixels that cover it.</summary>
    private static SKRectI ToRectI(SKRect rect) => new(
        (int)MathF.Floor(rect.Left),
        (int)MathF.Floor(rect.Top),
        (int)MathF.Ceiling(rect.Right),
        (int)MathF.Ceiling(rect.Bottom));

    /// <summary>
    /// Re-reads the platform's light/dark preference through <see cref="SystemTheme"/> and,
    /// when it no longer matches the palette, switches the palette and repaints. Backends call this
    /// once at startup and again from their theme-changed notification (<c>WM_SETTINGCHANGE</c> and
    /// <c>WM_THEMECHANGED</c> on Windows).
    /// </summary>
    /// <returns>True when the appearance changed.</returns>
    public bool RefreshTheme()
    {
        if (!SystemTheme.Refresh())
        {
            return false;
        }

        Invalidate();
        return true;
    }

    /// <summary>
    /// Routes a pointer move: hover enter and leave, the move itself, the cursor the control asks
    /// for, and the extension of a selection being dragged. A captured control receives the move
    /// wherever the pointer is.
    /// </summary>
    /// <param name="location">The pointer position, in logical client pixels.</param>
    /// <param name="modifiers">The modifier keys held while the pointer moved.</param>
    /// <remarks>
    /// A press only turns into a selection once the pointer has travelled
    /// <see cref="SelectionDragThreshold"/> from where it was pressed, so a plain click still reaches
    /// the control underneath.
    /// </remarks>
    public void ProcessMouseMove(SKPoint location, Modifiers modifiers = Modifiers.None) => Guard(() =>
    {
        _mousePosition = location;
        _pointerModifiers = modifiers;

        var hit = HitTest(location, hover: true);

        if (!ReferenceEquals(hit, _hovered))
        {
            SetHovered(hit, location, modifiers);
        }

        var target = _captured ?? hit;

        if (target is not null)
        {
            Route(new MouseEventArgs(
                ToLocal(target, location),
                modifiers: modifiers,
                clickCount: 0,
                buttons: _pressedButtons)
            {
                Target = target,
                Kind = InputEventKind.PointerMove,
                HostLocation = location,
            });
        }

        SetCursorFor(_captured ?? hit);

        if (_selecting && _selectionOwner is null)
        {
            if (!_draggingSelection)
            {
                var dx = location.X - _selectionOrigin.X;
                var dy = location.Y - _selectionOrigin.Y;
                _draggingSelection = (dx * dx) + (dy * dy) >= SelectionDragThreshold * SelectionDragThreshold;
            }

            if (_draggingSelection)
            {
                ExtendSelection(location);
            }
        }
    });

    /// <summary>
    /// Routes a press: captures the pointer, moves the focus when the control under it takes focus,
    /// starts or clears a selection, and raises the press on the control.
    /// </summary>
    /// <param name="location">The pointer position, in logical client pixels.</param>
    /// <param name="button">The button that was pressed.</param>
    /// <param name="modifiers">The modifier keys held while the button was pressed.</param>
    /// <param name="clickCount">How many clicks the platform counts this press as; 2 is a double click.</param>
    /// <remarks>
    /// <para>
    /// The selection decision runs first, as the host tier's capture side: the press is what begins,
    /// extends or clears the selection, and the control under the pointer is told afterwards, so a
    /// control cannot swallow the press that was going to extend or clear a selection (**D17**,
    /// Q10).
    /// </para>
    /// <para>
    /// When this host is a popup's, the owner's two host tiers wrap the press (**D25**, Q9's pointer
    /// half). A popup has its own <see cref="UiHost"/> and its own window procedure, so without the
    /// crossing a press in a popup's tree would never reach the window that opened it: a
    /// window-level capture handler would not see it and a modal layer over the window could not
    /// hold it. The owner's capture side therefore runs first - and leaves the owner's selection
    /// alone, because a popup's press is not a press on the owner's surface and the context menu is
    /// a popup whose command is about that selection (**§4.4**); what it owns there is the modal
    /// hold. What stays the popup's is what belongs to the popup - its own host tiers, for its own
    /// selection, and its tree's own path.
    /// </para>
    /// <para>
    /// A press that cannot take the focus - the scrollbar a panel owns for itself, a plain label -
    /// leaves the selection and the caret of the focused text box alone, rather than clearing
    /// something the user is still typing into.
    /// </para>
    /// </remarks>
    public void ProcessMouseDown(
        SKPoint location,
        MouseButtons button = MouseButtons.Left,
        Modifiers modifiers = Modifiers.None,
        int clickCount = 1) => Guard(() =>
    {
        // A press is aimed at whatever is under it, so any arrangement the last frame's drags asked
        // for runs first: one press per gesture can afford it, where the moves that queue it cannot.
        FlushArrangements();
        _contextMenuSuppressed = false;

        if (_windowHost is { } ownerHost)
        {
            // The owner's Host, capture. It runs for a press into a popup, and what it says is that
            // the press is not the owner's to manage: no owner selection begins, extends or
            // clears. A press that means "pick this command for the selection" - the context
            // menu's Copy row, which is the ladder's own proof in section 4.4 - cannot also mean
            // "there is no selection". The tier's own business here is the modal hold: a layer of
            // the owner's tree that covers this point holds the press so nothing enters the popup.
            if (ownerHost.RunHostCaptureForPopupPress(ToWindowHostLocation(location)))
            {
                return;
            }
        }

        _pressedButtons |= button;
        _pointerModifiers = modifiers;

        var hit = HitTest(location);
        _captured = hit;

        // The capture is what answers the cursor now, so taking it on this press is the moment the
        // answer can change without the pointer moving.
        RefreshCursor();

        // What the release will need to say whether it completed a click: the platform has already
        // counted this press, and the rest is the pointer not having gone anywhere.
        _pressTarget = _captured;
        _pressLocation = location;
        _pressClickCount = Math.Max(clickCount, 1);

        var takesFocus = hit is null || (hit.TabStop && hit.Focusable);

        if (button == MouseButtons.Left)
        {
            // A press into a popup drawn in this host's overlay layer is a press into a popup, so it
            // does not manage the owner's selection either: the two presentations answer the same
            // way, and pressing a popup's Copy row cannot clear the text the row copies (**D25**,
            // §4.4). Selection of the popup's own content still begins, because that is what the
            // hit control's own units make the press mean.
            RunHostCapture(
                location,
                hit,
                takesFocus && !IsInsideOverlay(hit),
                (modifiers & Modifiers.Shift) != 0,
                clickCount);
        }

        if (hit is null)
        {
            SetFocus(null);
            return;
        }

        if (takesFocus)
        {
            SetFocus(hit);
        }

        // The press is aimed at the control under the pointer - the capture was just set to it -
        // and travels the path from there. The host tiers above have already run: the capture
        // override changes the target, not the ladder (**D7**-**D9**, **D19**).
        var target = _captured ?? hit;

        Route(new MouseEventArgs(ToLocal(target, location), button, modifiers, clickCount, buttons: _pressedButtons)
        {
            Target = target,
            Kind = InputEventKind.PointerPress,
            HostLocation = location,
        });

        if (_windowHost is { } owner)
        {
            // The owner's Host, bubble, after the popup's own path. It holds the commands that
            // consume the owner's selection, and a press is not one of them.
            owner.RunHostBubbleForPopupPress();
        }
    });

    /// <summary>
    /// The host tier's capture side for a press: decides whether it begins, extends or clears the
    /// selection, and does so before the control under the pointer is told about it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the host tier's capture side, whose set is closed: the input that manages the
    /// selection, and nothing else. For a press that is the whole set, and it stays ahead of the
    /// path that <see cref="ProcessKeyDown"/> walks: while a selection exists the selection is what
    /// a press means, so a control must not be able to swallow the press that was going to extend
    /// or clear it (**D17**, Q10). Moving it after the control would give a control exactly that
    /// power, which is why the call sits where it does rather than wherever it is convenient.
    /// </para>
    /// <para>
    /// A press that cannot take the focus - the scrollbar a panel owns for itself, a plain label -
    /// leaves the selection and the caret of the focused text box alone, rather than clearing
    /// something the user is still typing into.
    /// </para>
    /// <para>
    /// A Shift-held single press on the control that already owns the selection is an extension
    /// press, not a new selection: <see cref="BeginSelection"/> releases the current owner, and a
    /// text box answers that by collapsing its anchor onto its caret, so the press would extend
    /// from the caret the previous extension left behind instead of from the anchor the user
    /// placed. The host therefore leaves the owner alone and lets the control's own handler extend
    /// from its preserved anchor. A double or triple press keeps the ordinary path, because those
    /// presses select a word or everything and re-anchor either way.
    /// </para>
    /// </remarks>
    /// <param name="location">The pointer position, in logical client pixels.</param>
    /// <param name="hit">The control under the pointer, or null over empty surface.</param>
    /// <param name="takesFocus">Whether this press moves the focus to <paramref name="hit"/>.</param>
    /// <param name="shiftHeld">Whether Shift was held for the press.</param>
    /// <param name="clickCount">How many clicks of the sequence this press is.</param>
    private void RunHostCapture(SKPoint location, Control? hit, bool takesFocus, bool shiftHeld, int clickCount)
    {
        var selectionTarget = FindSelectionTarget(hit);
        if (selectionTarget is null)
        {
            _selecting = false;
            _draggingSelection = false;

            if (takesFocus)
            {
                ClearSelection();
            }
        }
        else if (shiftHeld && clickCount == 1 && ReferenceEquals(selectionTarget, _selectionOwner))
        {
            // An extension press on the current owner: leave its anchor exactly where it is and
            // let the control's own press handler move its caret from there. Beginning a host
            // selection here would release the owner below and collapse the anchor onto the
            // caret, which is the moving end the press is supposed to extend from the fixed end.
            _selectionOrigin = location;
            _selecting = false;
            _draggingSelection = false;
        }
        else
        {
            _selectionOrigin = location;
            _selecting = true;
            _draggingSelection = false;
            BeginSelection(selectionTarget, location);
        }
    }

    /// <summary>
    /// Routes a button release, ending any selection drag and raising the release on the captured
    /// control, or on the control under the pointer when nothing was captured.
    /// </summary>
    /// <param name="location">The pointer position, in logical client pixels.</param>
    /// <param name="button">The button that was released.</param>
    /// <param name="modifiers">The modifier keys held while the button was released.</param>
    public void ProcessMouseUp(SKPoint location, MouseButtons button = MouseButtons.Left, Modifiers modifiers = Modifiers.None) => Guard(() =>
    {
        _pressedButtons &= ~button;
        _pointerModifiers = modifiers;

        if (button == MouseButtons.Left)
        {
            _selecting = false;
            _draggingSelection = false;
        }

        // The release follows the pointer capture, not the focus and not the hit test: a control
        // that received the press receives the release wherever the pointer has gone (**D23**).
        var target = _captured ?? HitTest(location);
        _captured = null;

        // A release completes a click only on the control the press landed on, and only where the
        // pointer has not travelled far enough to have been dragged. The count is the one the
        // platform gave the press - 0 says this release completed nothing, so a control can raise
        // the gesture without keeping a clock or remembering where the press was.
        int clicks = 0;
        if (target is not null && ReferenceEquals(target, _pressTarget))
        {
            var travel = location - _pressLocation;
            if ((travel.X * travel.X) + (travel.Y * travel.Y) <= DragThreshold * DragThreshold)
            {
                clicks = _pressClickCount;
            }
        }

        _pressTarget = null;

        if (target is not null)
        {
            var e = new MouseEventArgs(ToLocal(target, location), button, modifiers, clicks, buttons: _pressedButtons)
            {
                Target = target,
                Kind = InputEventKind.PointerRelease,
                HostLocation = location,
            };

            Route(e);

            // A right click's click event owns the context menu as its default action: a click
            // handler that suppresses the event's default keeps the platform's following context
            // menu request from raising any context menu events.
            if (button == MouseButtons.Right)
            {
                _contextMenuSuppressed = e.DefaultPrevented || e.Handled;
            }
        }

        // Whoever was owning the cursor while the button was down has let go, and the pointer has not
        // moved to say so: the control under it answers again from here. Asked after the release is
        // routed, so a control that ends its own gesture while handling the release has already said
        // what it shows now.
        RefreshCursor();
    });

    /// <summary>
    /// The owner's host tier around a press that landed in a popup's tree - the capture side
    /// (**D25**).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The tier runs, and its answer on a press that landed in a popup is that the press is not the
    /// owner's to manage: it does not begin, extend or clear the owner's selection. That is not an
    /// omission, it is the case the ladder has to get right. The context menu is a popup whose
    /// command is *about* the selection (**§4.4** is the proof of the ladder), so right-clicking a
    /// selection and pressing its Copy row is a press that means "pick this command for the
    /// selection" - a press that cleared the selection first would destroy exactly the text the
    /// command exists to copy. A drop-down opened over a selection is the same shape. The popup's
    /// own capture side still runs, inside this one, for the popup's own selection.
    /// </para>
    /// <para>
    /// What the tier does own here is the modal hold. A key reaches a modal through the sink chain,
    /// because a modal can be an <see cref="IInputSink"/> - an <see cref="Overlay"/> is one. A press
    /// cannot: the sink chain carries keys and typed text and nothing else. So a modal that has to
    /// cover a popup claims presses at this tier, by covering the point in the owner's own tree. A
    /// modal written as a container capture handler alone sees no popup at all, and one written only
    /// as a sink sees its keys and not its presses - this is the tier that closes both gaps.
    /// </para>
    /// <para>
    /// The owner's <em>tree</em> is what is tested for the hold, not the overlay layer: the dismiss
    /// catcher that covers a window under an open popup is an overlay rather than part of the tree,
    /// and the popup's own surface is above both - neither of them is a modal layer.
    /// </para>
    /// </remarks>
    /// <param name="windowLocation">The press, in the owner window's client coordinates.</param>
    /// <returns>True when the owner holds the press and it must not reach the popup.</returns>
    internal bool RunHostCaptureForPopupPress(SKPoint windowLocation)
    {
        if (_layoutPending)
        {
            PerformLayout();
        }

        for (var hit = _root?.HitTest(windowLocation); hit is not null; hit = hit.Parent)
        {
            if (hit.HoldsPressesAgainstPopups)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The owner's host tier around a press that landed in a popup's tree - the bubble side
    /// (**D25**), after the popup's own path has had the press.
    /// </summary>
    /// <remarks>
    /// The tier holds the commands that consume the selection, and a press is not one of them: what
    /// the owner does with a press once the popup has had it is nothing. The position is named here
    /// rather than left implicit so that a command which later belongs to it has somewhere to land
    /// that is not the popup.
    /// </remarks>
    internal void RunHostBubbleForPopupPress()
    {
    }

    /// <summary>
    /// Whether <paramref name="control"/> is a popup drawn in this host's overlay layer, or is inside
    /// one.
    /// </summary>
    /// <remarks>
    /// The overlay layer is how a popup is presented when the platform has no surface to give it, so
    /// "the press landed in a popup" has to be recognisable there too - otherwise the same gesture
    /// answers differently on a backend with popup windows and one without (**D25**).
    /// </remarks>
    private bool IsInsideOverlay(Control? control)
    {
        if (control is null || _overlays is not { Count: > 0 } overlays)
        {
            return false;
        }

        for (var current = control; current is not null; current = current.Parent)
        {
            if (overlays.Contains(current))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Maps a point from this host's client space into the space of the window that owns it, which
    /// is what a popup host's platform callbacks arrive in and what the owner's tiers work in.
    /// </summary>
    /// <param name="location">A point in this host's client coordinates.</param>
    private SKPoint ToWindowHostLocation(SKPoint location) =>
        new(location.X + _originInWindowHost.X, location.Y + _originInWindowHost.Y);

    /// <summary>Clears the hover state when the pointer leaves the surface.</summary>
    public void ProcessMouseLeave() => Guard(() =>
    {
        var location = _mousePosition;
        _mousePosition = null;
        SetHovered(null, location, _pointerModifiers);
        SetCursor(Cursor.Default);
    });

    /// <summary>
    /// Drops the pointer capture because the platform took the pointer away, without raising a
    /// release on the control that held it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Adapters call this when the platform says the gesture is no longer the UI's: on Windows, the
    /// system's own move loop taking the press (<c>WM_NCLBUTTONDOWN</c>), and <c>WM_CAPTURECHANGED</c>
    /// for every other way a capture can go. The move loop consumes the button-up the host would
    /// otherwise have cleared the capture with, and a capture that outlives its press is not a
    /// cosmetic leak: every later wheel turn and button release is routed to the captured control
    /// rather than to whatever is under the pointer, so a window dragged by its own drag region stops
    /// scrolling until something else presses and releases inside the UI.
    /// </para>
    /// <para>
    /// The release is deliberately not raised. The platform owns the gesture from here, and a control
    /// told its drag ended would act on an ending the user never performed; ending the selection drag
    /// is the only state the host itself has to undo.
    /// </para>
    /// </remarks>
    public void ProcessCaptureLost() => Guard(() =>
    {
        _captured = null;
        _pressTarget = null;
        _pressedButtons = MouseButtons.None;
        _contextMenuSuppressed = false;
        _selecting = false;
        _draggingSelection = false;
        RefreshCursor();
    });

    /// <summary>
    /// Makes <paramref name="hit"/> the hovered control, raising the enter and leave events on every
    /// control whose hover changed.
    /// </summary>
    /// <param name="hit">The control under the pointer, or null when the pointer left the surface.</param>
    /// <param name="location">The pointer position, in logical client pixels; defaults to the last move.</param>
    /// <param name="modifiers">The modifier keys held while the pointer entered or left.</param>
    /// <remarks>
    /// The pointer is over one control and over each of that control's ancestors that asked to be
    /// told about their descendants (<see cref="Control.HoverIncludesChildren"/>), so that chain is
    /// what the events travel along: a leave goes deepest first, so a container hears about it after
    /// its child, and an enter goes shallowest first, so it hears before it.
    /// </remarks>
    private void SetHovered(Control? hit, SKPoint? location = null, Modifiers modifiers = Modifiers.None)
    {
        var pointer = location ?? _mousePosition ?? SKPoint.Empty;

        _previousHoverChain.Clear();
        _previousHoverChain.AddRange(_hoverChain);

        _hoverChain.Clear();

        if (hit is not null)
        {
            // The same walk the routed events use, so the tree has one definition of the chain
            // above a control. Enter and leave are state rather than routed events (**D10**), which
            // is why the chain is read here rather than offered the two passes. The buffer is given
            // back before the events below are raised, so a handler that routes cannot see a path
            // this walk is still holding.
            var path = RentInputPath(hit, out int length);

            try
            {
                for (int i = 0; i < length; i++)
                {
                    var control = path[i];

                    if (ReferenceEquals(control, hit) || control.HoverIncludesChildren)
                    {
                        _hoverChain.Add(control);
                    }
                }
            }
            finally
            {
                ReleaseInputPath();
            }
        }

        _hovered = hit;

        for (int i = _previousHoverChain.Count - 1; i >= 0; i--)
        {
            if (!_hoverChain.Contains(_previousHoverChain[i]))
            {
                var control = _previousHoverChain[i];
                control.RaiseMouseLeave(HoverEventArgs(control, pointer, modifiers));
            }
        }

        foreach (var control in _hoverChain)
        {
            if (!_previousHoverChain.Contains(control))
            {
                control.RaiseMouseEnter(HoverEventArgs(control, pointer, modifiers));
            }
        }
    }

    /// <summary>Creates the event data for one hover enter or leave at <paramref name="location"/>.</summary>
    private MouseEventArgs HoverEventArgs(Control control, SKPoint location, Modifiers modifiers) =>
        new(control.HostToClient(location), modifiers: modifiers, clickCount: 0, buttons: _pressedButtons)
        {
            Target = control,
            HostLocation = location,
        };

    /// <summary>
    /// Routes a wheel turn to the control under the pointer. Returns true when something consumed
    /// it, which tells the adapter the platform has nothing left to do with the event.
    /// </summary>
    /// <param name="location">The pointer position, in logical client pixels.</param>
    /// <param name="delta">
    /// How far to scroll, in logical pixels. Positive scrolls toward the start of the content (up
    /// or left). Fractions are expected: a touchpad reports a fraction of a detent.
    /// </param>
    /// <param name="modifiers">The modifier keys held while the wheel turned.</param>
    /// <remarks>
    /// The turn is a routed pointer event like a press: it starts at the captured control or the
    /// control under the pointer and travels the path in the same order, so a wheel over a label
    /// inside a scrolling panel scrolls the panel. A node that claims the turn stops it where it is,
    /// which hands nothing further up the chain; a control that cannot move any further in the
    /// direction asked for leaves the event alone, which hands the rest of the turn to the container
    /// around it.
    /// </remarks>
    public bool ProcessMouseWheel(SKPoint location, float delta, Modifiers modifiers = Modifiers.None) => Guard(() =>
    {
        if (delta == 0f)
        {
            return false;
        }

        _pointerModifiers = modifiers;

        var target = _captured ?? HitTest(location);

        if (target is null)
        {
            return false;
        }

        var e = new MouseEventArgs(
            ToLocal(target, location),
            modifiers: modifiers,
            clickCount: 0,
            delta: delta,
            buttons: _pressedButtons)
        {
            Target = target,
            Kind = InputEventKind.PointerWheel,
            HostLocation = location,
        };

        Route(e);

        return e.Handled;
    }, false);

    /// <summary>
    /// Shows the context menu for <paramref name="location"/>. Adapters call this from the
    /// platform's own context menu event (on Windows, <c>WM_CONTEXTMENU</c>), which is why the
    /// host does not raise it from a right button release: the platform message already covers
    /// both the mouse and the keyboard menu key. A right click's click event owns this menu as its
    /// default action, so a click handler that prevents the default suppresses the menu events.
    /// Returns true when a menu was handed to a presenter.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The pointer position selects the target, the way the focused control does for a key, and the
    /// three turns are the ones <see cref="ProcessKeyDown"/> walks. The control under the pointer
    /// composes the menu: its own <see cref="Control.ContextMenu"/> (or the nearest ancestor's, or
    /// whatever it builds from its own state) is the starting point, and the handlers it, its
    /// ancestors and finally this host added all receive that same
    /// <see cref="ContextMenuEventArgs.Menu"/> instance to add to. A text box contributes Cut,
    /// Copy, Paste and Select All, so an annotation menu sits beside the ordinary editing commands
    /// instead of replacing them.
    /// </para>
    /// <para>
    /// A handler that wants a menu of its own assigns a new menu to
    /// <see cref="ContextMenuEventArgs.Menu"/> (or clears the one it was given), which is how
    /// the control's contribution is suppressed. When the control has nothing to show, the host
    /// tier's bubble side is reached - <see cref="RunHostBubble(ContextMenuEventArgs, bool)"/> - and
    /// that is the same tier, in the same order, that reaches the application-wide handlers and then
    /// the selection's **Copy**: the control's turn, the application's handlers, the selection.
    /// </para>
    /// </remarks>
    public bool ProcessContextMenu(SKPoint location) => Guard(() =>
    {
        if (_contextMenuSuppressed)
        {
            _contextMenuSuppressed = false;
            return false;
        }

        var hit = HitTest(location);
        var args = new ContextMenuEventArgs(hit, location)
        {
            Menu = hit?.BuildContextMenu(),
        };

        bool handled = hit?.RaiseContextMenuOpening(args) ?? false;

        var menu = args.Menu;
        if (menu is null || menu.IsEmpty)
        {
            // The control's turn ended without a menu, so the host's bubble side is offered: the
            // application-wide handlers - unless the control ran one of its own - and then the
            // selection's Copy.
            menu = RunHostBubble(args, offerToApplication: !handled);
        }

        return menu is not null && menu.Show(this, hit, location);
    }, false);

    /// <summary>
    /// The host tier's bubble side for a context menu: the application-wide handlers, then - when
    /// they leave nothing to show - the selection's Copy.
    /// </summary>
    /// <remarks>
    /// This is the context menu's arm of <see cref="RunHostBubble(KeyEventArgs)"/>: the same tier,
    /// the same order, with the application handlers offered first because the control has already
    /// had its turn. The Copy row is the tier's own action rather than a fourth step bolted on, which
    /// is why a right-click with nothing nearer to answer produces exactly the menu Ctrl+C is the
    /// keyboard's way of asking for.
    /// </remarks>
    /// <param name="args">The event the control's own turn already ran.</param>
    /// <param name="offerToApplication">
    /// Whether the host's own handlers are offered. They are the fallback for a control that ran no
    /// handler and supplied no menu, so a control that answered has already had its turn.
    /// </param>
    /// <returns>The menu to show, or null when nothing has anything to show.</returns>
    private ContextMenu? RunHostBubble(ContextMenuEventArgs args, bool offerToApplication)
    {
        if (offerToApplication)
        {
            _contextMenuOpening?.Invoke(this, args);
        }

        var menu = args.Menu;
        return menu is null || menu.IsEmpty
            ? (_selection.IsEmpty ? null : ContextMenu.CreateCopyMenu(this))
            : menu;
    }

    /// <summary>
    /// Routes a key press along the input ladder and returns true when something consumed it,
    /// which tells the adapter to swallow the platform key event (and its text input).
    /// </summary>
    /// <remarks>
    /// <para>
    /// An input sink sees the key first - an open menu owns the keyboard while it is down. A sink
    /// that names a path - a popup or a menu - is answering <em>whose</em> key it is rather than
    /// delivering it: the popup's tree is a path of its own, and it hangs inside this host's tiers
    /// and ahead of the window's, so this method walks it (see
    /// <see cref="RouteSinkKeyDown(IInputSink, Key, Modifiers, bool)"/>).
    /// </para>
    /// <para>
    /// With no sink naming the key, the host tier's capture side is next, and for a key it has
    /// nothing to claim: its set is closed to the input that manages the selection, and of that set
    /// only the press exists today - no key destroys the selection. So it is named here and not
    /// called: the key reaches the window tier untouched, which is also what keeps the ordering
    /// from shadowing a mnemonic or an accelerator, because Alt+F and Ctrl+S are not in the set.
    /// The tier's one occupant is <see cref="RunHostCapture(SKPoint, Control?, bool, bool, int)"/> inside
    /// <see cref="ProcessMouseDown"/>, ahead of the control the press landed on (D17). Then come the
    /// window tier's capture side: the menu bar's Alt+mnemonic, the menu shortcuts, and focus
    /// traversal. They answer before the path, the way a native menu and a native focus ring do, so
    /// a shortcut is not shadowed by whichever control happens to have the focus, and Tab is never
    /// offered to the tree. macOS dispatches Command combinations through its own menu bar before a
    /// view sees them at all, so the same lookup there only ever covers the modifiers AppKit does
    /// not claim; a disabled menu item declines and the key carries on (D24).
    /// </para>
    /// <para>
    /// The focused control's turn is a path rather than a single node. The press travels the capture
    /// pass of <see cref="Control.OnInputCapture"/> from the root down to the target, then the bubble
    /// pass of <see cref="Control.OnInputBubble"/> from the target back up, and the control's own
    /// handling still runs once from the target's visit to the bubble pass. A node that stops
    /// propagation in either pass ends the dispatch; stopped in the capture pass, the target's own
    /// handling never runs at all.
    /// </para>
    /// <para>
    /// The last stop is the host tier's bubble side, <see cref="RunHostBubble(KeyEventArgs)"/>: the
    /// commands that consume the selection. Reaching it means the whole path declined the key, which
    /// is what lets a focused <see cref="TextBox"/> keep its own Ctrl+C for its own caret - a control
    /// claims such a command only when it performed it, so the aggregate is offered only what the
    /// tree did not take. Asking only with a selection is what stops the key being swallowed when
    /// there is nothing to copy, and the shortcuts are matched as <see cref="Shortcut"/>s rather
    /// than compared against <see cref="Modifiers.Control"/> directly, so Ctrl+Shift+C cannot be
    /// taken by the Ctrl+C path and macOS reaches both through Cmd.
    /// </para>
    /// <para>
    /// <paramref name="isRepeat"/> is the platform's answer to "is this key already down", and it is
    /// carried to both the sinks and the args rather than being acted on here: a repeat travels the
    /// ladder exactly like a fresh press, so the sinks and the controls are what decide whether a
    /// second press means a second action.
    /// </para>
    /// </remarks>
    /// <param name="key">The key that was pressed.</param>
    /// <param name="modifiers">The modifier keys held while it was pressed.</param>
    /// <param name="isRepeat">
    /// True when the platform is repeating a key that is already held. The backends read this from
    /// the platform, or synthesise it where the platform keeps no such flag; the editing
    /// accelerators AppKit feeds back in pass false, because nothing synthesises a repeat.
    /// </param>
    public bool ProcessKeyDown(Key key, Modifiers modifiers = Modifiers.None, bool isRepeat = false) =>
        Guard(() =>
    {
        _contextMenuSuppressed = false;

        if (FindSinkForKeyDown(key, modifiers, isRepeat) is not { } taker)
        {
            return RouteWindowKeyDown(key, modifiers, isRepeat, skipPath: false);
        }

        // The press belongs to the sink that took it. Which sink, and whether it is still
        // listening, is what ProcessKeyUp needs to decide where the release goes.
        (_keysTakenBySinks ??= [])[key] = taker;

        return RouteSinkKeyDown(taker, key, modifiers, isRepeat);
    }, false);

    /// <summary>
    /// Delivers a key an input sink named down the path it named: the popup's own host tiers around
    /// the popup's path, and then the window's tiers for whatever the popup declined (**D25**).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The order is the owner's ladder with the popup's path threaded inside it: the owner's
    /// <c>Host, capture</c> (which has nothing to claim for a key), the popup's own
    /// <c>Host, capture</c>, the popup's capture and bubble passes, the popup's own
    /// <c>Host, bubble</c>, and only then the window's capture tier, its tree, its bubble tier and
    /// the owner's <c>Host, bubble</c>. That is what puts a key taken inside a popup ahead of the
    /// menu bar and the accelerators - a key the popup's control declines is answered false rather
    /// than swallowed, so the platform still turns it into typed text.
    /// </para>
    /// <para>
    /// The window's own control tree is off the popup's path - absent, not below it - so a capture
    /// handler on a window control does not see a key the popup received. When the popup was drawn
    /// in this host's overlay layer rather than given a surface, its content shares this host's
    /// focus and its path already is the path the window would walk, so that walk is not repeated.
    /// </para>
    /// <para>
    /// "The popup" means the top of a stack rather than one popup: the sink walk is newest-first
    /// and a popup declines while one opened inside it is up, so the sink that names the key is the
    /// innermost one showing and the path delivered is the innermost popup's. The levels below never
    /// hear the key, which is what keeps a submenu's arrow keys out of the menu it was opened from.
    /// </para>
    /// </remarks>
    /// <param name="taker">The sink that said the key was its own.</param>
    /// <param name="key">The key that was pressed.</param>
    /// <param name="modifiers">The modifier keys held while it was pressed.</param>
    /// <param name="isRepeat">True when the platform is repeating a held key.</param>
    /// <returns>True when something on the popup's path or the window's claimed the key.</returns>
    private bool RouteSinkKeyDown(IInputSink taker, Key key, Modifiers modifiers, bool isRepeat)
    {
        // A sink that does not name a path delivered the key itself: it was offered the key, it
        // answered, and there is nothing further to do with it. So did a sink that named a path but
        // decided this key on policy instead - Escape belongs to a popup whether it closes on it or
        // not - because policy is answered where the key was named and must not become a delivery.
        if (taker is not IInputPathSink sink || !sink.NamesPath)
        {
            return true;
        }

        // A sink that names a path with nothing to aim at - a popup whose tree has no control that
        // can take a key - declines: the key carries on to the window exactly as if the sink had
        // not answered at all.
        if (sink.PathTarget is not { } target || sink.PathHost is not { } popupHost)
        {
            return RouteWindowKeyDown(key, modifiers, isRepeat, skipPath: false);
        }

        var e = new KeyEventArgs(key, modifiers, isRepeat)
        {
            Target = target,
            Kind = InputEventKind.KeyPress,
        };

        if (popupHost.RoutePopupKeyDown(e))
        {
            return true;
        }

        return RouteWindowKeyDown(key, modifiers, isRepeat, skipPath: ReferenceEquals(popupHost, this));
    }

    /// <summary>
    /// The window's own share of a key: its capture tier, its control tree, and its bubble tier,
    /// which is the host tier's <see cref="RunHostBubble(KeyEventArgs)"/>.
    /// </summary>
    /// <param name="key">The key that was pressed.</param>
    /// <param name="modifiers">The modifier keys held while it was pressed.</param>
    /// <param name="isRepeat">True when the platform is repeating a held key.</param>
    /// <param name="skipPath">
    /// True when the path has already been walked for this key, which is the case for a popup drawn
    /// in this host's overlay layer: its content is what this host has focused, so walking the
    /// window's tree again would deliver the key a second time to the same control.
    /// </param>
    /// <returns>True when a tier or the tree claimed the key.</returns>
    private bool RouteWindowKeyDown(Key key, Modifiers modifiers, bool isRepeat, bool skipPath)
    {
        var e = new KeyEventArgs(key, modifiers, isRepeat)
        {
            Kind = InputEventKind.KeyPress,
        };

        if (RunWindowCapture(e))
        {
            return true;
        }

        if (!skipPath && _focused is { } focused)
        {
            e.Target = focused;

            Route(e);

            if (e.Handled)
            {
                return true;
            }
        }

        return RunHostBubble(e);
    }

    /// <summary>
    /// The window tier's capture side: the menu bar's Alt+mnemonic, the menu accelerators, and
    /// focus traversal, in the order they have always been offered. Each one claims the key by
    /// stopping propagation, so the path and the selection never see it.
    /// </summary>
    /// <remarks>
    /// The tier sits above the path and is not a node on it, so it does not touch
    /// <see cref="InputEventArgs.IsCapturing"/>: that property says which of the two path passes a
    /// node is being asked in, and no pass is running here.
    /// </remarks>
    /// <returns>True when the window tier claimed the key.</returns>
    private bool RunWindowCapture(KeyEventArgs e)
    {
        if (_menuBar is { } bar && bar.ProcessKeyDown(e.Key, e.Modifiers, e.IsRepeat))
        {
            // Alt+mnemonic reaches the bar before anything else, the way a native menu bar is
            // reached even when a control has the focus. The mnemonic is offered the repeat flag
            // like every other receiver on the ladder, so the one tier that could see a held
            // Alt+letter can tell it from a fresh press.
            e.StopPropagation();
        }
        else if (Window is { } window && window.TryInvokeShortcut(e.Key, e.Modifiers))
        {
            e.StopPropagation();
        }
        else if (e.Key == Key.Tab)
        {
            MoveFocus((e.Modifiers & Modifiers.Shift) != 0 ? -1 : 1);
            e.StopPropagation();
        }

        return e.Handled;
    }

    /// <summary>
    /// The host tier's bubble side, last: the commands that consume the selection.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Reaching here means the whole path declined the key. The selection spanning controls is scope
    /// rather than an element - this host's answer to <c>document.getSelection()</c> - and the
    /// commands that consume it are the host's, but only after the tree has had its turn: a focused
    /// control may own Copy for its own caret, and a <see cref="TextBox"/> is allowed to copy that.
    /// That is the ownership rule of D18, and it is why a control claims a consuming command only
    /// when it performed it.
    /// </para>
    /// <para>
    /// With nothing selected the tier has nothing to say and the key stays declined, which keeps the
    /// platform free to do whatever it otherwise would with it. The two shortcuts are matched as
    /// <see cref="Shortcut"/>s rather than compared against <see cref="Modifiers.Control"/> directly,
    /// so Ctrl+Shift+C cannot be taken by the Ctrl+C path and macOS reaches both through Cmd.
    /// </para>
    /// </remarks>
    /// <param name="e">The key the whole path declined.</param>
    /// <returns>True when the tier copied, false when the key is not one of its commands.</returns>
    private bool RunHostBubble(KeyEventArgs e)
    {
        if (_selection.IsEmpty)
        {
            return false;
        }

        if (CopySelectionShortcut.Matches(e.Key, e.Modifiers))
        {
            return CopySelection();
        }

        if (CopySelectionAsPlainTextShortcut.Matches(e.Key, e.Modifiers))
        {
            return CopySelectionAsPlainText();
        }

        return false;
    }

    /// <summary>
    /// Routes a key release to the input sinks and then up the focused control's path.
    /// </summary>
    /// <param name="key">The key that was released.</param>
    /// <param name="modifiers">The modifier keys held while it was released.</param>
    /// <remarks>
    /// <para>
    /// The sinks are asked first, in the same order as for the press - newest first - so an open
    /// popup completes a keyboard activation inside itself instead of the window's own focused
    /// control doing so: a <see cref="Button"/> raises its click on key-up. A sink that names a
    /// path is delivered down it, exactly as for the press, so the release travels the popup's own
    /// path between the owner's host tiers and the window's tiers are reached only for what the
    /// popup declined (**D25**).
    /// </para>
    /// <para>
    /// A sink that declines a release has declined a press the same way, so the release carries on
    /// down the same chain and ends at the focused control, which is where a declined press ends.
    /// The one thing that changes is a sink that took the press and has gone by the release: Escape
    /// closes the popup its sink was forwarding into, and that popup keeps the release even though
    /// nothing is left to answer for it. A second popup - the level above - and the control behind
    /// must not act on the second half of a keystroke the popup already took.
    /// </para>
    /// <para>
    /// The release is aimed at the control that has the focus now, whatever had it when the key went
    /// down, and travels the same path the press does: the capture pass from the root down to the
    /// target, then the bubble pass back up, where the focused control's own handling runs from the
    /// target's visit and each ancestor is offered the release after it.
    /// </para>
    /// </remarks>
    public void ProcessKeyUp(Key key, Modifiers modifiers = Modifiers.None) =>
        Guard(() =>
        {
            if (FindSinkForRelease(key, modifiers) is { } taker)
            {
                // The release belongs to the sink that took the press, and it is delivered down
                // the same path the press named.
                _keysTakenBySinks?.Remove(key);
                RouteSinkKeyUp(taker, key, modifiers);
                return;
            }

            if (_keysTakenBySinks is { } taken && taken.TryGetValue(key, out var takenBy))
            {
                taken.Remove(key);

                if (_inputSinks?.Contains(takenBy) != true)
                {
                    return;
                }
            }

            RouteWindowKeyUp(key, modifiers);
        });

    /// <summary>
    /// Delivers a release an input sink named down the path it named, and on to the window for
    /// whatever the popup declined (**D25**).
    /// </summary>
    /// <remarks>
    /// The popup's host tier runs its capture and bubble positions for the release too, but its
    /// bubble side claims nothing here: the commands that consume the selection are chosen from a
    /// press, and offering the release as well would copy the selection twice for one Ctrl+C.
    /// </remarks>
    /// <param name="taker">The sink that said the release was its own.</param>
    /// <param name="key">The key that was released.</param>
    /// <param name="modifiers">The modifier keys held while it was released.</param>
    private void RouteSinkKeyUp(IInputSink taker, Key key, Modifiers modifiers)
    {
        if (taker is not IInputPathSink sink || !sink.NamesPath)
        {
            return;
        }

        if (sink.PathTarget is not { } target || sink.PathHost is not { } popupHost)
        {
            RouteWindowKeyUp(key, modifiers);
            return;
        }

        var e = new KeyEventArgs(key, modifiers)
        {
            Target = target,
            Kind = InputEventKind.KeyRelease,
        };

        if (popupHost.RoutePopupKeyUp(e))
        {
            return;
        }

        RouteWindowKeyUp(key, modifiers, skipPath: ReferenceEquals(popupHost, this));
    }

    /// <summary>The window's own share of a key release: its focused control's path, and nothing else.</summary>
    /// <param name="key">The key that was released.</param>
    /// <param name="modifiers">The modifier keys held while it was released.</param>
    /// <param name="skipPath">
    /// True when the path has already been walked for this release, which is the case for a popup
    /// drawn in this host's overlay layer.
    /// </param>
    private void RouteWindowKeyUp(Key key, Modifiers modifiers, bool skipPath = false)
    {
        if (skipPath || _focused is not { } focused)
        {
            return;
        }

        Route(new KeyEventArgs(key, modifiers)
        {
            Target = focused,
            Kind = InputEventKind.KeyRelease,
        });
    }

    /// <summary>
    /// Routes a key down this popup's own path, wrapped by this host's own two tiers (**D25**).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The popup's host has both positions on the ladder even though the popup is not a window: its
    /// capture side manages the popup's selection at the moment the press arrives, and its bubble
    /// side is where its own consuming commands are reached - the duties a <see cref="TextBox"/>
    /// inside a popup needs. Application-wide handlers stay with the owner, which is why the owner
    /// never hears about a control inside a popup twice.
    /// </para>
    /// <para>
    /// The popup's capture side claims no key today for the same reason the window's does not: its
    /// closed set is the input that manages the selection, and no key destroys one. It is named here
    /// rather than omitted so the position exists before something wants to stand in it.
    /// </para>
    /// </remarks>
    /// <param name="e">The press, aimed at the control the popup has focused.</param>
    /// <returns>True when the popup's path or its own host tier claimed the key.</returns>
    internal bool RoutePopupKeyDown(KeyEventArgs e)
    {
        Route(e);

        return e.Handled || RunHostBubble(e);
    }

    /// <summary>
    /// Routes a key release down this popup's own path, with the same tiers as the press (**D25**).
    /// </summary>
    /// <param name="e">The release, aimed at the control the popup has focused now.</param>
    /// <returns>True when the popup's path claimed the release.</returns>
    internal bool RoutePopupKeyUp(KeyEventArgs e)
    {
        Route(e);

        return e.Handled;
    }

    /// <summary>
    /// Runs both passes of a routed input event over the target's path: the capture pass from the
    /// root down to the target, then - unless propagation was stopped - the bubble pass back up.
    /// </summary>
    /// <param name="e">
    /// The event, whose <see cref="InputEventArgs.Target"/> decides the route; an event with no
    /// target is not routed at all.
    /// </param>
    /// <remarks>
    /// <para>
    /// The path is built once into a buffer this host keeps and read by both passes, in opposite
    /// directions, so a routed event allocates no array at all once its depth has been seen -
    /// including a pointer move, which runs at pointer rate.
    /// <see cref="InputEventArgs.IsCapturing"/> is set by the capture pass and cleared before the
    /// bubble pass starts.
    /// </para>
    /// <para>
    /// An inert control - or a disabled one, which is inert too - is a wall rather than a gate: the
    /// capture pass stops before the first node whose <see cref="Control.EffectiveInert"/> is true,
    /// and the bubble pass starts at the node before it. A target inside an inert subtree is
    /// therefore never visited by either pass, and neither is anything between it and the inert
    /// control - the subtree is transparent to the event, which is the rule the whole span below it
    /// would otherwise only have had at the leaf. The capture pass returns where it stopped so the
    /// bubble pass can use the same bound; when nothing on the path is inert the bound is the path's
    /// length and the walk is the whole path, as before. The event's
    /// <see cref="InputEventArgs.Target"/> is left as it was, so the legacy virtual is never
    /// dispatched for an event whose target was skipped.
    /// </para>
    /// <para>
    /// Each node is offered its own view of the event,
    /// <see cref="InputEventArgs.ForControl"/>, which for a pointer event carries the position in
    /// that node's coordinates. The flags are copied back after every visit, so the two axes travel
    /// with the event rather than with the copy a node happened to be handed.
    /// </para>
    /// </remarks>
    private void Route(InputEventArgs e)
    {
        if (e.Target is not { } target)
        {
            return;
        }

        var path = RentInputPath(target, out int length);

        try
        {
            // The capture pass reports where it stopped, which is the first inert node's index or
            // the path's length. That is the bubble pass's bound as well: the reachable prefix is
            // the whole of the event's route in both directions.
            int reachable = RouteCapture(e, path, length);

            if (e.Handled)
            {
                return;
            }

            RouteBubble(e, path, reachable);
        }
        finally
        {
            ReleaseInputPath();
        }
    }

    /// <summary>
    /// Fills this host's path buffer for the nesting level the caller is at with
    /// <paramref name="target"/>'s path, root first, and returns it with the number of nodes in it.
    /// </summary>
    /// <param name="target">The control the event is aimed at, which is the path's last node.</param>
    /// <param name="length">The number of nodes in the returned buffer.</param>
    /// <returns>
    /// The buffer, valid until the matching <see cref="ReleaseInputPath"/>. Its length may exceed
    /// <paramref name="length"/>; only the first that many entries are the path.
    /// </returns>
    /// <remarks>
    /// The first walk at a nesting level allocates its buffer, and so does a walk that is deeper than
    /// the deepest one that level has seen. Everything else - every key press, every pointer move -
    /// reuses what is there. The entries past the path are cleared, because a buffer outlives the
    /// tree it was filled from and stale entries would keep detached controls alive.
    /// </remarks>
    private Control[] RentInputPath(Control target, out int length)
    {
        int depth = 0;

        for (Control? current = target; current is not null; current = current.Parent)
        {
            depth++;
        }

        int level = _inputPathDepth++;

        if (level == _inputPaths.Count)
        {
            _inputPaths.Add(null);
        }

        var buffer = _inputPaths[level];

        if (buffer is null || buffer.Length < depth)
        {
            buffer = new Control[depth];
            _inputPaths[level] = buffer;
        }
        else if (buffer.Length > depth)
        {
            Array.Clear(buffer, depth, buffer.Length - depth);
        }

        length = depth;

        for (Control? current = target; current is not null; current = current.Parent)
        {
            buffer[--depth] = current;
        }

        return buffer;
    }

    /// <summary>Ends the walk that <see cref="RentInputPath"/> started at the current nesting level.</summary>
    private void ReleaseInputPath() => _inputPathDepth--;

    /// <summary>
    /// Runs the capture pass: the root first, then each node down to the target, which is the last
    /// node visited. A node that stops propagation ends the walk, and because the bubble pass then
    /// never runs the target's own handling does not happen either.
    /// </summary>
    /// <returns>
    /// The number of nodes the walk covers on both passes: the index of the first node that is
    /// <see cref="Control.EffectiveInert"/>, or <paramref name="length"/> when there is none. The
    /// inert node itself is not visited, so its capture handlers do not run and neither do those of
    /// anything between it and the target.
    /// </returns>
    private static int RouteCapture(InputEventArgs e, Control[] path, int length)
    {
        e.IsCapturing = true;

        try
        {
            for (int i = 0; i < length; i++)
            {
                if (path[i].EffectiveInert)
                {
                    return i;
                }

                var node = e.ForControl(path[i]);
                path[i].RaiseInputCapture(node);
                e.CopyFlagsFrom(node);

                if (e.Handled)
                {
                    return length;
                }
            }
        }
        finally
        {
            e.IsCapturing = false;
        }

        return length;
    }

    /// <summary>
    /// Runs the bubble pass: the target first, whose own handling is dispatched from inside
    /// <see cref="Control.OnInputBubble"/>, then each ancestor up to the root. A node that stops
    /// propagation ends the walk, so an event the target claimed is not seen by the containers
    /// above it.
    /// </summary>
    /// <param name="e">The event, whose flags carry what each node said between visits.</param>
    /// <param name="path">The path, root first, as <see cref="RentInputPath"/> filled it.</param>
    /// <param name="length">
    /// How many of the path's nodes are on the event's route - the bound <see cref="RouteCapture"/>
    /// returned, which excludes an inert node and everything below it.
    /// </param>
    private static void RouteBubble(InputEventArgs e, Control[] path, int length)
    {
        e.IsCapturing = false;

        for (int i = length - 1; i >= 0; i--)
        {
            var node = e.ForControl(path[i]);
            path[i].RaiseInputBubble(node);
            e.CopyFlagsFrom(node);

            if (e.Handled)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Routes typed text to the focused control, after the input sinks have been offered it.
    /// </summary>
    /// <param name="text">The characters the platform produced for one input event.</param>
    public void ProcessTextInput(string text) =>
        Guard(() =>
        {
            if (ProcessTextInSinks(text))
            {
                return;
            }

            _focused?.RaiseTextInput(new TextInputEventArgs(text));
        });

    /// <summary>
    /// Asks the focused control whether it takes text composition at all, such as a text box that
    /// is not read-only. A platform input method calls this when it begins a composition.
    /// </summary>
    /// <returns>
    /// True when the control took the composition, false when nothing is focused or the control
    /// declined.
    /// </returns>
    /// <remarks>
    /// Until a composition begins nothing is held: a control that declines is never touched by a
    /// preedit, and the commit still arrives through <see cref="ProcessTextInput"/> as ordinary
    /// text, so a field that refuses composition is simply a field where the preedit is not shown.
    /// </remarks>
    public bool BeginComposition() =>
        Guard(() => _focused?.RaiseCompositionStarted() ?? false, false);

    /// <summary>
    /// Offers the focused control the uncommitted text of a composition and the position of the
    /// platform's caret inside it.
    /// </summary>
    /// <param name="text">The preedit string. It is not part of the control's value.</param>
    /// <param name="caretIndex">Where the platform's caret sits inside <paramref name="text"/>.</param>
    /// <returns>True when the control is composing, false when nothing is focused or it declined.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is null.</exception>
    public bool UpdateComposition(string text, int caretIndex)
    {
        ArgumentNullException.ThrowIfNull(text);

        return Guard(() => _focused?.RaiseCompositionUpdated(text, caretIndex) ?? false, false);
    }

    /// <summary>
    /// Ends a composition with <paramref name="text"/>: the focused control drops its preedit and
    /// the text goes through the ordinary text path.
    /// </summary>
    /// <param name="text">The committed text, which may be empty.</param>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is null.</exception>
    /// <remarks>
    /// The commit is exactly as if the same characters had been typed: it is offered to the input
    /// sinks first and then inserted by the control, so undo, validation,
    /// <see cref="TextBox.MaxLength"/> and the autocomplete handler all see an ordinary insert.
    /// </remarks>
    public void CommitComposition(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        Guard(() =>
        {
            _focused?.RaiseCompositionCancelled();
            ProcessTextInput(text);
        });
    }

    /// <summary>
    /// Ends a composition without committing anything, leaving the focused control's value and
    /// undo history exactly as they were.
    /// </summary>
    public void CancelComposition() => Guard(() => _focused?.RaiseCompositionCancelled());

    /// <summary>
    /// The insertion point of the focused control, in host (logical) coordinates, which is where a
    /// platform input method places its candidate window.
    /// </summary>
    /// <param name="bounds">The caret rect, or an empty rect when there is no answer.</param>
    /// <returns>True when a control answered.</returns>
    /// <remarks>
    /// A control with no caret of its own answers its own bounds, so a backend always has a
    /// sensible rectangle to anchor to. Each backend converts from this host space into the space
    /// its platform wants, rather than the other way round.
    /// </remarks>
    public bool TryGetCaretBounds(out SKRect bounds)
    {
        if (_focused is { } control && control.TryGetCaretBounds(out bounds))
        {
            return true;
        }

        bounds = default;
        return false;
    }

    /// <summary>
    /// Pushes <paramref name="sink"/> onto the window's input sinks, so it sees keys, their releases
    /// and typed text before the focused control does. Dispose the result to remove it again.
    /// </summary>
    public IDisposable AddInputSink(IInputSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);

        _inputSinks ??= new List<IInputSink>();

        if (!_inputSinks.Contains(sink))
        {
            _inputSinks.Add(sink);
        }

        return new InputSinkToken(this, sink);
    }

    /// <summary>Removes a sink that <see cref="AddInputSink"/> added.</summary>
    public void RemoveInputSink(IInputSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _inputSinks?.Remove(sink);
    }

    /// <summary>
    /// Offers a key to the sinks, newest first, and answers with the one that took it. A sink may
    /// remove itself while it handles the key, so the walk re-reads the live list rather than a copy
    /// of it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// "Took it" means the sink answered true, which a sink that names a path does when it is
    /// claiming the key for its own tree rather than delivering it (**D25**): the answer is the
    /// same, and what the answer means is
    /// <see cref="RouteSinkKeyDown(IInputSink, Key, Modifiers, bool)"/>'s to read.
    /// </para>
    /// <para>
    /// <paramref name="isRepeat"/> is passed on rather than filtered on. A sink already receives
    /// every repeated press today, because every repeated key message is dispatched the same way, so
    /// leaving the flag out would not keep repeats from the first tier - it would only stop them
    /// being distinguishable there, which is the one thing a receiver that never saw the first press
    /// needs.
    /// </para>
    /// </remarks>
    private IInputSink? FindSinkForKeyDown(Key key, Modifiers modifiers, bool isRepeat)
    {
        if (_inputSinks is not { Count: > 0 } sinks)
        {
            return null;
        }

        for (var i = sinks.Count - 1; i >= 0; i--)
        {
            if (i >= sinks.Count)
            {
                continue;
            }

            // Read before the call: a sink that handles the key may close a popup, and closing one
            // takes its sink off this list, so the index it was found at need not be valid any more.
            var sink = sinks[i];

            if (sink.ProcessKeyDown(key, modifiers, isRepeat))
            {
                return sink;
            }
        }

        return null;
    }

    /// <summary>
    /// Offers a key release to the sinks, newest first, the same way a press is offered, and answers
    /// with the one that took it. A sink may remove itself while it handles the release - Escape
    /// closing the popup that had the press - so the walk re-reads the live list rather than a copy
    /// of it.
    /// </summary>
    private IInputSink? FindSinkForRelease(Key key, Modifiers modifiers)
    {
        if (_inputSinks is not { Count: > 0 } sinks)
        {
            return null;
        }

        for (var i = sinks.Count - 1; i >= 0; i--)
        {
            if (i >= sinks.Count)
            {
                continue;
            }

            var sink = sinks[i];

            if (sink.ProcessKeyUp(key, modifiers))
            {
                return sink;
            }
        }

        return null;
    }

    private bool ProcessTextInSinks(string text)
    {
        if (_inputSinks is not { Count: > 0 } sinks)
        {
            return false;
        }

        for (var i = sinks.Count - 1; i >= 0; i--)
        {
            if (i < sinks.Count && sinks[i].ProcessTextInput(text))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Moves keyboard focus to the given control (null clears focus).</summary>
    /// <remarks>
    /// <para>
    /// A control that cannot be reached - disabled, not focusable, or inside a container that has
    /// stopped showing its content, such as the section of a collapsed expander - is not focused.
    /// The Tab order already leaves such a control out; this is what stops anything else, a
    /// programmatic <see cref="Control.Focus"/> included, from putting the focus where the
    /// user cannot see it.
    /// </para>
    /// <para>
    /// Only the controls that gained and lost the focus are repainted: each of them invalidates its
    /// own client area from <see cref="Control"/>'s focus notifications, and every focus cue this
    /// library draws - a ring, a state border, a list row's accent - is painted inside the control
    /// that draws it. No container paints on behalf of a focused descendant, so there is nothing a
    /// window-wide repaint would add.
    /// </para>
    /// </remarks>
    public void SetFocus(Control? control)
    {
        if (ReferenceEquals(_focused, control))
        {
            return;
        }

        if (control is not null && (!control.Focusable || !control.IsReachable))
        {
            return;
        }

        var previous = _focused;

        // A composition belongs to the control it started on, so leaving the field ends it. The
        // preedit is dropped before the control hears about the lost focus, so nothing it does in
        // response sees a half-finished composition.
        previous?.RaiseCompositionCancelled();
        previous?.RaiseLostFocus();

        // A control's internal selection only lives while it holds focus, so leaving the
        // control ends it - that keeps a caret from lingering next to another selection.
        if (previous is not null && ReferenceEquals(_selectionOwner, previous))
        {
            ReleaseSelectionOwner();
        }

        // No invalidation here: each control that shows a focus cue invalidates itself from
        // RaiseLostFocus/RaiseGotFocus, and every ring this library draws is inside the control
        // that draws it. A blanket whole-window repaint here made every Tab and every click into a
        // field a full frame, which is exactly the cost partial updates exist to avoid.
        _focused = control;
        _focused?.RaiseGotFocus();
    }

    /// <summary>
    /// Sends every later pointer move, button release and wheel turn to <paramref name="control"/>
    /// until it releases the capture, whether or not the pointer is over it. A press captures the
    /// control it hit on its own; this is for a drag a control starts deliberately, so a scrollbar
    /// thumb keeps tracking the pointer outside the bar.
    /// </summary>
    /// <remarks>
    /// An inert control cannot take a new capture, for the same reason nothing else can reach it; a
    /// control that becomes inert after it took one keeps it, and the route cuts the path at the
    /// inert node instead, so the capture ends where it should - at the release.
    /// </remarks>
    /// <param name="control">The control to capture the pointer for.</param>
    /// <exception cref="ArgumentNullException"><paramref name="control"/> is null.</exception>
    public void CaptureMouse(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);

        if (control.EffectiveInert)
        {
            return;
        }

        _captured = control;

        // The cursor answers from the capture now, so the control that just took it may already show
        // something else than what is under the pointer did.
        RefreshCursor();
    }

    /// <summary>Gives up a capture taken by <paramref name="control"/>, if it is the one holding it.</summary>
    /// <param name="control">
    /// The control releasing the pointer. A control that does not hold the capture changes nothing.
    /// </param>
    public void ReleaseMouseCapture(Control control)
    {
        if (ReferenceEquals(_captured, control))
        {
            _captured = null;
            RefreshCursor();
        }
    }

    /// <summary>
    /// Declares that <paramref name="owner"/> is starting a selection of its own - a text box
    /// caret or selection, for example. Only one selection may exist at a time, so the host's
    /// control-level selection is cleared and any other control's internal selection is dropped
    /// before the caller proceeds.
    /// </summary>
    public void ClaimSelection(Control owner)
    {
        ArgumentNullException.ThrowIfNull(owner);

        var previous = _selectionOwner;
        _selectionOwner = owner;
        _selecting = false;
        _draggingSelection = false;

        // No host-wide repaint: `Clear` damages every control the control-level selection covered,
        // `RaiseSelectionCleared` makes the previous owner repaint itself, and the new owner
        // repaints from the caret activation or selection that called this. The blanket
        // `Invalidate()` that used to follow those three repainted the whole window for an owner
        // change that had nothing on screen outside the two controls.
        _selection.Clear();

        if (!ReferenceEquals(previous, owner))
        {
            previous?.RaiseSelectionCleared();
        }
    }

    /// <summary>Clears every selection: the control-level selection and any control's internal one.</summary>
    public void ClearSelection()
    {
        _selection.Clear();
        ReleaseSelectionOwner();
    }

    /// <summary>
    /// The shortcut that copies the selection, Ctrl+C - Cmd+C on macOS, since
    /// <see cref="Modifiers.Control"/> is the platform's accelerator modifier.
    /// </summary>
    public static Shortcut CopySelectionShortcut { get; } = new(Key.C, Modifiers.Control);

    /// <summary>
    /// The shortcut that copies the selection as plain text, Ctrl+Shift+C - Cmd+Shift+C on macOS.
    /// </summary>
    public static Shortcut CopySelectionAsPlainTextShortcut { get; } =
        new(Key.C, Modifiers.Control | Modifiers.Shift);

    /// <summary>
    /// Copies the current selection to the clipboard. Every control the selection touches
    /// contributes its own piece of the text, in visual order; inline pieces concatenate and
    /// block pieces are separated with <see cref="SelectionTextSeparator"/>. Controls that can
    /// describe their formatting also contribute an HTML flavour, so rich targets paste the
    /// formatting. Returns true when text was copied.
    /// </summary>
    /// <remarks>
    /// This is what <see cref="CopySelectionShortcut"/> presses and what the Copy row of
    /// <see cref="ContextMenu.CreateCopyMenu"/> invokes, so the key, the hint beside it and the row
    /// are one code path rather than three that can drift apart.
    /// </remarks>
    public bool CopySelection()
    {
        var text = _selection.GetText(SelectionTextSeparator);
        if (text.Length == 0)
        {
            return false;
        }

        Clipboard.SetHtml(text, _selection.GetHtml(SelectionTextSeparator));
        return true;
    }

    /// <summary>
    /// Copies the current selection to the clipboard as plain text: the same characters
    /// <see cref="CopySelection"/> writes, without the HTML flavour.
    /// Returns true when text was copied.
    /// </summary>
    /// <remarks>
    /// The plain flavour is a property of the selection rather than of any one page's menu, so the
    /// host owns it the same way it owns the formatted one.
    /// </remarks>
    public bool CopySelectionAsPlainText()
    {
        var text = _selection.GetText(SelectionTextSeparator);
        if (text.Length == 0)
        {
            return false;
        }

        Clipboard.SetText(text);
        return true;
    }

    private void ReleaseSelectionOwner()
    {
        var previous = _selectionOwner;
        if (previous is null)
        {
            return;
        }

        _selectionOwner = null;
        previous.RaiseSelectionCleared();
    }

    /// <summary>
    /// Finds the control under a point. <paramref name="hover"/> asks for the control the pointer
    /// belongs to, which is the one below an overlay that only exists to catch presses.
    /// </summary>
    private Control? HitTest(SKPoint location, bool hover = false)
    {
        // Hit testing reads the rectangles layout produced, and a size that arrived since the last
        // frame has not been laid out yet. Answering it here aims the pointer at the tree that is
        // about to be on screen rather than the one it was in a frame ago.
        if (_layoutPending)
        {
            PerformLayout();
        }

        // A press on a title of the bar's own open menu belongs to the bar even while the dismiss
        // catcher covers it, so clicking another title switches menus and clicking the open one
        // closes it. Everywhere else, and over any other popup, the catcher keeps the press.
        var titleBar = _menuBar is { } bar && bar.HitTestTitle(new SKPoint(
            location.X - bar.Bounds.Left,
            location.Y - bar.Bounds.Top)) >= 0 ? bar : null;

        if (_overlays is not null)
        {
            for (int i = _overlays.Count - 1; i >= 0; i--)
            {
                var overlay = _overlays[i];

                if (overlay.PassesHoverThrough &&
                    (hover || titleBar?.OwnsDismissCatcher(overlay) == true))
                {
                    continue;
                }

                if (overlay.HitTest(location) is { } hit)
                {
                    return hit;
                }
            }
        }

        if (_menuBar?.HitTest(location) is { } barHit)
        {
            return barHit;
        }

        return _root?.HitTest(location);
    }

    /// <summary>
    /// Runs an entry point that a backend calls from a platform callback, so a failure reaches
    /// <see cref="Application.AddUnhandledExceptionHandler"/> instead of unwinding into the native frame
    /// that called it. With no application the exception is rethrown to the caller, which is what a
    /// standalone host has always done.
    /// </summary>
    private static void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
        }
    }

    /// <summary>Guarded variant of <see cref="Guard(Action)"/> for an entry point that returns a value.</summary>
    private static T Guard<T>(Func<T> func, T fallback)
    {
        try
        {
            return func();
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
            return fallback;
        }
    }

    /// <summary>
    /// Guarded invocation of a handler list, without the closure <see cref="Guard(Action)"/> would need.
    /// </summary>
    /// <param name="action">The handlers to run; may be null or multicast.</param>
    /// <param name="state">What to pass them.</param>
    /// <remarks>
    /// A frame runs these on every paint, so the lambda a <c>Guard(() => action(state))</c> would capture
    /// is one allocation per frame per handler list. The lambda is what makes that allocation, not the
    /// call: an existing delegate is passed straight through.
    /// </remarks>
    private static void Guard<T>(Action<T> action, T state)
    {
        try
        {
            action(state);
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
        }
    }

    private void BeginSelection(Control control, SKPoint location)
    {
        ReleaseSelectionOwner();
        _selection.Begin(new SelectionPosition(control, control.GetSelectionOffset(ToLocal(control, location))));
    }

    private void ExtendSelection(SKPoint location)
    {
        var position = ResolveSelectionPosition(location);
        if (position.IsEmpty)
        {
            return;
        }

        _selection.SetFocus(position);
    }

    /// <summary>
    /// Resolves a pointer location to a selection position. A location over a selectable control
    /// maps straight into that control; a location outside every selectable control - the gap
    /// between two controls, the padding of a panel, or beyond the surface - clamps to the
    /// nearest one, so dragging off the end of the content selects up to that end instead of
    /// freezing wherever the pointer last happened to be over a control.
    /// </summary>
    private SelectionPosition ResolveSelectionPosition(SKPoint location)
    {
        var target = FindSelectionTarget(HitTest(location));
        if (target is not null)
        {
            return new SelectionPosition(target, target.GetSelectionOffset(ToLocal(target, location)));
        }

        var nearest = FindNearestSelectable(location) ?? _selection.Focus.Control ?? _selection.Anchor.Control;
        return nearest is null
            ? default
            : new SelectionPosition(nearest, nearest.GetSelectionOffset(ToLocal(nearest, location)));
    }

    /// <summary>
    /// The selectable control whose client area is closest to <paramref name="location"/>. Ties
    /// keep the control that currently holds the moving end of the selection, so a drag along an
    /// edge between two neighbours does not flicker between them.
    /// </summary>
    private Control? FindNearestSelectable(SKPoint location)
    {
        var current = _selection.Focus.Control;
        Control? best = current is { } control && control.SelectionUnitCount > 0 ? control : null;
        float bestDistance = best is null
            ? float.MaxValue
            : DistanceToRect(location, ToHost(best, best.ClientRect));

        CollectNearestSelectable(_root, location, ref best, ref bestDistance);
        return best;
    }

    private static void CollectNearestSelectable(
        Control? control,
        SKPoint location,
        ref Control? best,
        ref float bestDistance)
    {
        if (control is null || !control.Visible || control.EffectiveInert)
        {
            return;
        }

        if (control.SelectionUnitCount > 0)
        {
            // Matches the selection's own walk: a selectable control hides its children.
            float distance = DistanceToRect(location, ToHost(control, control.ClientRect));
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = control;
            }

            return;
        }

        if (!control.HasChildren)
        {
            return;
        }

        foreach (var child in control.Controls)
        {
            CollectNearestSelectable(child, location, ref best, ref bestDistance);
        }
    }

    private static float DistanceToRect(SKPoint point, SKRect rect)
    {
        float dx = point.X < rect.Left ? rect.Left - point.X : point.X > rect.Right ? point.X - rect.Right : 0f;
        float dy = point.Y < rect.Top ? rect.Top - point.Y : point.Y > rect.Bottom ? point.Y - rect.Bottom : 0f;
        return MathF.Sqrt((dx * dx) + (dy * dy));
    }

    /// <summary>Maps a point from a control's coordinate space to the host's.</summary>
    /// <remarks>
    /// A zoomed container scales both the child's own position and the content offset it applies
    /// while painting, so the multiplication happens after both have been added.
    /// </remarks>
    private static SKPoint ToHost(Control control, SKPoint point)
    {
        for (var current = control; current is not null; current = current.Parent)
        {
            point = new SKPoint(point.X + current.Left, point.Y + current.Top);

            if (current.Parent is { } parent)
            {
                var offset = parent.GetChildOffset(current);
                var multiplier = parent.GetChildScaleFactor(current);
                point = new SKPoint(
                    (point.X + offset.X) * multiplier,
                    (point.Y + offset.Y) * multiplier);
            }
        }

        return point;
    }

    /// <summary>Maps a rectangle from a control's coordinate space to the host's.</summary>
    internal static SKRect ToHost(Control control, SKRect rect)
    {
        var origin = ToHost(control, SKPoint.Empty);
        var scale = control.EffectiveScaleMultiplier;

        return new SKRect(
            origin.X + (rect.Left * scale),
            origin.Y + (rect.Top * scale),
            origin.X + (rect.Right * scale),
            origin.Y + (rect.Bottom * scale));
    }

    /// <summary>
    /// Returns the control that should own a selection position for <paramref name="control"/>:
    /// the control itself when it is selectable, otherwise its nearest selectable ancestor (so
    /// clicking a link or a chip inside a selectable label selects the label).
    /// </summary>
    private static Control? FindSelectionTarget(Control? control)
    {
        for (var current = control; current is not null; current = current.Parent)
        {
            // A scrollbar inside a selectable control is chrome, not content: the press belongs to
            // the bar and must not begin, extend or release a selection of the control around it.
            if (current is ISelectionBarrier)
            {
                return null;
            }

            if (current.SelectionUnitCount > 0)
            {
                return current;
            }
        }

        return null;
    }

    private void SetCursor(Cursor cursor)
    {
        if (_cursor == cursor)
        {
            return;
        }

        _cursor = cursor;
        _cursorChanged?.Invoke(this);
    }

    /// <summary>
    /// Sets the cursor from the control that owns the pointer, which is the captured control when
    /// there is one and the control under the pointer otherwise.
    /// </summary>
    /// <remarks>
    /// The capture comes first for the same reason input routing puts it first: while a control holds
    /// the pointer it is the control the gesture belongs to, and what it is dragging can be a frame
    /// behind the pointer. Asking whatever is under the pointer in that moment is what made a pressed
    /// splitter flicker between its resize cursor and the arrow.
    /// </remarks>
    /// <param name="owner">The control that captured the pointer, or the one under it.</param>
    private void SetCursorFor(Control? owner)
    {
        SetCursor(owner is not null && _mousePosition is { } position
            ? owner.GetCursorAt(ToLocal(owner, position))
            : Cursor.Default);
    }

    /// <summary>
    /// Asks the control under the pointer for its cursor again, after something in the tree changed
    /// what it shows - or after the capture moved the question to another control.
    /// </summary>
    /// <remarks>
    /// The answer is resolved from the captured control when there is one, which is the point of it:
    /// a drag that has left the thing being dragged keeps the cursor the drag started with.
    /// </remarks>
    internal void RefreshCursor()
    {
        SetCursorFor(_captured ?? (_mousePosition is { } position ? HitTest(position, hover: true) : null));
    }

    private void MoveFocus(int direction)
    {
        var focusable = new List<Control>();
        CollectFocusable(_root, focusable);
        if (focusable.Count == 0)
        {
            return;
        }

        int current = _focused is null ? -1 : focusable.IndexOf(_focused);
        int next = current < 0
            ? (direction >= 0 ? 0 : focusable.Count - 1)
            : ((current + direction) % focusable.Count + focusable.Count) % focusable.Count;

        SetFocus(focusable[next]);
    }

    /// <summary>
    /// The controls Tab reaches under <paramref name="root"/>, in the order it reaches them, by the
    /// same rules <see cref="MoveFocus"/> uses for the window's own tree.
    /// </summary>
    /// <remarks>
    /// A popup walks its content with this instead of moving the window's focus: the popup's tree is
    /// not the window's tree, so <see cref="MoveFocus"/> would step onto the controls behind it.
    /// </remarks>
    /// <param name="root">The top of the subtree to walk, or null for nothing.</param>
    /// <returns>The tab stops, empty when there are none.</returns>
    internal static List<Control> CollectTabStops(Control? root)
    {
        var stops = new List<Control>();
        CollectFocusable(root, stops);
        return stops;
    }

    /// <summary>
    /// Collects the controls Tab can reach, in the order it reaches them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Tab order is per container, the way WinForms nests it: each container visits its own
    /// children in <see cref="Control.TabIndex"/> order, and a container that is itself a tab
    /// stop is collected before its children, so it is entered as a unit rather than interleaved
    /// with them. A child container's indices are therefore only compared with its siblings' -
    /// a control inside a nested panel does not sort against controls outside it.
    /// </para>
    /// <para>
    /// Equal <see cref="Control.TabIndex"/> values fall back to the order the children were
    /// added in, so the result is deterministic rather than dependent on how a sort happens to
    /// permute equals. With the default index of 0 everywhere that makes the walk plain tree order,
    /// which is what the host did before it ordered by index at all.
    /// </para>
    /// <para>
    /// Only the order changes here. Which controls are eligible is unchanged: a control is a stop
    /// when it is <see cref="Control.TabStop"/> and <see cref="Control.Focusable"/>, and
    /// an invisible or inert control - or one inside an invisible or inert subtree, which includes
    /// every subtree a container above it disabled, or one inside a container that has stopped
    /// showing its content - takes no part in the walk at all.
    /// That last case is a collapsed <see cref="Expander"/>: its section stays in the tree but
    /// is showing nothing, so nothing inside it is a stop. The walk asks the control rather than
    /// knowing what kind of container it is looking at, which is what lets any container that
    /// arranges its children to nothing say the same thing.
    /// </para>
    /// </remarks>
    private static void CollectFocusable(Control? control, List<Control> output)
    {
        if (control is null || !control.IsReachable)
        {
            return;
        }

        if (control.TabStop && control.Focusable)
        {
            output.Add(control);
        }

        int count = control.Controls.Count;
        if (count == 0)
        {
            return;
        }

        if (count == 1)
        {
            CollectFocusable(control.Controls[0], output);
            return;
        }

        // Array.Sort is not stable, so the current position is part of the key: that is what makes
        // equal indices keep tree order. The library does not reference System.Linq for an OrderBy.
        var order = new int[count];
        for (int i = 0; i < count; i++)
        {
            order[i] = i;
        }

        Array.Sort(order, (left, right) =>
        {
            int byIndex = control.Controls[left].TabIndex.CompareTo(control.Controls[right].TabIndex);
            return byIndex != 0 ? byIndex : left.CompareTo(right);
        });

        foreach (int index in order)
        {
            CollectFocusable(control.Controls[index], output);
        }
    }

    /// <summary>Maps a host point into a control's client coordinates.</summary>
    /// <remarks>
    /// <para>
    /// This is the control's own public inverse, deliberately, rather than a second walk of the
    /// parent chain here: the mapping has to undo a parent's zoom before the level above it, because
    /// a parent's multiplier applies to its child's position and content offset as much as to the
    /// child's own coordinates. A control-first loop that divides and then subtracts applies the
    /// innermost inverse to the host point, so it divides every ancestor's position by the
    /// multiplier as well - a click inside a zoomed panel that sits away from the origin then lands
    /// tens of pixels away from the pointer.
    /// </para>
    /// <para>
    /// With every multiplier at one the order is invisible (subtractions commute and the division is
    /// a no-op), which is why the coordinate path only had to state the rule once zoom arrived.
    /// Sharing <see cref="Control.HostToClient"/> means the input path and the public
    /// control-to-host conversions cannot drift apart again.
    /// </para>
    /// </remarks>
    private static SKPoint ToLocal(Control control, SKPoint point) => control.HostToClient(point);

    /// <summary>
    /// The subscription <see cref="AddInputSink"/> hands back. It is not an
    /// <see cref="HandlerToken{T}"/> because a sink is an object, not a handler delegate.
    /// </summary>
    private sealed class InputSinkToken : IDisposable
    {
        private UiHost? _host;
        private readonly IInputSink _sink;

        /// <summary>Remembers the host and the sink it will remove.</summary>
        /// <param name="host">The host the sink was added to.</param>
        /// <param name="sink">The sink to remove on disposal.</param>
        public InputSinkToken(UiHost host, IInputSink sink)
        {
            _host = host;
            _sink = sink;
        }

        /// <summary>Removes the sink again. Disposing twice is harmless.</summary>
        public void Dispose()
        {
            _host?.RemoveInputSink(_sink);
            _host = null;
        }
    }
}
