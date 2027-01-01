using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Kolvir.Backend.Win32;

/// <summary>
/// One Win32 window, built directly on <c>user32</c> so nothing here needs Windows Forms or
/// System.Drawing and the whole backend stays trimmable and NativeAOT friendly.
/// </summary>
/// <remarks>
/// <para>
/// The window owns an <see cref="UiHost"/>, rasterizes the control tree into a Skia surface
/// backed by a GDI DIB section, and forwards pointer, key and text input straight into the host.
/// The model never sees input; it only sees the events raised here.
/// </para>
/// <para>
/// The native window is created lazily, on the first <see cref="Show"/> or
/// <see cref="ShowDialog"/>: <see cref="Window"/> constructs the backend before the caller
/// has had a chance to set <c>Title</c>, <c>ClientSize</c> or <c>Resizable</c>, so there is nothing
/// worth creating a window for yet.
/// </para>
/// <para>
/// Each window registers its own window class, because Win32 keeps the class name process-global
/// and a per-window class is the only way to give two windows different icons or styles.
/// </para>
/// </remarks>
public sealed class Win32WindowBackend : IWindowBackend
{
    private Action<object>? _shown;
    private Action<object>? _closeRequested;
    private Action<object>? _closed;
    private Action<object>? _activated;
    private Action<object>? _deactivated;
    private Action<object>? _clientSizeChanged;
    private Action<object>? _locationChanged;
    private Action<object>? _scaleChanged;
    private Action<object>? _stateChanged;
    private Action? _nativeWindowRecreated;
    private static int _nextClassId;

    private readonly UiHost _host = new();
    private readonly Win32ApplicationBackend _application;
    private readonly NativeMethods.WndProc _wndProc;
    private readonly Dictionary<Cursor, IntPtr> _cursors = new();
    private readonly string _className;

    private IntPtr _hwnd;
    private IntPtr _moduleHandle;
    private bool _classRegistered;
    private bool _disposed;

    /// <summary>Whether <see cref="ShowDialog"/> disabled the owner, so closing has to undo it.</summary>
    private bool _ownerDisabledForModal;
    private List<NativeTeardownRegistration>? _nativeTeardowns;

    /// <summary>Everything that asked to see this window's messages, empty unless a feature attached one.</summary>
    private readonly Win32MessageFilters _messageFilters = new();

    /// <summary>
    /// Where the window procedure reads the input method's composition from. Internal, and defaulted to
    /// the real Imm32 reader, so no application can substitute one and the shipped path cannot be a
    /// fake; see <see cref="IWin32ImeComposition"/> for why the seam exists at all.
    /// </summary>
    internal IWin32ImeComposition ImeComposition { get; set; } = Win32ImeComposition.Instance;

    /// <summary>True while the focused control is holding uncommitted text from the input method.</summary>
    private bool _composing;

    /// <summary>
    /// The host that accepted the live composition. It is not always this window's host: a popup never
    /// takes the activation, so the composition is offered to the popup's own tree and the answer has
    /// to keep going there even if the focus moves before the composition ends.
    /// </summary>
    private UiHost? _composingHost;

    /// <summary>
    /// True while a refusal is being sent to the input method, so a start message provoked by the
    /// cancel itself cannot recurse.
    /// </summary>
    private bool _refusingComposition;

    /// <summary>
    /// The characters a commit has already inserted, which the input method's own WM_CHAR copies must
    /// not insert again. Emptied as each one arrives.
    /// </summary>
    private string _pendingCommitText = string.Empty;

    /// <summary>
    /// The high half of a character past the BMP, held until the WM_CHAR that carries its partner
    /// arrives, because one character cannot be handed over as half a pair.
    /// </summary>
    private char? _pendingHighSurrogate;

    /// <summary>True while this window holds the thread's keyboard focus, which is when a caret exists.</summary>
    private bool _hasKeyboardFocus;

    /// <summary>The window the thread's system caret was created for, or zero when there is none.</summary>
    private IntPtr _caretWindow;

    /// <summary>Where the system caret was last put, so a message that changed nothing costs no call.</summary>
    private int _caretX = int.MinValue;
    private int _caretY = int.MinValue;

    /// <summary>True once a diagnostic run has shown the system caret.</summary>
    private bool _caretShown;

    /// <summary>The model's window, kept so a native window replacement can re-run its hooks.</summary>
    private Window? _modelWindow;

    private string _title = string.Empty;
    private SKSize _clientSize = new(800f, 600f);
    private SKSize _minimumClientSize;
    private SKSize _maximumClientSize;
    private SKPoint? _location;
    private SKPoint? _reportedLocation;
    private bool _locationEventsEnabled;
    private bool _resizable = true;
    private bool _topMost;
    private IWindowBackend? _owner;
    private WindowState _state = WindowState.Normal;
    private MenuBar? _menuBar;
    private readonly bool _useMenus;

    /// <summary>
    /// True when this window may draw through a GPU tier. Mutable because a switch can turn it on or off
    /// while the window runs; the window's drawing surface is rebuilt either way.
    /// </summary>
    private bool _useHardwareAcceleration;

    /// <summary>
    /// The acceleration the application's user chose, or null when the backend picks for itself. Mutable
    /// for the same reason: <see cref="TrySwitchAcceleration"/> replaces it and rebuilds the surface.
    /// </summary>
    private Win32GfxChoice? _selectedAcceleration;

    private Icon? _icon;
    private IntPtr _bigIcon;
    private IntPtr _smallIcon;

    private float _scale = 1f;

    private WindowChrome _chrome = WindowChrome.System;

    /// <summary>The colour asked for the caption strip and the frame line, null meaning DWM's own.</summary>
    private SKColor? _captionColor;
    private SKColor? _borderColor;

    /// <summary>Frame insets measured from the client rect <c>DefWindowProc</c> computed, in device
    /// pixels. Left and right are the same number; the bottom is <see cref="_frameHeight"/>.</summary>
    private int _frameWidth;
    private int _frameHeight;

    /// <summary>The resize band reported by the hit test, zeroed while maximized because the screen
    /// edges are not resizable.</summary>
    private int _hitBandWidth;
    private int _hitBandHeight;
    private Action<object>? _chromeMetricsChanged;

    /// <summary>The snapshot for a decorated window: the platform owns nothing the seam reports.</summary>
    private static readonly WindowChromeMetrics SystemMetrics = new();

    /// <summary>Whether a pointer press is still being dispatched to the application, and where it
    /// landed in client coordinates - the move loop wants the same point in screen coordinates, which
    /// is converted when the drag starts.</summary>
    private bool _pressActive;

    /// <summary>The button the active press is holding, so a window swap can end it.</summary>
    private MouseButtons _pressButton;
    private int _pressClientX;
    private int _pressClientY;

    private CaptionButtons _captionButtons = CaptionButtons.None;

    /// <summary>Which emulated caption button the pointer is over, and which one is held down.</summary>
    private int _hotCaption = -1;
    private int _pressedCaption = -1;
    private bool _overCaption;
    private IntPtr _memoryDc;
    private IntPtr _dib;
    private IntPtr _dibBits;
    private IntPtr _previousBitmap;
    private int _bufferWidth;
    private int _bufferHeight;
    private SKSurface? _skia;
    private int _bufferGeneration;
    private int _paintedGeneration;

    private IWin32GpuSurface? _gpu;
    private HdrPreference _hdrPreference = KolvirHdrFeature.IsEnabled ? Win32HdrStartup.Preference : HdrPreference.SdrOnly;

    /// <summary>
    /// Set while <see cref="OnPaint"/> is on the stack, so an on-demand purge cannot run in the middle
    /// of a frame: the paint owns the context and the tier's surfaces until it returns.
    /// </summary>
    private bool _painting;

    /// <summary>
    /// When a pending frame is due to be painted synchronously, because a stream of input messages
    /// would otherwise keep the message loop from ever handing back <c>WM_PAINT</c>.
    /// </summary>
    private readonly Win32PaintPacing _paintPacing;

    /// <summary>The working surface the tier that exists was built with, for the toggle instrument.</summary>
    private string? _preferenceSurface;

    /// <summary>What the last preference change did, or null when none was asked for.</summary>
    private string? _hdrPreferenceNote;
    private bool _gpuUnavailable;

    /// <summary>
    /// The monitor the present ladder was last run for, so a move within one display costs nothing and
    /// a move to another one is noticed even when both displays have the same rectangle.
    /// </summary>
    private readonly Win32PresentMoveGate _presentMoves = new();



    /// <summary>Timer id for the posted present renegotiation, distinct from the IME heartbeat.</summary>
    private const nuint PresentRenegotiateTimerId = 0x4B57;


    /// <summary>
    /// How long a resize waits for the edge to stop moving before rebuilding, in milliseconds.
    /// </summary>
    /// <remarks>
    /// The frames in between are the last one presented, stretched by DXGI to the new client area -
    /// which is what every toolkit does while an edge is being dragged. A rebuild per size message is
    /// a reallocation and a full-retained-surface rebuild per pixel of drag, which is the cost the
    /// reader reported on hardware.
    /// </remarks>

    /// <summary>
    /// How long the move path waits before renegotiating. A drag emits moves faster than this, so the
    /// timer is always reset before it fires and the work happens once, after the pointer stops.
    /// </summary>
    private const uint PresentRenegotiateDelayMilliseconds = 120;

    private string _gfxReason = "cpu (not started)";

    // The brush the window erases to before a frame exists, kept across paints because a resize is
    // a bad time to be creating GDI objects; deleted with the window.
    private IntPtr _eraseBrush;
    private uint _eraseBrushColor;

    private bool _trackingLeave;
    private long _lastClickTime;
    private int _clickCount;
    private int _lastClickX;
    private int _lastClickY;

    internal Win32WindowBackend(Win32ApplicationBackend application, Window window)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(window);

        _application = application;

        // The delegate must stay rooted for as long as the window class points at it.
        _wndProc = WindowProc;

        // One class per window: the name has to be unique process-wide, and UnregisterClassW in
        // Dispose would otherwise pull the class out from under a sibling window.
        _className = "Kolvir.Window." + Interlocked.Increment(ref _nextClassId).ToString(CultureInfo.InvariantCulture);

        _host.AddInvalidatedHandler(_ => InvalidatePending());
        _host.AddCursorChangedHandler(_ => ApplyCursor());
        Theme.AddChangedHandler(OnThemeChanged);

        // The window keeps a drawing buffer between frames and copies it to the screen with
        // BitBlt, so only the part that changed has to be painted and copied.
        _host.PartialUpdates = true;

        // Resolved once, when the window is created: the application's presentation choice does not
        // change while a window is open, and the presenters are installed from it.
        _useMenus = !(application.Application?.Options.MenuPresentation ?? MenuPresentation.Auto)
            .UsesNativeMenus();

        // Read once, the way the menu choice is: the option is a window-creation decision, and the
        // surface cannot switch between GL and the DIB after the window has allocated one.
        _useHardwareAcceleration = application.Application?.Options.GfxHardwareAcceleration ?? false;

        // A saved choice replaces the order the backend would have picked for itself, and carries its
        // own answer to "accelerate at all": asking for a GPU family is asking for acceleration, and
        // asking for the CPU path is the same request as turning the option off. What the service holds
        // wins over the option because a switch made while an earlier window was open has to carry over
        // to the next one; with nothing switched the service has nothing to say and the option decides,
        // just as it did before a switch existed.
        _selectedAcceleration = Win32GfxOptions.FromSelected(
            application.Acceleration.Requested ?? application.Application?.Options.GfxAcceleration);

        if (_selectedAcceleration is { } selected)
        {
            _useHardwareAcceleration = !selected.CpuOnly;
        }

        if (!_useHardwareAcceleration)
        {
            _gpuUnavailable = true;
            _gfxReason = _selectedAcceleration is { CpuOnly: true } ? "cpu (chosen)" : "cpu (disabled)";
        }

