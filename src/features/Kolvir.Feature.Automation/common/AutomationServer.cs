using System.Net;

namespace Kolvir.Feature.Automation;

/// <summary>
/// The automation surface: a TCP listener speaking the newline-delimited JSON protocol in
/// <c>dev-docs/AUTOMATION.md</c>, attached to a running application.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is the opt-in.</b> An application is scriptable because it calls
/// <see cref="Attach(Application, AutomationOptions)"/> - or the <c>UseAutomation</c> extension beside it - and for no other reason:
/// nothing in the core library or in any backend references this assembly, so an application that
/// does not attach it does not carry it.
/// </para>
/// <para>
/// <b>It is a remote-control surface.</b> Everything defaults to the safe answer: loopback only, no
/// token, and a non-loopback bind that has to be asked for explicitly. The token is empty by
/// default, so an application that wants authentication sets one; an authentication-less listener
/// on a routable address is a warning in the log rather than something the feature will refuse to
/// do, because a test rig on a private network sometimes wants exactly that.
/// </para>
/// <para>
/// Attaching registers two hooks on the application it is given: a startup handler that takes the
/// display snapshot and starts counting painted frames, and an exit handler that stops the
/// listener. The socket itself starts listening here, so a client can connect during startup and
/// ask what the application is before its first window exists - it simply gets no frames until
/// there is something painting.
/// </para>
/// </remarks>
public sealed class AutomationServer : IDisposable
{
    private readonly Application _application;
    private readonly AutomationOptions _options;
    private readonly ControlAccessorSet? _accessors;
    private readonly Action<string> _log;
    private readonly CommandRegistry _registry;
    private readonly WindowRegistry _windows = new();
    private readonly ControlRegistry _controls = new();
    private readonly WindowModeLedger _modes = new();
    private readonly FrameClock _frames = new();
    private readonly ForcedRenderer _renderer;
    private readonly object _gate = new();
    private readonly List<IDisposable> _hooks = [];
    private readonly Dictionary<Window, IDisposable> _frameTokens = [];
    private AutomationListener? _listener;
    private IReadOnlyList<Screen> _screens = [];
    private int _stopped;

    private AutomationServer(
        Application application,
        AutomationOptions options,
        ControlAccessorSet? accessors,
        Action<string> log)
    {
        _application = application;
        _options = options;
        _accessors = accessors;
        _log = log;
        _registry = CommandRegistry.CreateDefault();
        _renderer = new ForcedRenderer(application);
    }

    /// <summary>
    /// Attaches the automation surface to <paramref name="application"/>, without control accessors.
    /// </summary>
    /// <param name="application">The application to drive. It is not started by this call.</param>
    /// <param name="options">Where to listen, and under what terms.</param>
    /// <returns>The server, which stops the listener when disposed.</returns>
    /// <exception cref="ArgumentNullException">Either argument is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// The bind address is not an IP literal or <c>localhost</c>, or it is not loopback and
    /// <see cref="AutomationOptions.AllowRemote"/> is false, or the port cannot be bound.
    /// </exception>
    /// <remarks>
    /// <para>
    /// Safe to call before <see cref="Application.Run()"/> and nowhere else: the server keeps the
    /// application for its lifetime, so attaching twice to one application would double every log
    /// line and every frame count.
    /// </para>
    /// <para>
    /// <b>No accessors is a supported state.</b> The window commands and <c>sync</c> work; every
    /// property and event command answers <see cref="AutomationErrorCodes.NoAccessors"/> naming the
    /// reason, and <c>hello</c> says so before one is attempted. That is the honest answer for a build
    /// whose application has not run the generator, and it is why <c>hello</c> reports coverage at all.
    /// </para>
    /// </remarks>
    public static AutomationServer Attach(Application application, AutomationOptions options) =>
        Attach(application, options, accessors: null);

    /// <summary>
    /// Attaches the automation surface to <paramref name="application"/>, with a generated accessor set.
    /// </summary>
    /// <param name="application">The application to drive. It is not started by this call.</param>
    /// <param name="options">Where to listen, and under what terms.</param>
    /// <param name="accessors">
    /// The set the <c>Kolvir.Feature.Automation.Generators</c> generator emitted for this application's
    /// compilation - <c>ControlAccessors.All</c> - or null to attach without property and event access.
    /// </param>
    /// <returns>The server, which stops the listener when disposed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="application"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// The bind address is not an IP literal or <c>localhost</c>, or it is not loopback and
    /// <see cref="AutomationOptions.AllowRemote"/> is false, or the port cannot be bound.
    /// </exception>
    /// <remarks>
    /// <b>Registration is explicit and there is no static magic.</b> Nothing here discovers an accessor
    /// set, and there is no module initializer that could attach one: the application names the
    /// generated type, and an application that names nothing gets no property access rather than a
    /// reflective one. D7 has the reasoning.
    /// </remarks>
    public static AutomationServer Attach(
        Application application,
        AutomationOptions options,
        ControlAccessorSet? accessors)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(options);

        // Resolved and validated before anything is subscribed or bound, so an address the
        // application is not allowed to use fails at the call site with a sentence rather than as a
        // listener that quietly exists on every interface.
        IPEndPoint endpoint = options.CreateEndpoint();

