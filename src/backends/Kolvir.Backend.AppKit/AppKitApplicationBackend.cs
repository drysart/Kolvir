using System.Runtime.ExceptionServices;
using AppKit;
using CoreGraphics;
using Foundation;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Kolvir.Backend.AppKit;

/// <summary>
/// The AppKit half of <see cref="Application"/>: owns the <c>NSApplication</c>, the run loop,
/// the process-wide menu bar and the platform services every macOS window shares.
/// </summary>
/// <remarks>
/// <para>
/// macOS has one menu bar and one application delegate for the whole process, so both live here
/// rather than on a window. The active window's <see cref="MenuBar"/> is mirrored into
/// <c>NSApplication.MainMenu</c> whenever it changes or the active window changes, which is the
/// only place the macOS presentation of the model differs from Windows and Linux.
/// </para>
/// <para>
/// The loop is <c>NSApplication.Run</c>. Modal work re-enters it - a modal window with
/// <c>RunModalForWindow</c>, a dialog with its own modal session - which is the same run loop in a
/// modal mode, so queued <see cref="Invoke"/> work keeps flowing while a dialog is open.
/// </para>
/// </remarks>
public sealed class AppKitApplicationBackend : IApplicationBackend, IAppKitAccelerationTarget
{
    private Action<object>? _activated;
    private Action<object, SecondInstanceEventArgs>? _secondInstance;
    /// <summary>How often queued work is drained and the system appearance re-read.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private readonly Queue<Action> _pending = new();
    private readonly object _pendingGate = new();
    private readonly List<AppKitWindowBackend> _windows = [];
    private readonly object _windowsGate = new();

    private AppKitAppDelegate? _appDelegate;
    private InstanceLock? _instanceLock;
    private NSTimer? _pollTimer;
    private NSTimer? _idleTimer;
    private AppKitWindowBackend? _activeWindow;
    private int _uiThreadId;
    private int _exitCode;
    private int _modalDepth;
    private bool _initialized;
    private bool _shutDown;

    /// <summary>Creates the backend. Nothing touches AppKit until <see cref="Initialize"/>.</summary>
    public AppKitApplicationBackend() => _uiThreadId = Environment.CurrentManagedThreadId;

    /// <summary>The application this backend belongs to, or null before <see cref="Initialize"/>.</summary>
    public Application? Application { get; private set; }

    /// <summary>
    /// The macOS light/dark preference, as the application will see it.
    /// </summary>
    /// <remarks>
    /// Exposed because the palette sometimes has to be right before an <see
    /// cref="Application"/> exists: the harness's headless <c>--render</c> mode paints through
    /// the headless backend, which installs no system theme, so the host applies this one itself.
    /// </remarks>
    public ISystemTheme SystemTheme { get; } = new AppKitSystemTheme();

    /// <inheritdoc />
    public void Initialize(Application application)
    {
        ArgumentNullException.ThrowIfNull(application);

        Application = application;
        _uiThreadId = Environment.CurrentManagedThreadId;

        // Registers the managed/Objective-C bridge. Nothing AppKit related works before this.
        NSApplication.Init();

        var native = NSApplication.SharedApplication;
        native.ActivationPolicy = NSApplicationActivationPolicy.Regular;

        // The delegate must stay rooted: AppKit holds an unretained reference to it.
        _appDelegate = new AppKitAppDelegate(this);
        native.Delegate = _appDelegate;

        // Windows are created and shown before Run is entered, which is earlier than AppKit
        // finishes launching on its own. Finishing the launch here means the windows that follow
        // are ordered in normally instead of waiting for a launch that has not happened yet.
        native.FinishLaunching();

        // A Mac has one icon for the whole process: the Dock tile and the app switcher read this.
        // It is also the only way to set it without shipping an .icns in the bundle.
        if (AppKitIcons.Create(application.Options.Icon) is { } applicationIcon)
        {
            native.ApplicationIconImage = applicationIcon;
        }

        if (SystemTheme is AppKitSystemTheme theme)
        {
            theme.AddChangedHandler(OnSystemThemeChanged);
        }

        // A popup needs a parent window to be a child of, which only exists once the application
        // has started, so the service is installed here rather than with the other adapters.
        PopupService.Current = new AppKitPopupService();

        _initialized = true;
        RebuildMenuBar();
    }

    /// <inheritdoc />
    public int Run()
    {
        _uiThreadId = Environment.CurrentManagedThreadId;

        if (!_initialized)
        {
            return -1;
        }

        StartPollTimer();
        NSApplication.SharedApplication.Run();
        return _exitCode;
    }

