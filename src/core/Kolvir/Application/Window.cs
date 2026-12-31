using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Kolvir;

/// <summary>
/// One OS window. Thin: it forwards to an <see cref="IWindowBackend"/> and raises the
/// cross-platform events. It does not duplicate <see cref="UiHost"/>; <see cref="Host"/>
/// <em>is</em> the host.
/// </summary>
/// <remarks>
/// <para>
/// A window owns a service scope, so a service registered with
/// <see cref="ServiceCollectionExtensions.AddWindowScoped{TService}"/> is created once per
/// window and disposed when it closes. Input never passes through this type: the backend forwards
/// pointer and key events straight into <see cref="Host"/>.
/// </para>
/// <para>
/// Creating a window requires an <see cref="Application"/> to exist. The application does not
/// own the window's lifetime; you do, with <see cref="Dispose"/>.
/// </para>
/// </remarks>
public sealed partial class Window : IDisposable, IHasScrollbarTheme
{
    private Action<object>? _shown;
    private Action<object, CancelEventArgs>? _closing;
    private Action<object>? _closed;
    private Action<object>? _activated;
    private Action<object>? _deactivated;
    private Action<object>? _clientSizeChanged;
    private Action<object>? _locationChanged;
    private Action<object>? _scaleChanged;
    private Action<object>? _stateChanged;
    private readonly Application _application;
    private readonly IServiceScope _scope;
    private readonly IWindowHook[] _windowHooks;
    private Control? _content;
    private MenuBar? _menuBar;
    private ToolTip? _toolTip;
    private Window? _owner;
    private bool _clientSizeSet;
    private bool _isShown;
    private bool _shownRaised;
    private bool _isClosed;
    private bool _closeDeferred;
    private bool _tornDown;
    private SKSize? _pendingClientSize;
    private bool _clientSizeDeferred;
    private Union<SKColor, ThemeColor, InheritedValue> _captionColor = PropertyValue.Inherited;
    private Union<SKColor, ThemeColor, InheritedValue> _borderColor = PropertyValue.Inherited;
    private Union<ScrollbarTheme, InheritedValue> _scrollbarTheme = PropertyValue.Inherited;

    /// <summary>Creates an untitled window with no content.</summary>
    /// <exception cref="InvalidOperationException">No <see cref="Application"/> exists yet.</exception>
    public Window()
        : this(string.Empty, null)
    {
    }

    /// <summary>Creates an untitled window showing <paramref name="content"/>.</summary>
    /// <param name="content">The root of the window's control tree.</param>
    public Window(Control? content)
        : this(string.Empty, content)
    {
    }

    /// <summary>Creates a window titled <paramref name="title"/> showing <paramref name="content"/>.</summary>
    /// <param name="title">Title bar text.</param>
    /// <param name="content">The root of the window's control tree.</param>
    /// <exception cref="InvalidOperationException">No <see cref="Application"/> exists yet.</exception>
    public Window(string title, Control? content)
    {
        _application = Application.Current
            ?? throw new InvalidOperationException(
                "Create the Application before creating windows.");

        _scope = _application.Services.CreateScope();
        _scope.ServiceProvider.GetRequiredService<WindowAccessor>().Window = this;

        Backend = _application.Backend.CreateWindow(this);
        Host = Backend.Host;
        Host.Services = _scope.ServiceProvider;
        Host.Window = this;

        if (!string.IsNullOrEmpty(title))
        {
            Backend.Title = title;
        }

        // The application-wide icon is the default every window starts with; a window that wants a
        // different one assigns Icon afterwards.
        Backend.Icon = _application.Options.Icon;

        if (content is not null)
        {
            Content = content;
        }

        Backend.AddShownHandler(OnBackendShown);
        Backend.AddCloseRequestedHandler(OnBackendCloseRequested);
        Backend.AddClosedHandler(OnBackendClosed);
        Backend.AddActivatedHandler(OnBackendActivated);
        Backend.AddDeactivatedHandler(OnBackendDeactivated);
        Backend.AddClientSizeChangedHandler(OnBackendClientSizeChanged);
        Backend.AddLocationChangedHandler(OnBackendLocationChanged);
        Backend.AddScaleChangedHandler(OnBackendScaleChanged);
        Backend.AddStateChangedHandler(OnBackendStateChanged);

        // Window-scoped, so each window gets its own instance and its own per-window state.
        _windowHooks = _scope.ServiceProvider.GetServices<IWindowHook>().ToArray();
        RaisePhase(WindowPhase.Created);
    }

    /// <summary>
    /// The control tree's root. Assigning it is the same as assigning <see cref="UiHost.Root"/>.
    /// </summary>
    /// <remarks>
    /// The window owns the tree: closing it disposes the root, and the root disposes its children in
    /// turn. Once the window has closed this is null - the window hands back no disposed control -
    /// and so is <see cref="UiHost.Root"/>. An application that wants to keep a window's content has
    /// to move it out first, by assigning it to <see cref="Content"/> of another window or by
    /// clearing this one before the close.
    /// </remarks>
    public Control? Content
    {
        get => _content;
        set
        {
            if (ReferenceEquals(_content, value))
            {
                return;
            }

            _content = value;
            Host.Root = value;
        }
    }

