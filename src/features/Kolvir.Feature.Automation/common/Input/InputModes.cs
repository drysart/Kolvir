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
/// and not silently downgraded: `native` on a Linux build, and `native` in a build whose platform half
/// is the portable one, are both <see cref="AutomationErrorCodes.ModeNotSupported"/> with a message
/// naming the platform. A script must never get a result from a different world than the one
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

    /// <summary>
    /// Refuses <paramref name="mode"/> when this build performs it but a permission it needs is not
    /// granted.
    /// </summary>
    /// <param name="mode">The mode the request asked for.</param>
    /// <param name="command">The command an error message names, for a reader.</param>
    /// <param name="facet">Which half of the platform's capability this command needs.</param>
    /// <param name="what">What is refused, for the sentence: <c>input</c>, or a screenshot.</param>
    /// <remarks>
    /// <para>
    /// <b>A second refusal, deliberately, and not a second code for the same thing.</b>
    /// <see cref="Require"/> answers "this platform has no native path" - Linux, or a build that
    /// compiled the portable assembly - and that is final: no request will ever succeed there. This one
    /// answers "this platform has the path and this process may not use it yet", which a person fixes by
    /// opening a System Settings pane. A client that saw <c>mode_not_supported</c> for the second case
    /// would give up on a platform that does work, so the two are <c>mode_not_supported</c> and
    /// <c>native_unavailable</c> and the message says which permission and where to grant it.
    /// </para>
    /// <para>
    /// It is answered before the window is resolved and before anything is posted, because a native call
    /// without the permission is a silent no-op - the exact failure mode that a script cannot detect for
    /// itself.
    /// </para>
    /// </remarks>
    public static void RequireFacility(
        AutomationInputMode mode,
        string command,
        NativeFacet facet,
        string what)
    {
        if (mode != AutomationInputMode.Native || facet.Available)
        {
            return;
        }

        throw new AutomationCommandException(
            AutomationErrorCodes.NativeUnavailable,
            $"`{command}` cannot perform \"native\" {what} on this machine. {facet.Reason} "
            + "`hello` reports this in its \"modes\" block, per half, so a client can ask before it "
            + "sends the request; \"mode\":\"virtual\" needs neither permission.");
    }

    /// <summary>The modes this build performs, sorted, which is what <c>hello</c> publishes.</summary>
    /// <remarks>
    /// Derived from the platform half rather than declared beside it, for the same reason the capability
    /// list is derived from the dispatch table: a build cannot advertise a mode it cannot perform.
    /// </remarks>
    public static string[] Available() => Available(PlatformInput.Current);

    /// <summary>The modes a given platform half performs, sorted.</summary>
    /// <remarks>
    /// <see cref="IPlatformInput.Supported"/> and not its permissions: a macOS build with neither
    /// permission granted still performs <c>native</c> - it is this process that may not use it until a
    /// person grants one - and that is <c>native_unavailable</c> rather than <c>mode_not_supported</c>.
    /// The permission answer is the <c>native</c> block's own, one field further in.
    /// </remarks>
    public static string[] Available(IPlatformInput platform)
    {
        ArgumentNullException.ThrowIfNull(platform);

        return platform.Supported ? ["native", "virtual"] : ["virtual"];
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
    public static void WriteCapabilities(Utf8JsonWriter writer, AutomationInputMode defaultMode) =>
        WriteCapabilities(writer, defaultMode, PlatformInput.Current);

    /// <summary>
    /// Writes the block for a given platform half, which is how the four macOS permission states are
    /// asserted without granting a test process any permission.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Three answers, because there are three questions.</b> <c>available</c> is the modes this build
    /// implements, which is what <c>available</c> has always meant and what
    /// <c>mode_not_supported</c> follows from. The <c>native</c> block's own <c>available</c> is whether
    /// it can be performed now, which on macOS is both permissions granted. And <c>input</c> and
    /// <c>screenshots</c> are the two halves separately, because Accessibility and Screen Recording are
    /// two grants and a person can hold one without the other.
    /// </para>
    /// <para>
    /// A client that only reads <c>available</c> is no worse off than before this block had permissions
    /// in it: it sends the request and gets <c>native_unavailable</c> naming the pane. A client that reads
    /// <c>native.input</c> or <c>native.screenshots</c> decides before it sends anything, which is the
    /// whole reason the block exists.
    /// </para>
    /// </remarks>
    public static void WriteCapabilities(
        Utf8JsonWriter writer,
        AutomationInputMode defaultMode,
        IPlatformInput platform)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(platform);

        writer.WriteStartObject("modes");
        writer.WriteString("default", ProtocolText.ModeName(defaultMode));

        writer.WriteStartArray("available");

        foreach (string name in Available(platform))
        {
            writer.WriteStringValue(name);
        }

        writer.WriteEndArray();

        NativeAvailability availability = platform.Availability;

        writer.WriteStartObject("native");
        writer.WriteBoolean("available", availability.Available);
        writer.WriteString("platform", HostPlatform.Name);
        writer.WriteString("mechanism", platform.Mechanism);
        WriteReason(writer, availability.Reason);
        WriteFacet(writer, "input", availability.Input);
        WriteFacet(writer, "screenshots", availability.Screenshots);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    /// <summary>One half of the <c>native</c> block: whether it can run, and why not when it cannot.</summary>
    private static void WriteFacet(Utf8JsonWriter writer, string name, NativeFacet facet)
    {
        writer.WriteStartObject(name);
        writer.WriteBoolean("available", facet.Available);
        WriteReason(writer, facet.Reason);
        writer.WriteEndObject();
    }

    /// <summary>Writes a reason as a string or an explicit null, so the field is always present.</summary>
    /// <remarks>
    /// A client that switches on a field's presence must not have to treat "this build does not write
    /// it" and "there is nothing to say" as the same thing, which is why an available mode writes null
    /// rather than omitting the field.
    /// </remarks>
    private static void WriteReason(Utf8JsonWriter writer, string? reason)
    {
        if (reason is null)
        {
            writer.WriteNull("reason");
        }
        else
        {
            writer.WriteString("reason", reason);
        }
    }

}
