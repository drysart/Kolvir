using System.Globalization;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Kolvir.Backend.Gtk4;

/// <summary>
/// A GTK4 window hosting a SkiaSharp-drawn control tree.
/// </summary>
/// <remarks>
/// <para>
/// The native window is created lazily, on the first <see cref="Show"/> or
/// <see cref="ShowDialog"/>. That matters because the model allows windows to be configured - and
/// even created - before the application runs, and GTK cannot build a window before the display is
/// open.
/// </para>
/// <para>
/// GTK4 has no way to place a window on screen: <c>gtk_window_set_position</c> was removed in GTK4
/// because it fights the compositor, so <see cref="Location"/> is recorded but only honoured where
/// the platform allows it (it is not). <see cref="TopMost"/> is likewise a window-manager decision
/// on Wayland and is only stored. Both are kept so the model's API is uniform across platforms.
/// </para>
/// </remarks>
public sealed class Gtk4WindowBackend : IWindowBackend
{
    private Action<object>? _shown;
    private Action<Gtk4SkiaView>? _viewCreated;
    private Action<object>? _graphicsPathChanged;
    private Action<object>? _closeRequested;
    private Action<object>? _closed;
    private Action<object>? _activated;
    private Action<object>? _deactivated;
    private Action<object>? _clientSizeChanged;
    private Action<object>? _locationChanged;
    private Action<object>? _scaleChanged;
    private Action<object>? _stateChanged;
    private readonly Gtk4ApplicationBackend _application;
    private readonly UiHost _host = new();

    private Gtk.ApplicationWindow? _window;
    private Gtk.Box? _container;

    /// <summary>The window's child, which holds the content and the caption buttons over it.</summary>
    private Gtk.Overlay? _overlay;

    /// <summary>GTK's own caption buttons, when the application asked for them.</summary>
    private Gtk.WindowControls? _controls;

    private CaptionButtons _captionButtons = CaptionButtons.None;

    /// <summary>The settings object whose decoration layout this window follows, once subscribed.</summary>
    private Gtk.Settings? _layoutSettings;
    private Gtk4SkiaView? _view;
    private IContextMenuPresenter? _presenter;
    private Gtk4MenuBar? _menuBarWidget;
    private GLib.MainLoop? _modalLoop;
    private IWindowBackend? _owner;
    private readonly bool _useMenus;

    private string _title = string.Empty;
    private SKSize _clientSize = new(800f, 600f);
    private SKSize _minimumClientSize;
    private SKSize _maximumClientSize;
    private SKPoint? _location;
    private bool _resizable = true;
    private bool _topMost;
    private WindowState _state = WindowState.Normal;
    private WindowState _reportedState = WindowState.Normal;
    private MenuBar? _menuBar;
    private bool? _darkChrome;
    private Icon? _icon;

    private float _scale = 1f;
    private bool _disposed;
    private bool _presentPending;
    private bool _menuBarAttached;
    private List<NativeTeardownRegistration>? _nativeTeardowns;
    private bool _active;

    private Action<object>? _chromeMetricsChanged;
    private WindowChrome _chrome = WindowChrome.System;
    private SKColor? _captionColor;
    private SKColor? _borderColor;

    /// <summary>
    /// The widget that takes the title bar's place when the window is borderless: an empty box, which
    /// asks for no space at all.
    /// </summary>
    /// <remarks>
    /// It has to be a widget rather than <c>set_titlebar(null)</c>, because null restores GTK's own
    /// title bar instead of removing one. An empty <see cref="Gtk.Box"/> is enough: it has no minimum
    /// size of its own, so the strip collapses as soon as the theme's <c>min-height</c> on the title
    /// bar node is overridden - which is what <see cref="ChromeCss"/> does.
    /// </remarks>
    private Gtk.Widget? _zeroTitlebar;

    /// <summary>This window's stylesheet, and the class that scopes it to this window.</summary>
    private Gtk.CssProvider? _chromeProvider;
    private string? _chromeClass;

    private static int _chromeClassCounter;

    internal Gtk4WindowBackend(Gtk4ApplicationBackend application, Window window)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(window);

        _application = application;