    /// <summary>The host that paints this window's control tree.</summary>
    public UiHost Host { get; }

    /// <summary>
    /// The <see cref="ToolTip"/> shared by the controls in this window. The instance is created on
    /// the first read and the same instance answers every later read, until the window is disposed.
    /// </summary>
    /// <remarks>
    /// The window owns the tooltip and disposes it with the rest of the window. Controls normally get
    /// their text through <see cref="ToolTipExtensions"/>, which adds and removes them on this
    /// instance as they join and leave the window; a caller that needs settings such as
    /// <see cref="ToolTip.InitialDelay"/> changes them here.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The window has been closed.</exception>
    public ToolTip ToolTip
    {
        get
        {
            if (_toolTip is not null)
            {
                return _toolTip;
            }

            ObjectDisposedException.ThrowIf(_isClosed, this);
            return _toolTip = new ToolTip();
        }
    }

    /// <summary>
    /// Finds a control in this window's control tree whose <see cref="Control.Id"/> is
    /// <paramref name="id"/>.
    /// </summary>
    /// <param name="id">The identifier to look for. Compared ordinally, so case matters.</param>
    /// <param name="control">The control found, or null when there is none.</param>
    /// <returns>True when a control was found.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is null.</exception>
    /// <remarks>
    /// <para>
    /// The same walk as <see cref="Control.TryGetControlById"/> with the window's own
    /// <see cref="Content"/> as its root, which is the form an application uses: the window is what an
    /// id is expected to be unique within, so it is the scope a lookup is normally asked in.
    /// </para>
    /// <para>
    /// A window with no content has no controls and finds nothing. Menus, tool strips and dialogs are
    /// not part of the tree the root reaches, so a control in one of those is not found from here.
    /// </para>
    /// </remarks>
    public bool TryGetControlById(string id, [NotNullWhen(true)] out Control? control)
    {
        ArgumentNullException.ThrowIfNull(id);

        if (Content is { } content)
        {
            return content.TryGetControlById(id, out control);
        }

        control = null;
        return false;
    }

    /// <summary>The application this window belongs to.</summary>
    public Application Application => _application;

    /// <summary>This window's service scope. Disposed when the window closes.</summary>
    public IServiceProvider Services => _scope.ServiceProvider;

    /// <summary>
    /// The platform half, as the escape hatch for platform-specific work: cast it to the backend's
    /// own type to reach an <c>NSWindow</c> or an <c>HWND</c>.
    /// </summary>
    public IWindowBackend Backend { get; }

    /// <summary>The display the window is on, or null before it has been shown.</summary>
    public Screen? Screen => Backend.Screen;

    /// <summary>Logical-to-physical pixel ratio of the display the window is on.</summary>
    public float ScaleFactor => Backend.ScaleFactor;

    /// <summary>Title bar text.</summary>
    public string Title
    {
        get => Backend.Title;
        set => Backend.Title = value ?? string.Empty;
    }

    /// <summary>
    /// The window's icon, or null to keep the platform's generic application icon. Defaults to
    /// <see cref="ApplicationOptions.Icon"/>, which every window gets when it is created.
    /// </summary>
    /// <remarks>
    /// The icon reaches the title bar and the taskbar on Windows and the application icon on macOS,
    /// which is where a Mac shows it. GTK4 draws whatever the desktop's icon theme provides for
    /// <see cref="Icon.Name"/>, so a pixel-only icon has no effect there.
    /// </remarks>
    public Icon? Icon
    {
        get => Backend.Icon;
        set => Backend.Icon = value;
    }

    /// <summary>
    /// Client area size, in logical pixels. Reading it before the window is shown returns whatever
    /// the backend last reported. Setting it marks the size as explicit, which stops the window
    /// from sizing itself to <see cref="Content"/>.
    /// </summary>
    /// <remarks>
    /// A size assigned to a window that is already on screen while a host is painting is applied on
    /// the next loop turn. Resizing is also a surface reallocation, and a backend that reallocates
    /// during the paint frees the surface its paint path is still using - the same hazard a close
    /// has. The window keeps its current size for the frame being drawn and takes the new one
    /// immediately after it. A window that has never been shown has no surface to protect: it takes
    /// the size at once, so a window created and configured by a render inside a paint is created
    /// where and at the size the render asked for.
    /// </remarks>
    public SKSize ClientSize
    {
        get => _pendingClientSize ?? Backend.ClientSize;
        set
        {
            _clientSizeSet = true;

            if (_isShown && UiHost.IsPainting)
            {
                _pendingClientSize = value;

                if (!_clientSizeDeferred)
                {
                    _clientSizeDeferred = true;
                    _application.BeginInvoke(ApplyDeferredClientSize);
                }

                return;
            }

            _pendingClientSize = null;
            Backend.ClientSize = value;
        }
    }

