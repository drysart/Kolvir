using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Kolvir.Feature.Automation;

/// <summary>
/// The listening socket: it accepts clients, gives each one a session of its own and keeps the
/// server's start, stop and per-connection lines.
/// </summary>
/// <remarks>
/// <para>
/// Shutdown is the part worth reading. Stopping accept first is what makes the exit predictable;
/// then each connection is told to stop after the request it is serving, given a short grace to do
/// it, and closed if it has not. A client waiting in <c>sync</c> is in that grace, which is why the
/// frame wait is cancellable: the alternative is an exit that hangs on a script.
/// </para>
/// <para>
/// Nothing in <see cref="Stop"/> throws. It runs from the application's exit hook, where an
/// exception has nobody to report to and would turn a clean exit into a crash.
/// </para>
/// </remarks>
internal sealed class AutomationListener
{
    /// <summary>How long an in-flight request is given to finish before its socket is closed.</summary>
    /// <remarks>
    /// Short on purpose. A request that is waiting - `sync` does - is released by the cancellation
    /// token the moment the stop begins, so the grace only has to cover a request that is between
    /// reads; a connection that is idle is blocked in a read and is closed by the abort that
    /// follows. Exit is the one thing a shutdown may not do slowly on a busy machine.
    /// </remarks>
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromMilliseconds(250);

    private readonly AutomationOptions _options;
    private readonly CommandRegistry _registry;
    private readonly WindowRegistry _windows;
    private readonly ControlRegistry _controls;
    private readonly WindowModeLedger _modes;
    private readonly ControlAccessorSet? _accessors;
    private readonly Application _application;
    private readonly FrameClock _frames;
    private readonly ForcedRenderer _renderer;
    private readonly Func<IReadOnlyList<Screen>> _screens;
    private readonly Action<string> _log;
    private readonly ConcurrentDictionary<AutomationConnection, byte> _connections = new();

    // Deliberately never disposed: every connection holds this token, and a token whose source was
    // disposed throws on its WaitHandle rather than reporting cancellation. The source owns no
    // unmanaged resource of its own when no timer is involved, so letting it be collected is both
    // correct and cheaper than proving every connection has finished with it.
    private readonly CancellationTokenSource _stopping = new();
    private TcpListener? _listener;
    private Thread? _acceptThread;
    private int _stopped;

    public AutomationListener(
        IPEndPoint endpoint,
        AutomationOptions options,
        CommandRegistry registry,
        WindowRegistry windows,
        ControlRegistry controls,
        WindowModeLedger modes,
        ControlAccessorSet? accessors,
        Application application,
        FrameClock frames,
        ForcedRenderer renderer,
        Func<IReadOnlyList<Screen>> screens,
        Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(controls);
        ArgumentNullException.ThrowIfNull(modes);
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(screens);
        ArgumentNullException.ThrowIfNull(log);

        RequestedEndpoint = endpoint;
        _options = options;
        _registry = registry;
        _windows = windows;
        _controls = controls;
        _modes = modes;
        _accessors = accessors;
        _application = application;
        _frames = frames;
        _renderer = renderer;
        _screens = screens;
        _log = log;
    }

    /// <summary>The endpoint that was asked for, which may name port 0.</summary>
    public IPEndPoint RequestedEndpoint { get; }

    /// <summary>The endpoint actually bound, once <see cref="Start"/> has run.</summary>
    /// <remarks>
    /// The address is the one that was asked for, resolved: an IPv4 loopback endpoint by default, so
    /// a client connects to <c>127.0.0.1</c> and never discovers that <c>localhost</c> happened to
    /// resolve to <c>::1</c> on its machine.
    /// </remarks>
    public IPEndPoint? Endpoint { get; private set; }

