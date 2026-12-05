using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// <c>events.subscribe</c> and <c>events.unsubscribe</c>: make a control's events arrive on this
/// connection, and stop them.
/// </summary>
/// <remarks>
/// <para>
/// <b>Resolved through the generated accessor set.</b> The event names a build accepts are the
/// <c>Add…Handler</c> pairs the generator found on that control's type, so a request for an event that
/// does not exist is answered <c>unknown_event</c> with the list it could have asked for rather than by
/// an empty success.
/// </para>
/// <para>
/// <b>A subscription belongs to the connection that made it.</b> It is removed when that connection
/// ends, when the control leaves the tree, and on an explicit unsubscribe - and every one of those is
/// reachable more than once, so removal is a first-writer-wins dispose rather than a counter. A
/// subscription that outlived either half would be a handler firing at a socket nobody reads, which is
/// what D9's "per connection" rule exists to prevent.
/// </para>
/// </remarks>
internal static class EventSubscribeCommand
{
    internal const string Name = "events.subscribe";

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        ControlAccessorSet accessors = ControlReader.Require(context);
        ControlEventHub hub = ControlEvents.Require(context);
        Control control = ControlAddress.Resolve(context, request, out string id);
        ControlAccessor accessor = ControlReader.Accessor(accessors, control);
        string eventName = ReadEventName(request, accessor);

        UiThread.Run(context.Application, () => hub.Subscribe(accessor, control, eventName));

        result.WriteStartObject();
        result.WriteString("control", id);
        result.WriteString("event", eventName);
        result.WriteBoolean("subscribed", true);
        result.WriteNumber("subscriptions", hub.SubscriptionCount);
        result.WriteEndObject();
    }

    internal static string ReadEventName(JsonElement request, ControlAccessor accessor)
    {
        if (!request.TryGetProperty("event", out JsonElement element)
            || element.ValueKind != JsonValueKind.String
            || element.GetString() is not { Length: > 0 } name)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"event\" is the name of the event to subscribe to. `control.props list` reports the ones that exist.");
        }

        foreach (string candidate in accessor.Events)
        {
            if (string.Equals(candidate, name, StringComparison.Ordinal))
            {
                return name;
            }
        }

        var available = string.Join(", ", accessor.Events);

        throw new AutomationCommandException(
            AutomationErrorCodes.UnknownEvent,
            $"\"{name}\" is not an event of {accessor.TypeName}. This control has: {(available.Length == 0 ? "none" : available)}.");
    }
}

/// <summary><c>events.unsubscribe</c>: stop one subscription on this connection.</summary>
internal static class EventUnsubscribeCommand
{
    internal const string Name = "events.unsubscribe";

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        ControlAccessorSet accessors = ControlReader.Require(context);
        ControlEventHub hub = ControlEvents.Require(context);
        Control control = ControlAddress.Resolve(context, request, out string id);
        ControlAccessor accessor = ControlReader.Accessor(accessors, control);
        string eventName = EventSubscribeCommand.ReadEventName(request, accessor);

        bool removed = UiThread.Read(context.Application, () => hub.Unsubscribe(id, eventName));

        result.WriteStartObject();
        result.WriteString("control", id);
        result.WriteString("event", eventName);
        result.WriteBoolean("unsubscribed", removed);
        result.WriteNumber("subscriptions", hub.SubscriptionCount);
        result.WriteEndObject();
    }
}

/// <summary>Reaches the connection's event hub, or explains that it has none.</summary>
internal static class ControlEvents
{
    /// <summary>The hub this connection writes notifications through.</summary>
    /// <exception cref="AutomationCommandException"><see cref="AutomationErrorCodes.NoAccessors"/>.</exception>
    public static ControlEventHub Require(CommandContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return context.Events
            ?? throw new AutomationCommandException(
                AutomationErrorCodes.NoAccessors,
                "This application attached automation without a generated accessor set, so no control "
                + "event can be reached. Pass ControlAccessors.All to UseAutomation - the set the "
                + "Kolvir.Feature.Automation generator emits - and rebuild.");
    }
}
