using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// The one place a command waits for the application to paint, so that "return the frame it settled
/// at" means the same thing everywhere.
/// </summary>
/// <remarks>
/// <para>
/// <b>D4: a mutating command in this layer or above returns the frame it settled at.</b> A property
/// write changes what the window draws, so a script that read the control back immediately would be
/// reading the model rather than the screen, and a screenshot would be one frame stale. Waiting here
/// is what makes "set this, then look" mean something.
/// </para>
/// <para>
/// The repaint request is queued rather than waited for. A synchronous request from this thread would
/// be waiting on the UI thread to start a paint it has not been asked for yet, which is a deadlock with
/// extra steps; the frame clock is what the wait is on, and the queued work is what eventually signals
/// it.
/// </para>
/// </remarks>
internal static class FrameSync
{
    /// <summary>
    /// Asks the application to repaint and waits for the next frame.
    /// </summary>
    /// <param name="context">The connection's context.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <returns>The frame count the wait settled at.</returns>
    /// <exception cref="AutomationCommandException"><see cref="AutomationErrorCodes.SyncTimeout"/> when no frame arrived.</exception>
    public static long Settle(CommandContext context, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(context);

        RequestRepaint(context.Application);

        if (!context.Frames.TryWaitForNextFrame(timeout, context.Stopping, out long frame))
        {
            // A wait cut short by shutdown is not a timeout: the connection is closing and the session
            // turns the cancellation into no answer at all.
            context.Stopping.ThrowIfCancellationRequested();

            throw new AutomationCommandException(
                AutomationErrorCodes.SyncTimeout,
                $"No frame was painted within {timeout.TotalMilliseconds:0} ms.");
        }

        return frame;
    }

    /// <summary>Reads the timeout a request asked for, capped at the protocol's maximum.</summary>
    /// <param name="context">The connection's context, which carries the configured default.</param>
    /// <param name="request">The request.</param>
    /// <param name="field">The field to read, usually <c>timeoutMs</c>.</param>
    /// <returns>The timeout to use.</returns>
    /// <exception cref="AutomationCommandException">The field is present and is not a whole number of milliseconds.</exception>
    public static TimeSpan Timeout(CommandContext context, JsonElement request, string field = "timeoutMs")
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!request.TryGetProperty(field, out JsonElement element) || element.ValueKind == JsonValueKind.Null)
        {
            return context.Options.SyncTimeout;
        }

        if (element.ValueKind != JsonValueKind.Number
            || !element.TryGetInt32(out int milliseconds)
            || milliseconds < 0)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                $"\"{field}\" is a whole number of milliseconds, zero or greater.");
        }

        return TimeSpan.FromMilliseconds(Math.Min(milliseconds, AutomationProtocol.MaxSyncTimeoutMs));
    }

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