    /// <summary>
    /// Binds, starts accepting and reports what it bound.
    /// </summary>
    /// <exception cref="SocketException">
    /// The port is in use, or the address is not one this machine can bind - which is a startup
    /// failure the application should see rather than a listener that quietly does not exist.
    /// </exception>
    public void Start()
    {
        // The address form, never `new TcpListener(port)`: the one-argument constructor binds
        // IPAddress.Any, which is every interface, which makes Windows raise a firewall prompt for
        // this process. That prompt is a modal dialog, and a modal dialog during an automated run is
        // a hang - nothing can dismiss it, so the test times out instead of failing with a reason.
        // The loopback default is therefore load-bearing and this line is where it lives; do not
        // "simplify" it back.
        var listener = new TcpListener(RequestedEndpoint);

        try
        {
            listener.Start(backlog: 16);
        }
        catch (SocketException ex)
        {
            listener.Stop();
            throw new InvalidOperationException(
                $"The automation listener could not bind {RequestedEndpoint}: {ex.Message}",
                ex);
        }

        _listener = listener;
        Endpoint = (IPEndPoint)listener.LocalEndpoint;

        _log(
            $"automation: listening on {Endpoint.Address}:{Endpoint.Port} "
            + $"(default mode {ProtocolText.ModeName(_options.DefaultMode)}, "
            + $"authentication {(_options.RequiresAuthentication ? "required" : "off")})");

        if (_options.AllowRemote && !_options.RequiresAuthentication)
        {
            _log(
                "automation: warning - this listener accepts remote connections and has no token, so any "
                + "host that can reach the port can drive this application.");
        }

        _acceptThread = new Thread(AcceptLoop)
        {
            IsBackground = true,
            Name = "Kolvir automation accept",
        };

        _acceptThread.Start();
    }

    /// <summary>Stops accepting, ends the open connections, and reports the stop. Idempotent, never throws.</summary>
    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        try
        {
            _stopping.Cancel();

            try
            {
                _listener?.Stop();
            }
            catch (SocketException)
            {
                // Already closed.
            }

            var connections = _connections.Keys.ToArray();
            var deadline = DateTime.UtcNow + ShutdownGrace;

            foreach (AutomationConnection connection in connections)
            {
                connection.RequestStop();
            }

            foreach (AutomationConnection connection in connections)
            {
                connection.WaitForExit(Remaining(deadline));
            }

            // Whatever is still open is stuck - in a read, or in a frame wait that the cancellation
            // above has just released - so its socket is closed and the thread is given one more
            // chance to unwind.
            deadline = DateTime.UtcNow + ShutdownGrace;

            foreach (AutomationConnection connection in connections)
            {
                connection.Abort();
            }

            foreach (AutomationConnection connection in connections)
            {
                connection.WaitForExit(Remaining(deadline));
            }

            if (_acceptThread is { } thread && thread != Thread.CurrentThread)
            {
                thread.Join(1000);
            }

            _log("automation: stopped");
        }
        catch (Exception ex)
        {
            // The exit hook has nobody to report to, so the failure is logged and swallowed rather
            // than allowed to turn a clean exit into a crash.
            _log($"automation: stopped with an error: {ex.Message}");
        }
    }

    private void AcceptLoop()
    {
        while (!_stopping.IsCancellationRequested)
        {
            TcpClient client;

            try
            {
                client = _listener!.AcceptTcpClient();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                // A stopped listener is how this loop ends. Anything else means accepting has
                // stopped for good, which is worth one line rather than a silent server.
                if (!_stopping.IsCancellationRequested)
                {
                    _log($"automation: accepting connections stopped: {ex.Message}");
                }

                return;
            }

            if (_stopping.IsCancellationRequested)
            {
                Close(client);
                return;
            }

            Serve(client);
        }
    }

    private void Serve(TcpClient client)
    {
        try
        {
            // A request and its answer are small and a script waits for each one, so Nagle's delay
            // would be paid on every command.
            client.NoDelay = true;

            var outbox = new AutomationOutbox();
            var events = _accessors is null ? null : new ControlEventHub(_controls, _frames, outbox);

            // Layer 1's argument order, with each layer's own addition appended: the renderer is layer
            // 1's, the window registry layer 2's, the control registry layer 3's, and the mixed-mode
            // ledger this layer's.
            var context = new CommandContext(
                _application, _options, _frames, _renderer, _registry, _windows, _screens, _controls, _modes)
            {
                Stopping = _stopping.Token,
                Accessors = _accessors,
                Events = events,
            };

            var connection = new AutomationConnection(
                client,
                new AutomationSession(context),
                outbox,
                events,
                _log,
                this.Remove,
                _options.LogRequests);

            _connections.TryAdd(connection, 0);
            _log($"automation: client connected {connection.Remote}");
            connection.Start();
        }
        catch (Exception ex)
        {
            _log($"automation: a connection could not be started: {ex.Message}");
            Close(client);
        }
    }

    private void Remove(AutomationConnection connection) => _connections.TryRemove(connection, out _);

    private static void Close(TcpClient client)
    {
        try
        {
            client.Close();
        }
        catch (SocketException)
        {
            // Already gone.
        }
    }

    private static TimeSpan Remaining(DateTime deadline)
    {
        TimeSpan left = deadline - DateTime.UtcNow;
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }
}