    /// <inheritdoc />
    /// <remarks>
    /// AppKit already routes a Dock or Finder launch to the running application, so this only
    /// covers a second launch of the executable itself, which starts a new process. A Finder launch
    /// arrives through <see cref="AppKitAppDelegate.ApplicationShouldHandleReopen"/> instead.
    /// </remarks>
    public bool TryClaimSingleInstance()
    {
        _instanceLock = InstanceLock.Acquire(
            Application?.InstanceKey ?? nameof(Application),
            Application?.Options.ResolveCommandLine() ?? []);

        if (_instanceLock is null)
        {
            return false;
        }

        _instanceLock.AddSecondInstanceHandler((_, e) => _secondInstance?.Invoke(this, e));
        return true;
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
    public IDisposable AddSecondInstanceHandler(Action<object, SecondInstanceEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _secondInstance += handler;
        return new HandlerToken<Action<object, SecondInstanceEventArgs>>(RemoveSecondInstanceHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddSecondInstanceHandler"/> added.</summary>
    public void RemoveSecondInstanceHandler(Action<object, SecondInstanceEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _secondInstance -= handler;
    }

    /// <inheritdoc />
    public bool HasPendingWork
    {
        get
        {
            lock (_pendingGate)
            {
                return _pending.Count > 0;
            }
        }
    }

    /// <inheritdoc />
    public void RequestIdle()
    {
        if (!_initialized || _shutDown || _idleTimer is not null)
        {
            return;
        }

        // One-shot in effect: the timer invalidates itself the first time it fires. A 1 ms delay
        // lets the run loop deliver queued input and any frame the previous idle pass requested
        // first; RunIdle also refuses to run while Kolvir still has work pending.
        _idleTimer = NSTimer.CreateRepeatingTimer(TimeSpan.FromMilliseconds(1), _ => OnIdleTimer());
        NSRunLoop.Main.AddTimer(_idleTimer, NSRunLoopMode.Common);
    }

    /// <inheritdoc />
    public void Quit(int exitCode)
    {
        _exitCode = exitCode;

        if (!_initialized)
        {
            return;
        }

        var native = NSApplication.SharedApplication;

        // A modal session owns the loop while it runs, so ending the loop means ending that
        // session first; Stop alone would not be seen until the session returned.
        if (_modalDepth > 0)
        {
            native.AbortModal();
        }

        native.Stop(native);
        WakeUp();
    }

    /// <summary>
    /// Posts an empty application-defined event so a blocked run loop comes back around and
    /// notices <see cref="NSApplication.Stop"/>.
    /// </summary>
    /// <remarks>
    /// <c>-stop:</c> only clears a flag that <c>-run</c> checks between events. The loop is parked
    /// inside the run loop source waiting for the next event, and stopping the application does not
    /// generate one, so without a wake-up the loop stays parked and the process never exits.
    /// </remarks>
    private static void WakeUp()
    {
        using var wake = NSEvent.OtherEvent(
            NSEventType.ApplicationDefined,
            CGPoint.Empty,
            0,
            0,
            0,
            null!,
            0,
            IntPtr.Zero,
            IntPtr.Zero);

        NSApplication.SharedApplication.PostEvent(wake, true);
    }

    /// <inheritdoc />
    public void Invoke(Action action, bool synchronous)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (synchronous && Environment.CurrentManagedThreadId == _uiThreadId)
        {
            action();
            return;
        }

        if (!synchronous)
        {
            lock (_pendingGate)
            {
                _pending.Enqueue(action);
            }

            Wake();
            return;
        }

        using var completed = new ManualResetEventSlim();
        ExceptionDispatchInfo? failure = null;

        lock (_pendingGate)
        {
            _pending.Enqueue(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    failure = ExceptionDispatchInfo.Capture(ex);
                }
                finally
                {
                    completed.Set();
                }
            });
        }

        Wake();
        completed.Wait();
        failure?.Throw();
    }

    /// <inheritdoc />
    /// <remarks>
    /// macOS honours a sub-millisecond interval on a pool timer, so the portable wait is already
    /// as precise as anything the display can show.
    /// </remarks>
    public ITimerBackend CreateTimer(Action tick) => new ThreadPoolTimerBackend(tick);

    /// <inheritdoc />
    public IWindowBackend CreateWindow(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        var backend = new AppKitWindowBackend(this, window);

        lock (_windowsGate)
        {
            _windows.Add(backend);
        }

        return backend;
    }