    private void ApplyDeferredClientSize()
    {
        _clientSizeDeferred = false;

        if (_pendingClientSize is not { } size || _isClosed)
        {
            _pendingClientSize = null;
            return;
        }

        // The loop turn can arrive inside the paint that deferred it, so it waits for a turn that
        // is not: the size is a surface reallocation, not bookkeeping.
        if (UiHost.IsPainting)
        {
            _clientSizeDeferred = true;
            _application.BeginInvoke(ApplyDeferredClientSize);
            return;
        }

        _pendingClientSize = null;
        Backend.ClientSize = size;
    }

    /// <summary>Smallest client area the user may drag the window to, in logical pixels.</summary>
    public SKSize MinimumClientSize
    {
        get => Backend.MinimumClientSize;
        set => Backend.MinimumClientSize = value;
    }

    /// <summary>Largest client area the user may drag the window to, in logical pixels.</summary>
    public SKSize MaximumClientSize
    {
        get => Backend.MaximumClientSize;
        set => Backend.MaximumClientSize = value;
    }

    /// <summary>Top-left corner in logical screen coordinates.</summary>
    public SKPoint Location
    {
        get => Backend.Location;
        set => Backend.Location = value;
    }

    /// <summary>False for a fixed-size window.</summary>
    public bool Resizable
    {
        get => Backend.Resizable;
        set => Backend.Resizable = value;
    }

    /// <summary>True to keep the window above all others.</summary>
    /// <remarks>
    /// Windows and macOS honour this. Linux does not: GTK4 removed the keep-above call it would
    /// need, and Wayland leaves stacking to the compositor, so the value is recorded and otherwise
    /// ignored. Treat it as best effort rather than as the only thing keeping a window in front -
    /// use
    /// <see cref="Owner"/> for that, and note that ownership is itself only a hint on Wayland.
    /// </remarks>
    public bool TopMost
    {
        get => Backend.TopMost;
        set => Backend.TopMost = value;
    }

    /// <summary>The window's display state.</summary>
    public WindowState State
    {
        get => Backend.State;
        set => Backend.State = value;
    }

    /// <summary>
    /// The window this one is owned by, or null. An owned window always sits above its owner,
    /// minimizes with it and is closed with it. Also the default owner for <see
    /// cref="ShowDialog()"/>.
    /// </summary>
    /// <remarks>
    /// Assigning an owner after the window is shown restacks the native window, so a window can be
    /// re-parented at run time.
    /// </remarks>
    public Window? Owner
    {
        get => _owner;
        set
        {
            if (ReferenceEquals(_owner, value))
            {
                return;
            }

            if (ReferenceEquals(value, this))
            {
                throw new ArgumentException("A window cannot own itself.", nameof(value));
            }

            _owner = value;
            Backend.Owner = value?.Backend;
        }
    }

    /// <summary>
    /// The window's menu bar, or null to inherit <see cref="ApplicationOptions.MenuBar"/>.
    /// Per window on Windows and Linux; the macOS backend mirrors the active window's bar into the
    /// single global menu bar, which is the only place the two presentations diverge.
    /// </summary>
    /// <remarks>
    /// On macOS the bar is always the system menu bar and never one drawn inside the window, so the
    /// bar-only features listed on <see cref="MenuBar"/> are unavailable there. The menus
    /// themselves, their shortcuts and their drop-downs work the same way on all three platforms.
    /// </remarks>
    public MenuBar? MenuBar
    {
        get => _menuBar;
        set
        {
            _menuBar = value;
            Backend.MenuBar = value ?? _application.Options.MenuBar;
        }
    }

    /// <summary>
    /// Which parts of application-owned chrome this window's backend implements. Read it before
    /// reaching for any of the members below: they refuse what they cannot honour.
    /// </summary>
    /// <remarks>
    /// The answer is a property of the backend, so it is the same for every window and does not
    /// change over the life of one. An application that finds <see cref="ChromeCapabilities.None"/>
    /// should fall back to the decorated window it would have built anyway, not catch an exception.
    /// </remarks>
    public ChromeCapabilities ChromeCapabilities => Backend.ChromeCapabilities;

    /// <summary>
    /// How much of the window the platform draws. The default is
    /// <see cref="WindowChrome.System"/>, the ordinary decorated window.
    /// </summary>
    /// <remarks>
    /// <see cref="WindowChrome.Borderless"/> makes the application responsible for every visible
    /// pixel while the platform keeps the resize band and its window behaviours. Setting it may be
    /// done before or after <see cref="Show()"/>; before is cheaper, because the window is created with
    /// the mode rather than changed into it. Check <see cref="ChromeCapabilities"/> first - a backend
    /// that has not adopted the feature throws rather than silently staying decorated.
    /// </remarks>
    public WindowChrome Chrome
    {
        get => Backend.Chrome;
        set => Backend.Chrome = value;
    }

