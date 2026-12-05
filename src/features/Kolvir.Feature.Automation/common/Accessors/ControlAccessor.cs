using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// One property a generated accessor can reach: what it is called, what type it declares, whether it
/// can be read or written on this build, and which family of value it carries.
/// </summary>
/// <remarks>
/// <para>
/// The table of these is what <c>control.props list</c> answers with, and it is the reason a script can
/// tell "this property does not exist" from "this property exists and this build cannot move it":
/// a member whose type the generator has no conversion for is still listed, with
/// <see cref="Kind"/> <c>unsupported</c>, rather than silently left out.
/// </para>
/// <para>
/// <see cref="Writable"/> is about the public surface, not about the generator: a property with an
/// internal or private setter - <c>Control.IsFocused</c> is one - is readable and not writable, so a
/// script is refused with a fact rather than discovering it from a write that did nothing.
/// </para>
/// </remarks>
public sealed class ControlPropertyDescriptor
{
    /// <summary>Describes one property.</summary>
    /// <param name="name">The property's name, exactly as the compiler declared it.</param>
    /// <param name="typeName">The declared type, as a script writes it in a log.</param>
    /// <param name="readable">True when the property can be read.</param>
    /// <param name="writable">True when it has a public setter.</param>
    /// <param name="kind">
    /// One of <c>boolean</c>, <c>number</c>, <c>string</c>, <c>enum</c>, <c>color</c>, <c>size</c>,
    /// <c>point</c>, <c>rect</c>, <c>union</c> or <c>unsupported</c>.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="name"/> or <paramref name="kind"/> is empty.</exception>
    public ControlPropertyDescriptor(string name, string typeName, bool readable, bool writable, string kind)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(kind);

        Name = name;
        TypeName = typeName ?? string.Empty;
        Readable = readable;
        Writable = writable;
        Kind = kind;
    }

    /// <summary>The property's name.</summary>
    public string Name { get; }

    /// <summary>The property's declared type, such as <c>string</c> or <c>Thickness</c>.</summary>
    public string TypeName { get; }

    /// <summary>True when the property has a public getter.</summary>
    public bool Readable { get; }

    /// <summary>True when the property has a public setter.</summary>
    public bool Writable { get; }

    /// <summary>
    /// The family of value the property carries, or <c>unsupported</c> when this build has no
    /// generated conversion for it - in which case a read answers <c>{"$unsupported":"…"}</c> and a
    /// write is refused.
    /// </summary>
    public string Kind { get; }

    /// <summary>True when this build can move a value of the property's type in both directions.</summary>
    public bool Supported => !string.Equals(Kind, "unsupported", StringComparison.Ordinal);
}

/// <summary>
/// Receives one event from a subscribed control and writes its arguments.
/// </summary>
/// <remarks>
/// The callback is handed the writer positioned where the arguments go, inside the notification's
/// <c>data</c> object, so it writes a complete JSON object of its own. It is invoked synchronously on
/// the UI thread, inside the dispatch that raised the event, so it must not block: the server frames
/// the notification into bytes there and hands the bytes to the connection's own queue.
/// </remarks>
/// <param name="control">The control that raised the event.</param>
/// <param name="arguments">Writes the event's arguments.</param>
public delegate void ControlEventHandler(Control control, Action<Utf8JsonWriter> arguments);

/// <summary>
/// One event subscription, which removes itself when disposed.
/// </summary>
/// <remarks>
/// The generated accessors hand back one of these for every <c>Add…Handler</c> call, so the server has
/// one shape to dispose whatever the event was. Disposal is idempotent: a subscription can be ended by
/// the client, by the connection closing and by the control leaving the tree, and more than one of
/// those can happen.
/// </remarks>
public sealed class ControlEventSubscription : IDisposable
{
    private Action? _unsubscribe;

    /// <summary>Creates a subscription from the action that removes its handler.</summary>
    /// <param name="unsubscribe">The removal, called once.</param>
    /// <exception cref="ArgumentNullException"><paramref name="unsubscribe"/> is null.</exception>
    public ControlEventSubscription(Action unsubscribe)
    {
        ArgumentNullException.ThrowIfNull(unsubscribe);

        _unsubscribe = unsubscribe;
    }

    /// <summary>True once <see cref="Dispose"/> has run.</summary>
    public bool IsDisposed => Volatile.Read(ref _unsubscribe) is null;

    /// <summary>Removes the handler. Safe to call more than once, and from any thread.</summary>
    public void Dispose()
    {
        Action? unsubscribe = Interlocked.Exchange(ref _unsubscribe, null);

        unsubscribe?.Invoke();
    }
}

/// <summary>
/// Everything generated code knows about one control type: its descriptor table, direct read and
/// write access, and its events.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is the seam between the generator and the runtime.</b> An implementation is emitted code
/// that names the control's own members: the <c>switch</c> in <see cref="TryGet"/> contains
/// <c>case "Text": writer.WriteStringValue(value.Text);</c>, not a member lookup. Nothing here is
/// abstract over a member table, which is what keeps the feature free of reflection and able to claim
/// <c>IsAotCompatible</c>.
/// </para>
/// <para>
/// The methods are all UI-thread only. Every command that reaches them did so through
/// <see cref="UiThread"/>, and an event handler is invoked by the control on the thread that raised it.
/// </para>
/// </remarks>
public abstract class ControlAccessor
{
    /// <summary>The control type this accessor describes, as a script writes it.</summary>
    public abstract string TypeName { get; }

