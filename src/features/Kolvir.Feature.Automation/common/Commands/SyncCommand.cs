using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// <c>sync</c>: block until the application has painted one more frame, and report the frame count
/// it settled at.
/// </summary>
/// <remarks>
/// <para>
/// This is the primitive every script above this layer depends on. It is what turns "do X, then
/// look" into something that is not a sleep: a sleep guesses how long a layout pass, a paint and a
/// present take on this machine with this content, and a guess that is too short reads a frame from
/// before the change, while a guess that is too long makes every script slow. Waiting for a frame
/// costs exactly as long as the frame does.
/// </para>
/// <para>
/// The wait is on <see cref="FrameClock"/>, which counts the frames the application's own
/// windows painted. The request first asks the UI thread to repaint, because a script that has just
/// changed something and an application that has gone idle both look the same from here: without
/// that request, a `sync` against a quiescent window would wait for a frame nothing was going to
/// produce. The repaint request is queued rather than waited for, so the UI thread is never blocked
/// by the very client that is waiting on it.
/// </para>
/// <para>
/// A frame that does not arrive is an error, not a hang: the answer is
/// <see cref="AutomationErrorCodes.SyncTimeout"/> after the timeout the request asked for, capped by
/// <see cref="AutomationProtocol.MaxSyncTimeoutMs"/>.
/// </para>
/// </remarks>
internal static class SyncCommand
{
    internal const string Name = "sync";

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        TimeSpan timeout = context.Options.SyncTimeout;

        if (request.TryGetProperty("timeoutMs", out JsonElement timeoutElement)
            && timeoutElement.ValueKind != JsonValueKind.Null)
        {
            if (timeoutElement.ValueKind != JsonValueKind.Number
                || !timeoutElement.TryGetInt32(out int milliseconds)
                || milliseconds < 0)
            {
                throw new AutomationCommandException(
                    AutomationErrorCodes.InvalidRequest,
                    "\"timeoutMs\" is a whole number of milliseconds, zero or greater.");
            }

            timeout = TimeSpan.FromMilliseconds(Math.Min(milliseconds, AutomationProtocol.MaxSyncTimeoutMs));
        }

        RequestRepaint(context.Application);

        if (!context.Frames.TryWaitForNextFrame(timeout, context.Stopping, out long frame))
        {
            // A wait cut short by shutdown is not a timeout: the connection is closing and the
            // session turns this into no answer at all.
            context.Stopping.ThrowIfCancellationRequested();

            throw new AutomationCommandException(
                AutomationErrorCodes.SyncTimeout,
                $"No frame was painted within {timeout.TotalMilliseconds:0} ms.");
        }

        result.WriteStartObject();
        result.WriteNumber("frame", frame);
        result.WriteEndObject();
    }

    /// <summary>
    /// Asks every open window to repaint, without waiting for the UI thread to do it.
    /// </summary>
    /// <remarks>
    /// Queued with <c>synchronous: false</c> on purpose. A synchronous call from this thread would
    /// be waiting for the UI thread to finish a repaint it has not started yet, which is a deadlock
    /// with extra steps; the frame clock is what this command waits on, and that is signalled by the
    /// paint the queued work eventually causes.
    /// </remarks>
    private static void RequestRepaint(Application application)
    {
        if (!application.IsRunning || application.IsExiting)
        {
            return;
        }

        application.Backend.Invoke(
            () =>
            {
                foreach (Window window in application.Windows)
                {
                    window.Host.Invalidate();
                }
            },
            synchronous: false);
    }
}
