namespace Kolvir.Feature.Automation;

/// <summary>
/// The queue a connection's notifications wait in, written by the connection's own thread.
/// </summary>
/// <remarks>
/// <para>
/// <b>Events fire on the UI thread and are written somewhere else.</b> A control's handler runs inside
/// the paint or input dispatch that raised it, so a socket write there would hold the UI thread for as
/// long as the client takes to read - and a client that stopped reading would freeze the application.
/// The handler therefore frames the notification into bytes and posts them here; the connection's
/// notification thread drains the queue and writes.
/// </para>
/// <para>
/// Closing is what makes "a subscription never fires into a closed socket" true: after
/// <see cref="Close"/> a post is dropped rather than queued, so a handler that fires once more during
/// teardown writes nothing.
/// </para>
/// </remarks>
internal sealed class AutomationOutbox : IDisposable
{
    private readonly object _gate = new();
    private readonly Queue<byte[]> _lines = [];
    private readonly SemaphoreSlim _signal = new(0);
    private int _closed;

    /// <summary>True once the connection has closed and nothing more will be written.</summary>
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>Queues one complete line and wakes the connection's notification thread.</summary>
    /// <param name="line">The notification, including its terminating newline.</param>
    public void Post(byte[] line)
    {
        if (IsClosed)
        {
            return;
        }

        lock (_gate)
        {
            if (IsClosed)
            {
                return;
            }

            _lines.Enqueue(line);
        }

        _signal.Release();
    }

    /// <summary>Wakes the notification thread without queueing anything, for a coalesced flush to run.</summary>
    public void Wake()
    {
        if (!IsClosed)
        {
            _signal.Release();
        }
    }

    /// <summary>Waits for work, or for <paramref name="timeout"/>.</summary>
    public bool Wait(TimeSpan timeout) => _signal.Wait(timeout);

    /// <summary>Takes one queued line, or reports that there is none.</summary>
    public bool TryTake(out byte[]? line)
    {
        lock (_gate)
        {
            return _lines.TryDequeue(out line);
        }
    }

    /// <summary>Stops accepting notifications. Idempotent.</summary>
    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        _signal.Release();
    }

    /// <inheritdoc />
    public void Dispose() => Close();
}