    /// <summary>
    /// Whether the platform draws the caption buttons, or the application draws its own. Read
    /// <see cref="ChromeMetrics"/> for what was actually drawn.
    /// </summary>
    public CaptionButtons CaptionButtons
    {
        get => Backend.CaptionButtons;
        set => Backend.CaptionButtons = value;
    }

    /// <summary>
    /// What the platform still owns in this window - the pixels it paints, the ones it claims for
    /// resizing, the corners it clips, and the caption buttons it draws. Re-read it after
    /// <see cref="AddChromeMetricsChangedHandler"/> fires rather than caching it.
    /// </summary>
    public WindowChromeMetrics ChromeMetrics => Backend.ChromeMetrics;

    /// <summary>
    /// The colour the platform should use where it treats the window as a caption: a literal
    /// <see cref="SKColor"/>, a palette <see cref="ThemeColor"/> role, or
    /// <see cref="PropertyValue.Inherited"/> for the platform's own default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only meaningful for a borderless window. The property reports what was assigned, not what the
    /// platform holds; that is <see cref="IWindowBackend.CaptionColor"/> on <see cref="Backend"/>.
    /// </para>
    /// <para>
    /// There is no <c>EffectiveCaptionColor</c>: the platform owns the surface, so the window is the
    /// last place that can resolve a role. A literal is handed over as it is and a role is resolved
    /// through <see cref="Theme.ColorOf"/> when it is assigned, and again whenever the palette
    /// changes while the window is alive, so a role keeps following the theme the platform cannot
    /// see. <see cref="PropertyValue.Inherited"/> hands the surface back to the platform's default,
    /// which is what a null colour meant before this became a union.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The value was <c>default</c>, so it holds no case.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// The backend does not report <see cref="ChromeCapabilities.WindowColors"/>. The request is
    /// refused rather than silently ignored, and the window keeps the value it had.
    /// </exception>
    public Union<SKColor, ThemeColor, InheritedValue> CaptionColor
    {
        get => _captionColor;
        set
        {
            if (_captionColor.Equals(value))
            {
                return;
            }

            value.ThrowIfUnspecified();
            Backend.CaptionColor = ResolveChromeColor(value);
            _captionColor = value;
        }
    }

    /// <summary>
    /// The colour the platform should use for its own window border: a literal
    /// <see cref="SKColor"/>, a palette <see cref="ThemeColor"/> role, or
    /// <see cref="PropertyValue.Inherited"/> to keep the platform's default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the border the platform draws, not one the application draws. The property reports
    /// what was assigned, not what the platform holds; that is
    /// <see cref="IWindowBackend.BorderColor"/> on <see cref="Backend"/>.
    /// </para>
    /// <para>
    /// It resolves exactly like <see cref="CaptionColor"/>: a literal as it is, a role when it is
    /// assigned and again on every palette change, and
    /// <see cref="PropertyValue.Inherited"/> for the platform's default.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The value was <c>default</c>, so it holds no case.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// The backend does not report <see cref="ChromeCapabilities.WindowColors"/>. The request is
    /// refused rather than silently ignored, and the window keeps the value it had.
    /// </exception>
    public Union<SKColor, ThemeColor, InheritedValue> BorderColor
    {
        get => _borderColor;
        set
        {
            if (_borderColor.Equals(value))
            {
                return;
            }

            value.ThrowIfUnspecified();
            Backend.BorderColor = ResolveChromeColor(value);
            _borderColor = value;
        }
    }

    /// <summary>
    /// The theme every scrollbar in this window paints with unless a control between it and the bar
    /// assigns one: a <see cref="Kolvir.ScrollbarTheme"/>, or <see cref="PropertyValue.Inherited"/>
    /// for the built-in appearance. Defaults to <see cref="PropertyValue.Inherited"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The window is the last place the walk looks, so one assignment here themes the whole tree -
    /// every <see cref="Panel"/>, list and multi-line field in it - without touching any of them.
    /// A nearer control that implements <see cref="IHasScrollbarTheme"/> still wins for the bars
    /// under it.
    /// </para>
    /// <para>
    /// The window is not a control, so it is not in the tree the walk covers; the walk falls back to
    /// it after the root, which is also why the assignment has to invalidate the tree itself.
    /// <see cref="EffectiveScrollbarTheme"/> is what the window resolved, which for a window is the
    /// same as what was assigned unless that was inherited.
    /// </para>
    /// </remarks>
    public Union<ScrollbarTheme, InheritedValue> ScrollbarTheme
    {
        get => _scrollbarTheme;
        set
        {
            if (_scrollbarTheme.Equals(value))
            {
                return;
            }

            _scrollbarTheme = value;

            // The tree below resolved against the old answer and nothing in it can see this window
            // change, so the invalidation goes down from the root.
            Host.Root?.InvalidateAppearanceTree();
        }
    }

