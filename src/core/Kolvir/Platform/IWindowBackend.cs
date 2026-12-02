using SkiaSharp;

namespace Kolvir;

/// <summary>
/// The platform half of an <see cref="Window"/>: it owns the native window and the
/// <see cref="UiHost"/> that paints into it, and forwards the platform's notifications so the
/// model can raise its own events.
/// </summary>
/// <remarks>
/// <para>
/// A backend creates one of these per window and keeps it alive until the native window is gone.
/// <c>Window.Backend</c> exposes it as the escape hatch for platform-specific work: cast it to
/// the backend's own type to reach an <c>NSWindow</c> or an <c>HWND</c>.
/// </para>
/// <para>
/// <b>Input does not pass through the model.</b> The backend forwards pointer, key and text events
/// straight into <c>Host.ProcessMouseMove</c>, <c>ProcessMouseDown</c>, <c>ProcessMouseUp</c>,
/// <c>ProcessMouseLeave</c>, <c>ProcessMouseWheel</c>, <c>ProcessCaptureLost</c>, <c>ProcessKeyDown</c>,
/// <c>ProcessKeyUp</c>, <c>ProcessTextInput</c>, <c>ProcessContextMenu</c> and <c>SetClientSize</c>,
/// exactly as the harnesses do today. The model adds lifecycle, services and the loop around that; it
/// never interposes on input.
/// </para>
/// </remarks>
public interface IWindowBackend : IDisposable
{
    /// <summary>The host that paints this window's control tree. The backend creates and owns it.</summary>
    UiHost Host { get; }

    /// <summary>Logical-to-physical pixel ratio of the display the window is on.</summary>
    float ScaleFactor { get; }

    /// <summary>The display the window is on, or null before it has been shown.</summary>
    Screen? Screen { get; }

    /// <summary>
    /// What the display the window is on reports about itself, or
    /// <see cref="DisplayCapabilities.Unknown"/> when this backend cannot ask.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Re-read it rather than caching it: the figures are per output and change when the window moves
    /// to another display or a display changes mode. On Windows those moments are
    /// <c>WM_DISPLAYCHANGE</c>, <c>WM_DPICHANGED</c> and <c>WM_WINDOWPOSCHANGED</c>. Acquisition is a
    /// per-output enumeration and is safe to repeat.
    /// </para>
    /// <para>
    /// The default implementation reports unknown, so a backend that has not been taught to ask keeps
    /// compiling and keeps its old behaviour. Unknown is a real answer: a caller must not substitute a
    /// constant ceiling for it.
    /// </para>
    /// </remarks>
    DisplayCapabilities DisplayCapabilities => Kolvir.DisplayCapabilities.Unknown;

    /// <summary>
    /// What the window's present path is doing now, or <see cref="PresentState.Unknown"/> when this
    /// backend does not describe one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Unlike <see cref="DisplayCapabilities"/>, this is a cached value and is meant to be read
    /// freely.</b> The capability query enumerates outputs and has to be repeated; answering this one
    /// must not enumerate an adapter, query a COM object or touch a swap chain, because a page or a
    /// diagnostic that refreshes it is looking at a snapshot rather than asking the GPU a question. A
    /// backend refreshes the snapshot when the state changes.
    /// </para>
    /// <para>
    /// The figures are the renderer's own — the rung it chose, the format it holds, the tone map it
    /// fitted — so a caller cannot disagree with what is on screen by deriving them a second way.
    /// </para>
    /// <para>
    /// The default reports unknown, so a backend that has not been taught to describe its present path
    /// keeps compiling and keeps its old behaviour.
    /// </para>
    /// </remarks>
    PresentState PresentState => Kolvir.PresentState.Unknown;

