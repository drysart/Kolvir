using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Kolvir.Backend.Headless;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// A real listener attached to a real (headless) application, on a port the operating system chose.
/// </summary>
/// <remarks>
/// Port 0 and <see cref="AutomationServer.Endpoint"/> rather than a port the test picked: a port
/// picked by hand is a port another test, another run or another process may already hold, and the
/// failure then looks like a broken server.
/// </remarks>
internal sealed class ServerHarness : IDisposable
{
    private readonly ConcurrentQueue<string> _log;

    private ServerHarness(Application application, AutomationServer server, ConcurrentQueue<string> log)
    {
        Application = application;
        Server = server;
        _log = log;
    }

    public Application Application { get; }

    public AutomationServer Server { get; }

    /// <summary>The port actually bound.</summary>
    public int Port => Server.Endpoint!.Port;

    /// <summary>Everything the server has logged so far, oldest first.</summary>
    public IReadOnlyList<string> Log => [.. _log];

    public static ServerHarness Start(
        Action<AutomationOptions>? configure = null,
        ControlAccessorSet? accessors = null)
    {
        // The log sink is the harness's own queue, so a test asserts what the server reported rather
        // than watching a console.
        var log = new ConcurrentQueue<string>();
        var options = new AutomationOptions(0) { Log = log.Enqueue };
        configure?.Invoke(options);

        var application = new Application(
            new HeadlessApplicationBackend(),
            new ApplicationOptions { ApplicationName = "Automation Server Test" });

        return new ServerHarness(application, AutomationServer.Attach(application, options, accessors), log);
    }

    public void Dispose()
    {
        Server.Dispose();
        Application.Dispose();
    }
}

/// <summary>
/// A client that speaks the wire format and nothing else: it writes bytes and reads a line, so a
/// test sees exactly what a script would.
/// </summary>
internal sealed class RawAutomationClient : IDisposable
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private byte[] _pending = new byte[4096];
    private int _pendingLength;

    private RawAutomationClient(TcpClient client)
    {
        _client = client;
        _client.NoDelay = true;
        _client.ReceiveTimeout = (int)DefaultTimeout.TotalMilliseconds;
        _stream = client.GetStream();
    }

    public static RawAutomationClient Connect(int port, TimeSpan? timeout = null)
    {
        var client = new TcpClient();

        client.Connect(IPAddress.Loopback, port);

        if (timeout is { } limit)
        {
            client.ReceiveTimeout = (int)limit.TotalMilliseconds;
        }

        return new RawAutomationClient(client);
    }

    /// <summary>
    /// Connects, retrying until <paramref name="timeout"/> runs out, for a server that is still
    /// starting up.
    /// </summary>
    public static RawAutomationClient ConnectWithRetry(int port, TimeSpan timeout)
    {
        // The deadline is the cancellation source's, and the pause between attempts is a wait on that
        // source's handle: the timeout is a hang guard, not a threshold, so a slow runner makes this
        // wait longer without changing whether it succeeds (dev-docs/TESTING-RUNBOOK.md).
        using var timeoutSource = new CancellationTokenSource(timeout);
        Exception? last = null;

        while (!timeoutSource.IsCancellationRequested)
        {
            try
            {
                return Connect(port);
            }
            catch (SocketException ex)
            {
                last = ex;
                timeoutSource.Token.WaitHandle.WaitOne(100);
            }
        }

        throw new TimeoutException(
            $"Nothing accepted a connection on 127.0.0.1:{port} within {timeout}.", last);
    }

    /// <summary>Writes text as-is, without adding anything.</summary>
    public void Write(string text) => Write(ProtocolText.Utf8.GetBytes(text));

    public void Write(byte[] bytes) => _stream.Write(bytes, 0, bytes.Length);

    /// <summary>Sends one request line and reads the response line back.</summary>
    /// <remarks>
    /// A request that is not answered and a request whose answer never came are different failures, and
    /// the message says which one it was and what was being asked: a bare "no response" in a test log
    /// names neither the request nor the cause.
    /// </remarks>
    public string Send(string request)
    {
        Write(request + "\n");

        try
        {
            return Receive(DefaultTimeout, tellTimeoutApart: true)
                ?? throw new IOException($"the connection was closed without a response to: {request}");
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"{ex.Message} - waiting for an answer to: {request}", ex);
        }
    }

    /// <summary>Reads one newline-terminated line, or null when none arrived.</summary>
    /// <remarks>
    /// Null means "nothing arrived", covering both a closed connection and a wait that ran out, because
    /// the probes above want one answer to "is there a line yet". <see cref="Send"/> asks the narrower
    /// question - was the connection closed or merely silent - and passes
    /// <c>tellTimeoutApart</c> to get a <see cref="TimeoutException"/> for the second case.
    /// </remarks>
    public string? Receive(TimeSpan? timeout = null) => Receive(timeout, tellTimeoutApart: false);

    /// <summary>Reads one newline-terminated line, as <see cref="Receive(TimeSpan?)"/> does.</summary>
    private string? Receive(TimeSpan? timeout, bool tellTimeoutApart)
    {
        _client.ReceiveTimeout = (int)(timeout ?? DefaultTimeout).TotalMilliseconds;

        while (true)
        {
            int newline = Array.IndexOf(_pending, (byte)'\n', 0, _pendingLength);

            if (newline >= 0)
            {
                string line = ProtocolText.Utf8.GetString(_pending, 0, newline);
                int consumed = newline + 1;
                Array.Copy(_pending, consumed, _pending, 0, _pendingLength - consumed);
                _pendingLength -= consumed;
                return line;
            }

            if (_pendingLength == _pending.Length)
            {
                Array.Resize(ref _pending, _pending.Length * 2);
            }

            int read;

            try
            {
                read = _stream.Read(_pending, _pendingLength, _pending.Length - _pendingLength);
            }
            catch (IOException ex) when (
                tellTimeoutApart
                && ex.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut or SocketError.WouldBlock })
            {
                // A receive timeout is not the end of the stream. Reporting it as one is how a server
                // that is connected and silent gets diagnosed as a connection that closed.
                throw new TimeoutException(
                    $"no response within {timeout ?? DefaultTimeout}, and the connection is still open");
            }
            catch (IOException)
            {
                return null;
            }

            if (read <= 0)
            {
                return null;
            }

            _pendingLength += read;
        }
    }

    /// <summary>True when the server has closed the connection.</summary>
    public bool IsClosed(TimeSpan timeout) => Receive(timeout) is null;

    public void Dispose()
    {
        try
        {
            _client.Close();
        }
        catch (SocketException)
        {
            // Closing a client that is already gone is not a failure of the test.
        }
    }
}
