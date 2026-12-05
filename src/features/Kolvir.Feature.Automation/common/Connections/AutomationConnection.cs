using System.Net;
using System.Net.Sockets;

namespace Kolvir.Feature.Automation;

/// <summary>
/// One client's socket: it reads bytes, hands complete lines to its
/// <see cref="AutomationSession"/> and writes the answers back, until the client goes away or the
/// server stops.
/// </summary>
/// <remarks>
/// <para>
/// A connection owns a thread of its own, which is the unglamorous choice on purpose: a script that
/// calls <c>sync</c> blocks on that thread for as long as the frame takes, and the accept loop and
/// every other client have to keep working while it does. Nothing here touches the UI - the session
/// marshals the calls that must be marshalled - so a blocked connection blocks only itself.
/// </para>
/// <para>
/// A read error, a half-close or an aborted socket all end the loop the same way: the connection is
/// logged, closed and forgotten. No failure of one client is allowed to reach the accept loop.
/// </para>
/// </remarks>
internal sealed class AutomationConnection
{
    private readonly TcpClient _client;
    private readonly AutomationSession _session;
    private readonly Action<string> _log;
    private readonly Action<AutomationConnection> _onClosed;
    private readonly ManualResetEventSlim _exited = new(initialState: false);
    private readonly LineFramer _framer = new();
    private readonly List<FramedLine> _lines = [];
    private Thread? _thread;
    private volatile bool _stopRequested;

    public AutomationConnection(
        TcpClient client,
        AutomationSession session,
        Action<string> log,
        Action<AutomationConnection> onClosed)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(onClosed);

        _client = client;
        _session = session;
        _log = log;
        _onClosed = onClosed;
        Remote = Format(client.Client.RemoteEndPoint);
    }

    /// <summary>The client's endpoint, as the log reports it.</summary>
    public string Remote { get; }

    /// <summary>Starts the connection's own thread.</summary>
    public void Start()
    {
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = $"Kolvir automation client {Remote}",
        };

        _thread.Start();
    }

    /// <summary>Asks the loop to stop after the request it is serving, if any.</summary>
    public void RequestStop() => _stopRequested = true;

    /// <summary>Closes the socket, which is what unblocks a read that is waiting for a client.</summary>
    public void Abort()
    {
        try
        {
            _client.Close();
        }
        catch (SocketException)
        {
            // Already gone; closing is best effort and the thread's own exit is what matters.
        }
        catch (ObjectDisposedException)
        {
            // Same.
        }
    }

    /// <summary>Waits for the loop to finish, reporting whether it did within <paramref name="timeout"/>.</summary>
    public bool WaitForExit(TimeSpan timeout) =>
        _exited.Wait(timeout > TimeSpan.Zero ? timeout : TimeSpan.Zero);

    private void Run()
    {
        try
        {
            using NetworkStream stream = _client.GetStream();
            var buffer = new byte[8192];

            while (!_stopRequested)
            {
                int read;

                try
                {
                    read = stream.Read(buffer, 0, buffer.Length);
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
                {
                    break;
                }

                if (read <= 0)
                {
                    // The client closed its half of the connection.
                    break;
                }

                _lines.Clear();
                _framer.Append(buffer.AsSpan(0, read), _lines);

                foreach (FramedLine line in _lines)
                {
                    byte[]? response = _session.Handle(line);

                    if (response is null)
                    {
                        continue;
                    }

                    try
                    {
                        stream.Write(response, 0, response.Length);
                    }
                    catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
                    {
                        return;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // A protocol bug must not take the process down, and the line is the only trace of it.
            _log($"automation: client {Remote} failed: {ex.Message}");
        }
        finally
        {
            Abort();
            _onClosed(this);
            _log($"automation: client disconnected {Remote}");
            _exited.Set();
        }
    }

    private static string Format(EndPoint? endpoint) => endpoint switch
    {
        IPEndPoint ip => $"{ip.Address}:{ip.Port}",
        null => "an unknown endpoint",
        _ => endpoint.ToString() ?? "an unknown endpoint",
    };
}