    /// <summary>
    /// The theme this window's scrollbars paint with: the assigned one, else
    /// <see cref="Kolvir.ScrollbarTheme.Default"/>. There is nothing above a window to inherit from.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// <see cref="Kolvir.ScrollbarTheme"/> was assigned <c>default</c>, so it holds no case.
    /// </exception>
    public ScrollbarTheme EffectiveScrollbarTheme
    {
        get
        {
            _scrollbarTheme.ThrowIfUnspecified();

            return _scrollbarTheme.TryGetValue<ScrollbarTheme>(out var assigned)
                ? assigned
                : Kolvir.ScrollbarTheme.Default;
        }
    }

    /// <summary>
    /// Resolves a chrome colour to the concrete value the platform takes, with null for its own
    /// default.
    /// </summary>
    private static SKColor? ResolveChromeColor(Union<SKColor, ThemeColor, InheritedValue> value)
    {
        if (value.TryGetValue<SKColor>(out var literal))
        {
            return literal;
        }

        return value.TryGetValue<ThemeColor>(out var role) ? Theme.ColorOf(role) : null;
    }

    /// <summary>
    /// Re-resolves the two chrome colours against the current palette, which is what keeps an
    /// assigned role following the theme the platform cannot read.
    /// </summary>
    /// <remarks>
    /// Only a role needs this: a literal never changes and an inherited colour is the platform's
    /// own. The application calls it from the same loop that re-invalidates every window after a
    /// palette change. A role whose resolved colour is unchanged - because the palette edit did not
    /// touch that entry - is not handed over again, so the platform is not churned for nothing. A
    /// role could only have been stored after the backend accepted one, so the push here cannot be
    /// the first request a backend refuses.
    /// </remarks>
    internal void RefreshChromeColors()
    {
        if (_captionColor.TryGetValue<ThemeColor>(out var captionRole))
        {
            var caption = Theme.ColorOf(captionRole);
            if (Backend.CaptionColor != caption)
            {
                Backend.CaptionColor = caption;
            }
        }

        if (_borderColor.TryGetValue<ThemeColor>(out var borderRole))
        {
            var border = Theme.ColorOf(borderRole);
            if (Backend.BorderColor != border)
            {
                Backend.BorderColor = border;
            }
        }
    }

    /// <summary>
    /// Starts a window drag from the pointer press being handled. Call it synchronously from the
    /// press dispatch and do not deliver a click if it returns true.
    /// </summary>
    /// <returns>True when the platform started a drag; false when it did not.</returns>
    public bool TryBeginDrag() => Backend.TryBeginDrag();

    /// <summary>
    /// Starts a resize of <paramref name="edge"/> from the pointer press being handled, for an
    /// application that draws its own grip. Two adjacent edges name a corner.
    /// </summary>
    /// <param name="edge">The edge or corner to resize by.</param>
    /// <returns>True when the platform started a resize; false when it did not.</returns>
    public bool TryBeginResize(ResizeEdge edge) => Backend.TryBeginResize(edge);

