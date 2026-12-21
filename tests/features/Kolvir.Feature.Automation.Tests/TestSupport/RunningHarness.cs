using System.Runtime.ExceptionServices;
using Kolvir.Backend.Headless;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// A clock a test moves by hand, so "the animation advanced" is an assertion rather than a sleep.
/// </summary>
/// <remarks>
/// The same seam the core suite uses for the frame-floor tests: an animation that measures its gaps
/// with a <see cref="TimeProvider"/> can be advanced by exactly as much as the test means, and never
/// by as much as the machine happened to take.
/// </remarks>
internal sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>
/// A frame request manager that records the forced ticks and runs the handler a test supplies.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this is not the real manager.</b> The concrete managers live in the backends - Win32's is
/// <c>net10.0-windows</c> and this suite is portable - and the dispatch bookkeeping they share is
/// internal to core, so a portable test cannot construct one. This stands in for it and holds the
/// one rule that matters here: <see cref="ForceTick"/> throws unless the caller owns the UI thread,
/// which is what <see cref="IFrameRequestManager.ForceTick"/> documents and what the real managers
/// enforce through core. A forced tick that arrived on a socket thread therefore fails this test
/// rather than quietly dispatching handlers on a thread that cannot paint.
/// </para>
/// <para>
/// <see cref="AddFrameRequestedHandler"/> is unsupported because layer 1 never registers one: it
/// forces a tick and nothing else. Whether registration works is core's suite, not this one.
/// </para>
/// </remarks>
internal sealed class RecordingFrameRequestManager : IFrameRequestManager
{
    /// <summary>The application whose UI thread a forced tick has to arrive on.</summary>
    public Application? Application { get; set; }

    /// <summary>The animation, run once per forced tick, on the UI thread.</summary>
    public Action? OnTick { get; set; }

    /// <summary>How many forced ticks the feature asked for.</summary>
    public int Ticks { get; private set; }

    /// <summary>How many ticks arrived on a thread other than the UI thread. Must stay zero.</summary>
    public int TicksOffTheUiThread { get; private set; }

    public bool HasRegisteredHandlers => false;

    public FrameRequest AddFrameRequestedHandler(Action handler) =>
        throw new NotSupportedException("Layer 1 forces ticks; it registers no frame handlers.");

    public void RemoveFrameRequestedHandler(FrameRequest request)
    {
        // Nothing can have been registered, and removal is documented as idempotent, so this is the
        // documented no-op rather than an omission.
    }

    public void ForceTick()
    {
        if (Application is { } application && !application.CheckAccess())
        {
            TicksOffTheUiThread++;
            throw new InvalidOperationException(
                "IFrameRequestManager.ForceTick was called from a thread that does not own the UI. "
                + "Marshal first: the handlers touch controls.");
        }

        Ticks++;
        OnTick?.Invoke();
    }
}

/// <summary>
/// The headless backend with a real message loop: <see cref="Run"/> blocks until the application
/// quits, draining queued work on the calling thread, which is the thread that becomes the UI thread.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why the loop matters.</b> The stock headless backend drains its queue once and returns, so an
/// application built on it is never running, and a command that marshals with
/// <see cref="IApplicationBackend.Invoke"/> is never really marshalled. A forced settle reaches its
/// tick through exactly that marshal, and the tick's thread rule is one of the things being tested,
/// so the harness has to have a thread for it to arrive on.
/// </para>
/// <para>
/// Everything else - the windows, the screens, the timers - is the headless backend's own behaviour,
/// which keeps these tests about the feature rather than about the harness.
/// </para>
/// </remarks>
internal sealed class LoopingApplicationBackend : IApplicationBackend
{
    private readonly HeadlessApplicationBackend _inner = new();
    private readonly object _gate = new();
    private readonly Queue<Action> _pending = new();
    private readonly AutoResetEvent _wake = new(false);
    private volatile bool _quit;
    private int _exitCode;
    private int _uiThreadId;

    /// <summary>The frame manager this backend registers in every window's scope, if any.</summary>
    public RecordingFrameRequestManager? FrameRequests { get; init; }

    /// <summary>The thread the loop runs on, for a test that has to prove where something ran.</summary>
    public int UiThreadId => Volatile.Read(ref _uiThreadId);

    public void Initialize(Application application) => _inner.Initialize(application);

    public int Run()
    {
        Volatile.Write(ref _uiThreadId, Environment.CurrentManagedThreadId);

        while (!_quit)
        {
            Drain();
            _wake.WaitOne(10);
        }

        Drain();
        return _exitCode;
    }

    public bool TryClaimSingleInstance() => _inner.TryClaimSingleInstance();

    public IDisposable AddActivatedHandler(Action<object> handler) => _inner.AddActivatedHandler(handler);

    public void RemoveActivatedHandler(Action<object> handler) => _inner.RemoveActivatedHandler(handler);

    public IDisposable AddSecondInstanceHandler(Action<object, SecondInstanceEventArgs> handler) =>
        _inner.AddSecondInstanceHandler(handler);

    public void RemoveSecondInstanceHandler(Action<object, SecondInstanceEventArgs> handler) =>
        _inner.RemoveSecondInstanceHandler(handler);

    public void Quit(int exitCode)
    {
        _exitCode = exitCode;
        _quit = true;
        _wake.Set();
    }

