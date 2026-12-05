using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// <c>hello</c>: the handshake. Protocol version, what this build can do, who is answering, and
/// whether the client has to authenticate before it may do anything else.
/// </summary>
/// <remarks>
/// <para>
/// The capability list is read from the command table, so it is what this build dispatches and not
/// what a document says it should. A layer that adds a command adds it to the table and it appears
/// here; a build that ships a subset reports the subset. That is what lets the window, control-tree
/// and input layers land without this layer being rewritten, and it is why a client should ask
/// rather than assume.
/// </para>
/// <para>
/// A client may state the protocol version it was written against. One this build does not speak is
/// a clean <see cref="AutomationErrorCodes.UnsupportedProtocol"/> rather than a sequence of commands
/// that answer slightly differently from what the client expects.
/// </para>
/// </remarks>
internal static class HelloCommand
{
    internal const string Name = "hello";

    internal const string ServerName = "Kolvir.Feature.Automation";

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        if (request.TryGetProperty("protocol", out JsonElement protocol) && protocol.ValueKind != JsonValueKind.Null)
        {
            if (protocol.ValueKind != JsonValueKind.Number || !protocol.TryGetInt32(out int requested))
            {
                throw new AutomationCommandException(
                    AutomationErrorCodes.InvalidRequest,
                    "\"protocol\" is an integer version number.");
            }

            if (requested != AutomationProtocol.Version)
            {
                throw new AutomationCommandException(
                    AutomationErrorCodes.UnsupportedProtocol,
                    $"This build speaks protocol {AutomationProtocol.Version}; the client asked for {requested}.");
            }
        }

        result.WriteStartObject();
        result.WriteNumber("protocol", AutomationProtocol.Version);
        result.WriteString("server", ServerName);
        result.WriteString("application", ApplicationIdentity.Name(context.Application));
        result.WriteNumber("processId", Environment.ProcessId);
        result.WriteString("defaultMode", ProtocolText.ModeName(context.Options.DefaultMode));
        result.WriteBoolean("authenticationRequired", context.Options.RequiresAuthentication);

        // "Authenticated" is about this connection rather than about the server: a connection that
        // needs no token can run every command, so it is authenticated in the only sense that
        // matters to a client.
        result.WriteBoolean(
            "authenticated",
            context.IsAuthenticated || !context.Options.RequiresAuthentication);

        result.WriteStartArray("capabilities");

        foreach (string name in context.Registry.Names)
        {
            result.WriteStringValue(name);
        }

        result.WriteEndArray();

        // Which input and screenshot modes this build performs, and - when it does not perform one -
        // why, in a sentence naming the platform. A client that has to send a request to discover that
        // the mode it wanted is unavailable has already written the test that fails on it.
        InputModes.WriteCapabilities(result, context.Options.DefaultMode);

        // Coverage, so that "this property does not exist" and "this build was generated without
        // accessors" are two facts a script can tell apart before it writes the request that would
        // confuse them. The count is the number of control types the generated set covers, the
        // Control floor included.
        result.WriteStartObject("accessors");

        if (context.Accessors is { } accessors)
        {
            result.WriteBoolean("attached", true);
            result.WriteNumber("types", accessors.CoveredTypeCount);
        }
        else
        {
            result.WriteBoolean("attached", false);
            result.WriteNumber("types", 0);
            result.WriteString(
                "reason",
                "This application attached automation without a generated accessor set, so control "
                + "properties and events are unreachable. Pass ControlAccessors.All to UseAutomation.");
        }

        result.WriteEndObject();
        result.WriteEndObject();
    }
}