    /// <summary>
    /// Which present path this window wants, or <see cref="HdrPreference.Auto"/> for the best the
    /// display allows.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Setting it is a request, not a chain change: the window marks the present path as wanting a new
    /// rung and adopts it between frames, so frames keep going out on the chain that already works
    /// while the change is pending. The working surface is not part of a rung change: it was chosen when
    /// the window was created, and turning the preference off on a window that is already running buys
    /// the chain's memory rather than the surface's.
    /// </para>
    /// <para>
    /// A preference survives everything that renegotiates: a monitor move, a display change and a DPI
    /// change run the ladder again with this as one of its gates, rather than forgetting it.
    /// </para>
    /// <para>
    /// The default is <see cref="Kolvir.HdrPreference.SdrOnly"/>, so an application that never opts in
    /// presents through the sRGB chain into the sRGB surface: the same chain, surface and memory it had
    /// before any of this existed. A backend that cannot present an HDR path keeps the SDR surface
    /// whatever it is asked for; see <see cref="WorkingColorSpace.Resolve"/>.
    /// </para>
    /// <para>
    /// The working surface is chosen when the window is created, so changing this is a surface rebuild
    /// rather than a chain renegotiation: a backend rebuilds the window, and the present rung alone
    /// follows the preference on a window that stays.
    /// </para>
    /// </remarks>
    HdrPreference HdrPreference
    {
        get => Kolvir.HdrPreference.SdrOnly;
        set { }
    }

    /// <summary>
    /// What the last change to <see cref="HdrPreference"/> did, in one sentence, or null when nothing has
    /// been asked for or this backend does not say.
    /// </summary>
    /// <remarks>
    /// A change can be refused: a backend that rebuilds the working surface reports the rebuild's failure
    /// here, and the preference keeps the value it had. A page that shows the intent as though it had been
    /// adopted would be lying about the one thing it exists to check.
    /// </remarks>
    string? HdrPreferenceNote => null;

    /// <summary>Title bar text.</summary>
    string Title { get; set; }

    /// <summary>
    /// The window's icon, or null to keep the platform's generic application icon.
    /// </summary>
    /// <remarks>
    /// What an icon <em>is</em> differs per platform, so each backend applies it its own way:
    /// Windows sets the small icon for the title bar and the big one for the taskbar and Alt-Tab,
    /// both sized from the window's DPI; macOS has no per-window icon and sets the application icon
    /// instead; GTK4 uses <see cref="Icon.Name"/> because the theme, not the application, owns
    /// the pixels.
    /// </remarks>
    Icon? Icon { get; set; }

    /// <summary>Client area size, in logical pixels.</summary>
    SKSize ClientSize { get; set; }

    /// <summary>Smallest client area the user may drag the window to, in logical pixels.</summary>
    SKSize MinimumClientSize { get; set; }

    /// <summary>Largest client area the user may drag the window to, in logical pixels.</summary>
    SKSize MaximumClientSize { get; set; }

    /// <summary>Top-left corner in screen coordinates, in logical pixels.</summary>
    SKPoint Location { get; set; }

    /// <summary>False for a fixed-size window.</summary>
    bool Resizable { get; set; }

    /// <summary>True to keep the window above all others.</summary>
    bool TopMost { get; set; }

    /// <summary>The window's display state.</summary>
    WindowState State { get; set; }

    /// <summary>
    /// The window that owns this one, or null. An owned window is stacked above its owner and
    /// minimizes with it.
    /// </summary>
    /// <remarks>
    /// Assigning it once the native window exists applies the relationship immediately; before that
    /// it is recorded and applied when the window is created. Closing owned windows is the model's
    /// job, so a backend never has to cascade a close.
    /// </remarks>
    IWindowBackend? Owner { get; set; }

    /// <summary>
    /// The window's menu bar, or null for none. Per window on Windows and Linux; the AppKit backend
    /// mirrors the active window's bar into the single global macOS menu bar, which is the only
    /// place the two presentations diverge.
    /// </summary>
    MenuBar? MenuBar { get; set; }