    public void Invoke(Action action, bool synchronous)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (Environment.CurrentManagedThreadId == UiThreadId)
        {
            action();
            return;
        }

        if (!synchronous)
        {
            lock (_gate)
            {
                _pending.Enqueue(action);
            }

            _wake.Set();
            return;
        }

        // A synchronous call from another thread has to wait for the loop to run it, and has to see
        // the exception it threw: swallowing one would turn a failing command into a successful one
        // that did nothing.
        using var done = new ManualResetEventSlim(false);
        ExceptionDispatchInfo? error = null;

        lock (_gate)
        {
            _pending.Enqueue(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    error = ExceptionDispatchInfo.Capture(ex);
                }
                finally
                {
                    done.Set();
                }
            });
        }

        _wake.Set();
        done.Wait();
        error?.Throw();
    }

    public IWindowBackend CreateWindow(Window window) => _inner.CreateWindow(window);

    public ITimerBackend CreateTimer(Action tick) => _inner.CreateTimer(tick);

    public void RegisterServices(IServiceCollection services)
    {
        _inner.RegisterServices(services);

        if (FrameRequests is { } frameRequests)
        {
            services.AddSingleton<IFrameRequestManager>(frameRequests);
        }
    }

    public IReadOnlyList<Screen> GetScreens() => _inner.GetScreens();

    public void Shutdown() => _inner.Shutdown();

    public void RunApplicationHooks(ApplicationPhase phase, Application application) =>
        _inner.RunApplicationHooks(phase, application);

    private void Drain()
    {
        while (true)
        {
            Action next;

            lock (_gate)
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
}

/// <summary>
/// A real server over a real socket, attached to an application whose loop is running on a thread of
/// its own, with a window that cannot paint.
/// </summary>
/// <remarks>
/// This is the shape a forced settle was written for and the only shape in which the marshalled path
/// runs: the command arrives on a socket thread, the frame work happens on the UI thread, and the
/// window is minimised so the platform never paints it.
/// </remarks>
internal sealed class RunningHarness : IDisposable
{
    private readonly Thread _loop;

    private RunningHarness(
        Application application,
        AutomationServer server,
        LoopingApplicationBackend backend,
        Window window,
        Thread loop)
    {
        Application = application;
        Server = server;
        Backend = backend;
        MainWindow = window;
        _loop = loop;
    }

    public Application Application { get; }

    public AutomationServer Server { get; }

    public LoopingApplicationBackend Backend { get; }

    /// <summary>The application's one window, shown and minimised.</summary>
    public Window MainWindow { get; }

    public int Port => Server.Endpoint!.Port;

    /// <summary>
    /// Starts an application, shows <paramref name="window"/> and minimises it, attaches the server
    /// and runs the loop on a thread until <see cref="Dispose"/>.
    /// </summary>
    /// <param name="window">Builds the window. It is created and shown before the loop starts.</param>
    /// <param name="withFrameRequests">Whether the backend registers a frame request manager.</param>
    /// <param name="accessors">
    /// The generated accessor set to attach, or null to attach automation without one. Layer 3's
    /// commands need it; layer 2's do not.
    /// </param>
    public static RunningHarness Start(
        Func<Window> window,
        bool withFrameRequests = true,
        ControlAccessorSet? accessors = null)
    {
        ArgumentNullException.ThrowIfNull(window);

        var backend = new LoopingApplicationBackend
        {
            FrameRequests = withFrameRequests ? new RecordingFrameRequestManager() : null,
        };

        var application = new Application(
            backend,
            new ApplicationOptions { ApplicationName = "Running Automation Test" });

        backend.FrameRequests?.Application = application;

        AutomationServer server = AutomationServer.Attach(
            application,
            new AutomationOptions(0) { Log = _ => { } },
            accessors);

        Window created = window();
        created.Show();

        // The window is shown and then minimised, which is the state the whole path exists for: it
        // is on screen as far as the application is concerned, and the platform will never paint it.
        created.State = WindowState.Minimized;

        var loop = new Thread(() => application.Run()) { IsBackground = true, Name = "automation-ui" };
        loop.Start();

        var harness = new RunningHarness(application, server, backend, created, loop);
        harness.WaitUntilRunning();

        return harness;    }

    public RawAutomationClient Connect() => RawAutomationClient.Connect(Port);

    public void Dispose()
    {
        try
        {
            if (Application.IsRunning)
            {
                Backend.Quit(0);
            }
        }
        catch (Exception)
        {
            // An application already tearing down is not a failure of the test.
        }

        _loop.Join(TimeSpan.FromSeconds(10));
        Server.Dispose();
        Application.Dispose();
    }

    private void WaitUntilRunning()
    {
        using var timeoutSource = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // The conditions below are what says the loop started; the pause between looks is a wait on
        // the deadline's own handle, so a loaded runner waits longer rather than failing.
        while (!timeoutSource.IsCancellationRequested)
        {
            if (Application.IsRunning && MainWindow.IsShown && Backend.UiThreadId != 0)
            {
                return;
            }

            timeoutSource.Token.WaitHandle.WaitOne(10);
        }

        throw new InvalidOperationException("The application's loop did not start within 10 seconds.");
    }
}