        _paintPacing = new Win32PaintPacing(System.Diagnostics.Stopwatch.GetTimestamp(), System.Diagnostics.Stopwatch.Frequency);
    }

    /// <inheritdoc />
    public UiHost Host => _host;

    /// <summary>
    /// What this window is presenting with, for a one-line diagnostic: <c>vulkan: &lt;device&gt;</c>
    /// or <c>gl</c> when an accelerated surface came up, or <c>cpu (...)</c> naming why none did. It
    /// is decided when the native window allocates its drawing surface, so it is meaningful from
    /// <c>Shown</c> onwards.
    /// </summary>
    public string GraphicsPath => _gfxReason;

    /// <summary>
    /// The adapter name of the live tier - the Vulkan device, or the GL vendor and device - or null
    /// on the DIB path. Diagnostic only, and the same lifetime rule as the path.
    /// </summary>
    public string? GraphicsRenderer => _gpu?.Renderer;

    /// <inheritdoc />
    public float ScaleFactor => _scale;

    /// <inheritdoc />
    public Screen? Screen => _hwnd == IntPtr.Zero
        ? _application.PrimaryScreen
        : Win32ApplicationBackend.ScreenForWindow(_hwnd);

    /// <inheritdoc />
    /// <remarks>
    /// The values are re-read on every access, because the figures belong to the output the window is
    /// on and move when it is dragged to another one. The query walks every adapter and output, so it
    /// is also the answer for a machine where the device's own adapter enumerates no outputs.
    /// </remarks>
    public DisplayCapabilities DisplayCapabilities =>
        Win32DisplayCapabilities.Query(_hwnd, _gpu?.PresentChain ?? IntPtr.Zero);

    /// <summary>
    /// What the present path is doing, from the tier that is presenting.
    /// </summary>
    /// <remarks>
    /// A cached snapshot the tier refreshes when its state changes, so reading it costs nothing and a
    /// page can hold it up against what is on screen. A tier that does not describe its present path -
    /// OpenGL, Vulkan - reports unknown, and so does a window on the CPU path.
    /// </remarks>
    public PresentState PresentState => (_gpu as Win32D3D12Surface)?.PresentState ?? PresentState.Unknown;

    /// <summary>
    /// Which present path the application asked for.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Setting it rebuilds the window when the working surface would change, and only then. The working
    /// surface is decided when the window is created - it is a surface, not a chain - so turning the
    /// preference on or off is the same kind of change as switching the graphics tier, which is why it
    /// goes through the same rebuild (<see cref="RecreateWindow"/>): the gesture is ended, everything
    /// bound to the old handle lets go while the handle still exists, the new window is built hidden,
    /// gets its first frame and is then shown.
    /// </para>
    /// <para>
    /// <b>Only an explicit change does this.</b> A monitor move, a display change and a DPI change re-run
    /// the ladder for the present rung and never rebuild the window, because dragging a window between
    /// panels must not recreate it.
    /// </para>
    /// <para>
    /// <b>Auto with nothing to present costs nothing.</b> If the display has no HDR path, the surface
    /// would not change, so no rebuild happens and only the rung gate moves.
    /// </para>
    /// <para>
    /// <b>A rebuild that fails leaves the old window drawing.</b> The preference is then not adopted,
    /// which <see cref="HdrPreferenceNote"/> reports rather than leaving the caller to infer it from a
    /// value that never took.
    /// </para>
    /// </remarks>
    public HdrPreference HdrPreference
    {
        get => _hdrPreference;
        set
        {
            if (value == _hdrPreference)
            {
                HdrPreferenceNote = "The preference is already in force.";
                return;
            }

            HdrPreference before = _hdrPreference;
            string? surfaceBefore = _preferenceSurface;

            bool adopted = TrySwitchHdrPreference(value, out string note);
            HdrPreferenceNote = note;
            _hdrPreferenceNote = note;

            Win32PresentObservers.Current?.Preference(before, value, adopted, surfaceBefore, _preferenceSurface, _hdrPreferenceNote);
        }
    }

    /// <summary>
    /// What the last preference change did, in one sentence, or null when nothing has been asked for.
    /// </summary>
    /// <remarks>
    /// Set whether the change succeeded or not, so a page can show the sequence - the preference, what
    /// happened to it, and the rung that was finally adopted - instead of presenting an intent as though
    /// it had been adopted.
    /// </remarks>
    public string? HdrPreferenceNote { get; private set; }

    /// <summary>Changes the preference, rebuilding the window only when the working surface differs.</summary>
    /// <param name="preference">What the application now wants.</param>
    /// <param name="reason">One sentence saying what happened.</param>
    /// <returns>True when the preference is in force afterwards.</returns>
    internal bool TrySwitchHdrPreference(HdrPreference preference, out string reason)
    {
        if (!KolvirHdrFeature.IsEnabled)
        {
            // The preference is a runtime question about code that is not in this image. Saying so is
            // better than recording a value nothing reads and reporting that it took.
            reason = "This application was not built with the automatic present path (Kolvir.Hdr is off), so its windows present in SDR.";
            return false;
        }

        bool displayHasHdrPath = DisplayHasHdrPath();
        bool wantsFloat = DisplayPath.WorkingSurface(preference, backendCanPresentHdr: true, displayHasHdrPath) == WorkingColorSpace.Extended;
        bool rebuilds = DisplayPath.NeedsSurfaceRebuild(_hdrPreference, preference, displayHasHdrPath);
        bool hasFloat = DisplayPath.WorkingSurface(_hdrPreference, backendCanPresentHdr: true, displayHasHdrPath) == WorkingColorSpace.Extended;

        if (!rebuilds && wantsFloat == hasFloat)
        {
            // The surface does not change, so nothing is rebuilt: the preference is recorded, the gate
            // moves and the rung is negotiated again on the chain that already works.
            _hdrPreference = preference;
            ApplyPreferenceToChain(preference);

            reason = wantsFloat
                ? "Automatic: the working surface was already the half-float one."
                : "SDR only: the working surface was already the SDR one.";

            return true;
        }

        if (!rebuilds)
        {
            // Nothing to present a float surface with: the memory would buy nothing.
            _hdrPreference = preference;
            ApplyPreferenceToChain(preference);

            reason = "Automatic, but this display reports no HDR path: the SDR surface stays and nothing was rebuilt.";
            return true;
        }

        if (_hwnd == IntPtr.Zero)
        {
            // No window yet: the surface is built from the field when there is one.
            _hdrPreference = preference;
            reason = "Recorded; the window has not been created yet.";
            return true;
        }

        if (!OnOwningThread())
        {
            reason = "The working surface can only be changed from the thread that owns the window.";
            return false;
        }

        int width = _bufferWidth;
        int height = _bufferHeight;

        if (width <= 0 || height <= 0)
        {
            _hdrPreference = preference;
            reason = "Recorded; nothing has been sized yet, so the first paint builds the new surface.";
            return true;
        }

        // No window is thrown away. Direct3D 12 stays the tier either side of this, so the only thing that
        // has to change is what the window draws with: the chain is reallocated in the rung's format on
        // the same handle, and the retained buffer is rebuilt in the space the preference resolves to.
        // Rebuilding the window instead is what left a window that could no longer be resized.
        if (_gpu is not Win32D3D12Surface tier)
        {
            _hdrPreference = preference;
            ApplyPreferenceToChain(preference);

            reason = wantsFloat
                ? "Automatic: recorded, but this tier cannot present above white."
                : "SDR only: recorded.";

            return true;
        }

        if (!tier.ApplyPreference(preference))
        {
            // The old surface is still what the window draws with, and the preference keeps the value it
            // had: the note says so rather than showing an intent that did not take.
            reason = "The chain would not take the new present path, so the preference was not adopted.";
            return false;
        }

        _hdrPreference = preference;
        _preferenceSurface = tier.WorkingSurfaceName;

        // The surface under the paint is not the one that was there, so the next frame is a full one
        // regardless of what the damage tracking believes: nothing from the old surface can be
        // carried over, and a partial paint would carry memory instead.
        _bufferGeneration++;

        UpdateHostSize();
        Invalidate();
        NativeMethods.UpdateWindow(_hwnd);
        ApplyPreferenceToChain(preference);

        reason = wantsFloat
            ? $"Automatic: the window now draws into {tier.WorkingSurfaceName} and presents through {tier.PresentState.Rung}."
            : $"SDR only: the window now draws into {tier.WorkingSurfaceName} and presents through {tier.PresentState.Rung}.";

        return true;
    }

    /// <summary>Points the present path's gate at <paramref name="preference"/> and negotiates again.</summary>
    /// <param name="preference">What the application now wants.</param>
    /// <remarks>
    /// Never touches the chain here: the negotiation is posted and the rung is adopted between frames.
    /// </remarks>
    private void ApplyPreferenceToChain(HdrPreference preference)
    {
        if (_gpu is Win32D3D12Surface tier)
        {
            tier.HdrPreference = preference;
        }

        if (_gpu is null)
        {
            return;
        }

        RenegotiateForDisplay(
            always: true,
            what: preference == HdrPreference.SdrOnly ? "SDR present path requested" : "automatic present path requested",
            reason: "the application changed its preference");
    }

    /// <summary>True unless the output the window is on positively reports a path no HDR rung can use.</summary>
    /// <remarks>
    /// <para>
    /// The same first gate the ladder applies, so a display that would drop rungs 1 and 2 for
    /// <see cref="PresentRefusal.PathNotHdr"/> is also a display worth not rebuilding for.
    /// </para>
    /// <para>
    /// <b>Unknown counts as yes.</b> An output that could not be described is not an output that said
    /// no, and treating the two the same is how a preference silently stops working: the rebuild is
    /// skipped for a display that never answered, the surface stays SDR, and asking for the automatic
    /// path a second time skips it again. Whether the rung exists is the ladder's question, asked with a
    /// chain; this only decides whether to build the surface that could present one.
    /// </para>
    /// </remarks>
    private bool DisplayHasHdrPath() =>
        KolvirHdrFeature.IsEnabled
        && (Win32D3D12Surface.ForceExtendedSurface
            || DisplayPath.MayPresentHdr(DisplayCapabilities.Color.IsKnown, DisplayCapabilities.Color.ColorSpace));

    /// <inheritdoc />
    public string Title
    {
        get => _title;
        set
        {
            _title = value ?? string.Empty;

            if (_hwnd != IntPtr.Zero)
            {
                NativeMethods.SetWindowTextW(_hwnd, _title);
            }
        }
    }

    /// <inheritdoc />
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

            if (_hwnd == IntPtr.Zero)
            {
                return;
            }

            var outer = OuterSizeFor(value.Width, value.Height);
            NativeMethods.SetWindowPos(
                _hwnd,
                IntPtr.Zero,
                0,
                0,
                outer.Width,
                outer.Height,
                NativeMethods.SwpNoMove | NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);
        }
    }

    /// <inheritdoc />
    public SKSize MinimumClientSize
    {
        get => _minimumClientSize;
        set
        {
            _minimumClientSize = value;

            // Win32 asks for the limit on every drag, so nothing has to be pushed to the window.
        }
    }

    /// <inheritdoc />
    public SKSize MaximumClientSize
    {
        get => _maximumClientSize;
        set
        {
            _maximumClientSize = value;
        }
    }

    /// <inheritdoc />
    public SKPoint Location
    {
        get
        {
            if (_hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(_hwnd, out var rect))
            {
                return new SKPoint(rect.Left / _scale, rect.Top / _scale);
            }

            return _location ?? SKPoint.Empty;
        }
        set
        {
            _location = value;

            if (_hwnd == IntPtr.Zero)
            {
                return;
            }

            NativeMethods.SetWindowPos(
                _hwnd,
                IntPtr.Zero,
                (int)MathF.Round(value.X * _scale),
                (int)MathF.Round(value.Y * _scale),
                0,
                0,
                NativeMethods.SwpNoSize | NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);
        }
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
            ApplyResizable();
        }
    }

    /// <inheritdoc />
    public bool TopMost
    {
        get => _topMost;
        set
        {
            if (_topMost == value)
            {
                return;
            }

            _topMost = value;

            if (_hwnd == IntPtr.Zero)
            {
                return;
            }

            ApplyTopMost();
        }
    }

    /// <summary>
    /// The window's display state. <see cref="WindowState.FullScreen"/> maps to a maximized
    /// window for now; true borderless full screen needs a style save/restore that is not worth
    /// carrying until a control asks for it.
    /// </summary>
    public WindowState State
    {
        get => _hwnd == IntPtr.Zero ? _state : CurrentState();
        set
        {
            _state = value;

            if (_hwnd == IntPtr.Zero)
            {
                return;
            }

            var show = value switch
            {
                WindowState.Minimized => NativeMethods.SwMinimize,
                WindowState.Maximized or WindowState.FullScreen => NativeMethods.SwMaximize,
                _ => NativeMethods.SwRestore,
            };

            NativeMethods.ShowWindow(_hwnd, show);
        }
    }

    /// <summary>
    /// The window's menu bar, or null for none. When the application uses the library's own menus
    /// the bar is drawn inside the window, above the control tree; with native menus it is left to
    /// the platform, which on Windows draws no bar at all.
    /// </summary>
    public MenuBar? MenuBar
    {
        get => _menuBar;
        set
        {
            _menuBar = value;
            UpdateMenuBarView();
        }
    }

    /// <summary>The native window handle, or <see cref="IntPtr.Zero"/> before the window is shown.</summary>
    public IntPtr Handle => _hwnd;

    /// <summary>True while an application press is in flight on this window.</summary>
    internal bool HasActivePress => !_disposed && _hwnd != IntPtr.Zero && _pressActive;

    /// <summary>True once this backend has been disposed or its native window is gone.</summary>
    internal bool IsNativeWindowGone => _disposed || _hwnd == IntPtr.Zero;

    /// <summary>
    /// Validates and hands an active press over to an outbound platform drag. The capture is
    /// released and the host is told its gesture ended, mirroring the system move/resize handoff.
    /// </summary>
    internal bool TryPrepareNativeDragStart()
    {
        if (!HasActivePress || !NativeMethods.IsWindowVisible(_hwnd))
        {
            return false;
        }

        var virtualKey = _pressButton switch
        {
            MouseButtons.Left => 0x01,
            MouseButtons.Right => 0x02,
            MouseButtons.Middle => 0x04,
            _ => 0,
        };

        if (virtualKey == 0 || (NativeMethods.GetKeyState(virtualKey) & 0x8000) == 0)
        {
            return false;
        }

        _pressActive = false;
        _pressButton = MouseButtons.None;
        _host.ProcessCaptureLost();
        NativeMethods.ReleaseCapture();
        return true;
    }

    /// <summary>
    /// How much of the window the platform draws. Switching it live re-runs the frame calculation,
    /// which is what grows the client over the caption or hands it back.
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

            if (_hwnd != IntPtr.Zero && !_disposed)
            {
                ApplyChrome();
            }
        }
    }

    /// <summary>
    /// Borderless chrome, emulated caption buttons and the two DWM window colours are all implemented
    /// here; the colours need Windows 11, so they are reported honestly rather than assumed.
    /// </summary>
    public ChromeCapabilities ChromeCapabilities => new()
    {
        Borderless = true,
        CaptionButtons = true,
        WindowColors = NativeMethods.SupportsWindowColors(Environment.OSVersion.Version.Build),
    };

    /// <summary>
    /// The colour DWM paints the caption strip in. A borderless window's client covers that strip, so
    /// this is the only way to stop the restored frame from flashing it during a restore animation.
    /// </summary>
    /// <remarks>
    /// Null hands the strip back to DWM, which is what a decorated window wants. The colour has no
    /// alpha: <c>COLORREF</c> carries three channels and DWM composes the strip itself.
    /// </remarks>
    public SKColor? CaptionColor
    {
        get => _captionColor;
        set
        {
            EnsureWindowColorsSupported();
            if (_captionColor == value)
            {
                return;
            }

            _captionColor = value;
            ApplyWindowColors();
        }
    }

    /// <summary>
    /// The colour of the one-pixel line DWM draws around the window, on every edge including the top
    /// one the client covers.
    /// </summary>
    /// <remarks>
    /// Null hands the line back to DWM. <c>DWMWA_COLOR_NONE</c> exists as well and is not exposed:
    /// removing the line changes what the window looks like on screen, which is the application's
    /// decision to draw rather than an attribute to set by accident.
    /// </remarks>
    public SKColor? BorderColor
    {
        get => _borderColor;
        set
        {
            EnsureWindowColorsSupported();
            if (_borderColor == value)
            {
                return;
            }

            _borderColor = value;
            ApplyWindowColors();
        }
    }

    /// <summary>
    /// Whether the window shows caption buttons. Windows has none to offer in a borderless window, so
    /// asking for them makes this backend draw and hit test its own.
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
            _hotCaption = -1;
            _pressedCaption = -1;

            if (_hwnd != IntPtr.Zero && !_disposed)
            {
                InvalidateCaption();
                RaiseChromeMetricsChanged();
            }
        }
    }

    /// <summary>
    /// What the platform still owns in this window. Windows keeps its frame on three edges and hands
    /// the client the top edge, so the painted inset and the claimed band are different numbers.
    /// </summary>
    public WindowChromeMetrics ChromeMetrics
    {
        get
        {
            var metrics = ChromeMetricsFor(
                _chrome == WindowChrome.Borderless,
                _frameWidth,
                _frameHeight,
                _scale,
                _state == WindowState.Maximized);

            if (!ShowsCaptionButtons)
            {
                return metrics;
            }

            var (strip, buttons) = CaptionLayout();
            return metrics with
            {
                CaptionButtons = CaptionButtons.Platform,
                CaptionButtonStrip = strip,
                CaptionButtonBounds = buttons,
            };
        }
    }

    /// <summary>Whether this window draws caption buttons of its own, which needs both knobs set.</summary>
    private bool ShowsCaptionButtons =>
        _chrome == WindowChrome.Borderless && _captionButtons == CaptionButtons.Platform;

    /// <summary>The strip and buttons for the current client size and state.</summary>
    private (SKRect Strip, IReadOnlyList<CaptionButton> Buttons) CaptionLayout()
    {
        var width = 0f;
        if (_hwnd != IntPtr.Zero && NativeMethods.GetClientRect(_hwnd, out var client))
        {
            width = client.Right / _scale;
        }

        var dpi = (uint)MathF.Round(_scale * 96f);
        return Win32CaptionButtons.Layout(
            width,
            Win32CaptionButtons.Height(dpi, _scale),
            _state == WindowState.Maximized);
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

    /// <summary>
    /// Adds a filter that sees every message this window receives, before the window acts on it.
    /// </summary>
    /// <param name="filter">The filter to run.</param>
    /// <returns>A lease that removes the filter again when it is disposed.</returns>
    /// <remarks>
    /// <para>
    /// The seam exists for a feature package that needs a notification this backend does not model -
    /// the taskbar announcing that a window's button was re-created, say - rather than for an
    /// application that wants to take the window procedure over, so a filter that returns
    /// <c>true</c> stops the message reaching the window's own handling and has to mean it.
    /// </para>
    /// <para>
    /// Filters run in the order they were added, on the UI thread, and a message with no filter
    /// attached costs one length check. The type is part of the platform facility rather than of any
    /// one feature, which is what lets a feature package name it without the backend naming the
    /// feature.
    /// </para>
    /// </remarks>
    public IDisposable AddMessageFilter(Win32MessageFilter filter) => _messageFilters.Add(filter);

    /// <summary>Removes a filter added by <see cref="AddMessageFilter"/>.</summary>
    /// <param name="filter">The filter to remove. Removing one that is not attached does nothing.</param>
    public void RemoveMessageFilter(Win32MessageFilter filter) => _messageFilters.Remove(filter);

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
    private sealed class NativeTeardownRegistration(Win32WindowBackend owner, IDisposable teardown) : IDisposable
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

            if (_hwnd == IntPtr.Zero)
            {
                return;
            }

            // The owner is part of what the shell sees, so the frame is recomputed rather than just
            // the z-order adjusted: without it the taskbar keeps the old grouping.
            NativeMethods.SetWindowLongPtrW(_hwnd, NativeMethods.GwlpHwndParent, OwnerHandle);
            NativeMethods.SetWindowPos(
                _hwnd,
                IntPtr.Zero,
                0,
                0,
                0,
                0,
                NativeMethods.SwpNoMove |
                NativeMethods.SwpNoSize |
                NativeMethods.SwpNoZOrder |
                NativeMethods.SwpNoActivate |
                NativeMethods.SwpFrameChanged);
        }
    }

    /// <inheritdoc />
    public void Show()
    {
        if (!EnsureCreated())
        {
            return;
        }

        Present();
    }

    /// <inheritdoc />
    public void ShowDialog()
    {
        if (!EnsureCreated())
        {
            return;
        }

        if (OwnerHandle != IntPtr.Zero)
        {
            _ownerDisabledForModal = true;
            NativeMethods.EnableWindow(OwnerHandle, false);
        }

        try
        {
            Present();

            // The nested loop ends when this window is destroyed, which is the same signal
            // Window uses to decide whether the dialog ever reported a close.
            _application.RunNestedLoop(() => _hwnd != IntPtr.Zero);
        }
        finally
        {
            RestoreModalOwner();
        }
    }

    /// <summary>
    /// Gives the owner its activation back and re-enables it, which a modal window has to do
    /// before it is destroyed rather than after.
    /// </summary>
    /// <remarks>
    /// Destroying the foreground window makes Windows activate the next *eligible* one, and a
    /// disabled owner is not eligible: the foreground lands on some other application's window,
    /// which is raised over the owner until the `SetForegroundWindow` below runs.
    /// Measured on one close, the owner stayed inactive with a foreign window on top of it for
    /// 9-30 ms - the frame or two of flicker a user sees after a dialog's OK. Re-enabling first
    /// keeps the handover inside this application, so the owner is what appears. The flag is what
    /// makes this a modal concern only: an owned window that was never modal leaves a disabled
    /// owner alone.
    /// </remarks>
    private void RestoreModalOwner()
    {
        if (!_ownerDisabledForModal)
        {
            return;
        }

        _ownerDisabledForModal = false;

        var ownerHandle = OwnerHandle;
        if (ownerHandle == IntPtr.Zero)
        {
            return;
        }

        NativeMethods.EnableWindow(ownerHandle, true);
        NativeMethods.SetForegroundWindow(ownerHandle);
    }

    /// <inheritdoc />
    public void Activate()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        // A minimized window ignores SetForegroundWindow, so restore it first the way the taskbar
        // does; a second launch of the application must not leave the window it brought forward
        // still minimised.
        if (NativeMethods.IsIconic(_hwnd))
        {
            NativeMethods.ShowWindow(_hwnd, NativeMethods.SwRestore);
        }

        if (NativeMethods.SetForegroundWindow(_hwnd))
        {
            NativeMethods.SetFocus(_hwnd);
            return;
        }

        // Windows refuses a foreground change from a process that does not own the foreground.
        // Flashing the taskbar button is what is left, and it keeps the request visible.
        var flash = new NativeMethods.FLASHWINFO
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.FLASHWINFO>(),
            hwnd = _hwnd,
            dwFlags = NativeMethods.FlashwAll | NativeMethods.FlashwTimerNoForeground,
            uCount = uint.MaxValue,
        };

        NativeMethods.FlashWindowEx(ref flash);
    }

    /// <inheritdoc />
    public void Close()
    {
        if (!_disposed)
        {
            _closeRequested?.Invoke(this);
        }
    }

    /// <inheritdoc />
    public void SetTitleBarAppearance(bool dark) => NativeMethods.SetDarkTitleBar(_hwnd, dark);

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

    /// <summary>
    /// Adds a handler for the moment the native window has been replaced and the new handle is
    /// live.
    /// </summary>
    /// <param name="handler">The handler. It receives nothing; the new handle is <see cref="Handle"/>.</param>
    /// <returns>The token that removes it.</returns>
    /// <remarks>
    /// This is the internal half of <see cref="WindowPhase.NativeWindowRecreated"/>. It exists
    /// because a service that is not a hook still has to hear the phase - the frame request manager
    /// reads the handle every frame - and paying for a hook registration would make every window
    /// resolve the service whether it animates or not. It is raised before the window's hooks, with
    /// the replacement on screen, so anything bound to the old handle can let go.
    /// </remarks>
    internal IDisposable AddNativeWindowRecreatedHandler(Action handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _nativeWindowRecreated += handler;
        return new HandlerToken<Action>(RemoveNativeWindowRecreatedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddNativeWindowRecreatedHandler"/> added.</summary>
    internal void RemoveNativeWindowRecreatedHandler(Action handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _nativeWindowRecreated -= handler;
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

    /// <summary>
    /// Starts a window drag from the press being dispatched, and reports whether it did.
    /// </summary>
    /// <returns>True when the system's move loop was entered; false when no press was in flight.</returns>
    public bool TryBeginDrag()
    {
        if (!_pressActive || _hwnd == IntPtr.Zero)
        {
            return false;
        }

        BeginSystemDrag(NativeMethods.HtCaption);
        return true;
    }

    /// <summary>
    /// Starts a resize of <paramref name="edge"/> from the press being dispatched, and reports whether
    /// it did.
    /// </summary>
    /// <param name="edge">The edge or corner to resize by.</param>
    /// <returns>True when the system's resize loop was entered; false when no press was in flight or
    /// <paramref name="edge"/> named no edge.</returns>
    public bool TryBeginResize(ResizeEdge edge)
    {
        if (!_pressActive || _hwnd == IntPtr.Zero)
        {
            return false;
        }

        var hit = HitCodeFor(edge);
        if (hit == 0)
        {
            return false;
        }

        BeginSystemDrag(hit);
        return true;
    }

    /// <summary>
    /// Maps a seam edge onto Win32's hit-test code, or zero when nothing is named.
    /// </summary>
    /// <param name="edge">The edges to resize by; two adjacent ones name a corner.</param>
    /// <returns>The <c>HT*</c> code for that edge, or zero.</returns>
    internal static int HitCodeFor(ResizeEdge edge) => edge switch
    {
        ResizeEdge.Left => NativeMethods.HtLeft,
        ResizeEdge.Right => NativeMethods.HtRight,
        ResizeEdge.Top => NativeMethods.HtTop,
        ResizeEdge.Bottom => NativeMethods.HtBottom,
        ResizeEdge.Left | ResizeEdge.Top => NativeMethods.HtTopLeft,
        ResizeEdge.Right | ResizeEdge.Top => NativeMethods.HtTopRight,
        ResizeEdge.Left | ResizeEdge.Bottom => NativeMethods.HtBottomLeft,
        ResizeEdge.Right | ResizeEdge.Bottom => NativeMethods.HtBottomRight,
        _ => 0,
    };

    /// <summary>
    /// Hands the press to the system's own non-client move or resize loop - the one every title bar
    /// and every frame edge uses - so snapping, tiling, the global move cursor and the shell's
    /// animations come from the platform instead of being reimplemented here.
    /// </summary>
    /// <param name="hitCode">The <c>HT*</c> code that says whether this is a move or a resize.</param>
    /// <remarks>
    /// The application's capture has to be released first. The system loop takes the capture back as
    /// soon as the message is dispatched, and a capture still held by the application is what makes a
    /// drag report positions relative to the wrong window.
    /// </remarks>
    private void BeginSystemDrag(int hitCode)
    {
        _pressActive = false;

        // The move loop consumes the button-up this window would have ended the press with, so the UI
        // is told the gesture is over while it still can be: a capture left standing would route
        // every later wheel turn to the control the drag started on, wherever the pointer really is.
        // This is the same state a release leaves, and it is not left to the WM_CAPTURECHANGED that
        // ReleaseCapture produces a moment later: the handoff is the one case we know is coming.
        _host.ProcessCaptureLost();

        NativeMethods.ReleaseCapture();

        // WM_LBUTTONDOWN reported the press in client coordinates; the non-client move loop takes a
        // screen point, so convert before handing it over.
        var point = new NativeMethods.POINT { X = _pressClientX, Y = _pressClientY };
        NativeMethods.ClientToScreen(_hwnd, ref point);

        NativeMethods.SendMessageW(
            _hwnd,
            NativeMethods.WmNcLButtonDown,
            new IntPtr(hitCode),
            new IntPtr((point.Y << 16) | (point.X & 0xFFFF)));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        Theme.RemoveChangedHandler(OnThemeChanged);

        // Whatever the window registered natively has to let go while the window still exists: the
        // platform keeps calling into a registered object for as long as the window is alive.
        ReleaseNativeTeardowns();

        // The context belongs to the window's device context, so it has to go before the window
        // that owns that DC is destroyed.
        ReleaseGpu();

        if (_hwnd != IntPtr.Zero)
        {
            // Before the window goes away, so the modal handover happens while this window is
            // still the foreground one; see RestoreModalOwner.
            RestoreModalOwner();
            ReleaseCaret();
            NativeMethods.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        ReleaseIcons();
        ReleaseBuffer();
        ReleaseEraseBrush();

        if (_classRegistered)
        {
            NativeMethods.UnregisterClassW(_className, _moduleHandle);
            _classRegistered = false;
        }

        // System cursors are shared, so the cached handles are dropped without being destroyed.
        _cursors.Clear();

        _application.RemoveWindow(this);
        _closed?.Invoke(this);
    }

    /// <summary>Forwards a key press to the tree; returns true when the UI consumed it.</summary>
    /// <param name="wParam">The virtual-key code the message carried.</param>
    /// <param name="isRepeat">
    /// True when the message was the platform repeating a held key, read from the message's
    /// <c>lParam</c> bit 30 by <see cref="Win32ApplicationBackend"/>.
    /// </param>
    internal bool TryHandleKeyDown(IntPtr wParam, bool isRepeat)
    {
        var key = MapKey((int)wParam);
        var modifiers = CurrentModifiers();
        var handled = key != Key.None && _host.ProcessKeyDown(key, modifiers, isRepeat);

        // The library consumed the key, so the input method never saw it and cannot know the composition
        // it was holding is over. Resetting it here is what the GTK view does with its input context.
        if (handled)
        {
            CancelImeComposition();
        }

        return handled;
    }

    /// <summary>Maps a logical client point to physical screen pixels, for native menus.</summary>
    internal NativeMethods.POINT LogicalToScreen(SKPoint point)
    {
        var screen = new NativeMethods.POINT
        {
            X = (int)MathF.Round(point.X * _scale),
            Y = (int)MathF.Round(point.Y * _scale),
        };

        NativeMethods.ClientToScreen(_hwnd, ref screen);
        return screen;
    }

    /// <summary>The native handle of the owning window, or <see cref="IntPtr.Zero"/> when there is none.</summary>
    private IntPtr OwnerHandle => (_owner as Win32WindowBackend)?._hwnd ?? IntPtr.Zero;

    private bool EnsureCreated()
    {
        if (_hwnd != IntPtr.Zero)
        {
            return true;
        }

        if (_disposed)
        {
            return false;
        }

        _moduleHandle = NativeMethods.GetModuleHandleW(null);

        var windowClass = new NativeMethods.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
            style = NativeMethods.CsHRedraw | NativeMethods.CsVRedraw | NativeMethods.CsDblClks,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = _moduleHandle,
            lpszClassName = _className,

            // Black, and this is the one paint the window does not own. A resize exposes a strip of
            // client area before the next frame is ready, and with no class brush Windows leaves
            // whatever was behind the window smeared there; with one, the strip is erased to black
            // and the frame paints over it. A stock brush needs no lifetime of its own here.
            hbrBackground = NativeMethods.GetStockObject(NativeMethods.BlackBrush),
        };

        var icon = NativeMethods.LoadIconW(IntPtr.Zero, new IntPtr(NativeMethods.IdiApplication));
        windowClass.hIcon = icon;
        windowClass.hIconSm = icon;

        if (NativeMethods.RegisterClassExW(ref windowClass) == 0)
        {
            return false;
        }

        _classRegistered = true;

        // Create the window first: its DPI can only be queried once it exists, and sizing against
        // the wrong scale would crop the logical layout on high-DPI displays.
        var provisional = OuterSizeFor(_clientSize.Width, _clientSize.Height);

        _hwnd = NativeMethods.CreateWindowExW(
            0,
            _className,
            _title,
            StyleFor(),
            0,
            0,
            Math.Max(provisional.Width, 1),
            Math.Max(provisional.Height, 1),
            OwnerHandle,
            IntPtr.Zero,
            _moduleHandle,
            IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            if (_classRegistered)
            {
                NativeMethods.UnregisterClassW(_className, _moduleHandle);
                _classRegistered = false;
            }

            return false;
        }

        _scale = ScaleOf(NativeMethods.GetDpiForWindow(_hwnd));
        PlaceInitially();
        ApplyResizable();
        ApplyIcon();

        // Allocate the drawing surface now rather than waiting for the first WM_SIZE/WM_PAINT. The
        // presentation path is a property of the window, and a caller that wants to report it - the
        // demo's gfx line, a diagnostic - should not have to wait for a message to arrive.
        if (NativeMethods.GetClientRect(_hwnd, out var client) && client.Right > 0 && client.Bottom > 0)
        {
            EnsureBuffer(client.Right, client.Bottom);
        }

        UpdateHostSize();

        // The trace proves it is running before anything interesting happens: the file existing says the
        // instrumented build started, that the variable reached this process, and where it wrote. A
        // trace that only writes when a message arrives cannot tell "never asked" from "logger off".
        Win32ImeLog.WriteStartup(_hwnd, _className);
        if (Win32ImeLog.Enabled)
        {
            // The heartbeat is what makes a run correlatable in wall-clock time, and its absence around
            // the instant Win+Period is pressed is positive evidence that nothing messaged this process.
            NativeMethods.SetTimer(_hwnd, Win32ImeLog.HeartbeatTimerId, Win32ImeLog.HeartbeatMilliseconds, IntPtr.Zero);
        }

        return true;
    }

    private void Present()
    {
        NativeMethods.SetDarkTitleBar(_hwnd, Theme.IsDarkMode);
        ApplyWindowColors();

        // The presenters need a live HWND, so they can only be installed once the window exists.
        ContextMenuPresenter.Current = _useMenus
            ? new MenuPresenter()
            : new Win32ContextMenuPresenter(_hwnd, LogicalToScreen);
        PopupService.Current = new Win32PopupService();

        UpdateMenuBarView();

        NativeMethods.ShowWindow(_hwnd, NativeMethods.SwShow);

        // The display is known now that there is a handle to ask about, and the first frame starts
        // the forced-paint interval from when the window is actually on screen.
        ConfigurePaintPacing();
        NativeMethods.UpdateWindow(_hwnd);

        // Windows ignores a z-order change on a hidden window, so topmost can only be applied once
        // the window is visible - which is why it is not done when the window is created.
        ApplyTopMost();

        // Everything up to here was the framework placing the window. From this point a move is a
        // move the application did not make, so the first one is worth reporting.
        _reportedLocation = Location;
        _locationEventsEnabled = true;

        _shown?.Invoke(this);
    }

    /// <summary>
    /// Puts the window's menu bar into the host, or takes it out, as the menu presentation requires.
    /// </summary>
    /// <remarks>
    /// Called when the bar is assigned and again when the window is presented, because the bar can
    /// arrive either side of the window being shown. An existing view is kept and re-pointed rather
    /// than replaced, so a bar that is filled in after it is assigned keeps its open-menu state.
    /// </remarks>
    private void UpdateMenuBarView()
    {
        if (!_useMenus || _menuBar is null)
        {
            _host.MenuBar = null;
            return;
        }

        if (_host.MenuBar is { } existing)
        {
            existing.MenuBar = _menuBar;
            return;
        }

        _host.MenuBar = new MenuBarView(_menuBar);
    }

    /// <summary>
    /// Puts the window in the topmost band, or takes it out of it. Only has an effect once the
    /// window is visible.
    /// </summary>
    /// <remarks>
    /// Leaving the band needs <c>HWND_NOTOPMOST</c>; <c>HWND_TOP</c> would only move the window to
    /// the top of the band it is already in, so turning <see cref="TopMost"/> off had no effect.
    /// </remarks>
    private void ApplyTopMost() =>
        NativeMethods.SetWindowPos(
            _hwnd,
            _topMost ? NativeMethods.HwndTopMost : NativeMethods.HwndNoTopMost,
            0,
            0,
            0,
            0,
            NativeMethods.SwpNoMove | NativeMethods.SwpNoSize | NativeMethods.SwpNoActivate);

    /// <summary>Puts the window on the primary display's working area, honouring an explicit location.</summary>
    private void PlaceInitially()
    {
        var outer = OuterSizeFor(_clientSize.Width, _clientSize.Height);

        int x;
        int y;

        if (_location is { } location)
        {
            x = (int)MathF.Round(location.X * _scale);
            y = (int)MathF.Round(location.Y * _scale);
        }
        else
        {
            var work = NativeMethods.GetPrimaryWorkArea();
            x = work.Left + Math.Max(((work.Right - work.Left) - outer.Width) / 2, 0);
            y = work.Top + Math.Max(((work.Bottom - work.Top) - outer.Height) / 2, 0);
        }

        NativeMethods.SetWindowPos(
            _hwnd,
            IntPtr.Zero,
            x,
            y,
            outer.Width,
            outer.Height,
            NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);
    }

    private void ApplyResizable()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        var style = (uint)(long)NativeMethods.GetWindowLongPtrW(_hwnd, NativeMethods.GwlStyle);
        const uint frame = NativeMethods.WsThickFrame | NativeMethods.WsMaximizeBox | NativeMethods.WsMinimizeBox;
        style = _resizable ? style | frame : style & ~frame;

        NativeMethods.SetWindowLongPtrW(_hwnd, NativeMethods.GwlStyle, new IntPtr(style));
        NativeMethods.SetWindowPos(
            _hwnd,
            IntPtr.Zero,
            0,
            0,
            0,
            0,
            NativeMethods.SwpNoMove | NativeMethods.SwpNoSize | NativeMethods.SwpNoZOrder |
            NativeMethods.SwpNoActivate | NativeMethods.SwpFrameChanged);
    }

    private uint StyleFor() => _resizable
        ? NativeMethods.WsOverlappedWindow
        : NativeMethods.WsOverlappedWindow & ~(NativeMethods.WsThickFrame | NativeMethods.WsMaximizeBox | NativeMethods.WsMinimizeBox);

    /// <summary>
    /// Rebuilds the window's two icon handles, each sized from the window's DPI, and hands them to
    /// the shell: the small one is the title bar, the big one the taskbar and Alt-Tab. A window
    /// with no icon of its own keeps the window class's generic application icon.
    /// </summary>
    private void ApplyIcon()
    {
        if (_hwnd == IntPtr.Zero || _disposed)
        {
            return;
        }

        var dpi = NativeMethods.GetDpiForWindow(_hwnd);
        var big = CreateIconHandle(NativeMethods.GetSystemMetricsForDpi(NativeMethods.SmCxIcon, dpi));
        var small = CreateIconHandle(NativeMethods.GetSystemMetricsForDpi(NativeMethods.SmCxSmIcon, dpi));

        if (big == IntPtr.Zero || small == IntPtr.Zero)
        {
            // A half-replaced pair is worse than none, so both handles are dropped and the class
            // icon stays in place.
            DestroyIconHandle(big);
            DestroyIconHandle(small);
            return;
        }

        var previousBig = _bigIcon;
        var previousSmall = _smallIcon;
        _bigIcon = big;
        _smallIcon = small;

        NativeMethods.SendMessageW(_hwnd, NativeMethods.WmSetIcon, new IntPtr(NativeMethods.IconBig), big);
        NativeMethods.SendMessageW(_hwnd, NativeMethods.WmSetIcon, new IntPtr(NativeMethods.IconSmall), small);

        // The shell has already switched to the new handles, so the old ones are free to go.
        DestroyIconHandle(previousBig);
        DestroyIconHandle(previousSmall);
    }

    private void ReleaseIcons()
    {
        DestroyIconHandle(_bigIcon);
        DestroyIconHandle(_smallIcon);
        _bigIcon = IntPtr.Zero;
        _smallIcon = IntPtr.Zero;
    }

    private static void DestroyIconHandle(IntPtr handle)
    {
        if (handle != IntPtr.Zero)
        {
            NativeMethods.DestroyIcon(handle);
        }
    }

    /// <summary>Builds an <c>HICON</c> at <paramref name="size"/> pixels square, or <see cref="IntPtr.Zero"/>.</summary>
    private IntPtr CreateIconHandle(int size)
    {
        if (size <= 0 || _icon?.GetBitmap(size) is not { } bitmap)
        {
            return IntPtr.Zero;
        }

        var info = new NativeMethods.BITMAPINFO
        {
            bmiHeader = new NativeMethods.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                biWidth = size,
                // Negative height makes the DIB top-down, which is the row order Skia uses.
                biHeight = -size,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = NativeMethods.BiRgb,
            },
        };

        var color = NativeMethods.CreateDIBSection(
            IntPtr.Zero,
            ref info,
            NativeMethods.DibRgbColors,
            out var bits,
            IntPtr.Zero,
            0);

        if (color == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        // Icon hands out tightly packed premultiplied BGRA. GDI blends an icon's colour bitmap
        // as straight alpha, so the premultiplied bytes have to be expanded back or every partly
        // transparent pixel - which is every antialiased edge - comes out too dark.
        var pixels = bitmap.GetPixelSpan();
        var colorBytes = new byte[size * size * 4];

        // The monochrome mask repeats the alpha channel: a set bit means "show the desktop here".
        // Windows blends the colour bitmap's alpha itself, but the mask is what an icon falls back
        // to wherever alpha is ignored.
        var maskStride = ((size + 15) / 16) * 2;
        var maskBytes = new byte[maskStride * size];

        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var offset = ((y * size) + x) * 4;
                var alpha = pixels[offset + 3];

                if (alpha == 0)
                {
                    maskBytes[(y * maskStride) + (x / 8)] |= (byte)(0x80 >> (x % 8));
                    continue;
                }

                colorBytes[offset] = Unpremultiply(pixels[offset], alpha);
                colorBytes[offset + 1] = Unpremultiply(pixels[offset + 1], alpha);
                colorBytes[offset + 2] = Unpremultiply(pixels[offset + 2], alpha);
                colorBytes[offset + 3] = alpha;
            }
        }

        Marshal.Copy(colorBytes, 0, bits, colorBytes.Length);

        var mask = NativeMethods.CreateBitmap(size, size, 1, 1, maskBytes);
        if (mask == IntPtr.Zero)
        {
            NativeMethods.DeleteObject(color);
            return IntPtr.Zero;
        }

        var iconInfo = new NativeMethods.ICONINFO
        {
            fIcon = 1,
            hbmMask = mask,
            hbmColor = color,
        };

        var handle = NativeMethods.CreateIconIndirect(ref iconInfo);

        NativeMethods.DeleteObject(mask);
        NativeMethods.DeleteObject(color);

        return handle;
    }

    /// <summary>Expands one premultiplied colour channel back to straight alpha.</summary>
    private static byte Unpremultiply(byte value, byte alpha) =>
        (byte)Math.Min(255, ((value * 255) + (alpha / 2)) / alpha);

    private WindowState CurrentState()
    {
        if (NativeMethods.IsIconic(_hwnd))
        {
            return WindowState.Minimized;
        }

        return NativeMethods.IsZoomed(_hwnd) ? WindowState.Maximized : WindowState.Normal;
    }

    private IntPtr WindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            return HandleMessage(hwnd, message, wParam, lParam);
        }
        catch (Exception ex)
        {
            // An exception must never unwind into DispatchMessage: the native frame below this
            // delegate turns an escaping exception into a fail-fast with no hook at all.
            Application.HandleNativeBoundary(ex);
            return IntPtr.Zero;
        }
    }

    private IntPtr HandleMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            return HandleWindowMessage(hwnd, message, wParam, lParam);
        }
        finally
        {
            // The system caret follows the drawn one after every message rather than at a list of
            // call sites: a key, a click, a composition step and a relayout can each move the
            // insertion point, and anything that asks the thread where the caret is - an input
            // method, the emoji panel, the touch keyboard - must never read a stale position.
            SyncCaret();
        }
    }

    private IntPtr HandleWindowMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        // Messages raised while CreateWindowExW is still running arrive before _hwnd is assigned.
        if (_hwnd == IntPtr.Zero)
        {
            _hwnd = hwnd;
        }

        LogImeMessage(hwnd, message, wParam, lParam);

        // Anything that asked to see the window's messages sees them first, and can stop the message
        // here. The check is against the snapshot, which is empty for a window no feature attached
        // to, so an application that opts into nothing pays one comparison per message.
        if (!_messageFilters.IsEmpty && _messageFilters.Invoke(hwnd, message, wParam, lParam))
        {
            return IntPtr.Zero;
        }

        // A press on the window that belongs to a popup is reported to it: it closes the levels of the
        // chain the press is outside of (the portable layer decides how many) and stops there, so the
        // control underneath does not also act on it. That is what makes clicking the combo box that
        // owns an open drop-down close it rather than reopen it, and it is what the overlay
        // presentation gets from its dismiss catcher. A wheel turn and a move or a resize are not
        // presses, so they dismiss every popup of the window and are still delivered.
        switch (message)
        {
            case NativeMethods.WmLButtonDown:
            case NativeMethods.WmRButtonDown:
            case NativeMethods.WmMButtonDown:
                if (Win32PopupWindow.ReportOutsidePress(hwnd, ToLogical(lParam)))
                {
                    return IntPtr.Zero;
                }

                break;

            case NativeMethods.WmMouseWheel:
            case NativeMethods.WmMouseHWheel:
            case NativeMethods.WmMove:
            case NativeMethods.WmSize:
                Win32PopupWindow.DismissForOwner(hwnd);
                break;

            case NativeMethods.WmActivate:
                if (NativeMethods.LowWord(wParam) == NativeMethods.WaInactive)
                {
                    Win32PopupWindow.DismissForOwner(hwnd);
                }

                break;
        }

        switch (message)
        {
            case NativeMethods.WmPaint:
                OnPaint(hwnd);
                return IntPtr.Zero;

            case NativeMethods.WmPrintClient:
                // Lets the window be captured into an arbitrary DC (PrintWindow, screenshot tools,
                // automated visual tests) using the same back buffer that WM_PAINT blits from.
                OnPrintClient(wParam);
                return IntPtr.Zero;

            case NativeMethods.WmEraseBkgnd:
                // A resize exposes client area before the next frame exists, and this is the one
                // paint the window does itself. The colour is the window's own background rather
                // than the class brush's black, so the strip reads as the window instead of as a
                // frame that has not arrived. Both paint paths cover the whole update region in the
                // same BeginPaint/EndPaint, so this is never a flash of its own.
                return EraseBackground(wParam)
                    ? new IntPtr(1)
                    : NativeMethods.DefWindowProcW(hwnd, message, wParam, lParam);

            case NativeMethods.WmMove:
                OnMove();
                return IntPtr.Zero;

            case NativeMethods.WmSize:
                OnSize(NativeMethods.LowWord(lParam), NativeMethods.HighWord(lParam), (uint)wParam);
                return IntPtr.Zero;

            case NativeMethods.WmDpiChanged:
                OnDpiChanged(hwnd, wParam, lParam);
                RenegotiateForDisplay(always: true, what: "dpi change", reason: "the window crossed a DPI boundary, so its pixels changed");
                ConfigurePaintPacing();
                return IntPtr.Zero;

            case NativeMethods.WmDisplayChange:
                // A mode or resolution change on any display: the output's colour description, its
                // peak and the colour spaces its chain accepts can all have moved with it, and the
                // display's refresh rate may have changed with them.
                RenegotiateForDisplay(always: true, what: "display change", reason: "a display mode or resolution changed somewhere on the desktop");
                ConfigurePaintPacing();
                return IntPtr.Zero;

            case NativeMethods.WmNcCalcSize:
                return OnNcCalcSize(hwnd, wParam, lParam);

            case NativeMethods.WmNcHitTest:
                return OnNcHitTest(hwnd, lParam);

            case NativeMethods.WmGetMinMaxInfo:
                OnGetMinMaxInfo(lParam);
                return IntPtr.Zero;

            case NativeMethods.WmActivate:
                if (NativeMethods.LowWord(wParam) == 0)
                {
                    _deactivated?.Invoke(this);
                }
                else
                {
                    _activated?.Invoke(this);
                }

                return IntPtr.Zero;

            case NativeMethods.WmMouseMove:
                OnMouseMove(hwnd, lParam);
                return IntPtr.Zero;

            case NativeMethods.WmMouseLeave:
                _trackingLeave = false;
                OnMouseLeave(hwnd);
                return IntPtr.Zero;

            case NativeMethods.WmLButtonDown:
            case NativeMethods.WmLButtonDblClk:
                OnMouseDown(hwnd, lParam, MouseButtons.Left);
                return IntPtr.Zero;

            case NativeMethods.WmRButtonDown:
            case NativeMethods.WmRButtonDblClk:
                OnMouseDown(hwnd, lParam, MouseButtons.Right);
                return IntPtr.Zero;

            case NativeMethods.WmMButtonDown:
            case NativeMethods.WmMButtonDblClk:
                OnMouseDown(hwnd, lParam, MouseButtons.Middle);
                return IntPtr.Zero;

            case NativeMethods.WmLButtonUp:
                OnMouseUp(lParam, MouseButtons.Left);
                return IntPtr.Zero;

            case NativeMethods.WmRButtonUp:
                OnMouseUp(lParam, MouseButtons.Right);

                // Windows turns a right button release into WM_CONTEXTMENU inside the default
                // handler, so this message has to reach it or no menu is ever requested.
                return NativeMethods.DefWindowProcW(hwnd, message, wParam, lParam);

            case NativeMethods.WmMButtonUp:
                OnMouseUp(lParam, MouseButtons.Middle);
                return IntPtr.Zero;

            case NativeMethods.WmMouseWheel:
                OnMouseWheel(wParam, lParam, horizontal: false);
                return IntPtr.Zero;

            case NativeMethods.WmMouseHWheel:
                OnMouseWheel(wParam, lParam, horizontal: true);
                return IntPtr.Zero;

            case NativeMethods.WmKeyUp:
                OnKeyUp(wParam);
                return IntPtr.Zero;

            case NativeMethods.WmChar:
                OnChar(wParam);
                return IntPtr.Zero;

            case NativeMethods.WmKeyDown:
            case NativeMethods.WmSysKeyDown:
                // A keystroke starts new text, so anything a commit still owed is no longer coming and
                // the expectation must not survive to swallow a character the user actually typed.
                _pendingCommitText = string.Empty;
                break;

            case NativeMethods.WmTimer:
                if ((nuint)wParam == Win32ImeLog.HeartbeatTimerId)
                {
                    WriteImeHeartbeat();
                    return IntPtr.Zero;
                }

                if ((nuint)wParam == PresentRenegotiateTimerId)
                {
                    RunPostedRenegotiation();
                    return IntPtr.Zero;
                }



                break;

            case NativeMethods.WmCaptureChanged:
                // Windows took the pointer away - another window captured it, or it was given up
                // without a release on our side. The press that captured it is over with it, and the
                // UI has to hit-test again rather than keep sending everything to the control the
                // press started on. The move loop in BeginSystemDrag is the case that needs this: it
                // eats the button-up, so nothing else would ever end the press.
                _pressActive = false;
                _host.ProcessCaptureLost();
                return IntPtr.Zero;

            case NativeMethods.WmSetFocus:
                // The caret is per thread and exists only while a window of this thread has the focus,
                // so it is created here and dropped in WM_KILLFOCUS. It is never shown: the library
                // draws its own, and a second blinking caret would be a regression.
                _hasKeyboardFocus = true;
                Win32ImeLog.Write($"WM_SETFOCUS hwnd=0x{hwnd.ToInt64():X}: caret on the next message");
                break;

            case NativeMethods.WmKillFocus:
                _hasKeyboardFocus = false;
                ReleaseCaret();
                Win32ImeLog.Write($"WM_KILLFOCUS hwnd=0x{hwnd.ToInt64():X}: caret released");
                break;

            case NativeMethods.WmImeSetContext:
                return OnImeSetContext(hwnd, wParam, lParam);

            case NativeMethods.WmImeRequest:
                return OnImeRequest(hwnd, wParam, lParam);

            case NativeMethods.WmImeStartComposition:
                OnImeStartComposition(hwnd);
                return NativeMethods.DefWindowProcW(hwnd, message, wParam, lParam);

            case NativeMethods.WmImeComposition:
                // Never to DefWindowProc: the default handler is one of the ways the result string
                // becomes an ordinary WM_CHAR, and the commit has already inserted the text.
                OnImeComposition(hwnd, lParam);
                return IntPtr.Zero;

            case NativeMethods.WmImeEndComposition:
            {
                // A commit has already cleared the preedit, which is what makes this idempotent.
                // The composition belongs to the host that accepted it, not to whatever has the
                // focus now.
                var ending = _composingHost ?? _host;
                _composing = false;
                _composingHost = null;
                ending.CancelComposition();
                return IntPtr.Zero;
            }

            case NativeMethods.WmSetCursor:
                if (NativeMethods.LowWord(lParam) == NativeMethods.HtClient)
                {
                    NativeMethods.SetCursor(CursorFor(_host.Cursor));
                    return new IntPtr(1);
                }

                break;

            case NativeMethods.WmSettingChange:
            case NativeMethods.WmThemeChanged:
                // The system appearance may have moved; RefreshTheme only acts on a real change.
                _host.RefreshTheme();
                return NativeMethods.DefWindowProcW(hwnd, message, wParam, lParam);

            case NativeMethods.WmContextMenu:
                // Let the default handler run when nothing opened a menu, so a missing menu still
                // behaves like an ordinary window instead of silently swallowing the message.
                return OnContextMenu(lParam) ? IntPtr.Zero : NativeMethods.DefWindowProcW(hwnd, message, wParam, lParam);

            case NativeMethods.WmClose:
                // The model decides: Closing may cancel, in which case the window stays up.
                _closeRequested?.Invoke(this);
                return IntPtr.Zero;

            case NativeMethods.WmDestroy:
                // A window that is being replaced is not this window going away.
                if (hwnd == _hwnd)
                {
                    // The thread's caret belongs to a window that is about to stop existing.
                    ReleaseCaret();
                    _hwnd = IntPtr.Zero;
                }

                return IntPtr.Zero;
        }

        return NativeMethods.DefWindowProcW(hwnd, message, wParam, lParam);
    }

    /// <summary>
    /// Repaints whenever the palette is swapped - by the system appearance changing, or by the
    /// application assigning <see cref="Theme.Palette"/> - and keeps the title bar in step.
    /// </summary>
    private void OnThemeChanged(object sender)
    {
        NativeMethods.SetDarkTitleBar(_hwnd, Theme.IsDarkMode);
        Invalidate();
    }

    private void OnPaint(IntPtr hwnd)
    {
        var hdc = NativeMethods.BeginPaint(hwnd, out var paint);
        _painting = true;
        try
        {
            if (_gpu is not null)
            {
                // The retained offscreen buffer is the frame. A damaged paint updates only the
                // region the host accumulated; presenting stamps that whole buffer onto the window
                // with one Skia blit, so a small caret update no longer forces a full raster. If
                // Windows only wants pixels back (uncover, minimise/restore), the retained buffer is
                // blitted without repainting the tree at all.
                bool stalePixels = paint.rcPaint.Right > paint.rcPaint.Left
                    && paint.rcPaint.Bottom > paint.rcPaint.Top;

                bool damaged = _host.IsUpdatePending
                    || _gpu.NeedsFullRepaint
                    || _paintedGeneration != _bufferGeneration;

                if (Win32GlTrace.IsEnabled)
                {
                    Win32GlTrace.Write(
                        $"paint damaged={damaged} stale={stalePixels} retained={_gpu.HasRetainedBuffer}");
                }

                if (!damaged && !stalePixels)
                {
                    // Nothing was invalidated and Windows is not asking for pixels: do not submit a
                    // frame at all.
                    return;
                }

                SKRectI glArea = SKRectI.Empty;

                if (damaged || !_gpu.HasRetainedBuffer)
                {
                    // The direct tier has no retained contents of its own, so every paint it serves
                    // is a full frame. The retained tier paints only the damage.
                    glArea = Render(full: !_gpu.HasRetainedBuffer);

                    if (_gpu is null)
                    {
                        // The context was lost while rendering; the frame is now in the CPU buffer,
                        // so copy it out instead of leaving this paint empty until the next one.
                        Blit(hdc, glArea);
                        return;
                    }
                }

                var result = _gpu.Present();

                if (result == Win32PresentResult.RetryDirect)
                {
                    // The retained buffer failed; repaint this one frame against the default
                    // framebuffer and present again. The next paint stays on the direct tier.
                    glArea = Render(full: true);

                    if (_gpu is null)
                    {
                        Blit(hdc, glArea);
                        return;
                    }

                    result = _gpu.Present();
                }

                if (result != Win32PresentResult.Presented)
                {
                    // A driver reset, an RDP session change or a lost device: drop the accelerated tier
                    // and let the next paint use the DIB, rather than throwing from a paint handler.
                    LoseGpu(invalidate: true);
                }

                return;
            }

            if (_skia is null || _memoryDc == IntPtr.Zero)
            {
                return;
            }

            // The update region is everything Windows thinks is stale, which covers what the UI
            // asked for and also things it cannot know about - an uncovered window, a resize. The
            // buffer still holds the pixels of those, so they are copied back out of it rather than
            // added to the paint. Adding them would grow the paint to the whole update region, and
            // Windows reports that region as a single rectangle: two small changes at opposite ends
            // of a row would repaint everything between them.
            var stale = new SKRectI(
                (int)MathF.Floor(paint.rcPaint.Left / _scale),
                (int)MathF.Floor(paint.rcPaint.Top / _scale),
                (int)MathF.Ceiling(paint.rcPaint.Right / _scale),
                (int)MathF.Ceiling(paint.rcPaint.Bottom / _scale));

            // A buffer that was just allocated holds whatever was in that memory, so the frame it
            // starts with has to be painted in full even when the UI asked for nothing.
            if (!_host.IsUpdatePending && _paintedGeneration == _bufferGeneration)
            {
                Blit(hdc, stale);
                return;
            }

            var area = Render();
            Blit(hdc, new SKRectI(
                Math.Min(stale.Left, area.Left),
                Math.Min(stale.Top, area.Top),
                Math.Max(stale.Right, area.Right),
                Math.Max(stale.Bottom, area.Bottom)));
        }
        finally
        {
            _painting = false;
            _paintPacing.MarkPainted(System.Diagnostics.Stopwatch.GetTimestamp());
            NativeMethods.EndPaint(hwnd, ref paint);
        }
    }

    /// <summary>
    /// Adopts the refresh rate of the display the window is on as the interval for forced paints.
    /// </summary>
    private void ConfigurePaintPacing() =>
        _paintPacing.SetRefreshRate(
            _hwnd == IntPtr.Zero ? null : Screen?.RefreshRate,
            System.Diagnostics.Stopwatch.GetTimestamp(),
            System.Diagnostics.Stopwatch.Frequency);

    /// <summary>
    /// Paints the window now when it has a frame waiting and the display interval has passed.
    /// </summary>
    /// <param name="now">The current timestamp, in <see cref="System.Diagnostics.Stopwatch"/> ticks.</param>
    /// <returns>True when a synchronous paint was requested.</returns>
    /// <remarks>
    /// Called by the message loop after every dispatched message. <c>WM_PAINT</c> is the lowest
    /// priority message Windows hands out, so a held scrollbar drag or image pan's stream of pointer
    /// moves keeps the loop from ever returning it and the window shows no new frame until the
    /// pointer stops. Painting here for a pending frame bounded by the display interval is what
    /// keeps the content moving under the pointer. Re-entry is refused while a paint is on the
    /// stack; a hidden window has nothing visible to show.
    /// </remarks>
    internal bool PaintPendingIfDue(long now)
    {
        if (_painting || _hwnd == IntPtr.Zero || !_host.IsUpdatePending || !_paintPacing.IsDue(now))
        {
            return false;
        }

        if (!NativeMethods.IsWindowVisible(_hwnd))
        {
            return false;
        }

        // Advance before painting: UpdateWindow runs the message procedure re-entrantly, and the
        // time spent painting belongs to this frame rather than making the next one due at once.
        _paintPacing.MarkPainted(now);
        NativeMethods.UpdateWindow(_hwnd);
        return true;
    }

    private void OnPrintClient(IntPtr hdc)
    {
        if (_gpu is not null)
        {
            // WM_PRINTCLIENT hands over a foreign DC, and a GL back buffer cannot be BitBlt'd from.
            // Paint one CPU frame into a temporary DIB instead, so a screenshot or a visual test
            // still gets pixels without turning the window's own presentation back into GDI.
            RenderCpuSnapshot(hdc);
            return;
        }

        if (_skia is null || _memoryDc == IntPtr.Zero)
        {
            return;
        }

        // Printing and the like copy the window into a fresh surface that holds no previous frame,
        // so everything has to be painted and copied.
        Blit(hdc, Render(full: true));
    }

    /// <summary>Copies an area of the drawing buffer to a device context.</summary>
    /// <param name="hdc">The context to copy to.</param>
    /// <param name="area">The area to copy, in logical pixels.</param>
    private void Blit(IntPtr hdc, SKRectI area)
    {
        var left = (int)MathF.Floor(area.Left * _scale);
        var top = (int)MathF.Floor(area.Top * _scale);
        var right = (int)MathF.Ceiling(area.Right * _scale);
        var bottom = (int)MathF.Ceiling(area.Bottom * _scale);

        left = Math.Max(left, 0);
        top = Math.Max(top, 0);
        right = Math.Min(right, _bufferWidth);
        bottom = Math.Min(bottom, _bufferHeight);

        if (right <= left || bottom <= top)
        {
            return;
        }

        NativeMethods.BitBlt(hdc, left, top, right - left, bottom - top, _memoryDc, left, top, NativeMethods.SrcCopy);
    }

    /// <summary>Paints the part of the UI that changed into the drawing buffer.</summary>
    /// <param name="full">Paint everything, whatever the UI asked for.</param>
    /// <returns>The area that was painted, in logical pixels.</returns>
    private SKRectI Render(bool full = false)
    {
        if (_gpu is not null && !_gpu.MakeCurrent())
        {
            // The context cannot be made current - the window never paints GL on any other thread,
            // so this is a lost context, not a threading mistake. Fall back for the rest of the
            // window's life.
            LoseGpu(invalidate: false);
        }

        var surface = _gpu?.Surface ?? _skia;
        if (surface is null)
        {
            return SKRectI.Empty;
        }

        // A buffer that was just allocated holds whatever was in that memory, so the frame it
        // starts with has to cover all of it.
        if (_paintedGeneration != _bufferGeneration)
        {
            _paintedGeneration = _bufferGeneration;
            full = true;
        }

        if (_gpu?.TakeNeedsFull() == true)
        {
            full = true;
        }

        long paintStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var area = PaintHost(surface, full);
        double painted = (System.Diagnostics.Stopwatch.GetTimestamp() - paintStarted) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        // The resize trace asks each frame what the paint cost it, so the number in the report is the
        // one the UI thread actually spent rather than a second measurement of something else.
        Win32PresentObservers.Painted(painted);

        if (Win32GlTrace.IsEnabled)
        {
            Win32GlTrace.Write($"render full={full} area={area.Width}x{area.Height} scale={_scale} {painted:F2}ms");
        }

        // GL submit and swap happen in OnPaint, after the host has finished the frame.
        return area;
    }

    /// <summary>Paints the control tree into a surface at the current scale.</summary>
    private SKRectI PaintHost(SKSurface surface, bool full)
    {
        var canvas = surface.Canvas;
        canvas.Save();
        canvas.Scale(_scale);

        var area = _host.Paint(canvas, full);

        if (ShowsCaptionButtons)
        {
            // The buttons belong to the backend and are painted over the application's own content in the
            // same frame, so they scale, clip and composite with it rather than living in a window of
            // their own over the top.
            var (strip, buttons) = CaptionLayout();
            Win32CaptionButtons.Draw(canvas, buttons, _hotCaption, _pressedCaption, Theme.IsDarkMode);
            area = SKRectI.Union(area, SKRectI.Ceiling(strip));
        }

        canvas.Restore();
        canvas.Flush();

        return area;
    }

    /// <summary>
    /// Paints one whole CPU frame straight into a caller-supplied DC. Only used for
    /// <c>WM_PRINTCLIENT</c> while GL is presenting.
    /// </summary>
    private void RenderCpuSnapshot(IntPtr hdc)
    {
        if (_bufferWidth <= 0 || _bufferHeight <= 0)
        {
            return;
        }

        var info = new NativeMethods.BITMAPINFO();
        info.bmiHeader.biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>();
        info.bmiHeader.biWidth = _bufferWidth;
        info.bmiHeader.biHeight = -_bufferHeight;
        info.bmiHeader.biPlanes = 1;
        info.bmiHeader.biBitCount = 32;
        info.bmiHeader.biCompression = NativeMethods.BiRgb;

        var dib = NativeMethods.CreateDIBSection(
            IntPtr.Zero,
            ref info,
            NativeMethods.DibRgbColors,
            out var bits,
            IntPtr.Zero,
            0);

        if (dib == IntPtr.Zero)
        {
            return;
        }

        var dc = NativeMethods.CreateCompatibleDC(IntPtr.Zero);
        var previous = NativeMethods.SelectObject(dc, dib);

        try
        {
            var imageInfo = new SKImageInfo(_bufferWidth, _bufferHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(imageInfo, bits, _bufferWidth * 4);

            if (surface is null)
            {
                return;
            }

            PaintHost(surface, full: true);
            NativeMethods.BitBlt(hdc, 0, 0, _bufferWidth, _bufferHeight, dc, 0, 0, NativeMethods.SrcCopy);
        }
        finally
        {
            if (previous != IntPtr.Zero)
            {
                NativeMethods.SelectObject(dc, previous);
            }

            NativeMethods.DeleteDC(dc);
            NativeMethods.DeleteObject(dib);
        }
    }

    private void OnMove()
    {
        if (_hwnd == IntPtr.Zero || _disposed)
        {
            return;
        }

        // Before the location bookkeeping below, which returns early for the moves that are not the
        // application's: a drag from one monitor to another is exactly the case that must not be
        // missed, and the first one after the window appears is no different.
        RenegotiateForDisplay(always: false, what: "monitor move", reason: "the window is on another display");

        var location = Location;

        if (!_locationEventsEnabled)
        {
            // The initial placement and the show-time messages are not a move the application made.
            // Record where the window ended up so the first genuine move compares against it.
            _reportedLocation = location;
            return;
        }

        if (_reportedLocation == location)
        {
            return;
        }

        _reportedLocation = location;
        _locationChanged?.Invoke(this);
    }

    /// <summary>
    /// Re-runs whatever the tier negotiates with the display, when a display can have changed under
    /// the window.
    /// </summary>
    /// <param name="always">
    /// True for a message that says the display itself changed, false for a move, which only matters
    /// when the window ended up on a different monitor.
    /// </param>
    /// <remarks>
    /// <para>
    /// The four moments are a move to another monitor, a display mode change, a DPI change and a
    /// resize. Each one can change what the output reports - its peak, its colour description, and the
    /// colour spaces its chain accepts - and a chain negotiated on one panel must not be carried
    /// silently to the other: the two HDR panels the working-space decision was measured on report
    /// different peaks and disagree about where they clip.
    /// </para>
    /// <para>
    /// A move is detected by the monitor handle rather than by the window's rectangle, because a
    /// window can be dragged across the seam between two panels of the same resolution without the
    /// rectangle telling the two apart. The handle is recorded whenever the ladder runs, so the first
    /// move after the window appears compares against the display it appeared on.
    /// </para>
    /// </remarks>
    /// <param name="what">What happened, for the snapshot's "last change" line.</param>
    /// <param name="reason">Why it happened, when the message knew.</param>
    private void RenegotiateForDisplay(bool always, string what = "monitor move", string? reason = null)
    {
        if (!KolvirHdrFeature.IsEnabled || _gpu is null || _hwnd == IntPtr.Zero)
        {
            // A window whose image has no ladder does not read the monitor, start a timer, or drain the
            // chain for a move: WM_MOVE fires for every step of a drag and this is the branch that keeps
            // that message as cheap as it was before the present path existed.
            return;
        }

        IntPtr monitor = NativeMethods.MonitorFromWindow(_hwnd, NativeMethods.MonitorDefaultToNearest);

        // A move within one display is the common case during a drag and costs a comparison. A move
        // to another display is the case the ladder exists for.
        if (!always && !_presentMoves.Move(monitor))
        {
            return;
        }

        _presentMoves.Reset(monitor);

        // Recorded before the timer is set, so the snapshot can say "a change is queued and the frames
        // in between are the old rung's" for as long as that is true.
        if (_gpu is Win32D3D12Surface tier)
        {
            tier.NoteUpgradeRequested(what, reason);
        }

        // Posted, never run here. This is reached from WM_MOVE, which fires for every step of a drag,
        // and the work behind it is a GPU drain and a chain reallocation - a second of frozen window
        // the user can feel. Setting the timer rather than posting a message also means the repeat
        // calls reset it, so a drag across the seam produces one negotiation once the pointer stops
        // rather than one per move.
        NativeMethods.SetTimer(_hwnd, PresentRenegotiateTimerId, PresentRenegotiateDelayMilliseconds, IntPtr.Zero);
    }

    private void RunPostedRenegotiation()
    {
        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.KillTimer(_hwnd, PresentRenegotiateTimerId);
        }

        if (_gpu is null || _hwnd == IntPtr.Zero || _disposed)
        {
            return;
        }

        // The window may have moved again while the timer was pending, and the move that set it may
        // have been a detour rather than a destination.
        _presentMoves.Reset(NativeMethods.MonitorFromWindow(_hwnd, NativeMethods.MonitorDefaultToNearest));
        _gpu.RenegotiateOutput();
    }

    private void OnSize(int width, int height, uint sizeType)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        // Four statements, exactly as they were before the HDR work. A resize changes how big the chain's
        // buffers are and nothing else, so it is applied on the size message: a deferral makes the chain
        // and the retained surface knowingly stale, which is a repaint delay with nothing to recommend
        // it. What made a resize expensive was inside EnsureBuffer, and that is where it was fixed.
        EnsureBuffer(width, height);
        UpdateHostSize();
        Invalidate();
        RaiseStateChanged(sizeType);
    }

    private void RaiseStateChanged(uint sizeType)
    {
        var state = sizeType switch
        {
            NativeMethods.SizeMinimized => WindowState.Minimized,
            NativeMethods.SizeMaximized => WindowState.Maximized,
            _ => WindowState.Normal,
        };

        if (state == _state)
        {
            return;
        }

        _state = state;
        _stateChanged?.Invoke(this);

        // Maximizing removes the resize band and restoring puts it back.
        RaiseChromeMetricsChanged();
    }

    private void OnDpiChanged(IntPtr hwnd, IntPtr wParam, IntPtr lParam)
    {
        // Follow the rectangle Windows suggests so the window keeps its logical size.
        var suggested = Marshal.PtrToStructure<NativeMethods.RECT>(lParam);
        NativeMethods.SetWindowPos(
            hwnd,
            IntPtr.Zero,
            suggested.Left,
            suggested.Top,
            suggested.Right - suggested.Left,
            suggested.Bottom - suggested.Top,
            NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);

        // The high word of wParam is the new DPI; the low word is the direction of the change.
        var scale = ScaleOf((uint)NativeMethods.HighWord(wParam));
        if (MathF.Abs(scale - _scale) < 0.001f)
        {
            return;
        }

        _scale = scale;

        // WM_SIZE above ran against the old scale; re-measure so the host sees logical pixels.
        UpdateHostSize();
        ApplyIcon();
        _scaleChanged?.Invoke(this);

        // The frame is measured in device pixels, so every logical inset changes with the display.
        RaiseChromeMetricsChanged();
    }

    private void OnGetMinMaxInfo(IntPtr lParam)
    {
        var info = Marshal.PtrToStructure<NativeMethods.MINMAXINFO>(lParam);

        if (_minimumClientSize.Width > 0f || _minimumClientSize.Height > 0f)
        {
            var minimum = OuterSizeFor(_minimumClientSize.Width, _minimumClientSize.Height);
            info.ptMinTrackSize.X = minimum.Width;
            info.ptMinTrackSize.Y = minimum.Height;
        }

        if (_maximumClientSize.Width > 0f || _maximumClientSize.Height > 0f)
        {
            var maximum = OuterSizeFor(_maximumClientSize.Width, _maximumClientSize.Height);
            info.ptMaxTrackSize.X = maximum.Width;
            info.ptMaxTrackSize.Y = maximum.Height;
        }

        Marshal.StructureToPtr(info, lParam, false);
    }

    /// <summary>
    /// Runs whenever the non-client area is recalculated. In borderless mode it lets
    /// <c>DefWindowProc</c> compute the ordinary framed client rect, measures the frame that was
    /// used, and then grows the client up over the caption - which is what lets the application own
    /// the top edge without giving up the frame on the other three.
    /// </summary>
    /// <remarks>
    /// RULE: derive the inset from <c>rgrc[0]</c>, the PROPOSED rect. <c>rgrc[1]</c> is the current
    /// rect and is stale after a move or a maximize; the Win32 spike read it once and produced a
    /// 1086 px client in a 700 px window.
    /// </remarks>
    private IntPtr OnNcCalcSize(IntPtr hwnd, IntPtr wParam, IntPtr lParam)
    {
        if (_chrome != WindowChrome.Borderless || wParam == IntPtr.Zero)
        {
            // System chrome, or the create-time form that carries a RECT* rather than
            // NCCALCSIZE_PARAMS and cannot be overridden.
            return NativeMethods.DefWindowProcW(hwnd, NativeMethods.WmNcCalcSize, wParam, lParam);
        }

        var proposed = Marshal.PtrToStructure<NativeMethods.NCCALCSIZE_PARAMS>(lParam).rgrc0;
        var result = NativeMethods.DefWindowProcW(hwnd, NativeMethods.WmNcCalcSize, wParam, lParam);
        var parameters = Marshal.PtrToStructure<NativeMethods.NCCALCSIZE_PARAMS>(lParam);
        var client = parameters.rgrc0;

        // Measure the frame rather than computing it: SM_CXSIZEFRAME plus SM_CXPADDEDBORDER is a
        // close guess at this inset, not the number the window actually got.
        var frameWidth = client.Left - proposed.Left;
        var frameHeight = proposed.Bottom - client.Bottom;
        if (frameWidth >= 0 && frameHeight >= 0)
        {
            // The pre-size call reports zeros, so keeping the last good values is what lets a
            // maximize still offset by the right height.
            _frameWidth = frameWidth;
            _frameHeight = frameHeight;
        }

        var maximizing = IsMaximizing(hwnd, proposed);

        // Maximized the top starts lower by the bottom inset, which is what lands the client exactly
        // on the work area rather than one frame above it.
        client.Top = maximizing ? proposed.Top + _frameHeight : proposed.Top;
        parameters.rgrc0 = client;
        Marshal.StructureToPtr(parameters, lParam, false);

        // Maximized, the window's edges are the screen's, so nothing may claim a resize band there.
        _hitBandWidth = maximizing ? 0 : _frameWidth;
        _hitBandHeight = maximizing ? 0 : _frameHeight;

        return result;
    }

    /// <summary>
    /// Reports the resize band for a borderless window instead of letting <c>DefWindowProc</c> decide.
    /// The client covers the caption, so the system would classify the top edge as client area and
    /// leave nothing to drag but a sliver of the frame.
    /// </summary>
    private IntPtr OnNcHitTest(IntPtr hwnd, IntPtr lParam)
    {
        if (_chrome != WindowChrome.Borderless)
        {
            return NativeMethods.DefWindowProcW(hwnd, NativeMethods.WmNcHitTest, IntPtr.Zero, lParam);
        }

        if (_hitBandWidth <= 0 || _hitBandHeight <= 0 || !NativeMethods.GetWindowRect(hwnd, out var window))
        {
            return new IntPtr(NativeMethods.HtClient);
        }

        // lParam carries signed screen coordinates; LowWord and HighWord sign extend them.
        var x = NativeMethods.LowWord(lParam) - window.Left;
        var y = NativeMethods.HighWord(lParam) - window.Top;
        var width = window.Right - window.Left;
        var height = window.Bottom - window.Top;

        // Caption buttons win over the resize band, which wins over the application. They are
        // reported as client area so the press comes back here, where it is consumed.
        if (ShowsCaptionButtons)
        {
            var caption = new SKPoint((x - _frameWidth) / _scale, y / _scale);
            if (Win32CaptionButtons.HitTest(CaptionLayout().Buttons, caption) >= 0)
            {
                return new IntPtr(NativeMethods.HtClient);
            }
        }

        var left = x < _hitBandWidth;
        var right = x >= width - _hitBandWidth;
        var top = y < _hitBandHeight;
        var bottom = y >= height - _hitBandHeight;

        if (top && left)
        {
            return new IntPtr(NativeMethods.HtTopLeft);
        }

        if (top && right)
        {
            return new IntPtr(NativeMethods.HtTopRight);
        }

        if (bottom && left)
        {
            return new IntPtr(NativeMethods.HtBottomLeft);
        }

        if (bottom && right)
        {
            return new IntPtr(NativeMethods.HtBottomRight);
        }

        if (left)
        {
            return new IntPtr(NativeMethods.HtLeft);
        }

        if (right)
        {
            return new IntPtr(NativeMethods.HtRight);
        }

        if (top)
        {
            return new IntPtr(NativeMethods.HtTop);
        }

        return bottom ? new IntPtr(NativeMethods.HtBottom) : new IntPtr(NativeMethods.HtClient);
    }

    /// <summary>
    /// Whether the rect being calculated is a maximize. <c>IsZoomed</c> alone is not enough: during
    /// the transition the window is not maximized yet, so the proposed rect is compared with the
    /// monitor's work area as well.
    /// </summary>
    private static bool IsMaximizing(IntPtr hwnd, NativeMethods.RECT proposed)
    {
        if (NativeMethods.IsZoomed(hwnd))
        {
            return true;
        }

        var monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
        {
            return false;
        }

        var info = new NativeMethods.MONITORINFO
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>(),
        };

        if (!NativeMethods.GetMonitorInfoW(monitor, ref info))
        {
            return false;
        }

        return proposed.Left == info.rcWork.Left
            && proposed.Top == info.rcWork.Top
            && proposed.Right == info.rcWork.Right
            && proposed.Bottom == info.rcWork.Bottom;
    }

    /// <summary>
    /// Turns a colour into the <c>COLORREF</c> DWM's colour attributes take.
    /// </summary>
    /// <param name="color">The colour.</param>
    /// <returns><c>0x00BBGGRR</c>, the byte order every Win32 colour is in.</returns>
    /// <remarks>
    /// The channel order is reversed against SkiaSharp's, which is the whole of this method: a colour
    /// passed through unchanged is blue where it should be red. Alpha is dropped because
    /// <c>COLORREF</c> has no room for it.
    /// </remarks>
    internal static uint ToColorRef(SKColor color) =>
        (uint)(color.Red | (color.Green << 8) | (color.Blue << 16));

    /// <summary>Refuses a window colour where the running Windows build cannot honour it.</summary>
    private void EnsureWindowColorsSupported()
    {
        if (!ChromeCapabilities.WindowColors)
        {
            throw new NotSupportedException(
                "This version of Windows does not implement DWM window colours. Check ChromeCapabilities.WindowColors first.");
        }
    }

    /// <summary>Applies both window colours, or hands each one DWM did not get back to DWM.</summary>
    private void ApplyWindowColors()
    {
        if (_hwnd == IntPtr.Zero || _disposed)
        {
            return;
        }

        NativeMethods.SetCaptionColor(_hwnd, _captionColor is { } caption ? ToColorRef(caption) : null);
        NativeMethods.SetBorderColor(_hwnd, _borderColor is { } border ? ToColorRef(border) : null);
    }

    /// <summary>Re-runs the frame calculation after a chrome change and tells the application.</summary>
    private void ApplyChrome()
    {
        NativeMethods.SetWindowPos(
            _hwnd,
            IntPtr.Zero,
            0,
            0,
            0,
            0,
            NativeMethods.SwpNoMove | NativeMethods.SwpNoSize | NativeMethods.SwpNoZOrder |
            NativeMethods.SwpNoActivate | NativeMethods.SwpFrameChanged);

        // The client area keeps its size but not its content: the caption strip appears or disappears
        // with the chrome, and the insets the application lays out against change with it. Windows on
        // its own would hand back the region and let the paint blit the retained buffer, so the host
        // is told as well - that is what makes the next paint render rather than copy.
        _host.Invalidate();
        RaiseChromeMetricsChanged();
    }

    private void RaiseChromeMetricsChanged() => _chromeMetricsChanged?.Invoke(this);

    /// <summary>
    /// Builds the snapshot from the measured frame, converting device pixels to logical ones.
    /// </summary>
    /// <param name="borderless">Whether the window is in borderless mode at all.</param>
    /// <param name="frameWidth">Measured left and right frame inset, in device pixels.</param>
    /// <param name="frameHeight">Measured bottom frame inset, in device pixels.</param>
    /// <param name="scale">Logical-to-device ratio of the window's display.</param>
    /// <param name="maximized">Whether the window is maximized, which removes the resize band.</param>
    /// <returns>The snapshot the seam reports.</returns>
    internal static WindowChromeMetrics ChromeMetricsFor(
        bool borderless, int frameWidth, int frameHeight, float scale, bool maximized)
    {
        if (!borderless)
        {
            return SystemMetrics;
        }

        var safeScale = scale > 0f ? scale : 1f;
        var edge = frameWidth / safeScale;
        var band = frameHeight / safeScale;

        return new WindowChromeMetrics
        {
            // The system paints the frame on three edges and the client owns the top one, so there is
            // no top inset. The DWM border line that still crosses the top edge is cosmetic and
            // belongs to BorderColor rather than to this number.
            SurfaceInset = new Thickness(edge, 0f, edge, band),

            // What the band takes from the application's own pixels: the top edge only. On the other
            // three edges it lives in the frame the application never sees.
            ResizeInset = maximized ? Thickness.Empty : new Thickness(0f, band, 0f, 0f),

            CornerResizeExtent = maximized ? 0f : band,

            // Windows rounds its own corners on 11 and later but exposes no radius query, and a
            // square window has none, so nothing here may clip the application's drawing.
            CornerRadius = 0f,

            CaptionButtons = CaptionButtons.None,
            CaptionButtonSide = CaptionButtonSide.Right,
        };
    }

    /// <summary>Clears the pointer state when it leaves the window, including the caption strip.</summary>
    /// <remarks>
    /// A pointer that leaves the window while over a caption button never produces another mouse
    /// move, so without this the button stays lit - and on the way to another application, that is
    /// the state a screenshot or a user would be left looking at.
    /// </remarks>
    private void OnMouseLeave(IntPtr hwnd)
    {
        if (_overCaption || _hotCaption >= 0)
        {
            _overCaption = false;
            _hotCaption = -1;
            InvalidateCaption();
        }

        _host.ProcessMouseLeave();
    }

    private void OnMouseMove(IntPtr hwnd, IntPtr lParam)
    {
        if (!_trackingLeave)
        {
            var track = new NativeMethods.TRACKMOUSEEVENT
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.TRACKMOUSEEVENT>(),
                dwFlags = NativeMethods.TmeLeave,
                hwndTrack = hwnd,
            };

            _trackingLeave = NativeMethods.TrackMouseEvent(ref track);
        }

        if (UpdateCaptionHover(lParam))
        {
            return;
        }

        _host.ProcessMouseMove(ToLogical(lParam), CurrentModifiers());
    }

    /// <summary>
    /// Tracks which emulated caption button the pointer is over, and reports whether the pointer is
    /// inside the strip - in which case the application must not also be told about the move.
    /// </summary>
    /// <param name="lParam">The client point from the mouse message.</param>
    /// <returns>True when the pointer belongs to the caption strip.</returns>
    private bool UpdateCaptionHover(IntPtr lParam)
    {
        if (!ShowsCaptionButtons)
        {
            return false;
        }

        var (strip, buttons) = CaptionLayout();
        var point = ToLogical(lParam);
        var inside = strip.Contains(point);
        var hot = inside ? Win32CaptionButtons.HitTest(buttons, point) : -1;

        if (inside != _overCaption)
        {
            _overCaption = inside;

            // The application is told it lost the pointer, so a control does not keep its own hover
            // highlight lit behind a button that now owns the pointer.
            if (inside)
            {
                _host.ProcessMouseLeave();
                NativeMethods.SetCursor(NativeMethods.LoadCursorW(IntPtr.Zero, new IntPtr(NativeMethods.IdcArrow)));
            }
        }

        if (hot != _hotCaption)
        {
            _hotCaption = hot;
            InvalidateCaption();
        }

        return inside;
    }

    /// <summary>Asks for the caption strip to be repainted after a change to it.</summary>
    /// <remarks>
    /// The strip is drawn by the backend over the application's content, so it is not part of the
    /// host's damage - and a paint with no host damage does not render at all: it blits the retained
    /// buffer back to the window, which holds the previous frame. Invalidating the window alone
    /// therefore made a hover, a press or the buttons appearing wait for the application to happen to
    /// repaint over them. Adding the strip to the host's damage is what makes the next paint render.
    /// </remarks>
    private void InvalidateCaption()
    {
        var strip = CaptionLayout().Strip;

        if (strip.Width <= 0f || strip.Height <= 0f)
        {
            Invalidate();
            return;
        }

        _host.Invalidate(strip);
    }

    private void OnMouseDown(IntPtr hwnd, IntPtr lParam, MouseButtons button)
    {
        if (button == MouseButtons.Left && ShowsCaptionButtons)
        {
            var index = Win32CaptionButtons.HitTest(CaptionLayout().Buttons, ToLogical(lParam));
            if (index >= 0)
            {
                // A press on a caption button is consumed here: caption buttons win over the resize
                // band and over the application, and nothing downstream may see this one.
                _pressedCaption = index;
                NativeMethods.SetCapture(hwnd);
                InvalidateCaption();
                return;
            }
        }

        NativeMethods.SetCapture(hwnd);

        // The press is in flight while the application handles it, and a system drag loop can only be
        // entered from inside one. WM_LBUTTONDOWN carries client coordinates; they are converted to
        // screen coordinates when the drag starts, which is the frame the move loop expects.
        _pressActive = true;
        _pressButton = button;
        _pressClientX = NativeMethods.LowWord(lParam);
        _pressClientY = NativeMethods.HighWord(lParam);

        _host.ProcessMouseDown(ToLogical(lParam), button, CurrentModifiers(), NextClickCount(lParam));
    }

    private void OnMouseUp(IntPtr lParam, MouseButtons button)
    {
        if (_pressedCaption >= 0)
        {
            var index = _pressedCaption;
            _pressedCaption = -1;
            NativeMethods.ReleaseCapture();

            var buttons = CaptionLayout().Buttons;
            if (button == MouseButtons.Left && Win32CaptionButtons.HitTest(buttons, ToLogical(lParam)) == index)
            {
                ActivateCaptionButton(buttons[index].Kind);
            }

            InvalidateCaption();
            return;
        }

        _pressActive = false;
        _pressButton = MouseButtons.None;
        _host.ProcessMouseUp(ToLogical(lParam), button, CurrentModifiers());
        NativeMethods.ReleaseCapture();
    }

    /// <summary>
    /// Ends a press the application is still holding, because the window it began on is about to go.
    /// </summary>
    /// <remarks>
    /// A switch can be triggered from inside a press - the row the user picked is underneath the pointer
    /// - and replacing the window takes the capture and the button-up with it. Without this the
    /// application keeps a press that never ends, which shows up as a list that goes on selecting
    /// whatever the pointer passes over. The release is delivered at the pointer's current position, so
    /// it ends where the user would expect it to.
    /// </remarks>
    private void EndActiveGesture()
    {
        if (_pressedCaption >= 0)
        {
            _pressedCaption = -1;
            InvalidateCaption();
        }

        if (!_pressActive)
        {
            NativeMethods.ReleaseCapture();
            return;
        }

        var point = default(NativeMethods.POINT);

        if (!NativeMethods.GetCursorPos(out point) || !NativeMethods.ScreenToClient(_hwnd, ref point))
        {
            point = new NativeMethods.POINT { X = _pressClientX, Y = _pressClientY };
        }

        // The button up goes through the same path a real one does, so the application sees a release
        // rather than a window disappearing from underneath it.
        OnMouseUp(new IntPtr((point.X & 0xFFFF) | ((point.Y & 0xFFFF) << 16)), _pressButton);
    }

    /// <summary>
    /// Runs what a caption button does, through the same window commands a system-drawn button would
    /// have used, so the window's own handling - the model's close request, the state change, the
    /// maximise animation - happens exactly as it always does.
    /// </summary>
    /// <param name="kind">The button that was released.</param>
    private void ActivateCaptionButton(CaptionButtonKind kind)
    {
        switch (kind)
        {
            case CaptionButtonKind.Close:
                NativeMethods.PostMessageW(_hwnd, NativeMethods.WmClose, IntPtr.Zero, IntPtr.Zero);
                break;

            case CaptionButtonKind.Minimize:
                NativeMethods.SendMessageW(_hwnd, NativeMethods.WmSysCommand, new IntPtr(NativeMethods.ScMinimize), IntPtr.Zero);
                break;

            case CaptionButtonKind.Maximize:
                NativeMethods.SendMessageW(_hwnd, NativeMethods.WmSysCommand, new IntPtr(NativeMethods.ScMaximize), IntPtr.Zero);
                break;

            case CaptionButtonKind.Restore:
                NativeMethods.SendMessageW(_hwnd, NativeMethods.WmSysCommand, new IntPtr(NativeMethods.ScRestore), IntPtr.Zero);
                break;
        }
    }

    /// <summary>
    /// Forwards a wheel turn. The delta sits in the high word of <paramref name="wParam"/> in
    /// 120ths of a detent, and - unlike every other mouse message - the position is in screen
    /// pixels rather than client ones.
    /// </summary>
    private void OnMouseWheel(IntPtr wParam, IntPtr lParam, bool horizontal)
    {
        var detents = NativeMethods.HighWord(wParam) / 120f;
        var pixels = detents * UiHost.WheelPixelsPerDetent;

        // A tilt wheel's positive delta points right; the host measures toward the start.
        if (horizontal)
        {
            pixels = -pixels;
        }

        var location = ScreenToLogical(NativeMethods.LowWord(lParam), NativeMethods.HighWord(lParam));
        _host.ProcessMouseWheel(location, pixels, CurrentModifiers());
    }

    private void OnKeyUp(IntPtr wParam)
    {
        var key = MapKey((int)wParam);
        if (key != Key.None)
        {
            _host.ProcessKeyUp(key, CurrentModifiers());
        }
    }

    /// <summary>
    /// Windows asks for a context menu through its own message, after the right button release or
    /// when the keyboard menu key is pressed, which is exactly the single entry point the UI
    /// library expects. The location is in screen pixels; the host works in logical client pixels.
    /// </summary>
    private bool OnContextMenu(IntPtr lParam)
    {
        var screen = new NativeMethods.POINT
        {
            X = NativeMethods.LowWord(lParam),
            Y = NativeMethods.HighWord(lParam),
        };

        // (-1, -1) means the keyboard asked for the menu. There is no per-control anchor to hang
        // it off here, so it opens at the pointer, which is where the user is looking.
        if (screen.X == -1 && screen.Y == -1 && !NativeMethods.GetCursorPos(out screen))
        {
            return false;
        }

        return _host.ProcessContextMenu(ScreenToLogical(screen.X, screen.Y));
    }

    /// <summary>
    /// Turns a <c>WM_CHAR</c> into text for the focused control, dropping the copies that belong to a
    /// composition commit and pairing a character that arrives in two messages.
    /// </summary>
    private void OnChar(IntPtr wParam)
    {
        var character = (char)(int)wParam;

        // A commit inserted its text through the ordinary text path, and the input method still turns
        // the same characters into WM_CHAR. Dropping the ones it owes is what stops a commit from
        // inserting twice.
        if (ConsumeCommittedChar(character))
        {
            return;
        }

        // WM_CHAR carries UTF-16 code units, so a character past the BMP arrives as two messages. The
        // high half is held until its partner arrives, which is what keeps such a character whole
        // instead of handing the host a lone surrogate.
        if (_pendingHighSurrogate is { } high)
        {
            _pendingHighSurrogate = null;

            if (char.IsLowSurrogate(character))
            {
                _host.ProcessTextInput(new string(new[] { high, character }));
                return;
            }

            // Not a pair, so the held unit was stray and is dropped; this character is handled alone.
        }

        if (char.IsHighSurrogate(character))
        {
            _pendingHighSurrogate = character;
            return;
        }

        if (char.IsControl(character) || char.IsLowSurrogate(character))
        {
            return;
        }

        _host.ProcessTextInput(character.ToString());
    }

    /// <summary>
    /// True when <paramref name="character"/> is the next one a commit has already inserted.
    /// </summary>
    /// <remarks>
    /// Matching is character by character rather than by count, so a WM_CHAR that is not the commit's
    /// own text clears the expectation and is delivered instead of being swallowed.
    /// </remarks>
    private bool ConsumeCommittedChar(char character)
    {
        if (_pendingCommitText.Length == 0)
        {
            return false;
        }

        if (_pendingCommitText[0] != character)
        {
            _pendingCommitText = string.Empty;
            return false;
        }

        _pendingCommitText = _pendingCommitText[1..];
        return true;
    }

    /// <summary>
    /// Answers what an input method asks about the caret. The emoji panel and the touch keyboard send
    /// <c>IMR_QUERYCHARPOSITION</c> before they decide where to appear, and a window that does not
    /// answer leaves them anchored to the window instead of to the insertion point.
    /// </summary>
    private unsafe IntPtr OnImeRequest(IntPtr hwnd, IntPtr wParam, IntPtr lParam)
    {
        // Only one request is answered here. Everything else belongs to the default handler, and
        // swallowing a request the backend does not implement would hide it.
        if ((uint)wParam != NativeMethods.ImrQueryCharPosition || lParam == IntPtr.Zero)
        {
            Win32ImeLog.Write($"  request wParam=0x{unchecked((uint)wParam):X4} is not IMR_QUERYCHARPOSITION: DefWindowProc");
            return NativeMethods.DefWindowProcW(hwnd, NativeMethods.WmImeRequest, wParam, lParam);
        }

        var size = (uint)sizeof(NativeMethods.IMECHARPOSITION);
        var position = (NativeMethods.IMECHARPOSITION*)lParam;

        // The caller sizes the structure it allocated. An incoming size below ours means it expects a
        // smaller one, so writing ours would run past its buffer; Gecko and Chromium both answer
        // nothing in that case rather than a structure the caller will discard.
        var incomingSize = position->dwSize;
        var incomingCharPos = position->dwCharPos;

        if (incomingSize < size)
        {
            Win32ImeLog.Write(
                $"  IMR_QUERYCHARPOSITION rejected: incoming dwSize={incomingSize} < {size} charPos={incomingCharPos}");
            return IntPtr.Zero;
        }

        if (!NativeMethods.GetClientRect(hwnd, out var client))
        {
            Win32ImeLog.Write("  IMR_QUERYCHARPOSITION: no client rectangle, DefWindowProc");
            return NativeMethods.DefWindowProcW(hwnd, NativeMethods.WmImeRequest, wParam, lParam);
        }

        var document = new NativeMethods.POINT();
        NativeMethods.ClientToScreen(hwnd, ref document);

        // A window with nothing focused still has to answer. The shell's fallback when it has no anchor
        // at all is the bottom-right corner of the screen, which is what a report of "the panel opens in
        // the corner" looks like, so the client area's top-left is the honest answer for a window whose
        // controls hold no caret.
        var anchored = TryGetImeCaret(out var caretScreen, out var lineHeight);
        var origin = anchored ? caretScreen : document;

        if (lineHeight <= 0)
        {
            lineHeight = Math.Max(1, (int)MathF.Round(Theme.DefaultFont.LineHeight * _scale));
        }

        if (Win32ImeLog.Enabled)
        {
            var focused = InputHost.FocusedControl;
            Win32ImeLog.Write(
                $"  focused={focused?.GetType().Name ?? "<none>"} "
                + $"popup={(GetKeyboardPopup() is null ? "no" : "yes")} "
                + $"caret={(anchored ? $"{caretScreen.X},{caretScreen.Y}" : "-")}");
        }

        if (!anchored)
        {
            Win32ImeLog.Write("  IMR_QUERYCHARPOSITION: nothing is focused, answering from the client origin");
        }

        // A diagnostic run can answer with fixed screen coordinates instead, which is what decides
        // whether the shell uses the point at all or places the panel somewhere of its own choosing.
        var testPoint = Win32ImeLog.TestPoint;
        if (testPoint is { } point)
        {
            origin = new NativeMethods.POINT { X = (int)point.X, Y = (int)point.Y };
        }

        // dwCharPos stays as the caller set it: it names a character of the composition, and this
        // library commits text rather than holding a composition string of its own. dwSize is never
        // shrunk below what the caller allocated.
        position->dwSize = Math.Max(incomingSize, size);
        position->pt = origin;
        position->cLineHeight = (uint)lineHeight;
        position->rcDocument = new NativeMethods.RECT
        {
            Left = document.X,
            Top = document.Y,
            Right = document.X + client.Right,
            Bottom = document.Y + client.Bottom,
        };

        Win32ImeLog.Write(
            $"  IMR_QUERYCHARPOSITION answered: in dwSize={incomingSize} charPos={incomingCharPos} -> "
            + $"pt={position->pt.X},{position->pt.Y} line={position->cLineHeight} "
            + $"doc={position->rcDocument.Left},{position->rcDocument.Top},{position->rcDocument.Right},{position->rcDocument.Bottom} "
            + $"size={position->dwSize} result={size} pointer={PointerText()}"
            + (testPoint is null ? string.Empty : $" testPoint={position->pt.X},{position->pt.Y} (KOLVIR_IME_TEST_POINT)"));

        // The size is how an application says it handled the request.
        return new IntPtr((int)size);
    }

    /// <summary>
    /// The control tree that owns the keyboard for this window: the innermost live popup's when a
    /// popup is open with something focusable in it, otherwise the window's own.
    /// </summary>
    /// <remarks>
    /// A popup is shown without activating, so Windows still considers this window the focused one and
    /// every input message arrives here. The caret and the composition, though, belong to the popup's
    /// tree - which is why an input method's questions are answered from there while one is open.
    /// </remarks>
    private UiHost InputHost => GetKeyboardPopup()?.Host ?? _host;

    /// <summary>The popup currently forwarding the keyboard, or null when the window has it.</summary>
    private Win32PopupWindow? GetKeyboardPopup() =>
        Win32PopupWindow.TryGetKeyboardPopup(_hwnd, out var popup) ? popup : null;

    /// <summary>
    /// The caret an input method should anchor to, in physical screen pixels, with the line height in
    /// device pixels. It comes from the popup's tree while a popup holds the keyboard, because that is
    /// where the user's caret is even though the owner window is the one Windows calls focused.
    /// </summary>
    private bool TryGetImeCaret(out NativeMethods.POINT screen, out int lineHeight)
    {
        if (GetKeyboardPopup() is { } popup && popup.TryGetImeCaret(out screen, out lineHeight))
        {
            return true;
        }

        screen = default;
        lineHeight = 0;

        if (!_host.TryGetCaretBounds(out var caret))
        {
            return false;
        }

        screen = LogicalToScreen(new SKPoint(caret.Left, caret.Top));

        var height = (_host.FocusedControl?.EffectiveFont ?? Theme.DefaultFont).LineHeight;
        if (height <= 0f)
        {
            height = caret.Height;
        }

        lineHeight = Math.Max(1, (int)MathF.Round(height * _scale));
        return true;
    }

    /// <summary>The caret in the client coordinates a composition form and the system caret take.</summary>
    private bool TryGetImeCaretClient(out int x, out int y, out int lineHeight)
    {
        if (!TryGetImeCaret(out var screen, out lineHeight))
        {
            x = 0;
            y = 0;
            return false;
        }

        NativeMethods.ScreenToClient(_hwnd, ref screen);
        x = screen.X;
        y = screen.Y;
        return true;
    }

    /// <summary>
    /// Keeps the thread's system caret on the focused control's insertion point.
    /// </summary>
    /// <remarks>
    /// The caret is created one pixel square and never shown - the library draws its own - so it exists
    /// only to answer the question "where is the insertion point" for anything that asks the thread
    /// rather than the window: an input method's candidate window, the emoji panel, the touch keyboard.
    /// A caret belongs to one window and a thread has one, so a second Kolvir window that takes the
    /// focus recreates it. This is a push, so it runs after every message rather than on a list of
    /// events: a key, a click, a composition step and a relayout can each move the caret.
    /// </remarks>
    private void SyncCaret()
    {
        if (_hwnd == IntPtr.Zero || !_hasKeyboardFocus)
        {
            return;
        }

        if (_caretWindow != _hwnd)
        {
            ReleaseCaret();
            NativeMethods.CreateCaret(_hwnd, IntPtr.Zero, 1, 1);
            _caretWindow = _hwnd;
        }

        if (!TryGetImeCaretClient(out var x, out var y, out _))
        {
            return;
        }

        if (x == _caretX && y == _caretY)
        {
            return;
        }

        NativeMethods.SetCaretPos(x, y);
        _caretX = x;
        _caretY = y;

        if (Win32ImeLog.Enabled)
        {
            var screen = new NativeMethods.POINT { X = x, Y = y };
            NativeMethods.ClientToScreen(_hwnd, ref screen);
            Win32ImeLog.Write(
                $"caret client={x},{y} screen={screen.X},{screen.Y} focus=0x{NativeMethods.GetFocus().ToInt64():X}");
        }

        // The composition window follows the caret from the moment there is one, not only while a
        // composition is running. The emoji panel reads this form, and an unset one sits at the client
        // origin - which is why the first open of a run landed at the window's top-left corner while
        // every later open, after our composition handler had written the form, landed at the caret.
        UpdateCompositionWindow(x, y);

        if (Win32ImeLog.ShowCaret && !_caretShown)
        {
            // Experiment 1: the only visibility signal a thread exposes is GUI_CARETBLINKING, which
            // ShowCaret sets. Nothing extra is drawn - the caret is still one pixel, under ours.
            _caretShown = NativeMethods.ShowCaret(_hwnd);
            Win32ImeLog.Write($"  ShowCaret -> {_caretShown} (KOLVIR_IME_SHOW_CARET)");
        }
    }

    /// <summary>
    /// Puts the input context's composition window at the caret with no composition active.
    /// </summary>
    /// <remarks>
    /// This runs only when the rounded caret point changed, so a message that did not move the caret
    /// costs nothing. The calls themselves are cheap - about 1.4 microseconds for
    /// <c>ImmGetContext</c>, <c>ImmSetCompositionWindow</c> and <c>ImmReleaseContext</c> together,
    /// measured on this machine - and a caret move is at most a few per second.
    /// </remarks>
    private void UpdateCompositionWindow(int x, int y)
    {
        var context = NativeMethods.ImmGetContext(_hwnd);
        if (context == IntPtr.Zero)
        {
            return;
        }

        try
        {
            PlaceCompositionWindow(context, x, y);
        }
        finally
        {
            NativeMethods.ImmReleaseContext(_hwnd, context);
        }
    }

    /// <summary>
    /// One line per IME message when the trace is on. This is what decides between "the application was
    /// never asked" and "it answered and was ignored", which are different problems with different
    /// fixes.
    /// </summary>
    private static void LogImeMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (!Win32ImeLog.Enabled || !IsImeMessage(message))
        {
            return;
        }

        var name = message switch
        {
            NativeMethods.WmImeSetContext => "WM_IME_SETCONTEXT",
            NativeMethods.WmImeStartComposition => "WM_IME_STARTCOMPOSITION",
            NativeMethods.WmImeEndComposition => "WM_IME_ENDCOMPOSITION",
            NativeMethods.WmImeComposition => "WM_IME_COMPOSITION",
            _ => "WM_IME_REQUEST",
        };

        Win32ImeLog.Write(
            $"{name} hwnd=0x{hwnd.ToInt64():X} focus=0x{NativeMethods.GetFocus().ToInt64():X} "
            + $"wParam=0x{unchecked((uint)wParam.ToInt64()):X4} lParam=0x{lParam.ToInt64():X}");
    }

    private static bool IsImeMessage(uint message) => message is
        NativeMethods.WmImeSetContext or NativeMethods.WmImeStartComposition
        or NativeMethods.WmImeEndComposition or NativeMethods.WmImeComposition
        or NativeMethods.WmImeRequest;

    /// <summary>The pointer position as text for the trace, or "?" when the system will not say.</summary>
    private static string PointerText() =>
        NativeMethods.GetCursorPos(out var pointer) ? $"{pointer.X},{pointer.Y}" : "?";

    /// <summary>
    /// One line every half second while tracing: what the thread's caret looks like right now and
    /// whether a composition is live. It proves the trace is alive, and it puts a timestamp on every
    /// moment of the run, so the instant the emoji panel was asked for can be found by looking for a gap
    /// with no IME line in it - which is positive evidence that the panel never messaged this process.
    /// The pointer is in the line because one hypothesis for a panel that lands in a fixed screen
    /// position is that it falls back to the mouse pointer, and a run can only be checked against that
    /// if the pointer is recorded at the same moments.
    /// </summary>
    private void WriteImeHeartbeat()
    {
        var info = new NativeMethods.GUITHREADINFO
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.GUITHREADINFO>(),
        };

        NativeMethods.GetGUIThreadInfo(0, ref info);

        Win32ImeLog.Write(
            $"heartbeat caretWindow=0x{info.hwndCaret.ToInt64():X} "
            + $"rcCaret={info.rcCaret.Left},{info.rcCaret.Top},{info.rcCaret.Right},{info.rcCaret.Bottom} "
            + $"focus=0x{NativeMethods.GetFocus().ToInt64():X} composing={_composing} "
            + $"caret=0x{_caretWindow.ToInt64():X} hasFocus={_hasKeyboardFocus} pointer={PointerText()}");
    }

    /// <summary>Destroys the thread's caret if this window is the one that created it.</summary>
    private void ReleaseCaret()
    {
        if (_caretWindow == IntPtr.Zero)
        {
            return;
        }

        NativeMethods.DestroyCaret();
        _caretWindow = IntPtr.Zero;
        _caretX = int.MinValue;
        _caretY = int.MinValue;
        _caretShown = false;
    }

    /// <summary>
    /// Stops the system drawing its own composition window, because the library draws the preedit
    /// itself, and leaves the rest of the message to the default handler.
    /// </summary>
    private IntPtr OnImeSetContext(IntPtr hwnd, IntPtr wParam, IntPtr lParam)
    {
        // The flag sits in the low 32 bits of the LPARAM and its value is unsigned, so the mask is
        // applied to the DWORD and the result widened back the way Windows fills an LPARAM.
        var flags = unchecked((uint)lParam.ToInt64()) & ~NativeMethods.IscShowUiCompositionWindow;
        return NativeMethods.DefWindowProcW(
            hwnd,
            NativeMethods.WmImeSetContext,
            wParam,
            new IntPtr(unchecked((int)flags)));
    }

    /// <summary>
    /// Asks the focused control to take a composition and, when it does, anchors the input method's
    /// window at the caret and tells it which font the field uses.
    /// </summary>
    private void OnImeStartComposition(IntPtr hwnd)
    {
        var host = InputHost;
        _composing = host.BeginComposition();
        _composingHost = _composing ? host : null;

        if (!_composing)
        {
            RefuseComposition(hwnd);
            return;
        }

        var context = NativeMethods.ImmGetContext(hwnd);
        if (context == IntPtr.Zero)
        {
            return;
        }

        try
        {
            PlaceCompositionWindow(context);
            SetCompositionFont(context);
        }
        finally
        {
            NativeMethods.ImmReleaseContext(hwnd, context);
        }
    }

    /// <summary>
    /// Tells the input method that the composition it just started is not wanted: the focused control
    /// refused it, and the input method has to take its own state and window down rather than keep
    /// them over a field that will never accept the text.
    /// </summary>
    /// <remarks>
    /// Declining in the host is invisible to the input method - it started a composition because it was
    /// asked to, and answering the message while keeping quiet leaves its window on screen over a
    /// read-only field. This is the one place a refusal is made audible. Saying this does not make the
    /// control refuse the *characters*: an input method that cancels still delivers what the user typed
    /// as ordinary text on the next key, and the field's own text-input path decides what to do with it.
    /// </remarks>
    private void RefuseComposition(IntPtr hwnd)
    {
        if (_refusingComposition)
        {
            // The cancel itself provoked another start message. Cancelling that too would be a loop,
            // and an unresponsive input method must not be able to ping-pong the window procedure.
            Win32ImeLog.Write(
                $"WM_IME_STARTCOMPOSITION refused while already refusing hwnd=0x{hwnd.ToInt64():X}: "
                + "another start arrived from the cancel and is not answered");
            return;
        }

        var context = NativeMethods.ImmGetContext(hwnd);
        if (context == IntPtr.Zero)
        {
            Win32ImeLog.Write($"WM_IME_STARTCOMPOSITION refused hwnd=0x{hwnd.ToInt64():X}: no input context to cancel on");
            return;
        }

        _refusingComposition = true;
        try
        {
            ImeComposition.Cancel(context);
            Win32ImeLog.Write($"WM_IME_STARTCOMPOSITION refused hwnd=0x{hwnd.ToInt64():X}: composition cancelled");
        }
        finally
        {
            _refusingComposition = false;
            NativeMethods.ImmReleaseContext(hwnd, context);
        }
    }

    /// <summary>
    /// Reads what the input method reports and routes it: the uncommitted text to the preedit, the
    /// committed text through the ordinary text path.
    /// </summary>
    private void OnImeComposition(IntPtr hwnd, IntPtr lParam)
    {
        var flags = unchecked((uint)lParam.ToInt64());
        var context = NativeMethods.ImmGetContext(hwnd);

        try
        {
            var source = ImeComposition;
            var host = _composingHost ?? InputHost;

            if ((flags & NativeMethods.GcsCompStr) != 0)
            {
                if (!_composing)
                {
                    // Some input methods report a composition without a start message first.
                    _composing = host.BeginComposition();
                    if (_composing)
                    {
                        _composingHost = host;
                    }
                }

                if (!_composing)
                {
                    // Nothing accepted this composition - read-only, disabled, or a control with no
                    // preedit - so the update belongs to nobody. Showing it would put uncommitted text
                    // over a field that will never take the commit.
                    Win32ImeLog.Write(
                        $"WM_IME_COMPOSITION dropped hwnd=0x{hwnd.ToInt64():X}: the focused control is not composing");
                    return;
                }

                host.UpdateComposition(source.CompositionString(context), source.CaretPosition(context));
            }

            if ((flags & NativeMethods.GcsResultStr) != 0)
            {
                if (!_composing)
                {
                    // A result for a composition this field refused. Inserting it would be text the
                    // field said it would not take, and the characters still arrive as WM_CHAR for a
                    // field that accepts ordinary input.
                    Win32ImeLog.Write(
                        $"WM_IME_COMPOSITION result dropped hwnd=0x{hwnd.ToInt64():X}: no live composition");
                    return;
                }

                var committed = source.ResultString(context);

                // The commit inserts the text, and the same characters are still on their way back as
                // WM_CHAR; remembering them is what lets OnChar drop that second copy.
                _pendingCommitText += committed;
                _composing = false;
                _composingHost = null;
                host.CommitComposition(committed);
            }

            if (_composing && context != IntPtr.Zero)
            {
                // The candidate window follows the caret, which the preedit has just moved.
                PlaceCompositionWindow(context);
            }
        }
        finally
        {
            if (context != IntPtr.Zero)
            {
                NativeMethods.ImmReleaseContext(hwnd, context);
            }
        }
    }

    /// <summary>
    /// Drops a live composition and tells the input method to abandon it as well. This is the Win32
    /// form of the GTK view resetting its input context after a key the library consumed: the input
    /// method never saw the key, so it must not carry a half-finished preedit into the next one.
    /// </summary>
    private void CancelImeComposition()
    {
        if (!_composing)
        {
            return;
        }

        _composing = false;

        var closing = _composingHost ?? InputHost;
        _composingHost = null;

        var context = NativeMethods.ImmGetContext(_hwnd);
        if (context != IntPtr.Zero)
        {
            try
            {
                ImeComposition.Cancel(context);
            }
            finally
            {
                NativeMethods.ImmReleaseContext(_hwnd, context);
            }
        }

        closing.CancelComposition();
    }

    /// <summary>
    /// Anchors the input method's window at the caret of the focused control: the host answers in
    /// logical client pixels and a composition form takes device pixels, so the window's scale is the
    /// only conversion.
    /// </summary>
    private void PlaceCompositionWindow(IntPtr context)
    {
        if (!TryGetImeCaretClient(out var x, out var y, out _))
        {
            return;
        }

        PlaceCompositionWindow(context, x, y);
    }

    /// <summary>Positions the input method's window at a point already in device client pixels.</summary>
    private static void PlaceCompositionWindow(IntPtr context, int x, int y)
    {
        var form = new NativeMethods.COMPOSITIONFORM
        {
            dwStyle = NativeMethods.CfsPoint,
            ptCurrentPos = new NativeMethods.POINT { X = x, Y = y },
        };

        NativeMethods.ImmSetCompositionWindow(context, ref form);
    }

    /// <summary>
    /// Tells the input method which font to draw its own window in, taken from the focused control so it
    /// matches the field rather than the system default.
    /// </summary>
    private unsafe void SetCompositionFont(IntPtr context)
    {
        if (InputHost.FocusedControl?.EffectiveFont is not { } font)
        {
            return;
        }

        var logFont = new NativeMethods.LOGFONTW
        {
            // The input method's window is drawn in device pixels, so the field's logical size is
            // scaled like everything else on this window.
            lfHeight = -(int)MathF.Round(font.Size * _scale),
            lfWeight = font.Weight,
            lfItalic = (byte)(font.Italic ? 1 : 0),
            lfCharSet = 1, // DEFAULT_CHARSET
        };

        // The struct is a local, so its address is stable for the call and the fixed buffer never needs
        // pinning. Passing the pointer keeps the struct blittable, which matters under NativeAOT.
        Win32LogFont.SetFaceName(&logFont, font.FamilyName);
        NativeMethods.ImmSetCompositionFontW(context, ref logFont);
    }

    private void UpdateHostSize()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        if (!NativeMethods.GetClientRect(_hwnd, out var client) || client.Right <= 0 || client.Bottom <= 0)
        {
            return;
        }

        var size = new SKSize(client.Right / _scale, client.Bottom / _scale);
        _clientSize = size;

        // The host is the authority on whether anything actually changed: _clientSize can already
        // hold this value because the model assigned ClientSize before the window existed, and in
        // that case the host has still never been told and the control tree has never been laid out.
        if (size == _host.ClientSize)
        {
            return;
        }

        _host.SetClientSize(size.Width, size.Height);
        _clientSizeChanged?.Invoke(this);
    }

    private void Invalidate()
    {
        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.InvalidateRect(_hwnd, IntPtr.Zero, false);
        }
    }

    /// <summary>Asks Windows to repaint just the part of the window the UI invalidated.</summary>
    /// <remarks>
    /// Invalidating the whole window would make every frame a whole frame, because the update
    /// region is added to the paint: Windows would hand back the entire client area on the next
    /// WM_PAINT, so the part that changed could never be smaller than everything.
    /// </remarks>
    private void InvalidatePending()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        var pending = _host.PendingUpdateBounds;
        var rect = new NativeMethods.RECT
        {
            Left = Math.Clamp((int)MathF.Floor(pending.Left * _scale), 0, _bufferWidth),
            Top = Math.Clamp((int)MathF.Floor(pending.Top * _scale), 0, _bufferHeight),
            Right = Math.Clamp((int)MathF.Ceiling(pending.Right * _scale), 0, _bufferWidth),
            Bottom = Math.Clamp((int)MathF.Ceiling(pending.Bottom * _scale), 0, _bufferHeight),
        };

        if (rect.Right > rect.Left && rect.Bottom > rect.Top)
        {
            NativeMethods.InvalidateRect(_hwnd, ref rect, false);
            return;
        }

        // Nothing has been measured yet, so there is no area to aim at. Losing the frame would be
        // worse than repainting the window.
        NativeMethods.InvalidateRect(_hwnd, IntPtr.Zero, false);
    }

    private SKPoint ToLogical(IntPtr lParam) =>
        new(NativeMethods.LowWord(lParam) / _scale, NativeMethods.HighWord(lParam) / _scale);

    /// <summary>Converts a point in screen pixels to the window's own logical pixels.</summary>
    /// <param name="screenX">The x coordinate, in screen pixels.</param>
    /// <param name="screenY">The y coordinate, in screen pixels.</param>
    /// <returns>The point relative to the window's top left corner, in logical pixels.</returns>
    /// <remarks>
    /// The window owns both halves of this: the origin it sits at and the scale factor it is drawn
    /// at. Two integers rather than a point type keep the conversion from publishing a piece of the
    /// backend's interop surface along with it.
    /// </remarks>
    public SKPoint ScreenToLogical(int screenX, int screenY)
    {
        var point = new NativeMethods.POINT { X = screenX, Y = screenY };
        NativeMethods.ScreenToClient(_hwnd, ref point);
        return new SKPoint(point.X / _scale, point.Y / _scale);
    }

    private static Modifiers CurrentModifiers()
    {
        var modifiers = Modifiers.None;

        if ((NativeMethods.GetKeyState(NativeMethods.VkShift) & 0x8000) != 0)
        {
            modifiers |= Modifiers.Shift;
        }

        if ((NativeMethods.GetKeyState(NativeMethods.VkControl) & 0x8000) != 0)
        {
            modifiers |= Modifiers.Control;
        }

        if ((NativeMethods.GetKeyState(NativeMethods.VkMenu) & 0x8000) != 0)
        {
            modifiers |= Modifiers.Alt;
        }

        return modifiers;
    }

    /// <summary>
    /// Win32 sends a separate double-click message, so successive presses are counted here to give
    /// the control tree the 1, 2, 3... sequence it expects.
    /// </summary>
    private int NextClickCount(IntPtr lParam)
    {
        var x = NativeMethods.LowWord(lParam);
        var y = NativeMethods.HighWord(lParam);
        var now = Environment.TickCount64;
        var slopX = NativeMethods.GetSystemMetrics(NativeMethods.SmCxDoubleClk) / 2;
        var slopY = NativeMethods.GetSystemMetrics(NativeMethods.SmCyDoubleClk) / 2;

        var withinTime = _clickCount > 0 && now - _lastClickTime <= NativeMethods.GetDoubleClickTime();
        var withinArea = Math.Abs(x - _lastClickX) <= slopX && Math.Abs(y - _lastClickY) <= slopY;

        _clickCount = withinTime && withinArea ? _clickCount + 1 : 1;
        _lastClickTime = now;
        _lastClickX = x;
        _lastClickY = y;
        return _clickCount;
    }

    private void ApplyCursor() => NativeMethods.SetCursor(CursorFor(_host.Cursor));

    private IntPtr CursorFor(Cursor cursor)
    {
        if (_cursors.TryGetValue(cursor, out var handle))
        {
            return handle;
        }

        var id = cursor switch
        {
            Cursor.Hand => NativeMethods.IdcHand,
            Cursor.IBeam => NativeMethods.IdcIBeam,
            Cursor.Cross => NativeMethods.IdcCross,
            Cursor.SizeAll => NativeMethods.IdcSizeAll,
            Cursor.SizeNS => NativeMethods.IdcSizeNs,
            Cursor.SizeWE => NativeMethods.IdcSizeWe,
            _ => NativeMethods.IdcArrow,
        };

        handle = NativeMethods.LoadCursorW(IntPtr.Zero, new IntPtr(id));
        _cursors[cursor] = handle;
        return handle;
    }

    private static Key MapKey(int virtualKey)
    {
        if (virtualKey is >= 0x41 and <= 0x5A)
        {
            return Key.A + (virtualKey - 0x41);
        }

        if (virtualKey is >= 0x30 and <= 0x39)
        {
            return Key.D0 + (virtualKey - 0x30);
        }

        return virtualKey switch
        {
            0x09 => Key.Tab,
            0x0D => Key.Enter,
            0x20 => Key.Space,
            0x1B => Key.Escape,
            0x08 => Key.Backspace,
            0x2E => Key.Delete,
            0x25 => Key.Left,
            0x27 => Key.Right,
            0x26 => Key.Up,
            0x28 => Key.Down,
            0x24 => Key.Home,
            0x23 => Key.End,
            0x21 => Key.PageUp,
            0x22 => Key.PageDown,
            _ => Key.None,
        };
    }

    private static float ScaleOf(uint dpi) => dpi > 0 ? dpi / 96f : 1f;

    private (int Width, int Height) OuterSizeFor(float clientWidth, float clientHeight)
    {
        var rect = new NativeMethods.RECT
        {
            Right = Math.Max((int)MathF.Round(clientWidth * _scale), 0),
            Bottom = Math.Max((int)MathF.Round(clientHeight * _scale), 0),
        };

        var dpi = (uint)MathF.Round(_scale * 96f);
        NativeMethods.AdjustWindowRectExForDpi(ref rect, StyleFor(), false, 0, dpi == 0 ? 96u : dpi);

        if (_chrome == WindowChrome.Borderless)
        {
            // The client is grown over the caption, so the top inset the frame would add is not part
            // of the window any more. rect.Top is that inset negated, so dropping it leaves rect.Bottom
            // as the whole height.
            return (rect.Right - rect.Left, rect.Bottom);
        }

        return (rect.Right - rect.Left, rect.Bottom - rect.Top);
    }

    private void EnsureBuffer(int width, int height)
    {
        if (_gpu is not null)
        {
            // Recorded, not acted on: the trace labels the frames around a size message.
            Win32PresentObservers.Current?.Queued();
            Win32PresentObservers.Sized();

            if (_gpu.Resize(width, height))
            {
                _bufferWidth = width;
                _bufferHeight = height;
                _bufferGeneration++;
                return;
            }

            // A resize that cannot rebuild the render target is as final as a lost context: keep the
            // window alive on the DIB rather than throwing from WM_SIZE.
            LoseGpu(invalidate: false);
        }
        else if (_useHardwareAcceleration && !_gpuUnavailable)
        {
            // The same rule the switch uses, through the same function: Auto buys the half-float surface
            // only where this display reports a path that could present above white. A linear surface on an
            // SDR path is memory spent on light the chain will clip, and deciding it here rather than in
            // the tier is what made creation and the switch disagree about one preference.
            var gpu = Win32Gfx.TryCreateAccelerated(
                _selectedAcceleration ?? Win32Gfx.DefaultChoice,
                hardwareAcceleration: true,
                _hdrPreference,
                DisplayHasHdrPath(),
                _hwnd,
                Win32GlProbe.Instance,
                Win32VulkanProbe.Instance,
                Win32D3D12Probe.Instance,
                width,
                height,
                out var reason);

            _gfxReason = reason;

            if (gpu is Win32D3D12Surface created)
            {
                // A tier built after the preference was set starts from it rather than deciding again
                // from scratch on the next renegotiation.
                created.HdrPreference = _hdrPreference;
                _preferenceSurface = created.WorkingSurfaceName;

                // Recorded so the report shows what creation bought for this preference and this display,
                // which is the pairing that once disagreed with the switch. Only an image that carries the
                // ladder has anything to record.
                if (KolvirHdrFeature.IsEnabled)
                {
                    Win32PresentObservers.Current?.Started(
                        _hdrPreference,
                        created.WorkingSurfaceName,
                        Win32D3D12Surface.ForceExtendedSurface
                            ? "KOLVIR_FORCE_SURFACE=extended, so the half-float surface was built whatever this display reports"
                            : DisplayHasHdrPath()
                                ? "this display reports a path an HDR rung could use"
                                : "this display reports gamma 2.2, so the SDR surface is the one the preference buys");
                }
            }

            if (gpu is not null)
            {
                ReleaseBuffer();
                _gpu = gpu;
                _bufferWidth = width;
                _bufferHeight = height;
                _bufferGeneration++;

                // The tier ran the present ladder while it was built, so this is the display the first
                // negotiation was made against.
                _presentMoves.Reset(NativeMethods.MonitorFromWindow(_hwnd, NativeMethods.MonitorDefaultToNearest));
                ReportAcceleration();
                return;
            }

            _gpuUnavailable = true;
        }

        EnsureCpuBuffer(width, height);
        ReportAcceleration();
    }

    /// <summary>
    /// Tells <see cref="IGpuAccelerationService"/> what this window is drawing with, so an application's
    /// settings list can show the live choice. Called when the drawing surface is decided and whenever
    /// the tier is lost.
    /// </summary>
    private void ReportAcceleration() => _application.Acceleration.Report(_gpu);

    /// <summary>
    /// Empties the active tier's Skia GPU resource cache from outside the paint path, and reports what
    /// the cache held on either side of it.
    /// </summary>
    /// <param name="tier">The tier that was purged, or the one that could not be.</param>
    /// <param name="before">What the cache held before the purge, in bytes.</param>
    /// <param name="after">What it held after the purge, in bytes.</param>
    /// <param name="limit">The most the cache may hold, in bytes.</param>
    /// <returns><see cref="Win32SkiaCacheRefusal.None"/> when a tier was purged, otherwise why not.</returns>
    /// <remarks>
    /// This exists to answer one question on real hardware: a drag-resize that settles above its
    /// baseline may be a cache refilling toward its budget or memory the purge cannot reach. Emptying
    /// the cache on demand and reading process memory either side of it is what separates the two, and
    /// it has to happen here because the tier owns the context and the thread rule.
    /// </remarks>
    internal Win32SkiaCacheRefusal TryPurgeSkiaCache(out string tier, out long before, out long after, out long limit)
    {
        tier = _gpu?.Tier ?? string.Empty;
        before = 0;
        after = 0;
        limit = 0;

        if (_gpu is not { } gpu)
        {
            return Win32SkiaCacheRefusal.CpuPath;
        }

        // The same thread rule the acceleration switch obeys, for the same reason: a GL context is
        // current on the thread that owns the window, and a purge elsewhere reaches the wrong one.
        if (_painting)
        {
            return Win32SkiaCacheRefusal.Painting;
        }

        if (!OnOwningThread())
        {
            return Win32SkiaCacheRefusal.WrongThread;
        }

        if (!gpu.TryGetSkiaCacheUsage(out before, out limit) || !gpu.PurgeSkiaCache())
        {
            return Win32SkiaCacheRefusal.NoContext;
        }

        gpu.TryGetSkiaCacheUsage(out after, out _);

        // The tier marks the retained contents undefined, so the next frame is a full paint rather
        // than a damage update over whatever the purge released.
        Invalidate();
        return Win32SkiaCacheRefusal.None;
    }

    /// <summary>
    /// Rebuilds this window's drawing surface so that it uses <paramref name="choice"/> from now on.
    /// </summary>
    /// <param name="choice">The tier to build, or the CPU path.</param>
    /// <param name="reason">One sentence saying what happened, filled in on success and on refusal.</param>
    /// <returns>True when the window is drawing with what was asked for afterwards.</returns>
    /// <remarks>
    /// <para>
    /// The old surface is dropped and a new one built at the current framebuffer size, which is the only
    /// way to change tiers: a swap chain cannot become a WGL context, and a WGL context cannot become a
    /// DIB. Everything above this line - the controls, their state, the retained damage - is untouched,
    /// so the window keeps looking like itself and merely misses the frames the rebuild takes.
    /// </para>
    /// <para>
    /// A request that cannot be honored is reported as a refusal even though the window is left working:
    /// it is drawn on the CPU path, which is not what was asked for. That is the honest answer for a
    /// caller that is about to show the user what they chose.
    /// </para>
    /// </remarks>
    internal bool TrySwitchAcceleration(Win32GfxChoice choice, out string reason)
    {
        if (_hwnd == IntPtr.Zero)
        {
            reason = "The window does not exist yet.";
            return false;
        }

        if (!OnOwningThread())
        {
            reason = "Acceleration can only be switched from the thread that owns the window.";
            return false;
        }

        int width = _bufferWidth;
        int height = _bufferHeight;

        if (width <= 0 || height <= 0)
        {
            // Nothing has been sized yet, so there is no surface to replace and nothing to contradict the
            // choice: the first paint builds it. The answer is optimistic for that reason alone - a later
            // paint that cannot build the tier falls back and reports it through ReportAcceleration.
            _selectedAcceleration = choice;
            _useHardwareAcceleration = !choice.CpuOnly;
            _gpuUnavailable = choice.CpuOnly;
            reason = string.Empty;
            return true;
        }

        // Whatever the old tier presented through, the window it presented on goes with it: a swap chain
        // keeps an HWND for good and a WGL context leaves its pixel format on the DC, so the new tier
        // needs a window with no history. Rebuilding the window is what a replacement costs. A press that
        // is in flight is ended first: the row being switched on is under the pointer, and the button-up
        // would otherwise go to a window that no longer exists.
        EndActiveGesture();

        if (RecreateWindow() is not { } presentation)
        {
            reason = "The window could not be rebuilt for the switch.";

            // The old window is still there, so it keeps drawing: the buffer and the tier are rebuilt on
            // it rather than leaving it with nothing.
            _gpuUnavailable = false;
            EnsureBuffer(width, height);
            return false;
        }

        _selectedAcceleration = choice;
        _useHardwareAcceleration = !choice.CpuOnly;
        _gpuUnavailable = choice.CpuOnly;
        _gfxReason = choice.CpuOnly ? "cpu (chosen)" : "cpu (not started)";

        EnsureBuffer(width, height);
        UpdateHostSize();

        // The frame on screen belonged to the window that was just thrown away, so the new one is
        // painted before it is shown: what comes back on screen is the finished frame, not a blank.
        Invalidate();
        NativeMethods.UpdateWindow(_hwnd);
        RestorePresentation(presentation);
        ReportAcceleration();

        if (!choice.CpuOnly && _gpu is null)
        {
            reason = $"Fell back to the CPU path: {_gfxReason}.";
            return false;
        }

        reason = _gpu is null ? "Now drawing on the CPU path." : $"Now drawing with {_gpu.Tier}.";
        return true;
    }

    /// <summary>How a window was being shown, so a replacement can be put back the same way.</summary>
    /// <param name="Previous">The window being replaced, still alive until the new one is on screen.</param>
    /// <param name="Left">The old window's screen x, which is where the replacement belongs.</param>
    /// <param name="Top">The old window's screen y.</param>
    /// <param name="Width">The old window's width.</param>
    /// <param name="Height">The old window's height.</param>
    /// <param name="Visible">Whether the window was on the screen.</param>
    /// <param name="Maximized">Whether it was maximised.</param>
    /// <param name="Minimized">Whether it was minimised.</param>
    /// <param name="Foreground">Whether it had the foreground.</param>
    /// <param name="Activated">Whether it was the active window of its thread.</param>
    /// <param name="Captured">Whether it held the mouse capture.</param>
    private readonly record struct WindowPresentation(
        IntPtr Previous,
        int Left,
        int Top,
        int Width,
        int Height,
        bool Visible,
        bool Maximized,
        bool Minimized,
        bool Foreground,
        bool Activated,
        bool Captured);

    /// <summary>
    /// Replaces the native window with a new, hidden one that carries no presentation history.
    /// </summary>
    /// <returns>How the old window was being shown, or null when it could not be replaced.</returns>
    /// <remarks>
    /// <para>
    /// This is the only way to take a window back from a swap chain. Once Direct3D 12 or Vulkan has
    /// presented through an HWND, releasing the chain does not give that window its GDI output back -
    /// invalidating it, a frame-changed window position, a full <c>RedrawWindow</c> and a
    /// <c>DWMWA_CLOAK</c> round-trip were all measured and none of them restore it - and a WGL context
    /// leaves a pixel format on the window's DC that can never be unset. A new HWND has neither.
    /// </para>
    /// <para>
    /// Everything bound to the old handle lets go while it still exists: popups owned by it, the native
    /// teardowns features registered, the GPU surface and the drawing buffer. The new window is made at
    /// the same place, size, style and owner, and is left hidden: the caller builds the new surface and
    /// puts the first frame into it before <see cref="RestorePresentation"/> shows the window again, so
    /// what the user sees come back is the finished frame. Hooks hear about it through
    /// <see cref="WindowPhase.NativeWindowRecreated"/>, which is where anything that registered against
    /// the old handle registers against the new one.
    /// </para>
    /// </remarks>
    private WindowPresentation? RecreateWindow()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return null;
        }

        var previous = _hwnd;

        var bounds = default(NativeMethods.RECT);
        NativeMethods.GetWindowRect(previous, out bounds);

        var presentation = new WindowPresentation(
            previous,
            bounds.Left,
            bounds.Top,
            Math.Max(bounds.Right - bounds.Left, 1),
            Math.Max(bounds.Bottom - bounds.Top, 1),
            NativeMethods.IsWindowVisible(previous),
            NativeMethods.IsZoomed(previous),
            NativeMethods.IsIconic(previous),
            NativeMethods.GetForegroundWindow() == previous,
            NativeMethods.GetActiveWindow() == previous,
            NativeMethods.GetCapture() == previous);

        // A visible window reports WS_VISIBLE in its style, and CreateWindowExW shows a window that
        // carries it - which runs the opening transition during creation, before the transitions
        // setting further down could apply to it. The replacement is created hidden instead, and shown
        // by RestorePresentation, so the setting is in force by the time the window is displayed.
        var style = (uint)NativeMethods.GetWindowLongPtrW(previous, NativeMethods.GwlStyle).ToInt64()
            & ~NativeMethods.WsVisible;

        // A maximised window reports the maximised rectangle from GetWindowRect, and a minimised one
        // reports somewhere off the bottom of the screen: neither is where the window belongs when it is
        // restored, so replacing one of those without the placement below leaves the replacement
        // restoring to the size it was maximised to rather than the size it had.
        var placement = default(NativeMethods.WINDOWPLACEMENT);
        placement.length = Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>();
        var placed = (presentation.Maximized || presentation.Minimized)
            && NativeMethods.GetWindowPlacement(previous, ref placement);

        // What was layered onto the old window comes off while the old window still exists.
        Win32PopupWindow.DismissForOwner(previous);
        ReleaseNativeTeardowns();
        ReleaseGpu();
        ReleaseBuffer();

        // Cleared first so the messages that arrive while the replacement is being created - and the
        // destroy that follows it - are not taken for this window's own.
        _hwnd = IntPtr.Zero;

        // Created where the old window is, so the only thing that could show a transition is the window
        // being shown - which is what the transitions setting below is for.
        var replacement = NativeMethods.CreateWindowExW(
            0,
            _className,
            _title,
            style,
            presentation.Left,
            presentation.Top,
            presentation.Width,
            presentation.Height,
            OwnerHandle,
            IntPtr.Zero,
            _moduleHandle,
            IntPtr.Zero);

        if (replacement == IntPtr.Zero)
        {
            // The old window is untouched and still works, so the switch is refused rather than
            // leaving the window with no surface at all; the caller rebuilds what was released.
            _hwnd = previous;
            return null;
        }

        _hwnd = replacement;

        _scale = ScaleOf(NativeMethods.GetDpiForWindow(_hwnd));

        if (placed)
        {
            // Applied while the window is hidden, so it sets the rectangle the window restores to
            // without displaying anything: the show still belongs to RestorePresentation, where the
            // transitions setting applies. rcNormalPosition is in the coordinates SetWindowPlacement
            // reads, so it goes back in unchanged.
            placement.showCmd = NativeMethods.SwHide;
            placement.flags = 0;
            NativeMethods.SetWindowPlacement(_hwnd, ref placement);
        }

        // Set before the window is ever shown, which is the state the docs describe it being read in.
        var transitions = NativeMethods.SetTransitionsDisabled(_hwnd, true);
        NativeMethods.SetDarkTitleBar(_hwnd, Theme.IsDarkMode);
        ApplyWindowColors();
        ApplyIcon();

        // The presenters were built around the old handle, so they are rebuilt around the new one.
        ContextMenuPresenter.Current = _useMenus
            ? new MenuPresenter()
            : new Win32ContextMenuPresenter(_hwnd, LogicalToScreen);

        if (Win32GlTrace.IsEnabled)
        {
            var restore = placed
                ? $"restore {placement.rcNormalPosition.Right - placement.rcNormalPosition.Left}x{placement.rcNormalPosition.Bottom - placement.rcNormalPosition.Top} kept"
                : "restore rect untouched";

            Win32GlTrace.Write(
                $"window replaced: 0x{previous:X} -> 0x{_hwnd:X} at {presentation.Width}x{presentation.Height}, created hidden={!NativeMethods.IsWindowVisible(_hwnd)}, transitions disabled -> 0x{transitions:X8}, {restore}");
        }

        return presentation;
    }

    /// <summary>
    /// Puts a replaced window on the screen the way the one it replaced was being shown, and then retires
    /// the old one.
    /// </summary>
    /// <param name="presentation">What <see cref="RecreateWindow"/> recorded.</param>
    /// <remarks>
    /// The replacement has already had DWM's transitions forcibly disabled, so showing it should not
    /// animate; the setting is left in place until the window is up, and then put back so the animations
    /// the user does ask for - minimising, restoring - behave as usual. The window that is being replaced
    /// has its transitions disabled too, immediately before it is destroyed, so its close does not
    /// animate either.
    /// </remarks>
    private void RestorePresentation(WindowPresentation presentation)
    {
        if (presentation.Visible)
        {
            var show = presentation.Minimized
                ? NativeMethods.SwShowMinNoActive
                : presentation.Maximized
                    ? NativeMethods.SwMaximize
                    : presentation.Foreground
                        ? NativeMethods.SwShow
                        : NativeMethods.SwShowNoActivate;

            NativeMethods.ShowWindow(_hwnd, show);
            NativeMethods.UpdateWindow(_hwnd);
        }

        if (presentation.Previous != IntPtr.Zero)
        {
            // The outgoing window is told the same thing, so its close is not animated either.
            var closing = NativeMethods.SetTransitionsDisabled(presentation.Previous, true);
            NativeMethods.DestroyWindow(presentation.Previous);

            if (Win32GlTrace.IsEnabled)
            {
                Win32GlTrace.Write($"window retired: transitions disabled -> 0x{closing:X8}");
            }
        }

        ApplyTopMost();

        if (presentation.Captured)
        {
            NativeMethods.SetCapture(_hwnd);
        }

        // A window that is created does not get the foreground on its own, and the one that had it has
        // just gone: the replacement is made active here, in the same step that removes the old one, so
        // the application keeps the keyboard and the focus it had.
        if (presentation.Foreground)
        {
            NativeMethods.SetForegroundWindow(_hwnd);
        }

        if (presentation.Foreground || presentation.Activated)
        {
            NativeMethods.SetActiveWindow(_hwnd);
            NativeMethods.SetFocus(_hwnd);
        }

        // The window is on the screen with its first frame in it, so the transitions the user does ask
        // for go back on: minimising and restoring it should behave like any other window.
        NativeMethods.SetTransitionsDisabled(_hwnd, false);

        // The replacement is on the screen and the old handle is about to go, so anything that reads
        // the handle hears first - including the frame clock's gate, which must ask the new window
        // for the next frame - and the window's hooks after it.
        _nativeWindowRecreated?.Invoke();

        if (_modelWindow is { } model)
        {
            RunWindowHooks(WindowPhase.NativeWindowRecreated, model);
        }
    }

    /// <summary>True when the calling thread is the one that created this window.</summary>
    /// <remarks>
    /// A Win32 window belongs to the thread that made it, and so does its drawing surface: rebuilding it
    /// from anywhere else is a violation of that rule rather than something to work around.
    /// </remarks>
    private bool OnOwningThread()
    {
        // The thread id is the call's return value; the out parameter is the *process* id, which is the
        // kind of thing worth saying out loud, because comparing that one to the calling thread's id is a
        // check that compiles, runs, and always says no.
        var ownerThread = NativeMethods.GetWindowThreadProcessId(_hwnd, out _);
        return ownerThread != 0 && ownerThread == NativeMethods.GetCurrentThreadId();
    }

    private void EnsureCpuBuffer(int width, int height)
    {
        if (_skia is not null && _bufferWidth == width && _bufferHeight == height)
        {
            return;
        }

        ReleaseBuffer();

        var info = new NativeMethods.BITMAPINFO();
        info.bmiHeader.biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>();
        info.bmiHeader.biWidth = width;
        info.bmiHeader.biHeight = -height; // Top-down rows match Skia's memory layout.
        info.bmiHeader.biPlanes = 1;
        info.bmiHeader.biBitCount = 32;
        info.bmiHeader.biCompression = NativeMethods.BiRgb;

        _dib = NativeMethods.CreateDIBSection(IntPtr.Zero, ref info, NativeMethods.DibRgbColors, out _dibBits, IntPtr.Zero, 0);
        if (_dib == IntPtr.Zero)
        {
            return;
        }

        _memoryDc = NativeMethods.CreateCompatibleDC(IntPtr.Zero);
        _previousBitmap = NativeMethods.SelectObject(_memoryDc, _dib);

        var imageInfo = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        _skia = SKSurface.Create(imageInfo, _dibBits, width * 4);

        if (_skia is null)
        {
            ReleaseBuffer();
            return;
        }

        _bufferWidth = width;
        _bufferHeight = height;
        _bufferGeneration++;
    }

    private void ReleaseBuffer()
    {
        _skia?.Dispose();
        _skia = null;

        if (_memoryDc != IntPtr.Zero)
        {
            if (_previousBitmap != IntPtr.Zero)
            {
                NativeMethods.SelectObject(_memoryDc, _previousBitmap);
                _previousBitmap = IntPtr.Zero;
            }

            NativeMethods.DeleteDC(_memoryDc);
            _memoryDc = IntPtr.Zero;
        }

        if (_dib != IntPtr.Zero)
        {
            NativeMethods.DeleteObject(_dib);
            _dib = IntPtr.Zero;
        }

        _dibBits = IntPtr.Zero;
        _bufferWidth = 0;
        _bufferHeight = 0;
    }

    /// <summary>
    /// Drops the accelerated stack - Vulkan or GL, whichever came up - and returns the window to its
    /// retained DIB. Used for a lost device or context, a failed present or a render target that cannot
    /// be rebuilt; the fallback lasts for the rest of this window's life rather than risking a stack
    /// that keeps failing.
    /// </summary>
    /// <param name="invalidate">Ask for a repaint, which the next WM_PAINT will satisfy with GDI.</param>
    private void LoseGpu(bool invalidate)
    {
        int width = _bufferWidth;
        int height = _bufferHeight;
        var tier = _gpu?.Tier ?? "gl";

        ReleaseGpu();
        _gpuUnavailable = true;
        _presentMoves.Reset(IntPtr.Zero);

        // The GL wording is what this line has always said; a Vulkan surface that dies names itself.
        _gfxReason = tier == "gl" ? "cpu (gl context lost)" : $"cpu ({tier} surface lost)";

        // The CPU buffer may be gone (it was released when the accelerated tier took over), so rebuild
        // it at the current framebuffer size before anything paints again.
        EnsureCpuBuffer(width, height);
        ReportAcceleration();

        if (invalidate)
        {
            Invalidate();
        }
    }

    private void ReleaseGpu()
    {
        _gpu?.Dispose();
        _gpu = null;
    }

    /// <summary>
    /// Erases the area Windows has decided is stale, in the window's own background colour.
    /// </summary>
    /// <remarks>
    /// Only the update region is filled, never the whole client area: this runs before the paint and
    /// the paint covers exactly that region, so anything outside it would be left as erase colour
    /// with no frame coming to correct it.
    /// </remarks>
    /// <param name="hdc">The device context Windows handed to <c>WM_ERASEBKGND</c>.</param>
    /// <returns>False when there is no brush to fill with, leaving the erase to the class background.</returns>
    private bool EraseBackground(IntPtr hdc)
    {
        var color = Win32EraseColor.Resolve(_host.Root, _clientSize, _host.EffectiveClearColor);

        // 0x00BBGGRR: a GDI brush takes Win32 colour order, not RGB.
        uint wanted = (uint)(color.Red | (color.Green << 8) | (color.Blue << 16));

        if (_eraseBrush == IntPtr.Zero || _eraseBrushColor != wanted)
        {
            ReleaseEraseBrush();

            _eraseBrush = NativeMethods.CreateSolidBrush(wanted);
            _eraseBrushColor = wanted;
        }

        if (_eraseBrush == IntPtr.Zero)
        {
            return false;
        }

        if (NativeMethods.GetUpdateRect(_hwnd, out var stale, false))
        {
            NativeMethods.FillRect(hdc, ref stale, _eraseBrush);
        }

        return true;
    }

    private void ReleaseEraseBrush()
    {
        if (_eraseBrush != IntPtr.Zero)
        {
            NativeMethods.DeleteObject(_eraseBrush);
            _eraseBrush = IntPtr.Zero;
        }
    }

    /// <inheritdoc />
    public void RunWindowHooks(WindowPhase phase, Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        // Remembered so that a native window replacement can re-run the hooks itself: the model's
        // window is the same object across a replacement, only the handle under it changed.
        _modelWindow = window;

        foreach (var hook in window.Services.GetServices<IWin32WindowHook>())
        {
            hook.OnPhase(phase, window, this);
        }
    }
}
