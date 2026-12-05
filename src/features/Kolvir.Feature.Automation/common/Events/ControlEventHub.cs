using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// One connection's control-event subscriptions, and the notifications they produce.
/// </summary>
/// <remarks>
/// <para>
/// <b>Subscriptions belong to a connection.</b> They are created by <c>events.subscribe</c> on one
/// session and are revoked when that session ends, so a test that crashes mid-run does not leave the
/// application pushing events into a socket nobody reads. That is the whole of the per-connection
/// state here; the ids are the server's, because an id has to mean the same control in every
/// transcript.
/// </para>
/// <para>
/// <b>Three things end a subscription, and more than one of them can happen.</b> The client asks; the
/// connection closes; or the control leaves the tree. The last one matters because a control that has
/// been detached has no coordinates, no window and no business being observed - and a subscription that
/// outlived its control would be a handler firing against a control nothing else references.
/// </para>
/// <para>
/// <b>Pointer-position events are coalesced to one notification per frame.</b> A drag produces far more
/// moves than the application paints frames, and forwarding every one of them fills the socket with
/// positions the application has already replaced. The rule is applied per <c>(control, event)</c>
/// pair and per frame: however many moves arrive inside one frame, a client sees one notification, and
/// it is the latest of them.
/// </para>
/// </remarks>
internal sealed class ControlEventHub : IDisposable
{
    /// <summary>
    /// The events that report a continuously moving pointer, and are therefore coalesced.
    /// </summary>
    /// <remarks>
    /// Deliberately a short list. <c>mouseWheel</c> is not on it: a wheel notification carries a
    /// delta, and dropping one drops scroll distance the script asked for. <c>mouseEnter</c> and
    /// <c>mouseLeave</c> are transitions rather than positions, so there is nothing to coalesce.
    /// </remarks>
    internal static readonly string[] CoalescedEvents = ["mouseMove"];

    private readonly ControlRegistry _controls;
    private readonly FrameClock _frames;
    private readonly AutomationOutbox _outbox;
    private readonly object _gate = new();
    private readonly List<Subscription> _subscriptions = [];
    private readonly Dictionary<Key, byte[]> _pending = [];
    private readonly Dictionary<Key, long> _emitted = [];
    private int _closed;

    /// <summary>Creates the hub for one connection.</summary>
    /// <param name="controls">The server's control ids.</param>
    /// <param name="frames">The frame clock, which is what "per frame" is measured against.</param>
    /// <param name="outbox">The queue the connection writes from.</param>
    public ControlEventHub(ControlRegistry controls, FrameClock frames, AutomationOutbox outbox)
    {
        ArgumentNullException.ThrowIfNull(controls);
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(outbox);

        _controls = controls;
        _frames = frames;
        _outbox = outbox;
    }

    /// <summary>How many subscriptions are live, which a test uses to see that disconnect removes them.</summary>
    public int SubscriptionCount
    {
        get
        {
            lock (_gate)
            {
                return _subscriptions.Count;
            }
        }
    }

    /// <summary>True when <paramref name="eventName"/> reports a pointer position and is coalesced.</summary>
    public static bool IsCoalesced(string eventName)
    {
        foreach (string name in CoalescedEvents)
        {
            if (string.Equals(name, eventName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Drops the subscription for one control and event, answering whether there was one.
    /// </summary>
    /// <remarks>
    /// Called on the UI thread, because disposing the subscription removes a handler from the control.
    /// </remarks>
    public bool Unsubscribe(string controlId, string eventName)
    {
        ArgumentNullException.ThrowIfNull(controlId);
        ArgumentNullException.ThrowIfNull(eventName);

        Subscription? match = null;

        lock (_gate)
        {
            foreach (Subscription subscription in _subscriptions)
            {
                if (string.Equals(subscription.ControlId, controlId, StringComparison.Ordinal)
                    && string.Equals(subscription.EventName, eventName, StringComparison.Ordinal))
                {
                    match = subscription;
                    break;
                }
            }
        }

        if (match is null)
        {
            return false;
        }

        match.Dispose();
        return true;
    }

    /// <summary>
    /// Attaches a subscription and returns it.
    /// </summary>
    /// <exception cref="AutomationCommandException">
    /// The accessor has no such event, or the control is not of the type the accessor describes.
    /// </exception>
    public IDisposable Subscribe(ControlAccessor accessor, Control control, string eventName)
    {
        ArgumentNullException.ThrowIfNull(accessor);
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(eventName);

        if (Volatile.Read(ref _closed) != 0)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InternalError,
                "This connection is closing, so a subscription cannot be added to it.");
        }

        string id = _controls.IdOf(control);
        ControlEventHandler handler = (sender, arguments) => Deliver(id, eventName, sender, arguments);

        if (!accessor.TrySubscribe(control, eventName, handler, out IDisposable? token, out string? error) || token is null)
        {
            throw new AutomationCommandException(
                error is null ? AutomationErrorCodes.UnknownEvent : AutomationErrorCodes.UnknownEvent,
                error ?? $"There is no event named \"{eventName}\" on this control.");
        }

        var subscription = new Subscription(this, id, eventName, token);

        // A control that leaves the tree stops being observable. Hooking the control's own
        // removal notification rather than polling for it is what keeps this cheap, and the handler
        // lives on the control rather than here, so the hub holds no reference that would keep a
        // detached control alive.
        subscription.TreeToken = control.AddRemovedFromTreeHandler(_ => subscription.Dispose());

        lock (_gate)
        {
            _subscriptions.Add(subscription);
        }

        return subscription;
    }

    /// <summary>
    /// Framed one event for delivery. Runs on the UI thread, inside the control's own dispatch.
    /// </summary>
    /// <remarks>
    /// The bytes are built here rather than later because the arguments are live UI state: a control
    /// that has moved on has different ones. Building a few hundred bytes is a cheap price for not
    /// holding the UI thread across a socket write, which is what posting to the outbox avoids.
    /// </remarks>
    public void Deliver(string controlId, string eventName, Control control, Action<Utf8JsonWriter> arguments)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return;
        }

        byte[] line = Frame(controlId, eventName, arguments);

        if (IsCoalesced(eventName))
        {
            lock (_gate)
            {
                _pending[new Key(controlId, eventName)] = line;
            }

            _outbox.Wake();
            return;
        }

        _outbox.Post(line);
    }

