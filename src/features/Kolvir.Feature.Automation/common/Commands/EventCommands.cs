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
/// <b>Every subscription has an id.</b> A client may hold several on the same control and event, so the
/// pair is not an identity - the id is. <c>events.subscribe</c> takes an optional
/// <c>subscriptionId</c> and otherwise generates one, and the reply always states the id in force;
/// <c>events.unsubscribe</c> takes nothing else, because an id is the only thing that names exactly one
/// subscription. A client id that is already live is refused rather than replacing the subscription the
/// client still believes it has.
/// </para>
/// <para>
/// <b>A subscription belongs to the connection that made it.</b> It is removed when that connection
/// ends, when the control leaves the tree, and on an explicit unsubscribe - and every one of those is
/// reachable more than once, so removal is a first-writer-wins dispose rather than a counter. A
/// subscription that outlived either half would be a handler firing at a socket nobody reads, which is
/// what D9's "per connection" rule exists to prevent. When the server is the one ending it, it says so
/// with a terminal notification; see the hub.
/// </para>
/// </remarks>
internal static class EventSubscribeCommand
{
    internal const string Name = "events.subscribe";

    /// <summary>The longest subscription id a client may ask for.</summary>
    internal const int MaximumSubscriptionIdLength = 64;

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        ControlAccessorSet accessors = ControlReader.Require(context);
        ControlEventHub hub = ControlEvents.Require(context);
        Control control = ControlAddress.Resolve(context, request, out string id);
        ControlAccessor accessor = ControlReader.Accessor(accessors, control);
        string eventName = ReadEventName(request, accessor);
        string? requestedId = ReadSubscriptionId(request);

        string subscriptionId = UiThread.Read(
            context.Application,
            () => hub.Subscribe(accessor, control, eventName, requestedId));

        result.WriteStartObject();
        result.WriteString("control", id);
        result.WriteString("event", eventName);
        result.WriteString("subscriptionId", subscriptionId);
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

    /// <summary>Reads the optional <c>subscriptionId</c>, or <c>null</c> when the request omits it.</summary>
    internal static string? ReadSubscriptionId(JsonElement request)
    {
        if (!request.TryGetProperty("subscriptionId", out JsonElement element))
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.String || element.GetString() is not { Length: > 0 } id)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"subscriptionId\" is the id to know this subscription by, as a non-empty string. Omit it "
                + "and the server generates one.");
        }

        if (id.Length > MaximumSubscriptionIdLength)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                $"\"subscriptionId\" is at most {MaximumSubscriptionIdLength} characters, and this one is {id.Length}.");
        }

        return id;
    }
}

/// <summary><c>events.unsubscribe</c>: stop one subscription on this connection, by its id.</summary>
/// <remarks>
/// The id is required and is the only form this command accepts. Unsubscribing by control and event
/// would be ambiguous the moment a client holds two subscriptions on one pair - it would have to pick
/// one, and picking is exactly the silent choice this layer refuses to make.
/// </remarks>
internal static class EventUnsubscribeCommand
{
    internal const string Name = "events.unsubscribe";

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        ControlEventHub hub = ControlEvents.Require(context);

        if (!request.TryGetProperty("subscriptionId", out JsonElement element) || element.ValueKind != JsonValueKind.String)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"subscriptionId\" is the id the subscribe reply reported. It is the only way to name one "
                + "subscription, because a control and an event can carry several.");
        }

        string subscriptionId = element.GetString() ?? string.Empty;

        SubscriptionEnd? ended = UiThread.Read(context.Application, () => hub.Unsubscribe(subscriptionId));

        if (ended is null)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.UnknownSubscription,
                $"No live subscription on this connection has the id \"{subscriptionId}\". An id stops existing " +
                "when its subscription ends - by this command, by its connection closing, or because the control " +
                "it observed was collected, which is announced as a `subscriptionEnded` notification.");
        }

        result.WriteStartObject();
        result.WriteString("control", ended.Value.ControlId);
        result.WriteString("event", ended.Value.EventName);
        result.WriteString("subscriptionId", subscriptionId);
        result.WriteBoolean("unsubscribed", true);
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