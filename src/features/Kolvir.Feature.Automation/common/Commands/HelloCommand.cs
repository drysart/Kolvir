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
        result.WriteEndObject();
    }
}
