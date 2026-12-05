using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// Which of the two modes a request asks for, and which of them this build can actually perform.
/// </summary>
/// <remarks>
/// <para>
/// <b>The mode is per request.</b> A test that wants to prove a keyboard shortcut reaches the
/// application may need the real input queue, while the step before it - clicking into the text box so
/// the shortcut has a focus to reach - is faster and more reliable virtually and does not depend on
/// where the pointer happens to be. D3 has the reasoning; this is where it is read.
/// </para>
/// <para>
/// <b>A mode this build cannot perform is refused before anything is touched.</b> Not approximated,
/// and not silently downgraded: `native` on a Linux or macOS build, and `native` in a build whose
/// platform half is the portable one, are both <see cref="AutomationErrorCodes.ModeNotSupported"/> with
/// a message naming the platform. A script must never get a result from a different world than the one
/// it asked for, and finding out later from a screenshot that does not match is the failure this
/// prevents.
/// </para>
/// </remarks>
internal static class InputModes
{
    /// <summary>
    /// The mode <paramref name="request"/> asks for, or the session's default when it says nothing.
    /// </summary>
    /// <exception cref="AutomationCommandException">The field is present and is not a mode name.</exception>
    public static AutomationInputMode Read(CommandContext context, JsonElement request)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!request.TryGetProperty("mode", out JsonElement element) || element.ValueKind == JsonValueKind.Null)
        {
            return context.Options.DefaultMode;
        }

        string? requested = element.ValueKind == JsonValueKind.String ? element.GetString() : null;

        return requested?.ToLowerInvariant() switch
        {
            "virtual" => AutomationInputMode.Virtual,
            "native" => AutomationInputMode.Native,
            _ => throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"mode\" is \"virtual\" or \"native\"."),
        };
    }

    /// <summary>
    /// Refuses <paramref name="mode"/> when this build cannot perform it.
    /// </summary>
    /// <param name="mode">The mode the request asked for.</param>
    /// <param name="command">The command an error message names, for a reader.</param>
    /// <exception cref="AutomationCommandException"><see cref="AutomationErrorCodes.ModeNotSupported"/>.</exception>
    public static void Require(AutomationInputMode mode, string command)
    {
        if (mode != AutomationInputMode.Native || PlatformInput.Current.Supported)
        {
            return;
        }

        throw new AutomationCommandException(
            AutomationErrorCodes.ModeNotSupported,
            $"`{command}` cannot perform \"native\" input on this build. {PlatformInput.Current.UnsupportedReason} "
            + "`hello` reports the modes this build has in its own \"modes\" block, so a client can ask "
            + "rather than discover this by failing.");
    }

    /// <summary>The modes this build performs, sorted, which is what <c>hello</c> publishes.</summary>
    /// <remarks>
    /// Derived from the platform half rather than declared beside it, for the same reason the capability
    /// list is derived from the dispatch table: a build cannot advertise a mode it cannot perform.
    /// </remarks>
    public static string[] Available()
    {
        return PlatformInput.Current.Supported ? ["native", "virtual"] : ["virtual"];
    }

    /// <summary>
    /// Writes <c>hello</c>'s <c>modes</c> block: what this build performs, and why it does not perform
    /// the other one.
    /// </summary>
    /// <remarks>
    /// The point of the block is that a client does not have to send a <c>native</c> request to learn
    /// it would be refused, and that a person reading a transcript can see which platform the build was
    /// running on. So the reason is a sentence rather than a code, and it names the platform.
    /// </remarks>
    public static void WriteCapabilities(Utf8JsonWriter writer, AutomationInputMode defaultMode)
    {
        ArgumentNullException.ThrowIfNull(writer);

        IPlatformInput platform = PlatformInput.Current;

        writer.WriteStartObject("modes");
        writer.WriteString("default", ProtocolText.ModeName(defaultMode));

        writer.WriteStartArray("available");

        foreach (string name in Available())
        {
            writer.WriteStringValue(name);
        }

        writer.WriteEndArray();

        writer.WriteStartObject("native");
        writer.WriteBoolean("available", platform.Supported);
        writer.WriteString("platform", HostPlatform.Name);
        writer.WriteString("mechanism", platform.Mechanism);

        if (platform.Supported)
        {
            writer.WriteNull("reason");
        }
        else
        {
            writer.WriteString("reason", platform.UnsupportedReason);
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }
}