        var server = new AutomationServer(application, options, accessors, options.Log ?? Console.WriteLine);
        server.Start(endpoint);
        return server;
    }

    /// <summary>
    /// The endpoint the listener actually bound, or null when it is not listening.
    /// </summary>
    /// <remarks>
    /// Reported rather than assumed, because <see cref="AutomationOptions.Port"/> may be 0: a
    /// test - or an application that would rather not pick a number - asks the operating system for
    /// a free port and reads it back here.
    /// </remarks>
    public IPEndPoint? Endpoint => _listener?.Endpoint;

    /// <summary>The frame clock this server feeds and <c>sync</c> waits on.</summary>
    internal FrameClock Frames => _frames;

    /// <summary>
    /// The forced render that answers a <c>sync</c> against a window the platform will not paint.
    /// </summary>
    internal ForcedRenderer Renderer => _renderer;

    /// <summary>
    /// Stops listening, ends the open connections and releases everything the server subscribed.
    /// </summary>
    /// <remarks>
    /// Idempotent, and safe to call from any thread. It never throws: it runs from the application's
    /// exit hook as well as from a caller disposing the server, and neither can afford an exception.
    /// </remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        try
        {
            _listener?.Stop();
        }
        catch (Exception ex)
        {
            _log($"automation: stopping the listener failed: {ex.Message}");
        }

        ReleaseSubscriptions();
    }

    private void Start(IPEndPoint endpoint)
    {
        _listener = new AutomationListener(
            endpoint,
            _options,
            _registry,
            _windows,
            _controls,
            _modes,
            _accessors,
            _application,
            _frames,
            _renderer,
            () => _screens,
            _log);

        _listener.Start();

        // The displays are read here as well as at startup: the listener accepts connections from
        // this moment, and this call runs on the thread that is about to be the UI thread, so a
        // client that connects during startup gets a real screen list instead of an empty one. The
        // startup hook refreshes it once the window tree exists.
        TakeScreenSnapshot();

        _hooks.Add(_application.AddStartupHandler(_ => OnStartup()));
        _hooks.Add(_application.AddExitingHandler((_, _) => Dispose()));
    }

    /// <summary>Reads the displays, reporting rather than propagating a backend that will not say.</summary>
    private void TakeScreenSnapshot()
    {
        try
        {
            _screens = _application.Screens;
        }
        catch (Exception ex)
        {
            // A backend that cannot describe its displays costs the `app` command its screen list
            // and nothing else, so it is reported and the server carries on.
            _log($"automation: the displays could not be read: {ex.Message}");
        }
    }

    /// <summary>
    /// Takes the display snapshot and starts counting frames.
    /// </summary>
    /// <remarks>
    /// The startup hook rather than the constructor, because this runs on the UI thread with the
    /// window tree already built and before the first frame is painted, which is exactly the moment
    /// both pieces of information are available and cheap.
    /// </remarks>
    private void OnStartup()
    {
        TakeScreenSnapshot();

        foreach (Window window in _application.Windows)
        {
            Observe(window);
        }

        lock (_gate)
        {
            _hooks.Add(_application.AddWindowOpenedHandler((_, e) => Observe(e.Window)));
            _hooks.Add(_application.AddWindowClosedHandler((_, e) => Release(e.Window)));
        }
    }

    /// <summary>Counts every frame <paramref name="window"/> paints, once.</summary>
    private void Observe(Window window)
    {
        lock (_gate)
        {
            if (_frameTokens.ContainsKey(window))
            {
                return;
            }

            _frameTokens[window] = window.Host.AddFramePaintedHandler(_ => _frames.RecordFrame());
        }

        // The renderer remembers the window's size alongside the frame count, and has to be told
        // about the window before it can be asked to render it.
        _renderer.Observe(window);
    }

    private void Release(Window window)
    {
        IDisposable? token;

        lock (_gate)
        {
            _frameTokens.Remove(window, out token);
        }

        // The id goes with the window. A closed window's id has to stop resolving, or a script that
        // kept it would be driving whatever window came next.
        _windows.Forget(window);
        _modes.Forget(window);
        token?.Dispose();
        _renderer.Release(window);
    }

    private void ReleaseSubscriptions()
    {
        List<IDisposable> hooks;
        List<IDisposable> frames;

        lock (_gate)
        {
            hooks = [.. _hooks];
            frames = [.. _frameTokens.Values];
            _hooks.Clear();
            _frameTokens.Clear();
        }

        foreach (IDisposable hook in hooks)
        {
            try
            {
                hook.Dispose();
            }
            catch (Exception ex)
            {
                _log($"automation: a subscription could not be released: {ex.Message}");
            }
        }

        foreach (IDisposable frame in frames)
        {
            try
            {
                frame.Dispose();
            }
            catch (Exception ex)
            {
                _log($"automation: a frame handler could not be released: {ex.Message}");
            }
        }

        try
        {
            _renderer.ReleaseAll();
        }
        catch (Exception ex)
        {
            _log($"automation: a size handler could not be released: {ex.Message}");
        }
    }
}
