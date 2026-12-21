using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;

namespace Kolvir;

/// <summary>
/// Owns the message loop, the window list and the platform services. One per process;
/// <see cref="Current"/> is the ambient handle controls and services use to reach it.
/// </summary>
/// <remarks>
/// <para>
/// The application is the composition root: it builds the service container from the backend's
/// platform services plus the application's own registrations, then runs the backend's loop. Every
/// public member is UI-thread only, except <see cref="DebugPaint"/>; <see cref="Invoke"/> and
/// <see cref="BeginInvoke"/> are the only cross-thread entry points. For the duration of
/// <see cref="Run()"/> a
/// <see cref="System.Threading.SynchronizationContext"/> is installed over those two, so an
/// <c>await</c> in application code resumes on the UI thread; it is removed when the loop ends.
/// </para>
/// <para>
/// Disposing the application is the teardown path for one that never ran, such as a headless
/// render. <see cref="Run()"/> tears down on its own and calls it too, so disposing afterwards is
/// harmless.
/// </para>
/// </remarks>
public sealed partial class Application : IDisposable
{
    private Action<object>? _startup;
    private Action<object, ExitEventArgs>? _exiting;
    private Action<object, WindowEventArgs>? _windowOpened;
    private Action<object, WindowEventArgs>? _windowClosed;
    private Action<object>? _themeChanged;
    private Action<object>? _idle;
    private Action<object, ActivatedEventArgs>? _activated;
    private Action<object, SecondInstanceEventArgs>? _secondInstance;
    private Action<object, UnhandledExceptionEventArgs>? _unhandledException;
    /// <summary>The exit code a fault produces when nothing else has set one.</summary>
    private const int FaultExitCode = 1;

    private static readonly bool ValidateScopes =
#if DEBUG
        true;
#else
        false;
#endif

    private readonly ServiceProvider _provider;
    private readonly List<Window> _windows = [];
    private readonly Dictionary<Window, IDisposable> _framePaintedTokens = [];
    private readonly IApplicationHook[] _applicationHooks;
    private ExceptionDispatchInfo? _fault;
    private ExceptionDispatchInfo? _handlerFault;
    private IReadOnlyList<Screen>? _screens;
    private IDialogService? _dialogs;
    private int _uiThreadId;
    private int _exitCode;
    private bool _exitRequested;
    private bool _exitInProgress;
    private bool _running;
    private bool _idleDispatching;
    private bool _runCalled;
    private bool _primaryInstance = true;
    private bool _tornDown;
    private bool _teardownScheduled;

    // The debug paint is written by any thread and read by the UI thread on every paint, so the
    // duration and the on/off flag are two fields published in an order rather than a lock. The
    // tick count is written before the flag is raised, and the flag is lowered before the count is
    // touched again, so a reader that sees the flag set also sees the duration written with it.
    private long _debugPaintTicks;
    private int _debugPaintEnabled;

    /// <summary>Creates the application with default <see cref="ApplicationOptions"/>.</summary>
    /// <param name="backend">The platform half. The application owns it and shuts it down.</param>
    public Application(IApplicationBackend backend)
        : this(backend, new ApplicationOptions())
    {
    }

    /// <summary>Creates the application, its service container and the backend, in that order.</summary>
    /// <param name="backend">The platform half. The application owns it and shuts it down.</param>
    /// <param name="options">Application-wide configuration.</param>
    /// <exception cref="InvalidOperationException">An application already exists in this process.</exception>
    public Application(IApplicationBackend backend, ApplicationOptions options)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(options);

        if (Current is not null)
        {
            throw new InvalidOperationException(
                "An Application already exists in this process. One per process is the supported model; " +
                "use Application.Current to reach it.");
        }

        Backend = backend;
        Options = options;
        _uiThreadId = Environment.CurrentManagedThreadId;
        InstanceKey = ResolveInstanceKey(options);
        DebugPaint = ReadDebugPaintSetting();
        Current = this;

        backend.Initialize(this);

        // Subscribed before the claim, so a launch forwarded while this process is still starting up
        // is queued behind the loop rather than lost.
        backend.AddActivatedHandler(OnBackendActivated);
        backend.AddSecondInstanceHandler(OnBackendSecondInstance);

        _primaryInstance = !options.SingleInstance || backend.TryClaimSingleInstance();

        var services = new ServiceCollection();
        services.AddSingleton(this);
        services.AddSingleton(options);
        services.AddScoped<WindowAccessor>();

        // The CPU path is always available, so an application can ask what acceleration exists before
        // any backend has said anything, and a backend that offers more registers over the top of this.
        services.AddSingleton<IGpuAccelerationService>(static _ => new CpuGpuAccelerationService());

        backend.RegisterServices(services);
        options.ConfigureServices?.Invoke(services);

        // Composed after the application has declared its features, so the factory sees every format
        // they registered. One factory per application, built once from a fixed list: a control
        // resolves this one, and nothing can add a format to it at run time.
        services.AddSingleton<IImageDataFactory>(provider =>
            new ImageDataFactory(provider.GetServices<IImageFormatProvider>()));

