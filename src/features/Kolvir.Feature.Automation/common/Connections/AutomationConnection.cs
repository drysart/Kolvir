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
/// calls <c>sync</c> - or <c>wait</c> - blocks on that thread for as long as the condition takes, and
/// the accept loop and every other client have to keep working while it does. Nothing here touches
/// the UI - the session marshals the calls that must be marshalled - so a blocked connection blocks
/// only itself.
/// </para>
/// <para>
/// <b>Notifications are written by a second thread, not by the reader.</b> The reader is blocked in a
/// read for most of its life, so an event that arrived while it waited would sit in the queue until the
/// client happened to send something. The notification thread drains
/// <see cref="AutomationOutbox"/> and writes what it finds; both threads write under one lock, so a
/// notification and a response never interleave in the middle of a line. The UI thread is never
/// involved in either: it frames an event and posts the bytes.
/// </para>
/// <para>
/// A read error, a half-close or an aborted socket all end the loop the same way: the connection is
/// logged, its subscriptions are dropped, and it is forgotten. No failure of one client is allowed to
/// reach the accept loop.
/// </para>
/// </remarks>
internal sealed class AutomationConnection
{
    private readonly TcpClient _client;
    private readonly AutomationSession _session;
    private readonly AutomationOutbox _outbox;
    private readonly ControlEventHub? _events;
    private readonly Action<string> _log;
    private readonly bool _traceRequests;
    private readonly Action<AutomationConnection> _onClosed;
    private readonly ManualResetEventSlim _exited = new(initialState: false);
    private readonly LineFramer _framer = new();
    private readonly List<FramedLine> _lines = [];
    private readonly object _writeGate = new();
    private NetworkStream? _stream;
    private Thread? _reader;
    private Thread? _writer;
    private volatile bool _stopRequested;

    public AutomationConnection(
        TcpClient client,
        AutomationSession session,
        AutomationOutbox outbox,
        ControlEventHub? events,
        Action<string> log,
        Action<AutomationConnection> onClosed,
        bool traceRequests = false)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(onClosed);

        _client = client;
        _session = session;
        _outbox = outbox;
        _events = events;
        _log = log;
        _traceRequests = traceRequests;
        _onClosed = onClosed;
        Remote = Format(client.Client.RemoteEndPoint);
    }

    /// <summary>The client's endpoint, as the log reports it.</summary>
    public string Remote { get; }

    /// <summary>Starts the connection's reader and notification threads.</summary>
    public void Start()
    {
        _stream = _client.GetStream();

        _writer = new Thread(NotifyLoop)
        {
            IsBackground = true,
            Name = $"Kolvir automation notify {Remote}",
        };

        _reader = new Thread(Run)
        {
            IsBackground = true,
            Name = $"Kolvir automation client {Remote}",
        };

        _writer.Start();
        _reader.Start();
    }

    /// <summary>Asks the loops to stop after the work they are doing, if any.</summary>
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
        // Why this loop ended, which the disconnect line reports. "The client closed" and "a read
        // failed" are different facts, and a scripted run that hangs is diagnosed by them.
        string ending = "the client closed the connection";

        try
        {
            NetworkStream stream = _stream!;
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
                    ending = _stopRequested ? "the server stopped it" : $"reading failed: {ex.Message}";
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
                    if (_traceRequests)
                    {
                        _log($"automation: request {Trace(line)}");
                    }

                    byte[]? response = _session.Handle(line);

                    if (response is null)
                    {
                        continue;
                    }

                    if (!Write(stream, response))
                    {
                        ending = "writing the answer failed";
                        return;
                    }

                    if (_traceRequests)
                    {
                        _log($"automation: answered {Trace(line)}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // A protocol bug must not take the process down, and the line is the only trace of it.
            ending = $"the loop failed: {ex.Message}";
            _log($"automation: client {Remote} failed: {ex.Message}");
        }
        finally
        {
            End(ending);
        }
    }

    /// <summary>
    /// A request line, shortened for the trace.
    /// </summary>
    /// <remarks>
    /// The trace exists to say which request a connection reached, so its beginning is the informative
    /// part - the id and the command - and a request carrying a megabyte of screenshot reply is not
    /// quoted in full into a log.
    /// </remarks>
    private static string Trace(FramedLine line)
    {
        if (line.TooLong)
        {
            return "(an over-long line)";
        }

        string text = line.Text ?? string.Empty;

        return text.Length <= 160 ? text : text[..160] + "...";
    }

    /// <summary>
    /// Drains the notification queue until the connection ends.
    /// </summary>
    /// <remarks>
    /// The timeout on the wait is what lets this thread notice a stop that no notification announced -
    /// an idle client and a closed one look the same from here. It is also the interval at which
    /// coalesced notifications are flushed, which is why it is short: the frame check inside the hub is
    /// what enforces one per frame, and this only decides how promptly it is noticed.
    /// </remarks>
    private void NotifyLoop()
    {
        try
        {
            NetworkStream stream = _stream!;

            while (!_stopRequested)
            {
                _outbox.Wait(TimeSpan.FromMilliseconds(50));

                if (_stopRequested)
                {
                    break;
                }

                _events?.Flush();

                while (_outbox.TryTake(out byte[]? line))
                {
                    if (line is null)
                    {
                        break;
                    }

                    if (!Write(stream, line))
                    {
                        return;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            // The client is gone; the reader's own exit is what reports it.
        }
        catch (Exception ex)
        {
            _log($"automation: notifications for {Remote} failed: {ex.Message}");
        }
    }

    private bool Write(NetworkStream stream, byte[] bytes)
    {
        // One lock for both threads: a notification and a response are both whole lines, and two
        // threads writing without it would interleave them into a line that parses as neither.
        lock (_writeGate)
        {
            try
            {
                stream.Write(bytes, 0, bytes.Length);
                return true;
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Ends the connection: subscriptions first, then the queue, then the callbacks.
    /// </summary>
    /// <remarks>
    /// The order matters. Closing the hub removes every handler the client's subscriptions put on a
    /// control, which is what D9 promises - a test that crashes mid-run must not leave the application
    /// pushing events at a socket nobody reads. Closing the outbox first would be the other way round:
    /// a handler could fire between the two and post into a queue nothing drains.
    /// </remarks>
    private void End(string reason)
    {
        _stopRequested = true;

        try
        {
            _events?.Dispose();
        }
        catch (Exception ex)
        {
            _log($"automation: subscriptions for {Remote} could not be released: {ex.Message}");
        }

        _outbox.Close();
        Abort();
        _onClosed(this);
        _log($"automation: client disconnected {Remote} ({reason})");
        _exited.Set();
    }

    private static string Format(EndPoint? endpoint) => endpoint switch
    {
        IPEndPoint ip => $"{ip.Address}:{ip.Port}",
        null => "an unknown endpoint",
        _ => endpoint.ToString() ?? "an unknown endpoint",
    };
}