    /// <summary>
    /// Emits the coalesced notifications that this frame has not already emitted.
    /// </summary>
    /// <remarks>
    /// Called by the connection's notification thread. The frame count is read here rather than
    /// carried in, so a flush that happens to run late still attributes the notification to the frame
    /// it really belongs to; the per-key record of the last emitted frame is what makes "one per frame"
    /// hold no matter how often this runs.
    /// </remarks>
    public void Flush()
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return;
        }

        long frame = _frames.Count;
        List<byte[]> ready = [];

        lock (_gate)
        {
            List<Key>? taken = null;

            foreach (KeyValuePair<Key, byte[]> entry in _pending)
            {
                if (_emitted.TryGetValue(entry.Key, out long last) && last == frame)
                {
                    continue;
                }

                ready.Add(entry.Value);
                (taken ??= []).Add(entry.Key);
            }

            if (taken is not null)
            {
                foreach (Key key in taken)
                {
                    _pending.Remove(key);
                    _emitted[key] = frame;
                }
            }
        }

        foreach (byte[] line in ready)
        {
            _outbox.Post(line);
        }
    }

    /// <summary>Drops every subscription. Idempotent, and safe from any thread.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        List<Subscription> subscriptions;

        lock (_gate)
        {
            subscriptions = [.. _subscriptions];
            _subscriptions.Clear();
            _pending.Clear();
            _emitted.Clear();
        }

        foreach (Subscription subscription in subscriptions)
        {
            subscription.Dispose(notifyHub: false);
        }
    }

    private void Remove(Subscription subscription)
    {
        lock (_gate)
        {
            _subscriptions.Remove(subscription);

            var key = new Key(subscription.ControlId, subscription.EventName);
            _pending.Remove(key);
            _emitted.Remove(key);
        }
    }

    private static byte[] Frame(string controlId, string eventName, Action<Utf8JsonWriter> writeArguments)
    {
        var buffer = new ArrayBufferWriter<byte>(256);

        var options = new JsonWriterOptions
        {
            // The same relaxed encoder the responses use: this is a machine-to-machine line on a
            // socket, and escapes that make a transcript unreadable buy nothing here.
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        using (var writer = new Utf8JsonWriter(buffer, options))
        {
            writer.WriteStartObject();
            writer.WriteString("event", "control");
            writer.WritePropertyName("data");
            writer.WriteStartObject();
            writer.WriteString("control", controlId);
            writer.WriteString("event", eventName);
            writer.WritePropertyName("args");

            // The generated writer is handed the outer writer, so the arguments land exactly where
            // they belong without a second serialization.
            writeArguments(writer);

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        var written = buffer.WrittenSpan;
        var line = new byte[written.Length + 1];
        written.CopyTo(line);
        line[^1] = (byte)'\n';
        return line;
    }

    private readonly record struct Key(string ControlId, string EventName);

    /// <summary>One event subscription, and the three ways it can end.</summary>
    private sealed class Subscription : IDisposable
    {
        private readonly ControlEventHub _hub;
        private readonly IDisposable _token;
        private int _disposed;

        public Subscription(ControlEventHub hub, string controlId, string eventName, IDisposable token)
        {
            _hub = hub;
            ControlId = controlId;
            EventName = eventName;
            _token = token;
        }

        public string ControlId { get; }

        public string EventName { get; }

        /// <summary>The token that stops this control reporting its removal from the tree.</summary>
        public IDisposable? TreeToken { get; set; }

        public void Dispose() => Dispose(notifyHub: true);

        public void Dispose(bool notifyHub)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _token.Dispose();
            TreeToken?.Dispose();

            if (notifyHub)
            {
                _hub.Remove(this);
            }
        }
    }
}