    /// <summary>
    /// Which parts of application-owned chrome this backend implements. Ask here before asking for
    /// one: the members below refuse what they cannot honour.
    /// </summary>
    /// <remarks>
    /// The answer is fixed for the life of the backend, so it is safe to read once. A backend that
    /// reports <see cref="ChromeCapabilities.None"/> still throws from the chrome setters -
    /// capabilities make the refusal discoverable, they do not turn it into a silent no-op.
    /// </remarks>
    ChromeCapabilities ChromeCapabilities => ChromeCapabilities.None;

    /// <summary>
    /// How much of the window the platform draws: the ordinary decorated window, or one the
    /// application paints edge to edge.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="WindowChrome.Borderless"/> does not make the window a popup. The platform keeps
    /// its resize band, snapping, tiling, animations, shadow and minimise behaviour; what it still
    /// owns is reported by <see cref="ChromeMetrics"/>. Title bar behaviour stays the application's:
    /// there is no caption region on the seam.
    /// </para>
    /// <para>
    /// <b>The default implementation throws.</b> Check <see cref="ChromeCapabilities.Borderless"/>
    /// first and fall back to a decorated window when it is false. A backend that has not adopted
    /// borderless chrome refuses the request rather than silently staying decorated, so an application
    /// that asks anyway finds out where it asked instead of by looking at the window.
    /// </para>
    /// </remarks>
    WindowChrome Chrome
    {
        get => WindowChrome.System;
        set => throw new NotSupportedException(
            "This backend does not implement borderless window chrome.");
    }

    /// <summary>
    /// Whether the platform draws the window's caption buttons, or the application draws its own.
    /// </summary>
    /// <remarks>
    /// This is the request; <see cref="ChromeMetrics"/> is the answer, so an application reads back
    /// what it got. <see cref="CaptionButtons.Platform"/> is honoured by every backend that
    /// reports <see cref="ChromeCapabilities.CaptionButtons"/> - Windows draws and hit-tests the
    /// buttons itself rather than leaving the application to do it. The default implementation throws,
    /// like <see cref="Chrome"/>.
    /// </remarks>
    CaptionButtons CaptionButtons
    {
        get => CaptionButtons.None;
        set => throw new NotSupportedException(
            "This backend does not implement platform caption buttons.");
    }

    /// <summary>
    /// What the platform still owns in this window, as of the last change to it.
    /// </summary>
    /// <remarks>
    /// Re-read it rather than caching it: the values move when the window changes display scale, is
    /// maximised or restored, or the theme changes, and
    /// <see cref="AddChromeMetricsChangedHandler"/> is when to re-read. A backend with nothing to
    /// report returns the empty snapshot - system chrome, no insets, no rounded corners, no buttons.
    /// </remarks>
    WindowChromeMetrics ChromeMetrics => SystemMetrics;

    /// <summary>
    /// The colour the platform should use where it treats the window as a caption, or null for the
    /// platform's own default.
    /// </summary>
    /// <remarks>
    /// Only a borderless window needs this. On Windows the non-client strip is composited with a
    /// restored frame before any handler runs, so matching it to the title bar colour is the only way
    /// to keep a restore from flashing. Check <see cref="ChromeCapabilities.WindowColors"/> first;
    /// the default implementation throws.
    /// </remarks>
    SKColor? CaptionColor
    {
        get => null;
        set => throw new NotSupportedException(
            "This backend does not implement window caption colours.");
    }

    /// <summary>
    /// The colour the platform should use for the window's own border, or null to keep its default.
    /// </summary>
    /// <remarks>
    /// This is the border the platform draws, not one the application draws: on Windows the DWM
    /// border colour, on GTK the window's own CSS border. Check
    /// <see cref="ChromeCapabilities.WindowColors"/> first; the default implementation throws.
    /// </remarks>
    SKColor? BorderColor
    {
        get => null;
        set => throw new NotSupportedException(
            "This backend does not implement window border colours.");
    }