        // Resolved once, when the window is created: the application's presentation choice does not
        // change while a window is open, and the presenters are installed from it.
        _useMenus = !(application.Application?.Options.MenuPresentation ?? MenuPresentation.Auto)
            .UsesNativeMenus();
    }

    /// <inheritdoc />
    public UiHost Host => _host;

    /// <inheritdoc />
    public float ScaleFactor => _scale;

    /// <summary>
    /// What this window is presenting with, for a one-line diagnostic: <c>gl</c> when the GL seam
    /// came up, or <c>cpu (...)</c> naming why it did not. It is decided on the first render pass,
    /// so it is meaningful from <c>Shown</c> onwards.
    /// </summary>
    public string GraphicsPath => _view?.GraphicsPath ?? "cpu (no window)";

    /// <summary>
    /// The GL vendor and renderer when <see cref="GraphicsPath"/> is <c>gl</c>, or null on the CPU
    /// path. Diagnostic only, and the same lifetime rule as the path.
    /// </summary>
    public string? GraphicsRenderer => _view?.GraphicsRenderer;

    /// <summary>
    /// Rebuilds this window's presentation so that it draws with <paramref name="option"/> from now on.
    /// </summary>
    /// <param name="option">The choice, already known to be one this machine offers.</param>
    /// <param name="reason">One sentence saying what happened, filled in on success and on refusal.</param>
    /// <returns>True when the window is drawing with <paramref name="option"/> afterwards.</returns>
    /// <remarks>
    /// Nothing native is rebuilt: both tiers are already children of the same grid, so a switch drops one
    /// Skia surface and builds the other. The window, its controls and their state are untouched.
    /// </remarks>
    internal bool TrySwitchAcceleration(GpuAccelerationOption option, out string reason)
    {
        if (_view is null || _window is null)
        {
            reason = "The window does not exist yet.";
            return false;
        }

        if (!_view.TrySwitchAcceleration(option, out reason))
        {
            // The seam has already fallen back and the picture is painting: what is wrong is that the
            // window is not doing what was asked, so the refusal is the answer and Current follows the
            // fallback rather than the request.
            ReportAcceleration();
            return false;
        }

        ReportAcceleration();
        return true;
    }

    /// <summary>
    /// Tells <see cref="IGpuAccelerationService"/> what this window is drawing with, so an application's
    /// settings list can show the live choice. Called when the drawing surface is decided and whenever
    /// it changes.
    /// </summary>
    private void ReportAcceleration() => _application.Acceleration.Report(_view);

    /// <summary>
    /// Adds a handler that runs once <see cref="GraphicsPath"/> has stopped saying
    /// <c>cpu (not created)</c>.
    /// </summary>
    /// <remarks>
    /// The Win32 and AppKit backends allocate their drawing surface while showing the window, so
    /// their path is already final when <c>Shown</c> runs. GTK4 cannot: a GL context only exists
    /// once the area has been allocated and drawn, which happens after <c>Shown</c>. A caller that
    /// wants the footer or the <c>BENCH</c> line to name the path therefore reads it here as well -
    /// and a window that never asked for acceleration reports immediately.
    /// </remarks>
    /// <param name="handler">The handler, called with this backend.</param>
    /// <returns>A token that removes the handler.</returns>
    public IDisposable AddGraphicsPathChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        if (_view is { } view)
        {
            return view.AddGraphicsPathChangedHandler(handler);
        }

        _graphicsPathChanged += handler;
        return new HandlerToken<Action<object>>(RemoveGraphicsPathChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddGraphicsPathChangedHandler"/> added.</summary>
    public void RemoveGraphicsPathChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        _graphicsPathChanged -= handler;
        _view?.RemoveGraphicsPathChangedHandler(handler);
    }

    private void OnViewGraphicsPathChanged(object sender)
    {
        // Whatever the path became - the first decision, or a switch made while the window runs - the
        // service reports it, so a settings list follows the window rather than the request.
        ReportAcceleration();
        _graphicsPathChanged?.Invoke(this);
    }

    /// <inheritdoc />
    public Screen? Screen => _window is null
        ? _application.PrimaryScreen
        : Gtk4ApplicationBackend.ScreenForWindow(_window) ?? _application.PrimaryScreen;

    /// <summary>The native window, or null before it is created. Used to parent native dialogs.</summary>
    public Gtk.Window? Window => _window;

    /// <summary>The presenter that shows context menus for this window.</summary>
    internal IContextMenuPresenter? Presenter => _presenter;

    /// <inheritdoc />
    public string Title
    {
        get => _title;
        set
        {
            _title = value ?? string.Empty;

            if (_window is not null)
            {
                _window.Title = _title;
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// GTK4 takes an icon by name from the desktop's theme and has no binding that accepts a bitmap
    /// for a window, so only <see cref="Icon.Name"/> reaches the title bar; a pixel-only icon
    /// is stored and ignored. X11 window managers honour the name, and a Wayland compositor takes
    /// the icon from the application's desktop entry instead.
    /// </remarks>
    public Icon? Icon
    {
        get => _icon;
        set
        {
            _icon = value;
            ApplyIcon();
        }
    }

    /// <inheritdoc />
    public SKSize ClientSize
    {
        get => _clientSize;
        set
        {
            if (value.Width <= 0f || value.Height <= 0f || _clientSize == value)
            {
                return;
            }

            _clientSize = value;

            // GTK sizes windows in logical pixels, which is the same space the library uses, so no
            // scale conversion is involved beyond the ring, which is laid out and so has to be paid
            // for on top of the client.
            _window?.SetDefaultSize(
                ToPixels(value.Width) + (2 * BorderWidth),
                ToPixels(value.Height) + (2 * BorderWidth));

            // The drawing area reports its own size once GTK allocates it, but that happens a frame
            // after the window is presented - later than the Shown event, which the other two
            // backends raise with a host that already has its size. Seeding the host here keeps a
            // popup opened from a Shown handler from being clamped to a 0 x 0 client area.
            if (_host.ClientSize.Width <= 0f || _host.ClientSize.Height <= 0f)
            {
                _host.SetClientSize(value.Width, value.Height);
            }
        }
    }

    /// <inheritdoc />
    public SKSize MinimumClientSize
    {
        get => _minimumClientSize;
        set
        {
            _minimumClientSize = value;
            ApplySizeLimits();
        }
    }

    /// <inheritdoc />
    public SKSize MaximumClientSize
    {
        get => _maximumClientSize;
        set
        {
            // GTK has no maximum window size: the compositor, not the application, decides how big
            // a window may get. The value is recorded so the model round-trips it.
            _maximumClientSize = value;
        }
    }

    /// <inheritdoc />
    public SKPoint Location
    {
        get
        {
            if (_window is not null && _window.GetBounds(out var x, out var y, out _, out _))
            {
                return new SKPoint(x, y);
            }

            return _location ?? SKPoint.Empty;
        }
        set => _location = value;
    }

    /// <inheritdoc />
    public bool Resizable
    {
        get => _resizable;
        set
        {
            if (_resizable == value)
            {
                return;
            }

            _resizable = value;

            if (_window is not null)
            {
                _window.Resizable = value;
            }
        }
    }

    /// <summary>
    /// True to keep the window above all others. GTK4 removed <c>gtk_window_set_keep_above</c> and
    /// Wayland leaves stacking to the compositor, so the value is recorded and has no effect here.
    /// </summary>
    public bool TopMost
    {
        get => _topMost;
        set => _topMost = value;
    }

    /// <inheritdoc />
    public IWindowBackend? Owner
    {
        get => _owner;
        set
        {
            if (ReferenceEquals(_owner, value))
            {
                return;
            }

            _owner = value;
            SetTransient(_owner);
        }
    }

    /// <summary>
    /// The window's display state. GTK reports full screen and maximize separately, and both are
    /// honoured; minimize is polled because GTK does not notify on it.
    /// </summary>
    public WindowState State
    {
        get => _window is null ? _state : CurrentState();
        set
        {
            _state = value;

            if (_window is null)
            {
                return;
            }

            switch (value)
            {
                case WindowState.Minimized:
                    _window.Minimize();
                    break;

                case WindowState.Maximized:
                    _window.Unminimize();
                    _window.Maximize();
                    break;

                case WindowState.FullScreen:
                    _window.Unminimize();
                    _window.Fullscreen();
                    break;

                default:
                    _window.Unminimize();
                    if (_window.IsFullscreen())
                    {
                        _window.Unfullscreen();
                    }

                    if (_window.IsMaximized())
                    {
                        _window.Unmaximize();
                    }

                    break;
            }

            RaiseStateChangedIfNeeded();
        }
    }

    /// <inheritdoc />
    public MenuBar? MenuBar
    {
        get => _menuBar;
        set
        {
            if (ReferenceEquals(_menuBar, value))
            {
                return;
            }

            _menuBar = value;
            ApplyMenuBar();
        }
    }

    /// <summary>
    /// Borderless chrome, the two window colours and GTK's own caption buttons are implemented here.
    /// </summary>
    public ChromeCapabilities ChromeCapabilities => new()
    {
        Borderless = true,
        CaptionButtons = true,
        WindowColors = true,
    };

    /// <summary>
    /// How much of the window GTK draws. Borderless keeps the client-side decorations - so the
    /// compositor keeps the resize band, the shadow and the window's behaviours - and collapses the
    /// title bar to nothing.
    /// </summary>
    public WindowChrome Chrome
    {
        get => _chrome;
        set
        {
            if (_chrome == value)
            {
                return;
            }

            _chrome = value;
            ApplyWindowChrome();
            RaiseChromeMetricsChanged();
        }
    }

    /// <summary>
    /// The colour GTK paints the window's own surface in.
    /// </summary>
    /// <remarks>
    /// Null leaves the theme's colour, which is what a decorated window wants. GTK has no separate
    /// caption surface to colour, so this is the window surface itself - which in a borderless window
    /// is covered by the application's content and therefore only shows where the application leaves
    /// the window unpainted. It is implemented for parity with the platforms that do have a caption
    /// strip; on GTK the visible half of <see cref="ChromeCapabilities.WindowColors"/> is
    /// <see cref="BorderColor"/>.
    /// </remarks>
    public SKColor? CaptionColor
    {
        get => _captionColor;
        set
        {
            if (_captionColor == value)
            {
                return;
            }

            _captionColor = value;
            ApplyChromeCss();
        }
    }

    /// <summary>
    /// The colour of the one-pixel ring GTK draws round the window, which follows the rounded corners.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Null draws no ring at all, and then the whole window is the application's. A colour costs one
    /// logical pixel on every edge: GTK's ring is a <c>border</c> on the window, which is laid out, so
    /// the window is asked for two pixels more than the client it holds and
    /// <see cref="ChromeMetrics"/> reports the ring as <see cref="WindowChromeMetrics.SurfaceInset"/>.
    /// </para>
    /// <para>
    /// A <c>border</c> rather than an <c>outline</c>: an outline takes no space, which is tempting, but
    /// it is painted with the window's background and the child draws over half of it, so the ring came
    /// and went depending on whether the application had repainted. A border is outside the child's
    /// allocation, so nothing can draw over it.
    /// </para>
    /// </remarks>
    public SKColor? BorderColor
    {
        get => _borderColor;
        set
        {
            if (_borderColor == value)
            {
                return;
            }

            var hadRing = BorderWidth;
            _borderColor = value;
            ApplyChromeCss();

            // The ring is laid out, so gaining or losing one changes the client a borderless window
            // holds: the window is re-asked for the same client rather than being left two pixels
            // different.
            if (hadRing != BorderWidth)
            {
                ApplyRequestedSize();
                RaiseChromeMetricsChanged();
            }
        }
    }

    /// <summary>
    /// Whether the window shows GTK's caption buttons. Asking for them puts a real
    /// <see cref="Gtk.WindowControls"/> over the application's content, so they are the platform's own
    /// buttons: they take their own clicks, follow the desktop's decoration layout, and are visible to
    /// assistive technology.
    /// </summary>
    public CaptionButtons CaptionButtons
    {
        get => _captionButtons;
        set
        {
            if (_captionButtons == value)
            {
                return;
            }

            _captionButtons = value;
            ApplyCaptionButtons();
            RaiseChromeMetricsChanged();
        }
    }

    /// <summary>
    /// Starts a window drag from the press being handled.
    /// </summary>
    /// <remarks>
    /// The press has to be real and still in flight: GDK4 exposes no event serial, so
    /// <c>begin_move</c> relies on the implicit grab that a press starts and silently does nothing
    /// outside one. The backend keeps the press the view recorded, which is why the application can
    /// call this from inside its own mouse-down without knowing any of that.
    /// </remarks>
    /// <returns>True when a drag was started.</returns>
    public bool TryBeginDrag()
    {
        if (_window?.GetSurface() is not Gdk.Toplevel surface)
        {
            return false;
        }

        if (_view?.LastPress is not { Device: { } device } press)
        {
            return false;
        }

        surface.BeginMove(device, (int)press.Button, press.X, press.Y, press.Time);

        // The compositor owns the pointer from the handoff, and the release that would end the press
        // is delivered to the move, not here. Drop the press and the capture now, the way
        // Gtk.WindowHandle resets its own gestures after begin_move.
        _view.ReleasePressToPlatform();
        return true;
    }

    /// <summary>
    /// Starts a compositor resize from the press being handled, for an application that draws its own
    /// grip.
    /// </summary>
    /// <remarks>
    /// Same precondition as <see cref="TryBeginDrag"/>: a real press has to be in flight, because the
    /// compositor resizes through the grab that press began. GTK's own band already resizes, so this
    /// exists for applications that would rather draw the grip themselves.
    /// </remarks>
    /// <param name="edge">The edge or corner to resize by.</param>
    /// <returns>True when a resize was started.</returns>
    public bool TryBeginResize(ResizeEdge edge)
    {
        var surfaceEdge = SurfaceEdgeFor(edge);
        if (surfaceEdge is null || _window?.GetSurface() is not Gdk.Toplevel surface)
        {
            return false;
        }

        if (_view?.LastPress is not { Device: { } device } press)
        {
            return false;
        }

        surface.BeginResize(surfaceEdge.Value, device, (int)press.Button, press.X, press.Y, press.Time);

        // Same handoff as a move: the compositor keeps the pointer, so no release comes back.
        _view.ReleasePressToPlatform();
        return true;
    }

    /// <summary>The GDK edge two adjacent seam edges name, or null when they do not name one.</summary>
    /// <param name="edge">The seam edge flags.</param>
    /// <returns>The GDK edge, or null for none or for opposite edges.</returns>
    internal static Gdk.SurfaceEdge? SurfaceEdgeFor(ResizeEdge edge) => edge switch
    {
        ResizeEdge.Left => Gdk.SurfaceEdge.West,
        ResizeEdge.Right => Gdk.SurfaceEdge.East,
        ResizeEdge.Top => Gdk.SurfaceEdge.North,
        ResizeEdge.Bottom => Gdk.SurfaceEdge.South,
        ResizeEdge.Left | ResizeEdge.Top => Gdk.SurfaceEdge.NorthWest,
        ResizeEdge.Top | ResizeEdge.Right => Gdk.SurfaceEdge.NorthEast,
        ResizeEdge.Bottom | ResizeEdge.Left => Gdk.SurfaceEdge.SouthWest,
        ResizeEdge.Right | ResizeEdge.Bottom => Gdk.SurfaceEdge.SouthEast,
        _ => null,
    };

    /// <summary>
    /// What GTK still owns in this window. On GTK that is nothing inside the surface: the resize band
    /// is 12 logical pixels deep and lies entirely outside the application's pixels, so every pixel
    /// the application paints is its own to hit test.
    /// </summary>
    public WindowChromeMetrics ChromeMetrics
    {
        get
        {
            if (_chrome != WindowChrome.Borderless)
            {
                return SystemChromeMetrics;
            }

            var buttons = CaptionButtonLayout();

            return new WindowChromeMetrics
            {
                // One logical pixel on every edge when a ring was asked for, and nothing at all when
                // it was not: GTK's ring is laid out, so the child is that much smaller.
                SurfaceInset = BorderWidth == 0
                    ? default
                    : new Thickness(BorderWidth, BorderWidth, BorderWidth, BorderWidth),

                // Empty: the band is the ring outside the content, and the application never paints
                // there. The number is worth knowing all the same, so it is named below.
                ResizeInset = default,

                CornerResizeExtent = 0f,

                // Set explicitly by this backend rather than left to the theme, because the two GTK
                // versions measured here default to different radii (about 10 logical pixels on 4.14,
                // about 12 on 4.22) and an application clipping its own chrome has to know which.
                CornerRadius = BorderlessCornerRadius,

                CaptionButtons = buttons is null ? CaptionButtons.None : CaptionButtons.Platform,
                CaptionButtonSide = buttons?.Side ?? CaptionButtonSide.Right,
                CaptionButtonStrip = buttons?.Strip ?? SKRect.Empty,
                CaptionButtonBounds = buttons?.Buttons ?? [],
            };
        }
    }

    /// <summary>Adds a handler that runs when <see cref="ChromeMetrics"/> changes.</summary>
    public IDisposable AddChromeMetricsChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _chromeMetricsChanged += handler;
        return new HandlerToken<Action<object>>(RemoveChromeMetricsChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddChromeMetricsChangedHandler"/> added.</summary>
    public void RemoveChromeMetricsChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _chromeMetricsChanged -= handler;
    }

    /// <inheritdoc />
    public void Show()
    {
        // GTK refuses a window created before GApplication::startup, and the model shows windows
        // before it enters the loop. Creation is therefore deferred to the activate signal, which
        // is GTK's equivalent of AppKit's finishLaunching.
        _presentPending = true;

        if (!_application.IsLoopRunning)
        {
            return;
        }

        PresentPending();
    }

    /// <inheritdoc />
    public void ShowDialog()
    {
        if (!EnsureCreated())
        {
            return;
        }

        _window!.Modal = true;
        Present();

        // A nested main loop is GTK's version of a modal session: the parent window stops accepting
        // input, the rest of the application keeps painting, and the call returns when the dialog is
        // closed by Dispose.
        var loop = GLib.MainLoop.New(GLib.MainContext.Default(), false);
        _modalLoop = loop;
        _application.EnterModal(loop);

        try
        {
            loop.Run();
        }
        finally
        {
            _modalLoop = null;
            _application.ExitModal(loop);
        }
    }

    /// <inheritdoc />
    public void Activate()
    {
        if (_window is null)
        {
            return;
        }

        _window.Present();
        _view?.Focus();
    }

    /// <summary>
    /// Asks the model to close the window. GTK's own close button is vetoed for the same reason:
    /// the model has to raise its cancellable closing event before anything is destroyed.
    /// </summary>
    public void Close()
    {
        if (!_disposed)
        {
            _closeRequested?.Invoke(this);
        }
    }

    /// <inheritdoc />
    public void SetTitleBarAppearance(bool dark)
    {
        _darkChrome = dark;
        ApplyChrome();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        var window = _window;
        var view = _view;
        var menuBar = _menuBarWidget;
        var presenter = _presenter;
        var loop = _modalLoop;

        _window = null;
        _container = null;
        _overlay = null;
        _view = null;
        _viewCreated = null;
        _controls = null;
        _presenter = null;
        _menuBarWidget = null;
        _modalLoop = null;

        if (_layoutSettings is { } layoutSettings)
        {
            layoutSettings.OnNotify -= OnSettingsNotify;
            _layoutSettings = null;
        }

        // End the nested loop first: everything below would otherwise run while it is still the
        // active loop.
        if (loop is not null)
        {
            _application.ExitModal(loop);

            if (loop.IsRunning())
            {
                loop.Quit();
            }
        }

        // Only the native presenter holds a live popover; the portable one owns no native state, so
        // its menus close with the popups that the window is about to tear down.
        (presenter as Gtk4ContextMenuPresenter)?.Dismiss();

        if (PopupService.Current is Gtk4PopupService)
        {
            PopupService.Current = null;
        }

        // Whatever the window registered natively has to let go while the window still exists: the
        // platform keeps calling into a registered object for as long as the window is alive.
        ReleaseNativeTeardowns();

        if (view is not null)
        {
            view.RemoveMetricsChangedHandler(OnViewMetricsChanged);
            view.RemoveGraphicsPathChangedHandler(OnViewGraphicsPathChanged);
            view.Dispose();
        }

        menuBar?.Dispose();

        // The stylesheet is installed on the display, which outlives this window, so it comes off
        // before the window it was written for goes away.
        if (_chromeProvider is { } provider)
        {
            if (Gdk.Display.GetDefault() is { } providerDisplay)
            {
                Gtk.StyleContext.RemoveProviderForDisplay(providerDisplay, provider);
            }

            _chromeProvider = null;
        }

        if (window is not null)
        {
            window.OnNotify -= OnWindowNotify;
            window.Destroy();
        }

        _application.RemoveWindow(this);
        _closed?.Invoke(this);
    }

    /// <summary>Called by the application backend once the main loop exists.</summary>
    internal void PresentPending()
    {
        if (!_presentPending || _disposed)
        {
            return;
        }

        if (!EnsureCreated())
        {
            return;
        }

        _presentPending = false;
        Present();
    }

    /// <summary>Called by the application backend's poll timer; only reports under KOLVIR_DEBUG.</summary>
    internal void ReportStatistics()
    {
        _view?.ReportStatistics();
        RaiseStateChangedIfNeeded();
    }

    /// <summary>The view that shows the host, or null before the window has been shown.</summary>
    public Gtk4SkiaView? View => _view;

    /// <summary>
    /// Adds a handler that runs once the window's drawing area exists, or immediately when it
    /// already does.
    /// </summary>
    /// <param name="handler">The handler, called with the view and never more than once.</param>
    /// <returns>A registration that removes the handler.</returns>
    /// <remarks>
    /// GTK4 cannot build a window before the display is open, so the native window - and with it
    /// every widget a control tree is painted into - appears on the main loop, later than the
    /// model's <see cref="WindowPhase.Created"/>. This is the seam for the one kind of work that
    /// cannot be deferred to an invalidation: a service that has to register with a widget rather
    /// than wait for one to ask it something.
    /// </remarks>
    internal IDisposable AddViewCreatedHandler(Action<Gtk4SkiaView> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        _viewCreated += handler;

        // Answering now is not instead of listening: a caller that attaches after the window was
        // built still has to hear the answer, and a window has one view for its whole life.
        if (_view is { } view)
        {
            handler(view);
        }

        return new HandlerToken<Action<Gtk4SkiaView>>(RemoveViewCreatedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddViewCreatedHandler"/> added.</summary>
    internal void RemoveViewCreatedHandler(Action<Gtk4SkiaView> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _viewCreated -= handler;
    }

    /// <summary>
    /// Registers a native object that has to be released while the native window still exists.
    /// </summary>
    /// <param name="teardown">The object to dispose. It is disposed exactly once.</param>
    /// <returns>
    /// A registration that releases <paramref name="teardown"/> early when it is disposed, and that
    /// is harmless to dispose more than once. A caller that never disposes it leaves the release to
    /// the window's own disposal, which is the one point that still runs when a window is disposed
    /// without ever being closed.
    /// </returns>
    /// <remarks>
    /// The platform keeps calling into a registered native object for as long as the window is
    /// alive, so it has to be released before the window is destroyed. This is how a feature takes
    /// part in that without the backend knowing what it registered: the object is an
    /// <see cref="IDisposable"/> and nothing here is named after the feature that put it there.
    /// Registrations are released last in, first out.
    /// </remarks>
    public IDisposable RegisterNativeTeardown(IDisposable teardown)
    {
        ArgumentNullException.ThrowIfNull(teardown);

        var registration = new NativeTeardownRegistration(this, teardown);
        (_nativeTeardowns ??= []).Add(registration);
        return registration;
    }

    /// <summary>Releases everything registered with <see cref="RegisterNativeTeardown"/>.</summary>
    private void ReleaseNativeTeardowns()
    {
        var registrations = _nativeTeardowns;
        _nativeTeardowns = null;

        if (registrations is null)
        {
            return;
        }

        // What was layered on the window comes off in the reverse of the order it went on.
        for (var index = registrations.Count - 1; index >= 0; index--)
        {
            registrations[index].Dispose();
        }
    }

    /// <summary>One entry in the window's list, releasable early and harmless to dispose twice.</summary>
    private sealed class NativeTeardownRegistration(Gtk4WindowBackend owner, IDisposable teardown) : IDisposable
    {
        private IDisposable? _teardown = teardown;

        public void Dispose()
        {
            var current = _teardown;
            _teardown = null;

            if (current is null)
            {
                return;
            }

            owner._nativeTeardowns?.Remove(this);
            current.Dispose();
        }
    }

    internal void RaiseActivatedIfNeeded(bool active)
    {
        if (_active == active)
        {
            return;
        }

        _active = active;

        if (active)
        {
            // Becoming active is how a minimized window comes back: GTK4 does not tell us that the
            // window manager restored it, but it always restores focus with it.
            if (_state == WindowState.Minimized)
            {
                _state = WindowState.Normal;
                RaiseStateChangedIfNeeded();
            }

            _application.NotifyWindowActivated(this);
            _activated?.Invoke(this);
            return;
        }

        _application.NotifyWindowDeactivated(this);
        _deactivated?.Invoke(this);
    }

    /// <inheritdoc />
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

    /// <inheritdoc />
    public IDisposable AddCloseRequestedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _closeRequested += handler;
        return new HandlerToken<Action<object>>(RemoveCloseRequestedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddCloseRequestedHandler"/> added.</summary>
    public void RemoveCloseRequestedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _closeRequested -= handler;
    }

    /// <inheritdoc />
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

    /// <inheritdoc />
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

    /// <inheritdoc />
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

    /// <inheritdoc />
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

    /// <inheritdoc />
    /// <remarks>
    /// GTK 4 has no supported surface-position notification, and Wayland does not expose a surface
    /// position at all. The handler is stored so the contract is uniform, but nothing raises it here.
    /// </remarks>
    public IDisposable AddLocationChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _locationChanged += handler;
        return new HandlerToken<Action<object>>(RemoveLocationChangedHandler, handler);
    }

    /// <inheritdoc />
    public void RemoveLocationChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _locationChanged -= handler;
    }

    /// <inheritdoc />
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

    /// <inheritdoc />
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

    private bool EnsureCreated()
    {
        if (_window is not null)
        {
            return true;
        }

        if (_disposed || _application.NativeApplication is not { } native)
        {
            return false;
        }

        var window = Gtk.ApplicationWindow.New(native);
        window.Title = _title;
        window.Resizable = _resizable;
        window.SetDefaultSize(ToPixels(_clientSize.Width), ToPixels(_clientSize.Height));

        // Read once, the way the menu choice is, and then overridden by the acceleration value below:
        // asking for a GPU family is asking for acceleration, and asking for the CPU path is the same as
        // turning the option off. What the service holds wins over both, because a switch made while an
        // earlier window was open has to carry over to the next one, and KOLVIR_GL_OPTIONS decides when
        // the application named nothing at all - the same order of precedence the Win32 backend uses.
        var useHardwareAcceleration = _application.Application?.Options.GfxHardwareAcceleration ?? false;

        var choice = Gtk4GfxChoice.FromSelected(
            _application.Acceleration.Requested ?? _application.Application?.Options.GfxAcceleration)
            ?? Gtk4GfxOptions.FromEnvironment();

        if (choice is { } selected)
        {
            useHardwareAcceleration = !selected.CpuOnly;
        }

        var view = new Gtk4SkiaView(_host, useHardwareAcceleration);

        // The drawing area lives in a vertical box so a per-window menu bar can be packed above it,
        // and that box lives in an overlay so the platform's caption buttons can be stacked over the
        // application's own pixels.
        var container = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        container.Append(view.Widget);

        var overlay = Gtk.Overlay.New();
        overlay.SetChild(container);
        window.SetChild(overlay);

        // Returning true keeps GTK from destroying the window behind the model's back.
        window.OnCloseRequest += (_, _) =>
        {
            Close();
            return true;
        };

        window.OnNotify += OnWindowNotify;

        view.AddMetricsChangedHandler(OnViewMetricsChanged);
        view.AddGraphicsPathChangedHandler(OnViewGraphicsPathChanged);

        _window = window;
        _container = container;
        _overlay = overlay;
        _view = view;
        _presenter = _useMenus
            ? new MenuPresenter()
            : new Gtk4ContextMenuPresenter(view.Widget);

        _scale = view.ScaleFactor;
        _reportedState = CurrentState();

        ApplySizeLimits();
        ApplyMenuBar();
        ApplyWindowChrome();
        ApplyChrome();
        ApplyIcon();

        // The drawing area exists from here on. Anything that had to wait for a widget rather than
        // for the window to be shown is attached at this point, still before the first frame.
        _viewCreated?.Invoke(view);

        return true;
    }

    private void Present()
    {
        if (_window is null)
        {
            return;
        }

        ApplyChrome();
        ApplyWindowChrome();
        SetTransient(_owner);
        _window.Present();

        // A popup is a popover anchored to this window's drawing area, so the service can only be
        // installed once that widget exists. Like the context menu presenter it is process wide and
        // stateless: it resolves the owning window from the host it is handed.
        PopupService.Current = new Gtk4PopupService();

        // GTK reports the window as active only once it has been mapped, which is later than the
        // Shown event, so a menu opened from a Shown handler would otherwise find no presenter.
        // Moving between windows still hands the presenter to whichever one is active.
        ContextMenuPresenter.Current = _presenter;

        // A state requested before the window existed still has to be honoured, and a window can
        // only be minimized or maximized once it has been mapped.
        if (_state != WindowState.Normal)
        {
            State = _state;
        }

        _view?.Focus();
        _shown?.Invoke(this);
    }

    private void SetTransient(IWindowBackend? owner)
    {
        if (_window is null)
        {
            return;
        }

        // Null clears the relationship, which is what re-parenting a live window needs; GTK keeps
        // the window manager in step without any extra call.
        _window.SetTransientFor(owner is Gtk4WindowBackend { Window: { } parent } ? parent : null);
    }

    private void ApplyChrome()
    {
        if (_darkChrome is not { } dark)
        {
            return;
        }

        // GTK keeps a single appearance setting for the whole process, so every window asks for the
        // same theme. They always agree, because the palette itself is global.
        if (_application.SystemTheme is Gtk4SystemTheme theme)
        {
            theme.ApplyToGtk(dark);
        }
    }

    /// <summary>
    /// <c>GTK_STYLE_PROVIDER_PRIORITY_APPLICATION</c>, one above it.
    /// </summary>
    /// <remarks>
    /// The binding does not expose GTK's priority constants, so the ABI value is used directly: 600 is
    /// the application's own priority, and a window's chrome has to beat both the theme below it and
    /// the library's palette beside it.
    /// </remarks>
    private const uint CssPriorityApplication = 601u;

    /// <summary>Eight logical pixels between the buttons and the window's corner.</summary>
    private const int CaptionButtonInset = 8;

    /// <summary>How much of the client the ring takes on each edge, in logical pixels.</summary>
    /// <remarks>
    /// Zero unless a borderless window was given a ring colour: GTK's ring is a CSS border on the
    /// window, and a border is laid out, so the child it holds is that much smaller.
    /// </remarks>
    private int BorderWidth =>
        _chrome == WindowChrome.Borderless && _borderColor is not null ? 1 : 0;

    /// <summary>
    /// Asks the window for the client the application wanted, plus whatever the ring takes.
    /// </summary>
    /// <remarks>
    /// A window's requested size is the whole window, decorations included, so a client of 900 with a
    /// one-pixel ring has to ask for 902. Without this the application would silently get 898 - the
    /// same two pixels per axis the spike measured when the ring was first drawn - and a client size
    /// would stop meaning what it says.
    /// </remarks>
    private void ApplyRequestedSize()
    {
        if (_window is null)
        {
            return;
        }

        var border = BorderWidth;
        _window.SetDefaultSize(
            ToPixels(_clientSize.Width) + (2 * border),
            ToPixels(_clientSize.Height) + (2 * border));
    }

    /// <summary>The radius a borderless window's content is clipped to, in logical pixels.</summary>
    /// <remarks>
    /// Stated in the stylesheet rather than inherited from the theme, because the two GTK versions
    /// measured for this feature default to different radii - about 10 logical pixels on 4.14 and
    /// about 12 on 4.22 - and an application that clips its own chrome has to be told which one it is
    /// drawing inside.
    /// </remarks>
    private const float BorderlessCornerRadius = 12f;

    /// <summary>What a window with GTK's own chrome reports: it owns nothing of its own.</summary>
    private static readonly WindowChromeMetrics SystemChromeMetrics = new();

    /// <summary>
    /// Puts the window into the shape its <see cref="Chrome"/> asks for: GTK's own title bar, or
    /// nothing where it would be.
    /// </summary>
    /// <remarks>
    /// A borderless window stays <em>decorated</em>. GTK's client-side decoration is what gives it the
    /// resize band, the shadow and the rounded corners, so removing it would take away all three; only
    /// the title bar goes, and the ring the decoration draws stays under the application's control
    /// through <see cref="BorderColor"/>.
    /// </remarks>
    private void ApplyWindowChrome()
    {
        if (_window is null || _disposed)
        {
            return;
        }

        // The decoration change can re-create the window's surface underneath the application, and
        // GTK says so by unrealizing the area on some platforms and not on others. Dropping the
        // accelerated view's frame first means the first thing painted into whatever surface comes
        // out of the change is a whole frame.
        _view?.DropGlForChromeChange();

        if (_chrome == WindowChrome.Borderless)
        {
            _window.SetDecorated(true);
            _zeroTitlebar ??= Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
            _window.SetTitlebar(_zeroTitlebar);
        }
        else
        {
            // Null is not "no title bar": GTK reads it as the default one, which is exactly what
            // System chrome means. The widget has to stay alive for the borderless case to come back.
            _window.SetTitlebar(null);
        }

        ApplyChromeCss();

        // The ring is part of the window, so the size has to be asked for with it included.
        ApplyRequestedSize();
        ApplySizeLimits();
        ApplyCaptionButtons();

        // Replacing the title bar gives GTK a different window to build - on X11 the platform window is
        // re-created, which is why its id changes - and the replacement is not guaranteed to be on top
        // or even mapped where the old one was. Presenting it puts it back on screen, which is the
        // difference between a window that changes shape and one that vanishes until the window manager
        // is asked to map it again.
        _window.Present();
    }

    /// <summary>
    /// Puts GTK's caption buttons over the content, or takes them away.
    /// </summary>
    /// <remarks>
    /// They are only worth showing on a borderless window: a decorated one has real buttons in its own
    /// title bar, and adding a second set over the content would be a copy rather than the platform's
    /// chrome. The buttons are a plain <see cref="Gtk.WindowControls"/>, so which buttons there are,
    /// what they look like and what they do are all GTK's.
    /// </remarks>
    private void ApplyCaptionButtons()
    {
        if (_overlay is null || _disposed)
        {
            return;
        }

        if (!ShowsCaptionButtons)
        {
            if (_controls is not null)
            {
                _overlay.RemoveOverlay(_controls);
                _controls = null;
            }

            return;
        }

        if (_controls is null)
        {
            _controls = Gtk.WindowControls.New(Gtk.PackType.End);
            _overlay.AddOverlay(_controls);
        }

        ApplyDecorationLayout();
    }

    /// <summary>
    /// Aligns the buttons with the desktop's decoration layout and re-reads it when it changes.
    /// </summary>
    /// <remarks>
    /// The whole <c>start:end</c> string is handed to the widget, not just the half the buttons sit
    /// in: given half of it the widget has no layout to render and measures 0x0, which looks exactly
    /// like buttons that were never added.
    /// </remarks>
    private void ApplyDecorationLayout()
    {
        if (_controls is null)
        {
            return;
        }

        var layout = DecorationLayout();
        _controls.SetDecorationLayout(layout);

        // The desktop can move its buttons to the other end while the window is open, which is a
        // metrics change and a re-layout of the widget.
        if (_layoutSettings is null && Gtk.Settings.GetDefault() is { } settings)
        {
            _layoutSettings = settings;
            settings.OnNotify += OnSettingsNotify;
        }

        _controls.SetSide(SideFor(layout) == CaptionButtonSide.Left ? Gtk.PackType.Start : Gtk.PackType.End);
        _controls.SetValign(Gtk.Align.Start);
        _controls.SetHalign(SideFor(layout) == CaptionButtonSide.Left ? Gtk.Align.Start : Gtk.Align.End);

        // Eight pixels, which is where the platform puts them relative to the window's own corner.
        _controls.SetMarginTop(CaptionButtonInset);
        _controls.SetMarginStart(SideFor(layout) == CaptionButtonSide.Left ? CaptionButtonInset : 0);
        _controls.SetMarginEnd(SideFor(layout) == CaptionButtonSide.Left ? 0 : CaptionButtonInset);
    }

    /// <summary>Whether GTK's own caption buttons are on screen for this window.</summary>
    private bool ShowsCaptionButtons => _chrome == WindowChrome.Borderless
        && _captionButtons == CaptionButtons.Platform;

    /// <summary>Follows the desktop moving its buttons to the other end of the title bar.</summary>
    private void OnSettingsNotify(GObject.Object sender, GObject.Object.NotifySignalArgs args)
    {
        if (args.Pspec?.GetName() != "gtk-decoration-layout" || _controls is null)
        {
            return;
        }

        ApplyDecorationLayout();
        RaiseChromeMetricsChanged();
    }

    /// <summary>The desktop's decoration layout, as the <c>start:end</c> string GTK expects.</summary>
    private static string DecorationLayout()
    {
        var layout = Gtk.Settings.GetDefault()?.GtkDecorationLayout;

        // "minimize,maximize,close:" has no side separator and is not what the widget wants.
        return string.IsNullOrWhiteSpace(layout) || !layout.Contains(':', StringComparison.Ordinal)
            ? ":minimize,maximize,close"
            : layout;
    }

    /// <summary>Which end of the title bar the decoration layout puts its buttons at.</summary>
    private static CaptionButtonSide SideFor(string layout)
    {
        var separator = layout.IndexOf(':', StringComparison.Ordinal);
        var end = separator >= 0 ? layout[(separator + 1)..] : layout;

        // Buttons after the separator are the end side; when it is empty they are all on the start.
        return end.Contains("close", StringComparison.OrdinalIgnoreCase)
            || end.Contains("maximize", StringComparison.OrdinalIgnoreCase)
            || end.Contains("minimize", StringComparison.OrdinalIgnoreCase)
                ? CaptionButtonSide.Right
                : CaptionButtonSide.Left;
    }

    /// <summary>Where the buttons are, read back from the widgets GTK laid out.</summary>
    /// <returns>Null when no buttons are on screen.</returns>
    private (SKRect Strip, IReadOnlyList<CaptionButton> Buttons, CaptionButtonSide Side)?
        CaptionButtonLayout()
    {
        if (!ShowsCaptionButtons || _controls is null || _window is null)
        {
            return null;
        }

        if (!TryClientRect(_controls, out var strip))
        {
            return null;
        }

        var buttons = new List<CaptionButton>(3);
        for (var child = _controls.GetFirstChild(); child is not null; child = child.GetNextSibling())
        {
            // The children are the buttons themselves, and their allocation is the clickable area -
            // measured: a press in the gap between two of them reaches the application, so the rect
            // reported here is exactly what the button claims.
            if (!TryClientRect(child, out var bounds) || KindOf(child) is not { } kind)
            {
                continue;
            }

            buttons.Add(new CaptionButton(kind, bounds));
        }

        return (strip, buttons, SideFor(DecorationLayout()));
    }

    /// <summary>A widget's allocation in client coordinates, which is the window less the ring.</summary>
    private bool TryClientRect(Gtk.Widget widget, out SKRect rect)
    {
        rect = SKRect.Empty;

        if (_window is null || widget.GetWidth() <= 0 || widget.GetHeight() <= 0)
        {
            return false;
        }

        if (!widget.TranslateCoordinates(_window, 0, 0, out var x, out var y))
        {
            return false;
        }

        var ring = BorderWidth;
        rect = new SKRect(
            (float)(x - ring),
            (float)(y - ring),
            (float)(x - ring + widget.GetWidth()),
            (float)(y - ring + widget.GetHeight()));

        return true;
    }

    /// <summary>Which caption button a child of the controls is, from the icon it draws.</summary>
    private static CaptionButtonKind? KindOf(Gtk.Widget child)
    {
        // GTK's buttons carry a symbolic icon whose name is the platform's own name for the action,
        // so this reads what is there rather than assuming an order.
        string? name = null;

        if (child is Gtk.Image image)
        {
            name = image.GetIconName();
        }
        else if (child is Gtk.Button { } button && button.GetChild() is Gtk.Image buttonImage)
        {
            name = buttonImage.GetIconName();
        }

        return name switch
        {
            "window-minimize-symbolic" => CaptionButtonKind.Minimize,
            "window-maximize-symbolic" => CaptionButtonKind.Maximize,
            "window-restore-symbolic" => CaptionButtonKind.Restore,
            "window-close-symbolic" => CaptionButtonKind.Close,
            _ => null,
        };
    }

    /// <summary>Installs, rewrites or removes this window's stylesheet.</summary>
    private void ApplyChromeCss()
    {
        if (_window is null || _disposed)
        {
            return;
        }

        _chromeClass ??= "kolvir-window-"
            + (++_chromeClassCounter).ToString(CultureInfo.InvariantCulture);

        if (_chrome != WindowChrome.Borderless)
        {
            // A decorated window is the theme's business from top to bottom.
            _window.RemoveCssClass(_chromeClass);

            if (_chromeProvider is { } stale)
            {
                if (Gdk.Display.GetDefault() is { } staleDisplay)
                {
                    Gtk.StyleContext.RemoveProviderForDisplay(staleDisplay, stale);
                }

                _chromeProvider = null;
            }

            return;
        }

        if (Gdk.Display.GetDefault() is not { } display)
        {
            return;
        }

        _window.AddCssClass(_chromeClass);

        if (_chromeProvider is null)
        {
            _chromeProvider = Gtk.CssProvider.New();
            Gtk.StyleContext.AddProviderForDisplay(display, _chromeProvider, CssPriorityApplication);
        }

        _chromeProvider.LoadFromString(ChromeCss(_chromeClass));
    }

    /// <summary>
    /// The stylesheet a borderless window needs: the title bar collapsed to nothing, the corners
    /// clipped to a stated radius, and whichever colours the application asked for.
    /// </summary>
    /// <param name="cssClass">The class that scopes every rule to this window.</param>
    /// <returns>The stylesheet.</returns>
    private string ChromeCss(string cssClass)
    {
        var css = new StringBuilder();

        // Which of these nodes GTK uses for the title bar is theme dependent, so all of them are
        // collapsed. The widget alone is not enough - measured, a zero-measure widget without this
        // still reserved 46 logical pixels, because the theme's min-height applies to the node it
        // sits in - and this without the widget is not enough either, so both are needed.
        css.AppendLine($"window.{cssClass} titlebar,");
        css.AppendLine($"window.{cssClass} .titlebar,");
        css.AppendLine($"window.{cssClass} headerbar,");
        css.AppendLine($"window.{cssClass} .headerbar,");
        css.AppendLine($"window.{cssClass} windowtitlebar,");
        css.AppendLine($"window.{cssClass} windowtitlebar > * {{");
        css.AppendLine("  min-height: 0;");
        css.AppendLine("  min-width: 0;");
        css.AppendLine("  padding: 0;");
        css.AppendLine("  margin: 0;");
        css.AppendLine("  border: 0;");
        css.AppendLine("  background: none;");
        css.AppendLine("  box-shadow: none;");
        css.AppendLine("}");

        css.AppendLine($"window.{cssClass}.csd {{ border-radius: {BorderlessCornerRadius:0.###}px; }}");

        // Maximised and fullscreen windows are square: the compositor squares the corners it owns,
        // and a radius here would clip the content to a shape the window no longer has.
        css.AppendLine($"window.{cssClass}.csd.maximized,");
        css.AppendLine($"window.{cssClass}.csd.fullscreen {{ border-radius: 0; }}");

        if (_borderColor is { } border)
        {
            // Laid out, so it is outside the child and nothing can paint over it. The window is asked
            // for two pixels more than the client to pay for it - see ApplyRequestedSize.
            css.AppendLine($"window.{cssClass}.csd {{ border: {BorderWidth}px solid {CssColor(border)}; }}");
        }

        if (_captionColor is { } caption)
        {
            // The window's own surface, which is what shows through the corner arcs the content is
            // clipped to.
            css.AppendLine($"window.{cssClass}.csd {{ background-color: {CssColor(caption)}; }}");
        }

        return css.ToString();
    }

    /// <summary>One colour in GTK's syntax, alpha only when it is not opaque.</summary>
    private static string CssColor(SKColor color) => color.Alpha == 255
        ? $"#{color.Red:X2}{color.Green:X2}{color.Blue:X2}"
        : FormattableString.Invariant($"rgba({color.Red}, {color.Green}, {color.Blue}, {color.Alpha / 255.0:0.###})");

    private void RaiseChromeMetricsChanged() => _chromeMetricsChanged?.Invoke(this);

    /// <summary>Hands the icon's theme name to the window manager, which is all GTK4 accepts.</summary>
    private void ApplyIcon()
    {
        if (_window is not null && _icon?.Name is { Length: > 0 } name)
        {
            _window.SetIconName(name);
        }
    }

    private void ApplySizeLimits()
    {
        // GTK's size request is the minimum size a widget will accept, and it applies to the window,
        // so the ring has to be added the same way it is for the requested size.
        var border = BorderWidth;
        _window?.SetSizeRequest(
            ToPixels(_minimumClientSize.Width) + (2 * border),
            ToPixels(_minimumClientSize.Height) + (2 * border));
    }

    private void ApplyMenuBar()
    {
        if (_useMenus)
        {
            ApplyMenuBarView();
            return;
        }

        if (_container is null)
        {
            return;
        }

        if (_menuBar is null || _menuBar.Menus.Count == 0)
        {
            if (_menuBarAttached && _menuBarWidget is not null)
            {
                _container.Remove(_menuBarWidget.Widget);
                _menuBarAttached = false;
            }

            _menuBarWidget?.Dispose();
            _menuBarWidget = null;
            return;
        }

        _menuBarWidget ??= new Gtk4MenuBar();
        _menuBarWidget.SetMenus(_menuBar);

        if (!_menuBarAttached)
        {
            _container.Prepend(_menuBarWidget.Widget);
            _menuBarAttached = true;
        }
    }

    /// <summary>
    /// Puts the bar inside the Skia surface, so GTK4 draws the same strip Windows does. The host
    /// owns it, which means it needs no native widget and survives the window being re-presented.
    /// </summary>
    private void ApplyMenuBarView()
    {
        if (_menuBar is null || _menuBar.Menus.Count == 0)
        {
            _host.MenuBar = null;
            return;
        }

        // Re-point an existing view rather than replacing it, so a bar that is filled in after it is
        // assigned keeps the open-menu state.
        if (_host.MenuBar is { } existing)
        {
            existing.MenuBar = _menuBar;
            return;
        }

        _host.MenuBar = new MenuBarView(_menuBar);
    }

    private void OnViewMetricsChanged(object sender)
    {
        if (_view is null || _disposed)
        {
            return;
        }

        var width = _view.Width;
        var height = _view.Height;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var sizeChanged = Math.Abs(width - _clientSize.Width) > 0.5f || Math.Abs(height - _clientSize.Height) > 0.5f;
        _clientSize = new SKSize(width, height);

        var scale = _view.ScaleFactor;
        var scaleChanged = Math.Abs(scale - _scale) > 0.001f;
        _scale = scale;

        if (sizeChanged)
        {
            _clientSizeChanged?.Invoke(this);
        }

        if (scaleChanged)
        {
            _scaleChanged?.Invoke(this);
            RaiseChromeMetricsChanged();
        }

        RaiseStateChangedIfNeeded();
    }

    private void OnWindowNotify(GObject.Object sender, GObject.Object.NotifySignalArgs args)
    {
        switch (args.Pspec?.GetName())
        {
            case "is-active":
                RaiseActivatedIfNeeded(_window?.GetIsActive() ?? false);
                break;

            case "maximized" or "fullscreened":
                RaiseStateChangedIfNeeded();
                break;
        }
    }

    private WindowState CurrentState()
    {
        if (_window is null)
        {
            return _state;
        }

        if (_window.IsFullscreen())
        {
            return WindowState.FullScreen;
        }

        if (_window.IsMaximized())
        {
            return WindowState.Maximized;
        }

        return _state == WindowState.Minimized ? WindowState.Minimized : WindowState.Normal;
    }

    private void RaiseStateChangedIfNeeded()
    {
        var state = CurrentState();
        if (state == _reportedState)
        {
            return;
        }

        _reportedState = state;
        _stateChanged?.Invoke(this);

        // The corner radius and the outline both depend on whether the window is maximised, so a
        // state change is a chrome metrics change as well.
        RaiseChromeMetricsChanged();
    }

    private static int ToPixels(float value) => (int)MathF.Round(MathF.Max(value, 0f));

    /// <inheritdoc />
    public void RunWindowHooks(WindowPhase phase, Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        foreach (var hook in window.Services.GetServices<IGtk4WindowHook>())
        {
            hook.OnPhase(phase, window, this);
        }
    }
}
