using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// <c>ping</c>: liveness, and nothing else.
/// </summary>
/// <remarks>
/// Deliberately free of any state that could make it fail. A client uses it to know the socket is
/// alive and the server is answering; anything it might want to learn about the application belongs
/// in <c>app</c>, and anything about timing belongs in <c>sync</c>.
/// </remarks>
internal static class PingCommand
{
    internal const string Name = "ping";

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        result.WriteStartObject();
        result.WriteBoolean("pong", true);
        result.WriteEndObject();
    }
}