    /// <summary>Adds a handler that runs when <see cref="ChromeMetrics"/> changes.</summary>
    public IDisposable AddChromeMetricsChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Backend.AddChromeMetricsChangedHandler(handler);
    }

    /// <summary>Removes a handler that <see cref="AddChromeMetricsChangedHandler"/> added.</summary>
    public void RemoveChromeMetricsChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Backend.RemoveChromeMetricsChangedHandler(handler);
    }

    /// <summary>
    /// Runs a menu shortcut, inherited bar included, and reports whether an item claimed the key.
    /// The host calls this before handing a key to the focused control.
    /// </summary>
    internal bool TryInvokeShortcut(Key key, Modifiers modifiers) =>
        (_menuBar ?? _application.Options.MenuBar)?.TryInvokeShortcut(key, modifiers) ?? false;

    /// <summary>
    /// What a modal <see cref="ShowDialog(Window?)"/> returns once the window has closed.
    /// Defaults to <see cref="DialogResult.Cancel"/>, the value a dialog that was dismissed
    /// without choosing anything reports. Set it from the code that closes the window.
    /// </summary>
    public DialogResult DialogResult { get; set; } = DialogResult.Cancel;

    /// <summary>True once <see cref="Show()"/> has been called and before the window has closed.</summary>
    public bool IsShown => _isShown;

    /// <summary>True once the window has closed or been disposed.</summary>
    public bool IsClosed => _isClosed;

    /// <summary>Adds a handler that runs once the window is visible.</summary>
    public IDisposable AddShownHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _shown += handler;
        return new HandlerToken<Action<object>>(RemoveShownHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddShownHandler"/> added.</summary>
    public void RemoveShownHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _shown -= handler;
    }

    /// <summary>
    /// Adds a handler that runs when the window is about to close, whether from <see
    /// cref="Close"/>, a platform close button or <see cref="Application.Exit(int)"/>. Set
    /// <see cref="CancelEventArgs.Cancel"/> to keep it open.
    /// </summary>
    public IDisposable AddClosingHandler(Action<object, CancelEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _closing += handler;
        return new HandlerToken<Action<object, CancelEventArgs>>(RemoveClosingHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddClosingHandler"/> added.</summary>
    public void RemoveClosingHandler(Action<object, CancelEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _closing -= handler;
    }

    /// <summary>Adds a handler that runs after the window has closed and released its service scope.</summary>
    public IDisposable AddClosedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _closed += handler;
        return new HandlerToken<Action<object>>(RemoveClosedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddClosedHandler"/> added.</summary>
    public void RemoveClosedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _closed -= handler;
    }

    /// <summary>Adds a handler that runs when the window becomes the active window.</summary>
    public IDisposable AddActivatedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _activated += handler;
        return new HandlerToken<Action<object>>(RemoveActivatedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddActivatedHandler"/> added.</summary>
    public void RemoveActivatedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _activated -= handler;
    }

    /// <summary>Adds a handler that runs when the window stops being the active window.</summary>
    public IDisposable AddDeactivatedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _deactivated += handler;
        return new HandlerToken<Action<object>>(RemoveDeactivatedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddDeactivatedHandler"/> added.</summary>
    public void RemoveDeactivatedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _deactivated -= handler;
    }

    /// <summary>Adds a handler that runs when the client area changes size, including as a result of a DPI change.</summary>
    public IDisposable AddClientSizeChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _clientSizeChanged += handler;
        return new HandlerToken<Action<object>>(RemoveClientSizeChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddClientSizeChangedHandler"/> added.</summary>
    public void RemoveClientSizeChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _clientSizeChanged -= handler;
    }

    /// <summary>Adds a handler that runs when the window's screen position changes.</summary>
    /// <remarks>
    /// Windows and macOS report a move as the user drags or the platform places the window; the
    /// headless backend reports a <see cref="Location"/> change. GTK4 cannot report a surface
    /// position through its supported API, so this never fires on GTK4. Read <see cref="Location"/>
    /// for the new position.
    /// </remarks>
    public IDisposable AddLocationChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _locationChanged += handler;
        return new HandlerToken<Action<object>>(RemoveLocationChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddLocationChangedHandler"/> added.</summary>
    public void RemoveLocationChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _locationChanged -= handler;
    }

    /// <summary>Adds a handler that runs when the window moves to a display with a different scale factor.</summary>
    public IDisposable AddScaleChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _scaleChanged += handler;
        return new HandlerToken<Action<object>>(RemoveScaleChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddScaleChangedHandler"/> added.</summary>
    public void RemoveScaleChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _scaleChanged -= handler;
    }

    /// <summary>Adds a handler that runs when <see cref="State"/> changes.</summary>
    public IDisposable AddStateChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _stateChanged += handler;
        return new HandlerToken<Action<object>>(RemoveStateChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddStateChangedHandler"/> added.</summary>
    public void RemoveStateChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _stateChanged -= handler;
    }

    /// <summary>
    /// Converts a point in this window's client space to screen coordinates in the same logical
    /// unit as <see cref="Location"/>. A backend converts the result to physical pixels when it
    /// positions a native popup.
    /// </summary>
    /// <param name="logical">The client-space point.</param>
    /// <returns>The point in logical screen coordinates.</returns>
    public SKPoint LogicalToScreen(SKPoint logical) =>
        new(Location.X + logical.X, Location.Y + logical.Y);

    /// <summary>Shows the window, owned by <see cref="Owner"/> when it is set.</summary>
    /// <remarks>
    /// Legal before <see cref="Application.Run()"/>: the window is registered and becomes
    /// visible once the loop starts, so <c>app.MainWindow = new Window(...)</c> works inside
    /// an object initialiser.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The window has been closed.</exception>
    public void Show() => ShowCore();

    /// <summary>Sets <see cref="Owner"/> and shows the window.</summary>
    /// <param name="owner">The window that owns this one.</param>
    public void Show(Window owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        Owner = owner;
        ShowCore();
    }

    /// <summary>
    /// Shows the window modally and returns once it has closed. Disables the owner and re-enters
    /// the platform loop for as long as the modal session lasts.
    /// </summary>
    /// <returns><see cref="DialogResult"/>, which defaults to <see cref="DialogResult.Cancel"/>.</returns>
    /// <exception cref="ObjectDisposedException">The window has been closed.</exception>
    public DialogResult ShowDialog() => ShowDialogCore(_owner ?? _application.MainWindow);

    /// <summary>Shows the window modally, owned by <paramref name="owner"/>.</summary>
    /// <param name="owner">The window to disable while this one is up, or null for none.</param>
    /// <returns><see cref="DialogResult"/>, which defaults to <see cref="DialogResult.Cancel"/>.</returns>
    public DialogResult ShowDialog(Window? owner) => ShowDialogCore(owner);

    /// <summary>Brings the window to the front and gives it focus.</summary>
    public void Activate() => Backend.Activate();

    /// <summary>
    /// Closes the window. A handler added by <see cref="AddClosingHandler"/> may cancel it;
    /// otherwise the native window is destroyed, the handlers added by
    /// <see cref="AddClosedHandler"/> run, and then the control tree and the service scope are
    /// disposed.
    /// </summary>
    /// <remarks>
    /// The window becomes closed at once, but a close asked for from a frame-starting handler
    /// finishes its native teardown on the next loop turn: the host is inside
    /// <see cref="UiHost.Paint"/> and the backend is still holding the surface it handed there.
    /// </remarks>
    public void Close() => RequestClose();

    /// <summary>
    /// Closes the window and releases the control tree and the service scope. Idempotent.
    /// </summary>
    /// <remarks>
    /// A close asked for while a host is painting cannot finish there: the backend's paint path is
    /// still holding the surface it handed to <see cref="UiHost.Paint"/>, and disposing the backend
    /// frees that surface underneath it. The window becomes closed immediately - no further frames
    /// are wanted for it - and the native teardown runs on the next loop turn, outside every paint.
    /// </remarks>
    public void Dispose()
    {
        if (_isClosed)
        {
            // The pending turn is the normal path; a caller that disposes again from outside a
            // paint is asking for the teardown now, and the queued turn then finds it already done.
            if (_closeDeferred && !UiHost.IsPainting)
            {
                _closeDeferred = false;
                TearDown();
            }

            return;
        }

        _isClosed = true;
        _isShown = false;

        if (UiHost.IsPainting)
        {
            QueueTeardown();
            return;
        }

        TearDown();
    }

    private void TearDown()
    {
        if (_tornDown)
        {
            return;
        }

        _tornDown = true;

        // Owned windows go with their owner, the way a Windows owner destroys its owned windows.
        // No platform does this for us - AppKit only orders children out, and an HWND owner keeps
        // its children alive - so the cascade belongs in the model, where it happens once.
        foreach (var owned in _application.Windows)
        {
            if (ReferenceEquals(owned._owner, this))
            {
                owned.Dispose();
            }
        }

        Backend.RemoveShownHandler(OnBackendShown);
        Backend.RemoveCloseRequestedHandler(OnBackendCloseRequested);
        Backend.RemoveClosedHandler(OnBackendClosed);
        Backend.RemoveActivatedHandler(OnBackendActivated);
        Backend.RemoveDeactivatedHandler(OnBackendDeactivated);
        Backend.RemoveClientSizeChangedHandler(OnBackendClientSizeChanged);
        Backend.RemoveLocationChangedHandler(OnBackendLocationChanged);
        Backend.RemoveScaleChangedHandler(OnBackendScaleChanged);
        Backend.RemoveStateChangedHandler(OnBackendStateChanged);

        Backend.Dispose();

        RaisePhase(WindowPhase.Closed);
        _closed?.Invoke(this);
        _application.UnregisterWindow(this);

        // The window is the root of its control tree, so closing it disposes the tree the way any
        // control disposes its children. Closed handlers have already run, so they still see the
        // controls they were shown; nothing after this point can. Disposing here rather than later
        // keeps the host's reach into the tree - a control's Disposing handler resolving a scoped
        // service still works, which is why the scope below outlives it.
        if (_content is { } content)
        {
            _content = null;
            content.Dispose();
        }

        // Nothing hands back a disposed control, and the host is not left pointing at one either.
        Host.Root = null;

        // After the tree, so controls still detach from a live tooltip while they are disposed.
        _toolTip?.Dispose();

        // The scope, and the hook instances in it, are still alive here; that is what makes this
        // the last point at which a hook can reach other scoped services. The tree was disposed
        // just above, so its handlers had that same reach.
        RaisePhase(WindowPhase.Disposed);
        _scope.Dispose();
    }

    private void QueueTeardown()
    {
        if (_closeDeferred)
        {
            return;
        }

        _closeDeferred = true;
        _application.BeginInvoke(RunDeferredTeardown);
    }

    private void RunDeferredTeardown()
    {
        _closeDeferred = false;

        // The loop turn can itself be inside a paint if a backend pumps messages from one. The
        // invariant is that teardown never runs between Paint starting and returning, so a turn
        // that arrives too early asks for another one rather than breaking it.
        if (UiHost.IsPainting)
        {
            QueueTeardown();
            return;
        }

        TearDown();
    }

    /// <summary>Called by <see cref="Application.Run()"/> for a window shown before the loop started.</summary>
    internal void ShowNow()
    {
        if (_isShown || _isClosed)
        {
            return;
        }

        _isShown = true;
        ApplyDefaultSize();
        Backend.MenuBar = _menuBar ?? _application.Options.MenuBar;
        Backend.Owner = _owner?.Backend;
        RaisePhase(WindowPhase.Showing);

        // Every backend raises Shown itself, once the window is really on screen. Raising it here
        // as well would tell a handler that the window is up when a backend that defers to its
        // event loop - GTK4 - has not even created it yet.
        Backend.Show();
    }

    /// <summary>
    /// Runs the handlers <see cref="AddClosingHandler"/> added and, unless one of them cancels it,
    /// closes the window. Returns false when a handler cancelled the close.
    /// </summary>
    internal bool RequestClose()
    {
        if (_isClosed)
        {
            return true;
        }

        var args = new CancelEventArgs();
        _closing?.Invoke(this, args);
        if (args.Cancel)
        {
            return false;
        }

        RaisePhase(WindowPhase.Closing);
        Dispose();
        return true;
    }

    private void ShowCore()
    {
        ObjectDisposedException.ThrowIf(_isClosed, this);
        _application.RegisterWindow(this);

        if (_application.IsRunning)
        {
            ShowNow();
        }
    }

    private DialogResult ShowDialogCore(Window? owner)
    {
        ObjectDisposedException.ThrowIf(_isClosed, this);

        if (owner is not null)
        {
            Owner = owner;
        }

        DialogResult = DialogResult.Cancel;
        _application.RegisterWindow(this);
        _isShown = true;
        ApplyDefaultSize();
        Backend.MenuBar = _menuBar ?? _application.Options.MenuBar;
        Backend.Owner = _owner?.Backend;
        RaisePhase(WindowPhase.Showing);
        Backend.ShowDialog();
        RaiseShown();

        // A backend that never reported the close would leave the window registered forever.
        if (!_isClosed)
        {
            Dispose();
        }

        return DialogResult;
    }

    private void ApplyDefaultSize()
    {
        if (_clientSizeSet || _content is null)
        {
            return;
        }

        var desired = _content.Measure(new SKSize(float.PositiveInfinity, float.PositiveInfinity));
        var workingArea = (Backend.Screen ?? FindPrimaryScreen())?.WorkingArea;

        float width = desired.Width;
        float height = desired.Height;

        if (workingArea is { } area)
        {
            width = Math.Min(width, area.Width);
            height = Math.Min(height, area.Height);
        }

        if (width > 0 && height > 0)
        {
            Backend.ClientSize = new SKSize(width, height);
        }
    }

    private Screen? FindPrimaryScreen()
    {
        foreach (var screen in _application.Screens)
        {
            if (screen.IsPrimary)
            {
                return screen;
            }
        }

        return _application.Screens.Count > 0 ? _application.Screens[0] : null;
    }

    private void RaiseShown()
    {
        if (_shownRaised || _isClosed)
        {
            return;
        }

        _shownRaised = true;
        _application.NotifyWindowShown(this);
        RaisePhase(WindowPhase.Shown);
        _shown?.Invoke(this);
    }

    private void OnBackendShown(object sender) => Guard(RaiseShown);

    private void OnBackendCloseRequested(object sender) => Guard(() => RequestClose());

    private void OnBackendClosed(object sender) => Guard(Dispose);

    private void OnBackendActivated(object sender) =>
        Guard(() => _activated?.Invoke(this));

    private void OnBackendDeactivated(object sender) =>
        Guard(() => _deactivated?.Invoke(this));

    private void OnBackendClientSizeChanged(object sender) =>
        Guard(() => _clientSizeChanged?.Invoke(this));

    private void OnBackendLocationChanged(object sender) =>
        Guard(() => _locationChanged?.Invoke(this));

    private void OnBackendScaleChanged(object sender) => Guard(() =>
    {
        Host.PerformLayout();
        Host.Invalidate();
        _scaleChanged?.Invoke(this);
    });

    private void OnBackendStateChanged(object sender) =>
        Guard(() => _stateChanged?.Invoke(this));

    /// <summary>
    /// Raises <paramref name="phase"/> on the portable hooks and then hands it to the backend's
    /// typed ones, reversing both layers for a descending phase.
    /// </summary>
    /// <remarks>
    /// The same nesting rule as the application's phases: a hook registered first sets up first and
    /// tears down last. A hook that throws reaches
    /// <see cref="Application.AddUnhandledExceptionHandler"/> and does not stop the hooks after it.
    /// </remarks>
    private void RaisePhase(WindowPhase phase)
    {
        var ascending = phase is WindowPhase.Created or WindowPhase.Showing or WindowPhase.Shown;

        if (!ascending)
        {
            RunBackendHooks(phase);
        }

        for (var i = 0; i < _windowHooks.Length; i++)
        {
            var hook = _windowHooks[ascending ? i : _windowHooks.Length - 1 - i];

            try
            {
                hook.OnPhase(phase, this);
            }
            catch (Exception ex)
            {
                Application.HandleNativeBoundary(ex);
            }
        }

        if (ascending)
        {
            RunBackendHooks(phase);
        }
    }

    private void RunBackendHooks(WindowPhase phase)
    {
        try
        {
            Backend.RunWindowHooks(phase, this);
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
        }
    }

    /// <summary>
    /// Runs work a backend raises from a platform callback, so a failure reaches
    /// <see cref="Application.AddUnhandledExceptionHandler"/> rather than unwinding into native code.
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
}