    /// <summary>
    /// The descriptor table: every property this accessor covers, merged up the control's base chain
    /// and sorted by name.
    /// </summary>
    public abstract IReadOnlyList<ControlPropertyDescriptor> Properties { get; }

    /// <summary>The event names this accessor can subscribe to, sorted.</summary>
    public abstract IReadOnlyList<string> Events { get; }

    /// <summary>
    /// Writes the named property's current value, or reports that this accessor has no such property.
    /// </summary>
    /// <param name="control">The control to read. It must be of <see cref="TypeName"/>.</param>
    /// <param name="name">The property name.</param>
    /// <param name="writer">The writer, positioned where the value goes.</param>
    /// <returns>True when the property exists on this accessor; false when it does not.</returns>
    /// <remarks>
    /// A property whose type this build cannot write returns true and writes
    /// <c>{"$unsupported":"TypeName"}</c>: the property exists, which is the question the return value
    /// answers, and the value is honestly reported as unmovable.
    /// </remarks>
    public abstract bool TryGet(Control control, string name, Utf8JsonWriter writer);

    /// <summary>
    /// Writes the named property from <paramref name="value"/>.
    /// </summary>
    /// <param name="control">The control to write. It must be of <see cref="TypeName"/>.</param>
    /// <param name="name">The property name.</param>
    /// <param name="value">The value, as the request wrote it.</param>
    /// <param name="error">The reason the write failed, when it did.</param>
    /// <returns>True when the value was written.</returns>
    /// <remarks>
    /// The caller checks the descriptor table first, so a property that does not exist, has no setter
    /// or is unsupported never reaches here. What can still fail is the conversion: a string where a
    /// number belongs, a colour that is not a colour, a union case that does not exist.
    /// </remarks>
    public abstract bool TrySet(Control control, string name, JsonElement value, out string? error);

    /// <summary>
    /// Attaches <paramref name="handler"/> to the named event.
    /// </summary>
    /// <param name="control">The control to subscribe to. It must be of <see cref="TypeName"/>.</param>
    /// <param name="name">The event name, as <see cref="Events"/> reports it.</param>
    /// <param name="handler">Called on the UI thread each time the event fires.</param>
    /// <param name="token">The subscription, which removes the handler when disposed.</param>
    /// <param name="error">The reason the subscription failed, when it did.</param>
    /// <returns>True when the handler was attached.</returns>
    public abstract bool TrySubscribe(
        Control control,
        string name,
        ControlEventHandler handler,
        out IDisposable? token,
        out string? error);

    /// <summary>The descriptor for <paramref name="name"/>, or null when this accessor has no such property.</summary>
    /// <param name="name">The property name.</param>
    /// <returns>The descriptor, or null.</returns>
    public ControlPropertyDescriptor? Find(string name)
    {
        IReadOnlyList<ControlPropertyDescriptor> properties = Properties;

        for (int index = 0; index < properties.Count; index++)
        {
            if (string.Equals(properties[index].Name, name, StringComparison.Ordinal))
            {
                return properties[index];
            }
        }

        return null;
    }
}

/// <summary>
/// The generated accessor set an application hands to <c>UseAutomation</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Dispatch is most-derived first and ends in a floor.</b> <see cref="For"/> answers the most derived
/// accessor that covers the instance, and a type the generator did not cover - which only a JIT
/// application that loaded an assembly dynamically can produce - falls through to the <c>Control</c>
/// accessor rather than failing. That floor is the design: an uncovered control still answers with
/// <c>Name</c>, <c>Id</c>, <c>Text</c>, <c>Bounds</c> and the rest of the base surface, and reports its
/// own type as uncovered.
/// </para>
/// <para>
/// An application that passes no accessors gets no accessor set at all, and every property command
/// answers <see cref="AutomationErrorCodes.NoAccessors"/> naming the reason rather than throwing.
/// </para>
/// </remarks>
public abstract class ControlAccessorSet
{
    /// <summary>
    /// Every accessor in the set, including the <c>Control</c> floor.
    /// </summary>
    /// <remarks>
    /// Its count is what <c>hello</c> reports as the coverage of the build, so a script can tell a
    /// build that was generated without accessors from one whose coverage simply does not include the
    /// control it asked about.
    /// </remarks>
    public abstract IReadOnlyList<ControlAccessor> Types { get; }

    /// <summary>How many control types this set covers, the <c>Control</c> floor included.</summary>
    public int CoveredTypeCount => Types.Count;

    /// <summary>The most derived accessor that covers <paramref name="control"/>.</summary>
    /// <param name="control">The control to describe.</param>
    /// <returns>The accessor, which is never null: an uncovered type answers the <c>Control</c> floor.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="control"/> is null.</exception>
    public abstract ControlAccessor For(Control control);
}
