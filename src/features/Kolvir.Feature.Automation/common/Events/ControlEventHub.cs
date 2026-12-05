using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// One connection's control-event subscriptions, and the notifications they produce.
/// </summary>
/// <remarks>
/// <para>
/// <b>Subscriptions belong to a connection.</b> They are created by <c>events.subscribe</c> on one
/// session and are ended when that session ends, so a test that crashes mid-run does not leave the
/// application pushing events into a socket nobody reads.
/// </para>
/// <para>
/// <b>Every subscription has an identity of its own.</b> A client may hold several on one
/// <c>(control, event)</c> pair, and needs to be able to say which one it means. The id is either the
/// one the client asked for or one the server generated - <c>s1</c>, <c>s2</c>, â€¦ - and the subscribe
/// reply always carries the id that is in force. A client id that is already live is refused rather
/// than replacing the subscription the client still believes it has, and unsubscribing an id that is
/// not live is an error rather than a success.
/// </para>
/// <para>
/// <b>Exactly two things end a subscription: the client asking, and the connection ending.</b> A
/// control leaving the tree does not, because a control can leave and come back - a row scrolled out of
/// view and back in, a panel swapped out and restored - and a client that subscribed before the removal
/// expects the events after it.
/// </para>
/// <para>
/// <b>Nothing here keeps a control alive.</b> The subscription holds a
/// <see cref="WeakReference{T}"/> to its control, so subscribing is not a reason for a control to stay
/// in memory. That is the point: the server observes an application, it does not own it. The consequence
/// is that a control can be collected while a subscription is still attached to it, which the client is
/// told about - see below.
/// </para>
/// <para>
/// <b>A control that has been collected is announced, twice over.</b> The reliable half is the sweep: the
/// connection checks its subscriptions against <see cref="WeakReference{T}.TryGetTarget"/> before each
/// request, so a client that is actively scripting always learns the truth within one request. The
/// best-effort half is a finalizer on a tracker kept in a
/// <see cref="ConditionalWeakTable{TKey, TValue}"/> keyed by the control - the table is the one place a
/// value may reference its key without keeping it alive, which is what lets the tracker hold the token
/// that removes the handler - and it exists to reach a client that has stopped asking. Finalizers are not
/// a guarantee: they need not run at process exit and their timing is unspecified, which is exactly why
/// they are not the mechanism the protocol leans on.
/// </para>
/// <para>
/// <b>Pointer-position events are coalesced to one notification per frame, per subscription.</b> A drag
/// produces far more moves than the application paints frames. Coalescing across subscriptions would be
/// the wrong unit: one client's interest would silently absorb another's.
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

    /// <summary>The reason a terminal notification gives when the control it watched was collected.</summary>
    internal const string ControlCollectedReason = "control_collected";

    /// <summary>The notification name for a subscription the server ended on its own initiative.</summary>
    internal const string SubscriptionEndedEvent = "subscriptionEnded";

    private readonly ControlRegistry _controls;
    private readonly FrameClock _frames;
    private readonly AutomationOutbox _outbox;
    private readonly ConditionalWeakTable<Control, Tracker> _trackers = new();
    private readonly object _gate = new();
    private readonly List<Subscription> _subscriptions = [];
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _emitted = new(StringComparer.Ordinal);
    private int _nextId = 1;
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
    /// Attaches a subscription and returns the id it is known by.
    /// </summary>
    /// <param name="accessor">The generated accessor for the control's type.</param>
    /// <param name="control">The control to observe.</param>
    /// <param name="eventName">The event to observe.</param>
    /// <param name="subscriptionId">
    /// The id the client asked for, or <c>null</c> to have one generated.
    /// </param>
    /// <exception cref="AutomationCommandException">
    /// The accessor has no such event; or <paramref name="subscriptionId"/> is already live on this
    /// connection (<c>duplicate_subscription</c>).
    /// </exception>
    public string Subscribe(
        ControlAccessor accessor,
        Control control,
        string eventName,
        string? subscriptionId)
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

        string controlId = _controls.IdOf(control);
        string id = Reserve(subscriptionId);

        var subscription = new Subscription(this, id, controlId, eventName, control);
        ControlEventHandler handler = (sender, arguments) => Deliver(subscription, sender, arguments);

        if (!accessor.TrySubscribe(control, eventName, handler, out IDisposable? token, out string? error) || token is null)
        {
            Release(id);

            throw new AutomationCommandException(
                AutomationErrorCodes.UnknownEvent,
                error ?? $"There is no event named \"{eventName}\" on this control.");
        }

        // The token takes the handler back off the control, so it has to outlive the subscription - but
        // it captures the control, so nowhere that keeps it may keep the control. A
        // ConditionalWeakTable value slot is the one place that is true.
        Tracker tracker = _trackers.GetValue(control, watched => new Tracker(this));
        tracker.Add(new Registration(id, eventName, token));
        subscription.Attach(tracker);

        lock (_gate)
        {
            _subscriptions.Add(subscription);
        }

        return id;
    }

    /// <summary>
    /// Ends the subscription with <paramref name="subscriptionId"/>, answering what it was for, or
    /// <c>null</c> when no subscription on this connection has that id.
    /// </summary>
    /// <remarks>
    /// Called on the UI thread, because ending a subscription removes a handler from the control. It is
    /// the only way a subscription ends before its connection does, and it is the client's decision, so
    /// nothing is announced.
    /// </remarks>
    public SubscriptionEnd? Unsubscribe(string subscriptionId)
    {
        ArgumentNullException.ThrowIfNull(subscriptionId);

        Subscription? match;

        lock (_gate)
        {
            match = _subscriptions.Find(
                candidate => string.Equals(candidate.Id, subscriptionId, StringComparison.Ordinal));
        }

        if (match is null)
        {
            return null;
        }

        match.End();
        return new SubscriptionEnd(match.ControlId, match.EventName);
    }

    /// <summary>
    /// Retires the subscriptions whose controls have been collected, telling the client about each.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Called by the connection before it answers a request, which is what makes this the reliable half
    /// of collection detection: a client that is still scripting always finds out, without depending on
    /// a finalizer having run. The same pass prunes the id registry, so an id whose control has gone stops
    /// resolving at the same moment the subscription that observed it is retired.
    /// </para>
    /// <para>
    /// A burst is possible when several controls die at once - one notification per subscription, because
    /// each one has its own id and a client that holds three needs to know which three ended.
    /// </para>
    /// </remarks>
    public void Sweep()
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return;
        }

        _controls.Prune();

        List<Subscription>? dead = null;

        lock (_gate)
        {
            foreach (Subscription subscription in _subscriptions)
            {
                if (!subscription.IsAlive)
                {
                    (dead ??= []).Add(subscription);
                }
            }
        }

        if (dead is null)
        {
            return;
        }

        foreach (Subscription subscription in dead)
        {
            subscription.Collected();
        }
    }

    /// <summary>
    /// Emits the coalesced notifications that this frame has not already emitted.
    /// </summary>
    /// <remarks>
    /// Called by the connection's notification thread. The frame count is read here rather than
    /// carried in, so a flush that happens to run late still attributes the notification to the frame
    /// it really belongs to; the per-subscription record of the last emitted frame is what makes
    /// "one per frame" hold no matter how often this runs.
    /// </remarks>
    public void Flush()
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return;
        }

        long frame = _frames.Count;

        lock (_gate)
        {
            List<string>? taken = null;

            foreach (KeyValuePair<string, byte[]> entry in _pending)
            {
                if (_emitted.TryGetValue(entry.Key, out long last) && last == frame)
                {
                    continue;
                }

                _outbox.Post(entry.Value);
                (taken ??= []).Add(entry.Key);
            }

            if (taken is not null)
            {
                foreach (string id in taken)
                {
                    _pending.Remove(id);
                    _emitted[id] = frame;
                }
            }
        }
    }

    /// <summary>Drops every subscription, because the connection is ending. Idempotent.</summary>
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
        }

        foreach (Subscription subscription in subscriptions)
        {
            subscription.End();
        }
    }

    /// <summary>
    /// Retires one subscription whose control was collected, from the sweep or from a tracker finalizer.
    /// </summary>
    /// <remarks>
    /// Reached from a finalizer, so it must not throw and must not block on anything a UI thread holds
    /// for long: the only lock it takes is the one around the subscription list, which is never held
    /// across a call into application code.
    /// </remarks>
    internal void ControlCollected(string subscriptionId)
    {
        Subscription? match;

        lock (_gate)
        {
            match = _subscriptions.Find(
                candidate => string.Equals(candidate.Id, subscriptionId, StringComparison.Ordinal));
        }

        if (match is null)
        {
            // Already retired - by the sweep, by the client, or by the connection closing.
            return;
        }

        if (!match.TryMarkEnded())
        {
            return;
        }

        Forget(match);
        PostEnded(match);
    }

    private string Reserve(string? requested)
    {
        lock (_gate)
        {
            if (requested is not null)
            {
                if (!_ids.Add(requested))
                {
                    throw new AutomationCommandException(
                        AutomationErrorCodes.DuplicateSubscription,
                        $"\"{requested}\" is already the id of a live subscription on this connection. An id " +
                        "that is already in use is refused rather than replaced, because replacing it would " +
                        "cancel a subscription the client still believes it has. Send no \"subscriptionId\" to " +
                        "have one generated, or pick another.");
                }

                return requested;
            }

            // A generated id steps past anything a client happens to have chosen, so the two namespaces
            // cannot meet. The counter only goes up, so a generated id is never handed out twice.
            string generated;

            do
            {
                generated = string.Concat("s", (_nextId++).ToString(CultureInfo.InvariantCulture));
            }
            while (!_ids.Add(generated));

            return generated;
        }
    }

    private void Release(string subscriptionId)
    {
        lock (_gate)
        {
            _ids.Remove(subscriptionId);
        }
    }

    /// <summary>Forgets an ended subscription. Idempotent.</summary>
    private void Forget(Subscription subscription)
    {
        lock (_gate)
        {
            _subscriptions.Remove(subscription);
            _ids.Remove(subscription.Id);
            _pending.Remove(subscription.Id);
            _emitted.Remove(subscription.Id);
        }
    }

    /// <summary>Drops the tracker for a control once nothing on it is being watched through this hub.</summary>
    private void ReleaseTracker(Control control, Tracker tracker)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(tracker);

        if (!tracker.IsEmpty || !_trackers.TryGetValue(control, out Tracker? current) || !ReferenceEquals(current, tracker))
        {
            return;
        }

        _trackers.Remove(control);
    }

    /// <summary>
    /// Framed one event for delivery. Runs on the UI thread, inside the control's own dispatch.
    /// </summary>
    /// <remarks>
    /// The bytes are built here rather than later because the arguments are live UI state: a control
    /// that has moved on has different ones. Building a few hundred bytes is a cheap price for not
    /// holding the UI thread across a socket write, which is what posting to the outbox avoids.
    /// </remarks>
    private void Deliver(Subscription subscription, Control control, Action<Utf8JsonWriter> arguments)
    {
        // A detached control has no window and no dispatch, so its events are not reported - but the
        // subscription survives, because the control may be coming back.
        if (!subscription.IsLive || !ControlAddress.IsAttached(control))
        {
            return;
        }

        byte[] line = Frame(subscription, arguments);

        lock (_gate)
        {
            if (!subscription.IsLive)
            {
                return;
            }

            if (IsCoalesced(subscription.EventName))
            {
                _pending[subscription.Id] = line;
            }
            else
            {
                _outbox.Post(line);
            }
        }

        _outbox.Wake();
    }

    /// <summary>Queues the terminal notification for a subscription whose control was collected.</summary>
    /// <remarks>
    /// The message is about the <i>subscription</i>, not about the control: a client's model is the set of
    /// subscriptions it holds, so what it needs to hear is that one of them is no longer active. The
    /// subscription is already out of the connection's table by the time this runs, so a later
    /// <c>events.unsubscribe</c> with this id answers <c>unknown_subscription</c> - the message and the
    /// server's own state agree, which is the whole point of announcing it at all.
    /// </remarks>
    private void PostEnded(Subscription subscription)
    {
        var buffer = new ArrayBufferWriter<byte>(160);

        var options = new JsonWriterOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        using (var writer = new Utf8JsonWriter(buffer, options))
        {
            writer.WriteStartObject();
            writer.WriteString("event", SubscriptionEndedEvent);
            writer.WritePropertyName("data");
            writer.WriteStartObject();
            writer.WriteString("subscriptionId", subscription.Id);
            writer.WriteString("reason", ControlCollectedReason);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        ReadOnlySpan<byte> written = buffer.WrittenSpan;
        var line = new byte[written.Length + 1];
        written.CopyTo(line);
        line[^1] = (byte)'\n';

        _outbox.Post(line);
        _outbox.Wake();
    }

    private static byte[] Frame(Subscription subscription, Action<Utf8JsonWriter> writeArguments)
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
            writer.WriteString("control", subscription.ControlId);
            writer.WriteString("event", subscription.EventName);
            writer.WriteString("subscriptionId", subscription.Id);
            writer.WritePropertyName("args");

            // The generated writer is handed the outer writer, so the arguments land exactly where
            // they belong without a second serialization.
            writeArguments(writer);

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        ReadOnlySpan<byte> written = buffer.WrittenSpan;
        var line = new byte[written.Length + 1];
        written.CopyTo(line);
        line[^1] = (byte)'\n';
        return line;
    }

    /// <summary>One subscription on one control and event.</summary>
    private sealed class Subscription
    {
        private readonly ControlEventHub _hub;
        private readonly WeakReference<Control> _control;
        private WeakReference<Tracker>? _tracker;
        private int _ended;

        public Subscription(
            ControlEventHub hub,
            string id,
            string controlId,
            string eventName,
            Control control)
        {
            _hub = hub;
            Id = id;
            ControlId = controlId;
            EventName = eventName;

            // Weak on purpose: subscribing must not be a reason for a control to stay in memory.
            _control = new WeakReference<Control>(control);
        }

        /// <summary>The id the client knows this subscription by.</summary>
        public string Id { get; }

        public string ControlId { get; }

        public string EventName { get; }

        /// <summary>False once the subscription has ended, whichever way it ended.</summary>
        public bool IsLive => Volatile.Read(ref _ended) == 0;

        /// <summary>True while the control this subscription observes is still alive.</summary>
        public bool IsAlive => _control.TryGetTarget(out _);

        /// <summary>
        /// Holds the tracker that watches this control, weakly: the tracker keeps the token that
        /// captures the control, so holding it from here would undo the weak reference above.
        /// </summary>
        public void Attach(Tracker tracker) => _tracker = new WeakReference<Tracker>(tracker);

        /// <summary>Marks this subscription ended, answering whether this call was the one that did it.</summary>
        public bool TryMarkEnded() => Interlocked.Exchange(ref _ended, 1) == 0;

        /// <summary>
        /// Ends the subscription because the client asked: the handler comes off the control and the
        /// tracker forgets it.
        /// </summary>
        public void End()
        {
            if (!TryMarkEnded())
            {
                return;
            }

            if (_tracker is not null && _tracker.TryGetTarget(out Tracker? tracker))
            {
                tracker.Remove(Id);

                // Once nothing on this control is being watched through this hub, the tracker has no
                // work left: it would otherwise keep the hub alive for as long as the control lives,
                // purely to report nothing.
                if (tracker.IsEmpty && _control.TryGetTarget(out Control? control))
                {
                    _hub.ReleaseTracker(control, tracker);
                }
            }

            _hub.Forget(this);
        }

        /// <summary>
        /// Ends the subscription because its control was collected. There is no handler to remove and
        /// nothing to read: the control is gone.
        /// </summary>
        public void Collected()
        {
            if (!TryMarkEnded())
            {
                return;
            }

            _hub.Forget(this);
            _hub.PostEnded(this);
        }
    }

    /// <summary>
    /// One connection's reason to hear about a control's collection, kept in a
    /// <see cref="ConditionalWeakTable{TKey, TValue}"/> keyed by the control.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The value may reference its key - the table is built for exactly that - which is what lets the
    /// tracker hold the <see cref="IDisposable"/> token that removes a handler from the control without
    /// pinning the control. When the control becomes unreachable the entry goes, the tracker becomes
    /// collectible, and its finalizer runs.
    /// </para>
    /// <para>
    /// <b>The tracker holds its hub strongly, deliberately.</b> A report that cannot be delivered is
    /// worse than one that is late, and the hub is only reachable through the table's dependent edge in
    /// the reverse direction: holding it here does not make the tracker reachable, so the finalizer still
    /// runs when the control goes. A weak reference to the hub would let the hub be collected first and
    /// the report be lost silently - which is the failure this whole mechanism exists to avoid. The
    /// retention is bounded: the entry is dropped as soon as the last subscription on the control ends
    /// (<see cref="ControlEventHub.ReleaseTracker"/>), so a connection that stops watching a control stops
    /// keeping anything alive.
    /// </para>
    /// <para>
    /// <b>The finalizer is a courtesy, not a mechanism.</b> Finalizers may never run at process exit and
    /// their timing is unspecified; <see cref="ControlEventHub.Sweep"/> is what the protocol relies on. So
    /// the finalizer's only job is to reach a client that has stopped sending requests, and its body is
    /// written to survive having nothing to say: no throwing, no blocking, no reading the control, and no
    /// taking a lock - the registrations are read from a snapshot an array swap publishes.
    /// </para>
    /// </remarks>
    private sealed class Tracker
    {
        private readonly ControlEventHub _hub;
        private readonly object _gate = new();
        private Registration[] _registrations = [];

        public Tracker(ControlEventHub hub) => _hub = hub;

        /// <summary>True when nothing is watching this control through this hub any more.</summary>
        public bool IsEmpty => Volatile.Read(ref _registrations).Length == 0;

        public void Add(Registration registration)
        {
            lock (_gate)
            {
                _registrations = [.. _registrations, registration];
            }
        }

        public bool Remove(string subscriptionId)
        {
            Registration? match = null;

            lock (_gate)
            {
                foreach (Registration candidate in _registrations)
                {
                    if (string.Equals(candidate.SubscriptionId, subscriptionId, StringComparison.Ordinal))
                    {
                        match = candidate;
                        break;
                    }
                }

                if (match is null)
                {
                    return false;
                }

                var remaining = new List<Registration>(_registrations.Length);

                foreach (Registration candidate in _registrations)
                {
                    if (!string.Equals(candidate.SubscriptionId, subscriptionId, StringComparison.Ordinal))
                    {
                        remaining.Add(candidate);
                    }
                }

                _registrations = [.. remaining];
            }

            // Disposing the token is what takes the handler back off the control. Done outside the
            // lock, and only while the control is alive - which the caller guarantees by holding it.
            match.Value.Token.Dispose();
            return true;
        }

        ~Tracker()
        {
            try
            {
                Registration[] registrations = Volatile.Read(ref _registrations);

                if (registrations.Length == 0)
                {
                    return;
                }

                ControlEventHub hub = _hub;

                foreach (Registration registration in registrations)
                {
                    try
                    {
                        hub.ControlCollected(registration.SubscriptionId);
                    }
                    catch (Exception)
                    {
                        // One subscription failing to report must not cost the others theirs.
                    }
                }
            }
            catch (Exception)
            {
                // A finalizer that throws terminates the process. There is nothing left to report to:
                // the control this tracker was watching is gone.
            }
        }
    }

    /// <summary>What one subscription needs to be reported if its control is collected.</summary>
    private readonly record struct Registration(string SubscriptionId, string EventName, IDisposable Token);
}

/// <summary>What an ended subscription was for, which the unsubscribe reply reports.</summary>
/// <param name="ControlId">The control it observed.</param>
/// <param name="EventName">The event it observed.</param>
internal readonly record struct SubscriptionEnd(string ControlId, string EventName);