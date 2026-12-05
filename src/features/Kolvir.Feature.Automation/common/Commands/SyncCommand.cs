using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// <c>sync</c>: block until the application has painted one more frame, and report the frame count it
/// settled at.
/// </summary>
/// <remarks>
/// <para>
/// This is the primitive every script above this layer depends on. It is what turns "do X, then look"
/// into something that is not a sleep: a sleep guesses how long a layout pass, a paint and a present
/// take on this machine with this content, and a guess that is too short reads a frame from before the
/// change, while a guess that is too long makes every script slow. Waiting for a frame costs exactly as
/// long as the frame does.
/// </para>
/// <para>
/// The settle itself lives in <see cref="FrameSync"/>, because the property writes and the focus change
/// in layer 3 wait for the same thing and D4 has to mean one thing. That includes the forced path: a
/// window the platform will not paint is rendered rather than waited for, and the answer says so with
/// <c>painted</c> and <c>forced</c>. What is left here is the command: the timeout and the force a
/// request asked for, and the error a frame that never arrived produces.
/// </para>
/// </remarks>
internal static class SyncCommand
{
    internal const string Name = "sync";

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        TimeSpan timeout = FrameSync.Timeout(context, request);
        bool force = FrameSync.ReadForce(request);

        long frame = FrameSync.Settle(context, timeout, force, out bool forced);

        result.WriteStartObject();
        result.WriteNumber("frame", frame);

        // A client that cannot tell a real frame from a rendered one cannot tell a run that happened on
        // screen from one that did not.
        if (forced)
        {
            result.WriteBoolean("painted", true);
            result.WriteBoolean("forced", true);
        }

        result.WriteEndObject();
    }
}