    /// <inheritdoc />
    public void RegisterServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(this);
        services.AddSingleton<AppKitClipboard>();
        services.AddSingleton<IClipboard>(static provider => provider.GetRequiredService<AppKitClipboard>());
        services.AddSingleton<AppKitLauncher>();
        services.AddSingleton<ILauncher>(static provider => provider.GetRequiredService<AppKitLauncher>());
        services.AddSingleton(SystemTheme);
        services.AddSingleton<IDialogService, AppKitDialogService>();

        // The frame facility is per window and only exists while something is registered, so this
        // is the weak registration: the instance is created when a window first asks for it, and a
        // window that never animates never asks. It is registered as the interface a consumer
        // resolves rather than as its own type, and the type itself is internal to this assembly.
        services.AddWindowScoped<IFrameRequestManager>(static (window, _) =>
            window.Backend is AppKitWindowBackend backend
                ? new AppKitFrameRequestManager(backend)
                : throw new InvalidOperationException(
                    "An AppKit frame request manager needs an AppKit window."));

        // Over the CPU-only default the core registered: this backend can enumerate real GPUs, and it
        // owns the windows a switch has to rebuild.
        Acceleration = new AppKitGpuAccelerationService(this);
        services.AddSingleton(Acceleration);
        services.AddSingleton<IGpuAccelerationService>(Acceleration);
    }

    /// <summary>
    /// What this process can draw with, shared by every window so that they all report into one answer.
    /// </summary>
    /// <remarks>
    /// Windows are created outside the container - the application asks its backend for each one - so the
    /// backend holds this rather than each window resolving its own copy. It is registered as a singleton
    /// as well, so an application reaching <see cref="IGpuAccelerationService"/> through
    /// <see cref="Application.Services"/> gets this same instance and sees what the windows report.
    /// </remarks>
    internal AppKitGpuAccelerationService Acceleration { get; private set; } = new();

    /// <summary>
    /// Switches every open window to <paramref name="option"/>, which is what a live change of
    /// acceleration costs here: one rebuilt Metal layer per window.
    /// </summary>
    /// <param name="option">The choice, already known to be one this machine offers.</param>
    /// <param name="reason">One sentence saying what happened. Never null.</param>
    /// <returns>True when every window is drawing with <paramref name="option"/> afterwards.</returns>
    /// <remarks>
    /// AppKit is not thread safe, and every window here belongs to the main thread, so this only works
    /// when it is called from there - which is where a click handler runs. A window that refuses leaves
    /// the refusal's sentence in <paramref name="reason"/> and the earlier windows switched; with no
    /// window open at all the choice is simply recorded, and the next window starts with it.
    /// </remarks>
    bool IAppKitAccelerationTarget.Apply(GpuAccelerationOption option, out string reason)
    {
        AppKitWindowBackend[] windows;

        lock (_windowsGate)
        {
            windows = [.. _windows];
        }

        if (windows.Length == 0)
        {
            reason = $"No window is open; {option.Name} will be used by the next one.";
            return true;
        }

        if (!NSThread.IsMain)
        {
            reason = "Acceleration can only be switched from the main thread.";
            return false;
        }

        reason = string.Empty;
        var all = true;

        foreach (var window in windows)
        {
            if (!window.TrySwitchAcceleration(option, out var windowReason))
            {
                all = false;

                if (reason.Length == 0)
                {
                    reason = windowReason;
                }
            }
        }

        if (all)
        {
            reason = $"{windows.Length} window(s) now using {option.Name}.";
        }

        return all;
    }

    /// <inheritdoc />
    public IReadOnlyList<Screen> GetScreens()
    {
        var screens = new List<Screen>();

        NSScreen[]? native;
        try
        {
            native = NSScreen.Screens;
        }
        catch (Exception)
        {
            // No window server - a service, a CI agent, an ssh session. Reported below as one
            // synthetic display so a window still has somewhere to centre itself.
            native = null;
        }

        if (native is null || native.Length == 0)
        {
            screens.Add(new Screen(
                new SKRect(0f, 0f, 1920f, 1080f),
                new SKRect(0f, 0f, 1920f, 1055f),
                1f,
                isPrimary: true));

            return screens;
        }

        // AppKit's screen space has its origin at the bottom left of the primary display and y
        // growing up; the library's is top-left and y down. Converting against the primary
        // display's height is what makes a second display stacked above it report a negative y,
        // which is what the library expects.
        var primaryHeight = native[0].Frame.Height;

        for (var i = 0; i < native.Length; i++)
        {
            screens.Add(ToScreen(native[i], primaryHeight, isPrimary: i == 0));
        }

        return screens;
    }

    /// <inheritdoc />
    public void RunApplicationHooks(ApplicationPhase phase, Application application)
    {
        // Empty on purpose: this backend declares no typed application hooks yet.
    }

    /// <inheritdoc />
    public void Shutdown()
    {
        if (_shutDown)
        {
            return;
        }

        _shutDown = true;

        _instanceLock?.Dispose();
        _instanceLock = null;

        StopPollTimer();
        StopIdleTimer();

        lock (_pendingGate)
        {
            _pending.Clear();
        }

        lock (_windowsGate)
        {
            _windows.Clear();
        }

        _activeWindow = null;

        if (SystemTheme is AppKitSystemTheme theme)
        {
            theme.RemoveChangedHandler(OnSystemThemeChanged);
        }

        if (_appDelegate is not null)
        {
            NSApplication.SharedApplication.Delegate = null!;
            _appDelegate.Dispose();
            _appDelegate = null;
        }

        ContextMenuPresenter.Current = null;

        if (PopupService.Current is AppKitPopupService)
        {
            PopupService.Current = null;
        }

        if (ReferenceEquals(Kolvir.SystemTheme.Current, SystemTheme))
        {
            Kolvir.SystemTheme.Current = null;
        }

        _initialized = false;
    }

    /// <summary>The primary display, as <see cref="IWindowBackend.Screen"/> needs before a window exists.</summary>
    internal Screen PrimaryScreen
    {
        get
        {
            var screens = GetScreens();

            foreach (var screen in screens)
            {
                if (screen.IsPrimary)
                {
                    return screen;
                }
            }

            return screens[0];
        }
    }

    /// <summary>The window that currently has focus, or null when none does.</summary>
    internal AppKitWindowBackend? ActiveWindow => _activeWindow;

    /// <summary>The menu bar the process should show right now, or null for the standard one.</summary>
    internal MenuBar? MenuBarForActiveWindow()
    {
        if (_activeWindow is { } active)
        {
            return active.MenuBar;
        }

        // Nothing is focused - during startup, or after the last window closed but before the
        // loop ended - so the first window's bar stands in for the active one.
        lock (_windowsGate)
        {
            return _windows.Count > 0 ? _windows[0].MenuBar : null;
        }
    }

    /// <summary>Replaces <c>NSApplication.MainMenu</c> with the active window's menu bar.</summary>
    internal void RebuildMenuBar()
    {
        if (!_initialized)
        {
            return;
        }

        NSApplication.SharedApplication.MainMenu = AppKitMenuBar.Build(
            Application?.Options.ApplicationName ?? "Kolvir",
            MenuBarForActiveWindow(),
            this);
    }

    /// <summary>Records that <paramref name="window"/> became the active window.</summary>
    internal void NotifyWindowActivated(AppKitWindowBackend window)
    {
        if (ReferenceEquals(_activeWindow, window))
        {
            return;
        }

        _activeWindow = window;

        // A context menu is anchored to the view that shows it, so the presenter follows the
        // active window rather than being installed once per window.
        ContextMenuPresenter.Current = window.Presenter;
        RebuildMenuBar();
    }

    /// <summary>Records that <paramref name="window"/> stopped being the active window.</summary>
    internal void NotifyWindowDeactivated(AppKitWindowBackend window)
    {
        if (ReferenceEquals(_activeWindow, window))
        {
            _activeWindow = null;
        }
    }

    /// <summary>Drops a disposed window from the bookkeeping the menu bar and screens rely on.</summary>
    internal void RemoveWindow(AppKitWindowBackend window)
    {
        lock (_windowsGate)
        {
            _windows.Remove(window);
        }

        if (ReferenceEquals(_activeWindow, window))
        {
            _activeWindow = null;
        }

        if (ReferenceEquals(ContextMenuPresenter.Current, window.Presenter))
        {
            ContextMenuPresenter.Current = null;
        }

        RebuildMenuBar();
    }

    /// <summary>
    /// Feeds one of the standard editing accelerators into the active window, so the focused
    /// control handles it exactly as it would a real key press. AppKit consumes a menu's key
    /// equivalent before the view ever sees it, so the Edit menu has to route these itself.
    /// </summary>
    internal void SendAccelerator(Key key)
    {
        if (_activeWindow is { } window)
        {
            // The view never saw the key, so the input method did not either: a composition that
            // was live when the menu took it has to be taken down here.
            window.ResetInputComposition();

            // Nothing synthesises a repeat, and a menu key equivalent is one press by definition.
            window.Host.ProcessKeyDown(key, Modifiers.Control, isRepeat: false);
        }
    }

    /// <summary>Ends the application through the model, so every window gets to cancel the close.</summary>
    internal void RequestExit()
    {
        if (Application is { } application)
        {
            application.Exit();
            return;
        }

        NSApplication.SharedApplication.Stop(NSApplication.SharedApplication);
        WakeUp();
    }

    /// <summary>Called when AppKit asks the process to terminate, which includes logging out.</summary>
    internal void OnTerminationRequested()
    {
        // The model owns shutdown, so a quit closes the windows itself and ends the loop with
        // Stop; AppKit's own termination is cancelled. A window that refuses leaves the
        // application running, which is the whole point of asking it first.
        RequestExit();
    }

    /// <summary>
    /// Called when the user asks for the application again - a Dock icon click, a Finder launch or
    /// <c>open -a</c> - rather than when one of its windows is activated.
    /// </summary>
    internal void OnReopen()
    {
        var native = NSApplication.SharedApplication;

        // A Dock click on a hidden application unhides it first: ordering a window in while the
        // application is hidden would leave it invisible.
        if (native.Hidden)
        {
            native.Unhide(native);
        }

        _activated?.Invoke(this);
    }

    internal void EnterModal() => _modalDepth++;

    internal void ExitModal() => _modalDepth = Math.Max(_modalDepth - 1, 0);

    /// <summary>Converts one AppKit screen into the library's logical, y-down space.</summary>
    internal static Screen ToScreen(NSScreen screen, double primaryHeight, bool isPrimary)
    {
        var frame = screen.Frame;
        var visible = screen.VisibleFrame;

        return new Screen(
            ToLogical(frame, primaryHeight),
            ToLogical(visible, primaryHeight),
            (float)screen.BackingScaleFactor,
            isPrimary,
            RefreshRateOf(screen));
    }

    /// <summary>
    /// The display's refresh rate in Hz, or null when AppKit does not report one. AppKit reports
    /// the fastest rate the display supports, which is what a ProMotion panel should animate at.
    /// </summary>
    private static float? RefreshRateOf(NSScreen screen)
    {
        var rate = screen.MaximumFramesPerSecond;
        return rate > 0 ? (float)rate : null;
    }

    /// <summary>The display a window is on, in logical units.</summary>
    internal static Screen? ScreenForWindow(NSWindow window)
    {
        var screen = window.Screen;
        if (screen is null)
        {
            return null;
        }

        var all = NSScreen.Screens;
        var primaryHeight = all is { Length: > 0 } ? all[0].Frame.Height : screen.Frame.Height;
        var isPrimary = all is { Length: > 0 } && ReferenceEquals(all[0], screen);

        return ToScreen(screen, primaryHeight, isPrimary);
    }

    /// <summary>The top-left corner of <paramref name="window"/>, in the library's logical space.</summary>
    internal static SKPoint LocationOf(NSWindow window) => ToLogical(window.Frame, PrimaryHeightFor(window)).Location;

    /// <summary>
    /// The top-left corner of <paramref name="window"/>'s content, in the library's logical space -
    /// the origin the portable layer's client coordinates are measured from.
    /// </summary>
    /// <remarks>
    /// ContentLayoutRect is in window space with its origin at the frame's bottom left, so the
    /// distance from the top of the frame down to the top of the content is what turns it into an
    /// offset from the window's top left corner.
    /// </remarks>
    internal static SKPoint ClientOriginOf(NSWindow window)
    {
        var content = window.ContentLayoutRect;
        var origin = LocationOf(window);
        var contentTop = window.Frame.Height - content.Y - content.Height;

        return new SKPoint((float)(origin.X + content.X), (float)(origin.Y + contentTop));
    }

    /// <summary>The AppKit frame for a window at <paramref name="location"/> with a content size of <paramref name="contentSize"/>.</summary>
    internal static CGRect FrameFor(SKPoint location, SKSize contentSize, double primaryHeight) => new(
        location.X,
        primaryHeight - location.Y - contentSize.Height,
        contentSize.Width,
        contentSize.Height);

    /// <summary>The height of the primary display, which is the axis AppKit's screen space grows up from.</summary>
    internal static double PrimaryHeightFor(NSWindow window)
    {
        var screens = NSScreen.Screens;
        return screens is { Length: > 0 } ? screens[0].Frame.Height : window.Frame.Height;
    }

    private static SKRect ToLogical(CGRect rect, double primaryHeight) => new(
        (float)rect.X,
        (float)(primaryHeight - rect.Y - rect.Height),
        (float)(rect.X + rect.Width),
        (float)(primaryHeight - rect.Y));

    /// <summary>
    /// Hands the queued work to the main thread. This is the immediate path; the poll timer is the
    /// backstop for the run loop modes that do not service it, such as a live resize.
    /// </summary>
    private void Wake()
    {
        if (!_initialized)
        {
            // Nothing is draining yet: Run has not been entered, so the queue waits for it.
            return;
        }

        NSApplication.SharedApplication.BeginInvokeOnMainThread(Drain);
    }

    private void Drain()
    {
        while (true)
        {
            Action next;

            lock (_pendingGate)
            {
                if (_pending.Count == 0)
                {
                    return;
                }

                next = _pending.Dequeue();
            }

            next();
        }
    }

    private void StartPollTimer()
    {
        if (_pollTimer is not null)
        {
            return;
        }

        // Repeating, and not scheduled: the run loop is the one that starts it, in common modes, so
        // it keeps firing while a modal dialog or a live resize owns the loop, which is what keeps
        // queued work - including control timers - running there.
        _pollTimer = NSTimer.CreateRepeatingTimer(PollInterval, _ => OnPoll());
        NSRunLoop.Main.AddTimer(_pollTimer, NSRunLoopMode.Common);
    }

    private void StopPollTimer()
    {
        if (_pollTimer is null)
        {
            return;
        }

        _pollTimer.Invalidate();
        _pollTimer.Dispose();
        _pollTimer = null;
    }

    private void StopIdleTimer()
    {
        if (_idleTimer is null)
        {
            return;
        }

        _idleTimer.Invalidate();
        _idleTimer.Dispose();
        _idleTimer = null;
    }

    private void OnIdleTimer()
    {
        StopIdleTimer();

        if (Application?.RunIdle() == false && Application is { IsWorkPending: true, HasIdleHandlers: true })
        {
            bool pending;

            lock (_pendingGate)
            {
                pending = _pending.Count > 0;
            }

            // The run loop can service this timer before the queued callbacks it just posted; keep
            // one short retry alive for those. A pending frame asks for the next pass after it paints.
            if (pending)
            {
                RequestIdle();
            }
        }
    }

    private void OnPoll()
    {
        Drain();

        (SystemTheme as AppKitSystemTheme)?.Poll();

        AppKitWindowBackend[] windows;
        lock (_windowsGate)
        {
            windows = [.. _windows];
        }

        foreach (var window in windows)
        {
            window.ReportStatistics();
        }
    }

    private void OnSystemThemeChanged(object sender)
    {
        // A forced palette is an explicit choice, so the system must not override it.
        if (Application?.Options.ForcedDarkMode is not null)
        {
            return;
        }

        if (ReferenceEquals(Kolvir.SystemTheme.Current, SystemTheme))
        {
            Kolvir.SystemTheme.Refresh();
        }
    }

    /// <summary>
    /// The application delegate. It exists so AppKit's lifecycle decisions are made by the model
    /// rather than by AppKit's defaults, which assume a single window application.
    /// </summary>
    private sealed class AppKitAppDelegate : NSApplicationDelegate
    {
        private readonly AppKitApplicationBackend _application;

        public AppKitAppDelegate(AppKitApplicationBackend application) => _application = application;

        /// <summary>
        /// AppKit would otherwise end the process when the last window closes. Whether that ends
        /// the application is <see cref="ShutdownMode"/>'s decision, so it is declined here.
        /// </summary>
        public override bool ApplicationShouldTerminateAfterLastWindowClosed(NSApplication sender) => false;

        public override NSApplicationTerminateReply ApplicationShouldTerminate(NSApplication sender)
        {
            _application.OnTerminationRequested();
            return NSApplicationTerminateReply.Cancel;
        }

        /// <summary>
        /// A Dock click or a Finder launch on an application that is already running. Returning
        /// true lets AppKit do its own default work; the model decides what "come forward" means.
        /// </summary>
        public override bool ApplicationShouldHandleReopen(NSApplication sender, bool hasVisibleWindows)
        {
            _application.OnReopen();
            return true;
        }
    }
}