    /// <summary>
    /// Starts a window drag from the press that is being handled, and reports whether the platform
    /// took it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Call it synchronously from the pointer-down dispatch, before returning to the platform. The
    /// backend needs the press that is still in flight - GDK4 exposes no event serial, so a
    /// <c>begin_move</c> outside one silently does nothing - which is why this takes no arguments:
    /// the backend caches the press it dispatched.
    /// </para>
    /// <para>
    /// A <c>true</c> result means the application must not deliver the click that the same press
    /// would otherwise produce, or the control under the pointer activates when the drag ends.
    /// </para>
    /// <para>The default implementation reports that no drag was started.</para>
    /// </remarks>
    bool TryBeginDrag() => false;

    /// <summary>
    /// Starts a resize of <paramref name="edge"/> from the press that is being handled, and reports
    /// whether the platform took it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The ordinary way a window resizes is the platform's own band, described by
    /// <see cref="WindowChromeMetrics.ResizeInset"/> and
    /// <see cref="WindowChromeMetrics.CornerResizeExtent"/>; this is for an application that
    /// draws its own grip. Two adjacent edges name a corner. The same synchronous rule as
    /// <see cref="TryBeginDrag"/> applies.
    /// </para>
    /// <para>The default implementation reports that no resize was started.</para>
    /// </remarks>
    bool TryBeginResize(ResizeEdge edge) => false;