        // The same arrangement for fonts, for the same reason: a format is registered once, while
        // services are declared, and the loader an application resolves is composed from that list.
        services.AddSingleton<IFontLoader>(provider =>
            new FontLoader(provider.GetServices<IFontFormatProvider>()));

        // The one registry of application-supplied faces. It is the process-wide instance rather than
        // a new one, because realization happens with no control in sight - the theme fonts are
        // realized by whatever measures text first - and a face registered before this point has to
        // be the face a control resolves later.
        services.AddSingleton<IFontRegistry>(FontRegistry.Current);

        _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = ValidateScopes });
        Services = _provider;

        InstallProcessServices();
        Theme.AddChangedHandler(OnThemeChanged);

        // Resolved once for the life of the application: the same instances, in registration order,
        // at every phase, and nothing resolved while the application is tearing itself down.
        _applicationHooks = _provider.GetServices<IApplicationHook>().ToArray();
        RaisePhase(ApplicationPhase.Creating);

        // A hook that failed has already been reported. There is nothing left to run, so leave the
        // application in the state a failed start produces and let Run rethrow the fault.
        if (_fault is not null)
        {
            _exitRequested = true;
        }
    }

    /// <summary>The application in this process, or null before one has been created.</summary>
    public static Application? Current { get; private set; }

    /// <summary>Runs <paramref name="application"/>, so <c>Main</c> can be <c>return Application.Run(app);</c>.</summary>
    /// <param name="application">The application to run.</param>
    /// <returns>The process exit code.</returns>
    public static int Run(Application application)
    {
        ArgumentNullException.ThrowIfNull(application);
        return application.Run();
    }

    /// <summary>The platform half this application drives.</summary>
    public IApplicationBackend Backend { get; }

    /// <summary>The options this application was created with.</summary>
    public ApplicationOptions Options { get; }

    /// <summary>
    /// How long every invalidation is held flat red, or null to paint no red at all.
    /// </summary>
    /// <value>A positive duration while the debug paint is on; null while it is off.</value>
    /// <remarks>
    /// <para>
    /// While this is set, every invalidation the control tree raises is painted flat red on top of
    /// the finished frame and stays red for this long, then repainted as content. Nothing is
    /// exempt: a whole-window invalidation - a theme change, a focus move, a selection - is held
    /// red over the whole surface exactly as a single control's rectangle is, which is what makes
    /// the red a complete answer to "what did that action repaint".
    /// </para>
    /// <para>
    /// The value starts from the <c>KOLVIR_DEBUG_PAINT</c> environment variable, read once when the
    /// application is constructed: unset, empty, <c>0</c>, <c>false</c>, or an integer that is not
    /// positive means null; <c>1</c>, <c>true</c> or anything else that is not an integer means
    /// 80 ms; any other positive integer is that many milliseconds. The application can change the
    /// property at any time afterwards, from any thread. The host reads it on every invalidation and
    /// every paint, so new damage follows the new hold without a restart; clearing it also clears
    /// the red already on screen.
    /// </para>
    /// <para>
    /// A host painted without an application - a standalone <see cref="UiHost"/>, as a headless
    /// render uses - reads no setting and holds nothing red.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The assigned value is zero or negative. null is the way to turn it off.
    /// </exception>
    public TimeSpan? DebugPaint
    {
        get => Volatile.Read(ref _debugPaintEnabled) == 0
            ? null
            : TimeSpan.FromTicks(Interlocked.Read(ref _debugPaintTicks));
        set
        {
            if (value is not { } hold)
            {
                Volatile.Write(ref _debugPaintEnabled, 0);
                DrainDebugPaint();
                return;
            }

            if (hold <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    hold,
                    "The debug paint hold must be positive or null.");
            }

            Interlocked.Exchange(ref _debugPaintTicks, hold.Ticks);
            Volatile.Write(ref _debugPaintEnabled, 1);
        }
    }

    /// <summary>The hold <c>KOLVIR_DEBUG_PAINT</c> selects when it is switched on without a duration.</summary>
    private static TimeSpan DefaultDebugPaintHold => TimeSpan.FromMilliseconds(80);

    /// <summary>Reads <c>KOLVIR_DEBUG_PAINT</c> once, when the application is constructed.</summary>
    /// <remarks>
    /// The variable is in milliseconds because that is what an environment variable can hold; the
    /// property itself is a <see cref="TimeSpan"/>. A number that is not positive switches the
    /// debug paint off rather than being clamped, so <c>0</c> and a negative both mean null.
    /// </remarks>
    private static TimeSpan? ReadDebugPaintSetting()
    {
        var value = Environment.GetEnvironmentVariable("KOLVIR_DEBUG_PAINT");

        if (string.IsNullOrEmpty(value) || value is "0" or "false")
        {
            return null;
        }

        // "1" is the switch, not a one-millisecond hold: a red frame that fast would never be seen.
        if (value is "1")
        {
            return DefaultDebugPaintHold;
        }

        return int.TryParse(value, out var hold)
            ? hold > 0 ? TimeSpan.FromMilliseconds(hold) : null
            : DefaultDebugPaintHold;
    }

    /// <summary>
    /// Tells every open window that the debug paint has been switched off, so the red it is holding
    /// is replaced by the content underneath rather than left stranded.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The setting is written from any thread, so a caller off the UI thread has the work posted to
    /// it. A paint that happens anyway drains too - see <see cref="UiHost.Paint"/> - so a queue that
    /// never runs, as in a headless render, still cannot leave red behind.
    /// </para>
    /// <para>
    /// Nothing is done when there are no windows: the constructor reads the environment variable
    /// through the public property, before <see cref="Current"/> exists and before any window does.
    /// </para>
    /// </remarks>
    private void DrainDebugPaint()
    {
        if (_windows.Count == 0)
        {
            return;
        }

        if (CheckAccess())
        {
            DrainDebugPaintOnWindows();
            return;
        }

        BeginInvoke(DrainDebugPaintOnWindows);
    }

    private void DrainDebugPaintOnWindows()
    {
        foreach (var window in _windows.ToArray())
        {
            window.Host.DrainDebugFlashesForSetting();
        }
    }

    /// <summary>
    /// What identifies the application to the platform's single-instance mechanism:
    /// <see cref="ApplicationOptions.InstanceKey"/>, or <see cref="ApplicationOptions.ApplicationName"/>,
    /// or the entry assembly's name.
    /// </summary>
    /// <remarks>
    /// Set before the backend is initialized, because a backend that needs the key to create its
    /// native application - GTK4's D-Bus application id - has to know it then.
    /// </remarks>
    public string InstanceKey { get; }

    /// <summary>The application-scoped service provider. One per process.</summary>
    public IServiceProvider Services { get; }

    /// <summary>True from the moment <see cref="Run()"/> enters until it has returned.</summary>
    public bool IsRunning => _running;

    /// <summary>
    /// True once teardown has started, so nothing may ask the backend for new work.
    /// </summary>
    /// <remarks>
    /// The windows are disposed before the provider and the backend are, so a handler that runs
    /// during that window still sees <see cref="Current"/> and a live backend. This is what a
    /// feature asks before starting something it would only have to cancel - the debug paint's
    /// expiry wait, for instance, which would otherwise be created against a backend that is about
    /// to release it.
    /// </remarks>
    internal bool IsTearingDown => _tornDown;

    /// <summary>
    /// True once <see cref="Exit()"/> has been asked for, until a window refuses that exit or the
    /// application is torn down.
    /// </summary>
    /// <remarks>
    /// A window's closing handler can refuse a close, and <see cref="Exit(int)"/> asks every open
    /// window to close. A handler that refuses each of those closes would abort every exit, so a
    /// handler that distinguishes a platform close from the application's own shutdown reads this
    /// first: while it is true, the close belongs to <see cref="Exit(int)"/> and should be allowed.
    /// A refusal resets it, because the application is still running at that point.
    /// </remarks>
    public bool IsExiting => _exitRequested;

    /// <summary>
    /// True unless <see cref="ApplicationOptions.SingleInstance"/> is set and another process
    /// already owns the application, in which case this launch has been handed to that process.
    /// </summary>
    /// <remarks>
    /// A forwarded launch does nothing: <see cref="Run()"/> returns 0 without raising
    /// <see cref="AddStartupHandler"/> and without showing a window, so a second launch never flashes one.
    /// </remarks>
    public bool IsPrimaryInstance => _primaryInstance;

    /// <summary>The exit code <see cref="Run()"/> returns, or will return once it is called.</summary>
    public int ExitCode => _exitCode;

    /// <summary>The first failure the native boundary recorded, for a host driven without <see cref="Run()"/>.</summary>
    /// <remarks>
    /// <see cref="Run()"/> rethrows this itself, which is what makes a paint or an input failure fatal
    /// in an application that has a message pump. A test drives the model without ever calling
    /// <see cref="Run()"/>, so nothing would observe the fault: the failing frame would stop painting
    /// and the test would read the surface left over from the frame before it, and pass.
    /// </remarks>
    internal Exception? RecordedFault => _fault?.SourceException;

    /// <summary>
    /// The application's main window, or null when it has none. This is identity, never a
    /// requirement: it is the default owner for modal windows, the window <see cref="Activate"/>
    /// brings forward, and the window <see cref="ShutdownMode.OnMainWindowClose"/> watches.
    /// The first window shown becomes the main window; closing it does not clear it, so it can be
    /// shown again.
    /// </summary>
    public Window? MainWindow { get; set; }

    /// <summary>The open windows. A snapshot, so it is safe to enumerate while closing windows.</summary>
    public IReadOnlyList<Window> Windows => _windows.ToArray();

    /// <summary>
    /// True when the UI thread has known work waiting: a dirty or unlaid-out window, a queued
    /// <see cref="Invoke"/> callback, a frame-driven consumer such as a running animation, or a
    /// paint already in progress.
    /// </summary>
    /// <remarks>
    /// This is the portable half of the idle question. Native input that has not been dispatched
    /// is the backend's own business: a backend calls the idle handlers only when its message queue
    /// is empty, so a callback asking this during an idle pass sees the work Kolvir itself has
    /// scheduled and nothing else. Read it on the UI thread.
    /// </remarks>
    public bool IsWorkPending
    {
        get
        {
            if (UiHost.IsPainting || Backend.HasPendingWork)
            {
                return true;
            }

            foreach (var window in _windows)
            {
                if (window.Host.IsUpdatePending)
                {
                    return true;
                }

                if (window.Services.GetService(typeof(IFrameRequestManager)) is IFrameRequestManager
                    {
                        HasRegisteredHandlers: true,
                    })
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>The displays attached to the machine, as the backend reports them.</summary>
    public IReadOnlyList<Screen> Screens => _screens ??= Backend.GetScreens();

    /// <summary>
    /// The platform's message, file, folder and font dialogs. Never null: every backend registers
    /// one, because dialogs are part of v1.
    /// </summary>
    /// <exception cref="InvalidOperationException">The backend registered no <see cref="IDialogService"/>.</exception>
    public IDialogService Dialogs => _dialogs ??= Services.GetService<IDialogService>()
        ?? throw new InvalidOperationException(
            "The backend registered no IDialogService. Every backend must register one; " +
            "see IApplicationBackend.RegisterServices.");

    /// <summary>Adds a handler that runs inside <see cref="Run()"/>, before any window is shown.</summary>
    public IDisposable AddStartupHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _startup += handler;
        return new HandlerToken<Action<object>>(RemoveStartupHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddStartupHandler"/> added.</summary>
    public void RemoveStartupHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _startup -= handler;
    }

    /// <summary>
    /// Adds a handler that runs once as the loop ends, before windows are closed.
    /// <see cref="ExitEventArgs.ExitCode"/> can be replaced here.
    /// </summary>
    /// <remarks>
    /// Not cancellable on purpose. By the time the loop has ended there is nothing to return to on
    /// any of the three platforms, so a cancel flag would be a lie; a window that wants to refuse a
    /// shutdown does it from <see cref="Window.AddClosingHandler"/>, whose handlers run while
    /// the exit is still being decided.
    /// </remarks>
    public IDisposable AddExitingHandler(Action<object, ExitEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _exiting += handler;
        return new HandlerToken<Action<object, ExitEventArgs>>(RemoveExitingHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddExitingHandler"/> added.</summary>
    public void RemoveExitingHandler(Action<object, ExitEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _exiting -= handler;
    }

    /// <summary>Adds a handler that runs after a window has been shown.</summary>
    public IDisposable AddWindowOpenedHandler(Action<object, WindowEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _windowOpened += handler;
        return new HandlerToken<Action<object, WindowEventArgs>>(RemoveWindowOpenedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddWindowOpenedHandler"/> added.</summary>
    public void RemoveWindowOpenedHandler(Action<object, WindowEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _windowOpened -= handler;
    }

    /// <summary>Adds a handler that runs after a window has closed and has left <see cref="Windows"/>.</summary>
    public IDisposable AddWindowClosedHandler(Action<object, WindowEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _windowClosed += handler;
        return new HandlerToken<Action<object, WindowEventArgs>>(RemoveWindowClosedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddWindowClosedHandler"/> added.</summary>
    public void RemoveWindowClosedHandler(Action<object, WindowEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _windowClosed -= handler;
    }

    /// <summary>Adds a handler that runs after <see cref="Theme.Palette"/> or <see cref="Theme.FontFamily"/> changed.</summary>
    public IDisposable AddThemeChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _themeChanged += handler;
        return new HandlerToken<Action<object>>(RemoveThemeChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddThemeChangedHandler"/> added.</summary>
    public void RemoveThemeChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _themeChanged -= handler;
    }

    /// <summary>
    /// Adds a handler that runs on the UI thread when the application has no work to do and is
    /// about to wait for a native message or event.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Handlers run in registration order, and only while <see cref="IsWorkPending"/> is false; a
    /// handler that starts layout, paint, or queued work stops the rest of that idle pass so the
    /// UI can settle before another one runs. A handler should do a bounded amount of work and
    /// arrange for the work it creates to be laid out or painted; doing that schedules the next
    /// idle pass after the frame, rather than looping inside this one.
    /// </para>
    /// <para>
    /// The callback runs through the same fault boundary as the other application handlers, so an
    /// exception reached <see cref="AddUnhandledExceptionHandler"/> (or ends the application when
    /// nothing handled it).
    /// </para>
    /// </remarks>
    public IDisposable AddIdleHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _idle += handler;
        return new HandlerToken<Action<object>>(RemoveIdleHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddIdleHandler"/> added.</summary>
    public void RemoveIdleHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _idle -= handler;
    }

    /// <summary>
    /// Adds a handler that runs when the platform asks the application to come to the foreground
    /// without a new launch, such as a click on the macOS Dock tile. <see cref="Activate"/> is the
    /// default action.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Handlers always run on the UI thread, at a point where windows may be shown or closed. Set
    /// <see cref="ActivatedEventArgs.Handled"/> to replace the default action, which is to
    /// bring <see cref="MainWindow"/> forward.
    /// </para>
    /// <para>
    /// Not every platform delivers this: on Windows the shell restores the window itself, and on
    /// GTK4 a re-launch arrives as <see cref="AddSecondInstanceHandler"/> instead.
    /// </para>
    /// </remarks>
    public IDisposable AddActivatedHandler(Action<object, ActivatedEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _activated += handler;
        return new HandlerToken<Action<object, ActivatedEventArgs>>(RemoveActivatedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddActivatedHandler"/> added.</summary>
    public void RemoveActivatedHandler(Action<object, ActivatedEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _activated -= handler;
    }

    /// <summary>
    /// Adds a handler that runs when another launch of the application was forwarded to this
    /// process because
    /// <see cref="ApplicationOptions.SingleInstance"/> is set.
    /// </summary>
    /// <remarks>
    /// Handlers always run on the UI thread. <see cref="SecondInstanceEventArgs.Arguments"/>
    /// carries the second launch's command line, so a launch can open a document or a window here.
    /// The default action is to raise activation; set
    /// <see cref="SecondInstanceEventArgs.Handled"/> to replace it.
    /// </remarks>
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

    /// <summary>
    /// Adds a handler that runs when an exception escapes application, window or control code on
    /// the UI thread, instead of letting it unwind into the platform's message pump.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Handlers run in the order they were added, and all of them run: one handler setting
    /// <see cref="UnhandledExceptionEventArgs.Handled"/> does not stop the ones after it, so a
    /// handler can always observe a failure another handler has already claimed.
    /// </para>
    /// </remarks>
    /// <remarks>
    /// The exception is fatal unless a handler sets
    /// <see cref="UnhandledExceptionEventArgs.Handled"/>: the application then shuts down
    /// through the normal path - windows close, <see cref="AddExitingHandler"/> runs, services are
    /// disposed - and <see cref="Run()"/> rethrows it. A handled exception is swallowed and the loop
    /// keeps running, unless the failure happened inside the platform's own loop, in which case
    /// there is nothing left to run and the application exits with code 1.
    /// </remarks>
    public IDisposable AddUnhandledExceptionHandler(Action<object, UnhandledExceptionEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _unhandledException += handler;
        return new HandlerToken<Action<object, UnhandledExceptionEventArgs>>(RemoveUnhandledExceptionHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddUnhandledExceptionHandler"/> added.</summary>
    public void RemoveUnhandledExceptionHandler(Action<object, UnhandledExceptionEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _unhandledException -= handler;
    }

    /// <summary>Runs the message loop and returns the exit code. Call it once.</summary>
    /// <returns>The process exit code.</returns>
    /// <exception cref="InvalidOperationException"><see cref="Run()"/> was already called.</exception>
    /// <exception cref="Exception">An unhandled exception reached <see cref="AddUnhandledExceptionHandler"/> and was not handled.</exception>
    public int Run()
    {
        if (_runCalled)
        {
            throw new InvalidOperationException("Run() may only be called once per application.");
        }

        _runCalled = true;

        if (!_primaryInstance)
        {
            // The launch was handed to the process that owns the application, so there is nothing to
            // show and no loop to enter. Tearing down still releases the backend's resources.
            TearDown();
            return _exitCode;
        }

        _uiThreadId = Environment.CurrentManagedThreadId;
        _running = true;

        // Installed after the thread id, because a Send from another thread asks CheckAccess whether
        // it may run inline, and removed in the finally below. A process that is not inside a loop
        // has no context, so nothing that outlives the loop can marshal onto it.
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(UiSynchronizationContext.Instance);

        try
        {
            if (!_exitRequested)
            {
                Guard(() => _startup?.Invoke(this));

                // Windows shown before Run() become visible now, in the order they were created.
                foreach (var window in _windows.ToArray())
                {
                    if (_exitRequested)
                    {
                        break;
                    }

                    Guard(window.ShowNow);
                }

                if (!_exitRequested)
                {
                    RaisePhase(ApplicationPhase.Created);
                }

                if (!_exitRequested)
                {
                    _exitCode = Backend.Run();
                }
            }
        }
        catch (Exception ex) when (IsCatchable(ex))
        {
            // The loop is gone, so a handler can only decide whether Run rethrows.
            RecordFault(ReportUnhandledException(ex) ? null : ex);
        }
        finally
        {
            _running = false;
            TearDown();

            // Put back last, so teardown runs with the context still current: a hook or a window's
            // disposal may post work, and a post made once the loop has ended is dropped harmlessly
            // rather than resumed on a pool thread against a tree being disposed. Anything posted
            // after this point has no application at all and is dropped before it is queued.
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }

        _fault?.Throw();
        return _exitCode;
    }

    /// <summary>Asks the application to exit with code 0.</summary>
    public void Exit() => Exit(0);

    /// <summary>
    /// Asks the application to exit. Every open window is closed first and any of them may refuse,
    /// which aborts the exit; the handlers <see cref="AddExitingHandler"/> added run from
    /// <see cref="Run()"/> once the loop has ended.
    /// </summary>
    /// <param name="exitCode">The process exit code to return.</param>
    public void Exit(int exitCode)
    {
        if (_tornDown || _exitInProgress)
        {
            return;
        }

        _exitInProgress = true;
        try
        {
            _exitCode = exitCode;
            _exitRequested = true;

            foreach (var window in _windows.ToArray())
            {
                if (!window.RequestClose())
                {
                    _exitRequested = false;
                    return;
                }
            }

            if (_running)
            {
                Backend.Quit(exitCode);
            }
        }
        finally
        {
            _exitInProgress = false;
        }
    }

    /// <summary>Brings <see cref="MainWindow"/> forward, or the first open window when there is none.</summary>
    /// <remarks>
    /// The default action of <see cref="AddActivatedHandler"/> and <see
    /// cref="AddSecondInstanceHandler"/>. Does nothing once the application has been torn down or
    /// when every window is closed, so it stays safe to call from a platform callback that arrives
    /// during shutdown.
    /// </remarks>
    public void Activate()
    {
        if (_tornDown)
        {
            return;
        }

        var window = MainWindow ?? (_windows.Count > 0 ? _windows[0] : null);

        if (window is { IsClosed: false })
        {
            window.Activate();
        }
    }

    /// <summary>True when the calling thread is the UI thread.</summary>
    /// <returns>True on the UI thread.</returns>
    public bool CheckAccess() => Environment.CurrentManagedThreadId == _uiThreadId;

    /// <summary>Runs <paramref name="action"/> on the UI thread, waiting for it when called from another thread.</summary>
    /// <param name="action">The work to run.</param>
    public void Invoke(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (CheckAccess())
        {
            action();
            return;
        }

        Backend.Invoke(action, synchronous: true);
    }

    /// <summary>
    /// Queues <paramref name="action"/> on the UI thread and returns immediately. Queued work runs
    /// when the loop runs, so queueing before <see cref="Run()"/> is legal but does not run early.
    /// </summary>
    /// <param name="action">The work to queue.</param>
    /// <remarks>
    /// A queued action has no caller to report to, so an exception it throws is routed through
    /// <see cref="AddUnhandledExceptionHandler"/> rather than allowed to unwind into the message pump, where
    /// a native frame would make it unrecoverable.
    /// </remarks>
    public void BeginInvoke(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        Backend.Invoke(() => Guard(action), synchronous: false);
    }

    /// <summary>Tears the application down. Idempotent, and safe to call after <see cref="Run()"/>.</summary>
    public void Dispose() => TearDown();

    internal void RegisterWindow(Window window)
    {
        if (!_windows.Contains(window))
        {
            _windows.Add(window);
            _framePaintedTokens[window] = window.Host.AddFramePaintedHandler(OnWindowFramePainted);
        }
    }

    internal void UnregisterWindow(Window window)
    {
        if (!_windows.Remove(window))
        {
            return;
        }

        if (_framePaintedTokens.Remove(window, out var token))
        {
            token.Dispose();
        }

        Guard(() =>
        {
            _windowClosed?.Invoke(this, new WindowEventArgs(window));
            CheckShutdownMode(window);
        });
    }

    /// <summary>
    /// Runs one idle pass if the application has nothing pending. Called by backends when their
    /// message queue is empty and by the headless backend's explicit idle pump.
    /// </summary>
    internal bool RunIdle()
    {
        if (_idleDispatching || _exitRequested || _tornDown)
        {
            return false;
        }

        var handlers = _idle;

        if (handlers is null || IsWorkPending)
        {
            return false;
        }

        _idleDispatching = true;

        try
        {
            foreach (var handler in handlers.GetInvocationList())
            {
                if (_exitRequested || IsWorkPending)
                {
                    break;
                }

                Guard(() => ((Action<object>)handler)(this));
            }
        }
        finally
        {
            _idleDispatching = false;
        }

        return true;
    }

    /// <summary>True while at least one handler is waiting for an idle callback.</summary>
    internal bool HasIdleHandlers => _idle is not null;

    /// <summary>Arms the backend's next idle callback, if anything is listening for idle time.</summary>
    internal void RequestIdle()
    {
        if (_idle is null || _exitRequested || _tornDown)
        {
            return;
        }

        Backend.RequestIdle();
    }

    private void OnWindowFramePainted(object sender)
    {
        // A painted frame settles whatever layout the idle pass started, so ask the backend for
        // the next idle opportunity only after that, and only when nothing else is still pending.
        if (_idle is null || !_running || _exitRequested || _tornDown || IsWorkPending)
        {
            return;
        }

        Backend.RequestIdle();
    }

    internal void NotifyWindowShown(Window window)
    {
        MainWindow ??= window;
        Guard(() => _windowOpened?.Invoke(this, new WindowEventArgs(window)));
    }

    /// <summary>
    /// Reports <paramref name="exception"/> through <see cref="AddUnhandledExceptionHandler"/>.
    /// </summary>
    /// <param name="exception">The exception that escaped UI-thread code.</param>
    /// <returns>True when a handler claimed the exception.</returns>
    internal bool ReportUnhandledException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (_unhandledException is not { } handlers)
        {
            return false;
        }

        var args = new UnhandledExceptionEventArgs(exception);

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<object, UnhandledExceptionEventArgs>)handler)(this, args);
            }
            catch (Exception ex) when (IsCatchable(ex))
            {
                // A handler that throws must not stop the ones after it. Its own exception is only
                // used when nothing else was recorded, so the original fault is never displaced.
                _handlerFault ??= ExceptionDispatchInfo.Capture(ex);
            }
        }

        return args.Handled;
    }

    /// <summary>
    /// What identifies the application to the platform's single-instance mechanism.
    /// </summary>
    private static string ResolveInstanceKey(ApplicationOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.InstanceKey))
        {
            return options.InstanceKey;
        }

        if (!string.IsNullOrWhiteSpace(options.ApplicationName))
        {
            return options.ApplicationName;
        }

        return Assembly.GetEntryAssembly()?.GetName().Name ?? nameof(Application);
    }

    private void OnBackendActivated(object sender)
    {
        if (!CheckAccess())
        {
            BeginInvoke(RaiseActivated);
            return;
        }

        RaiseActivated();
    }

    private void OnBackendSecondInstance(object? sender, SecondInstanceEventArgs e)
    {
        if (!CheckAccess())
        {
            BeginInvoke(() => RaiseSecondInstance(e.Arguments));
            return;
        }

        RaiseSecondInstance(e.Arguments);
    }

    private void RaiseActivated()
    {
        if (_tornDown)
        {
            return;
        }

        var args = new ActivatedEventArgs();
        Guard(() => _activated?.Invoke(this, args));

        if (!args.Handled)
        {
            Activate();
        }
    }

    private void RaiseSecondInstance(IReadOnlyList<string> arguments)
    {
        if (_tornDown)
        {
            return;
        }

        var args = new SecondInstanceEventArgs(arguments);
        Guard(() => _secondInstance?.Invoke(this, args));

        if (!args.Handled)
        {
            RaiseActivated();
        }
    }

    private void CheckShutdownMode(Window closed)
    {
        if (_tornDown || !_running || _exitRequested)
        {
            return;
        }

        switch (Options.ShutdownMode)
        {
            case ShutdownMode.OnLastWindowClose when _windows.Count == 0:
            case ShutdownMode.OnMainWindowClose when ReferenceEquals(MainWindow, closed):
                Exit(_exitCode);
                break;
        }
    }

    private void InstallProcessServices()
    {
        if (_provider.GetService<IClipboard>() is { } clipboard)
        {
            Clipboard.Current = clipboard;
        }

        if (_provider.GetService<ILauncher>() is { } launcher)
        {
            Launcher.Current = launcher;
        }

        // The registry reads registered files through the application's loader, so a format the
        // application enabled while declaring its services - a WOFF provider, say - is what
        // RegisterFromFile unwraps with. The registry is a static because realization happens with no
        // services in sight, which is why this has to be pushed into it rather than resolved from it.
        if (_provider.GetService<IFontLoader>() is { } fonts)
        {
            FontRegistry.Current.UseLoader(fonts);
        }

        // A system theme only arrives from a backend. Without one there is no desktop preference
        // to follow, so the palette is left exactly as the application set it - which is what keeps
        // a headless render deterministic regardless of how the host machine is configured.
        if (_provider.GetService<ISystemTheme>() is { } theme)
        {
            SystemTheme.Current = theme;
        }

        if (!string.IsNullOrWhiteSpace(Options.FontFamily))
        {
            Theme.FontFamily = Options.FontFamily;
        }

        if (Options.ForcedDarkMode is { } dark)
        {
            Theme.Palette = dark ? Palette.Dark : Palette.Light;
        }
        else if (Options.FollowSystemAppearance && _provider.GetService<ISystemTheme>() is not null)
        {
            SystemTheme.Refresh();
        }
    }

    private void OnThemeChanged(object sender)
    {
        Guard(() =>
        {
            foreach (var window in _windows.ToArray())
            {
                window.Backend.SetTitleBarAppearance(Theme.IsDarkMode);
                window.RefreshChromeColors();
                window.Host.Invalidate();
            }

            _themeChanged?.Invoke(this);
        });
    }

    /// <summary>
    /// Reports an exception caught where it cannot be allowed to propagate - a platform callback
    /// such as a window procedure, whose caller is native code with no way to unwind a managed
    /// exception. Exceptions the model refuses to swallow are rethrown, which at such a boundary
    /// ends the process; that is the correct outcome for them.
    /// </summary>
    /// <param name="exception">The exception that escaped UI-thread code.</param>
    /// <remarks>
    /// <para>
    /// A backend calls this from every callback it hands to the platform, because an exception that
    /// unwinds into a native frame is a fail-fast with no hook. Exceptions the model dispatches
    /// itself - <see cref="AddStartupHandler"/>, <see cref="AddWindowOpenedHandler"/>, <see
    /// cref="AddWindowClosedHandler"/>,
    /// <see cref="AddThemeChangedHandler"/>, <see cref="AddExitingHandler"/>, <see cref="BeginInvoke"/> work and the
    /// tick - already go through it, so a backend only has to cover its own callbacks.
    /// </para>
    /// <para>
    /// When there is no <see cref="Current"/> application - a host painted standalone, as
    /// <c>--render</c> does - the exception is rethrown, so a plain <see cref="UiHost"/> keeps
    /// letting its caller see failures.
    /// </para>
    /// </remarks>
    public static void HandleNativeBoundary(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (Current is { } application)
        {
            application.HandleNativeBoundaryException(exception);
            return;
        }

        ExceptionDispatchInfo.Capture(exception).Throw();
    }

    private void HandleNativeBoundaryException(Exception exception)
    {
        if (!IsCatchable(exception))
        {
            ExceptionDispatchInfo.Capture(exception).Throw();
        }

        if (!ReportUnhandledException(exception))
        {
            Fault(exception);
        }
    }

    /// <summary>
    /// Runs work the model dispatches on the UI thread, so an exception reaches
    /// <see cref="AddUnhandledExceptionHandler"/> instead of unwinding into the platform's message pump.
    /// </summary>
    private void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            HandleNativeBoundaryException(ex);
        }
    }

    /// <summary>
    /// Records an unhandled exception as fatal and asks the application to exit. The loop is still
    /// alive here, so the shutdown is a normal one and <see cref="Run()"/> rethrows afterwards.
    /// </summary>
    private void Fault(Exception exception)
    {
        RecordFault(exception);

        if (!_running || _exitRequested)
        {
            return;
        }

        try
        {
            Exit(_exitCode);
        }
        catch (Exception ex) when (IsCatchable(ex))
        {
            // The shutdown path itself failed. Stop the loop anyway; the first fault still wins.
            RecordFault(ex);
            _exitRequested = true;
            Backend.Quit(_exitCode);
        }
    }

    private void RecordFault(Exception? exception)
    {
        if (exception is not null)
        {
            _fault ??= ExceptionDispatchInfo.Capture(exception);
        }

        _fault ??= _handlerFault;

        if (_exitCode == 0)
        {
            _exitCode = FaultExitCode;
        }
    }

    /// <summary>
    /// Exceptions that no application should be able to swallow: the process state is already
    /// unusable, so reporting them through the model would only hide a failure that must crash.
    /// </summary>
    private static bool IsCatchable(Exception exception) =>
        exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException);

    /// <summary>
    /// Raises <paramref name="phase"/> on the portable hooks and then hands it to the backend's
    /// typed ones, reversing both layers for a descending phase.
    /// </summary>
    /// <remarks>
    /// Reversing is what makes a pair of hooks nest: if <c>A</c> registers before <c>B</c>,
    /// <c>A</c> sets up before <c>B</c> and tears down after it. A hook that throws reaches
    /// <see cref="AddUnhandledExceptionHandler"/> and does not stop the hooks after it.
    /// </remarks>
    private void RaisePhase(ApplicationPhase phase)
    {
        var ascending = phase is ApplicationPhase.Creating or ApplicationPhase.Created;

        if (!ascending)
        {
            RunBackendHooks(phase);
        }

        for (var i = 0; i < _applicationHooks.Length; i++)
        {
            var hook = _applicationHooks[ascending ? i : _applicationHooks.Length - 1 - i];

            try
            {
                hook.OnPhase(phase, this);
            }
            catch (Exception ex)
            {
                HandleNativeBoundaryException(ex);
            }
        }

        if (ascending)
        {
            RunBackendHooks(phase);
        }
    }

    private void RunBackendHooks(ApplicationPhase phase)
    {
        try
        {
            Backend.RunApplicationHooks(phase, this);
        }
        catch (Exception ex)
        {
            HandleNativeBoundaryException(ex);
        }
    }

    private void TearDown()
    {
        if (_tornDown)
        {
            return;
        }

        // Disposing the application from a frame-starting handler would otherwise tear down the
        // windows whose surface is being painted. The whole teardown moves to the loop turn, the
        // same rule a single window close follows.
        if (UiHost.IsPainting)
        {
            if (!_teardownScheduled)
            {
                _teardownScheduled = true;
                Backend.Invoke(TearDown, synchronous: false);
            }

            return;
        }

        _teardownScheduled = false;
        _tornDown = true;
        _running = false;
        Theme.RemoveChangedHandler(OnThemeChanged);

        // A forwarded launch never entered the loop, so there is no exit to report.
        if (_runCalled && _primaryInstance)
        {
            RaisePhase(ApplicationPhase.Stopping);

            var args = new ExitEventArgs(_exitCode);
            Guard(() => _exiting?.Invoke(this, args));

            // A fault is never reported as success, whatever Exiting left behind.
            _exitCode = args.ExitCode == 0 && _fault is not null ? FaultExitCode : args.ExitCode;
        }

        foreach (var token in _framePaintedTokens.Values)
        {
            token.Dispose();
        }

        _framePaintedTokens.Clear();

        foreach (var window in _windows.ToArray())
        {
            window.Dispose();
        }

        _windows.Clear();
        _dialogs = null;
        _screens = null;

        if (_runCalled && _primaryInstance)
        {
            RaisePhase(ApplicationPhase.Stopped);
        }

        // Unconditional, unlike Stopping and Stopped: this is the only teardown a forwarded launch
        // or a headless render sees, and the last point at which a hook can reach a service the
        // container still owns.
        RaisePhase(ApplicationPhase.Disposed);

        _provider.Dispose();

        // The registry outlives the container, because a font realized with no services in sight still
        // reads registered families from it. Its loader does not: the providers behind it were the
        // container's. A registration made after this point reads through the built-in loader and, if
        // the data is a container, is told that no provider is installed - which is the truth.
        FontRegistry.Current.ClearLoader();

        if (ReferenceEquals(Current, this))
        {
            Current = null;
        }

        Backend.Shutdown();
    }
}