    /// <summary>Adds a handler that runs when <see cref="ChromeMetrics"/> changes.</summary>
    /// <remarks>
    /// It changes when the window moves to a display with a different scale factor, when the window
    /// is maximised or restored, and when the theme changes. A backend whose snapshot never moves
    /// returns a subscription that never fires.
    /// </remarks>
    IDisposable AddChromeMetricsChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return new HandlerToken<Action<object>>(RemoveChromeMetricsChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddChromeMetricsChangedHandler"/> added.</summary>
    void RemoveChromeMetricsChangedHandler(Action<object> handler)
    {
    }

    /// <summary>
    /// The snapshot a backend reports when the platform owns nothing: system chrome, no insets, no
    /// rounded corners and no caption buttons.
    /// </summary>
    private static readonly WindowChromeMetrics SystemMetrics = new();

    /// <summary>
    /// Creates and shows the native window, owned by <see cref="Owner"/> when it is set, and
    /// returns without waiting for it to close. The model raises its own events from the ones
    /// below.
    /// </summary>
    void Show();

    /// <summary>
    /// Shows the window modally: disables <see cref="Owner"/> and runs a nested platform loop that
    /// returns once this window has closed. The backend must tolerate that nesting - see
    /// <see cref="IDialogService"/> for what it requires.
    /// </summary>
    void ShowDialog();

    /// <summary>Brings the window to the front and gives it focus.</summary>
    void Activate();

    /// <summary>
    /// Requests a close. The backend reports it through <see cref="AddCloseRequestedHandler"/>
    /// rather than destroying the window, so the model can raise its cancellable closing event
    /// first.
    /// </summary>
    void Close();

    /// <summary>
    /// Applies dark or light system chrome: the caption on Windows, the title bar on macOS. A
    /// backend without system chrome ignores it.
    /// </summary>
    void SetTitleBarAppearance(bool dark);

    /// <summary>Adds a handler that runs once the native window is visible.</summary>
    IDisposable AddShownHandler(Action<object> handler);

    /// <summary>Removes a handler that <see cref="AddShownHandler"/> added.</summary>
    void RemoveShownHandler(Action<object> handler);

    /// <summary>Adds a handler that runs when the user asks to close the window, including from the title bar's close button.</summary>
    IDisposable AddCloseRequestedHandler(Action<object> handler);

    /// <summary>Removes a handler that <see cref="AddCloseRequestedHandler"/> added.</summary>
    void RemoveCloseRequestedHandler(Action<object> handler);

    /// <summary>Adds a handler that runs after the native window has been destroyed.</summary>
    IDisposable AddClosedHandler(Action<object> handler);

    /// <summary>Removes a handler that <see cref="AddClosedHandler"/> added.</summary>
    void RemoveClosedHandler(Action<object> handler);

    /// <summary>Adds a handler that runs when the window becomes the active window.</summary>
    IDisposable AddActivatedHandler(Action<object> handler);

    /// <summary>Removes a handler that <see cref="AddActivatedHandler"/> added.</summary>
    void RemoveActivatedHandler(Action<object> handler);

    /// <summary>Adds a handler that runs when the window stops being the active window.</summary>
    IDisposable AddDeactivatedHandler(Action<object> handler);

    /// <summary>Removes a handler that <see cref="AddDeactivatedHandler"/> added.</summary>
    void RemoveDeactivatedHandler(Action<object> handler);

    /// <summary>Adds a handler that runs when the client area changes size, including as a result of a DPI change.</summary>
    IDisposable AddClientSizeChangedHandler(Action<object> handler);

    /// <summary>Removes a handler that <see cref="AddClientSizeChangedHandler"/> added.</summary>
    void RemoveClientSizeChangedHandler(Action<object> handler);

    /// <summary>Adds a handler that runs when the window's screen position changes.</summary>
    /// <remarks>
    /// <para>
    /// Windows raises it from the native move message and macOS from the window's did-move
    /// notification. The headless backend raises it when <see cref="Location"/> changes, so a test
    /// can drive the same handler without a display. Read <see cref="Location"/> in the handler for
    /// the new position rather than reconstructing it from the event.
    /// </para>
    /// <para>
    /// GTK4 has no supported surface-position notification: GTK 4 does not expose a move signal,
    /// and Wayland does not expose a surface position at all. The handler therefore never fires on
    /// GTK4, on X11 or on Wayland, and a caller must not infer a position from <see cref="Location"/>
    /// assignments it made itself.
    /// </para>
    /// </remarks>
    IDisposable AddLocationChangedHandler(Action<object> handler);

    /// <summary>Removes a handler that <see cref="AddLocationChangedHandler"/> added.</summary>
    void RemoveLocationChangedHandler(Action<object> handler);

    /// <summary>Adds a handler that runs when the window moves to a display with a different scale factor.</summary>
    IDisposable AddScaleChangedHandler(Action<object> handler);

    /// <summary>Removes a handler that <see cref="AddScaleChangedHandler"/> added.</summary>
    void RemoveScaleChangedHandler(Action<object> handler);

    /// <summary>Adds a handler that runs when <see cref="State"/> changes.</summary>
    IDisposable AddStateChangedHandler(Action<object> handler);

    /// <summary>Removes a handler that <see cref="AddStateChangedHandler"/> added.</summary>
    void RemoveStateChangedHandler(Action<object> handler);

    /// <summary>
    /// Runs the backend's own typed window hooks for <paramref name="phase"/>.
    /// </summary>
    /// <param name="phase">The phase the window has just entered.</param>
    /// <param name="window">The window it belongs to.</param>
    /// <remarks>
    /// <para>
    /// The model calls this once per phase, after the portable <see cref="IWindowHook"/>s in
    /// an ascending phase and before them in a descending one, so a typed hook always tears down
    /// before the portable hook that set it up. The backend resolves its own
    /// <c>I&lt;Platform&gt;WindowHook</c> services from <paramref name="window"/> and runs them
    /// in registration order, reversed for a descending phase.
    /// </para>
    /// <para>
    /// An empty body is the correct implementation for a backend with no typed hooks; see
    /// <see cref="IApplicationBackend.RunApplicationHooks"/> for why the member exists anyway.
    /// </para>
    /// <para>
    /// <b>This member outlives <see cref="IDisposable.Dispose"/>.</b>
    /// <see cref="WindowPhase.Disposed"/> is raised after the model has disposed the backend, so
    /// an implementation must touch nothing native and must not assume the window still exists.
    /// </para>
    /// </remarks>
    void RunWindowHooks(WindowPhase phase, Window window);
}
