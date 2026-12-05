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
/// <b>A window the platform will not paint is rendered instead of waited for.</b> A minimised, hidden
/// or otherwise unpaintable window produces no frame at all, so waiting would spend the whole timeout
/// to report that a write which succeeded had not finished. When no window is in a state where the
/// platform would paint it, this ticks the application's frame handlers once and then renders the tree
/// itself - see <see cref="ForcedRenderer"/> - and says so, through <c>painted</c> and <c>forced</c>, so
/// a client can tell a real frame from a rendered one. An application with no window at all still waits
/// rather than rendering nothing, because a window may yet be created.
/// </para>
/// <para>
/// <b>A timeout that is genuine is still a timeout.</b> A window that is visible, unminimised and
/// simply not painting is something going wrong, and that answers
/// <see cref="AutomationErrorCodes.SyncTimeout"/> - the distinction between "the platform was never
/// going to paint" and "the application did not paint" is the point of having two paths.
/// </para>
/// <para>
/// <b>The repaint request is queued rather than waited for.</b> A synchronous request from this thread
/// would be waiting on the UI thread to start a paint it has not been asked for yet, which is a
/// deadlock with extra steps; the frame clock is what the wait is on, and the queued work is what
/// eventually signals it.
/// </para>
/// </remarks>
internal static class FrameSync
{
    /// <summary>
    /// Settles the application: renders when nothing could paint, and otherwise waits for the next
    /// frame.
    /// </summary>
    /// <param name="context">The connection's context.</param>
    /// <param name="timeout">How long to wait for a frame the platform will paint.</param>
    /// <param name="force">True to render whether or not a window could have painted.</param>
    /// <param name="forced">True when the answer came from a render rather than a real paint.</param>
    /// <returns>The frame count the settle produced.</returns>
    /// <exception cref="AutomationCommandException">
    /// <see cref="AutomationErrorCodes.SyncTimeout"/> when no frame arrived, or
    /// <see cref="AutomationErrorCodes.NoRenderSize"/> when a forced settle had nothing to render at.
    /// </exception>
    public static long Settle(CommandContext context, TimeSpan timeout, bool force, out bool forced)
    {
        ArgumentNullException.ThrowIfNull(context);

        int rendered = RenderIfNeeded(context, force);

        if (rendered > 0)
        {
            forced = true;
            return context.Frames.Count;
        }

        forced = false;

        // Asked to render and there was nothing to render at. A client that asked explicitly is owed
        // the reason rather than a timeout that says the application was slow, which it was not.
        if (force)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.NoRenderSize,
                "No window has a client size to render at. A forced frame uses the last non-empty "
                + "size a window had, and no window has been shown at one yet.");
        }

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

    /// <summary>Reads the optional <c>force</c> field, which is false when absent.</summary>
    /// <exception cref="AutomationCommandException">The field is present and is not a boolean.</exception>
    public static bool ReadForce(JsonElement request)
    {
        if (!request.TryGetProperty("force", out JsonElement force) || force.ValueKind == JsonValueKind.Null)
        {
            return false;
        }

        return force.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"force\" is true or false."),
        };
    }

    /// <summary>
    /// Renders instead of waiting, when a window the platform will not paint has asked for a settle,
    /// and returns how many windows it produced a frame for.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The decision and the render are one call on the UI thread rather than two, because both read the
    /// window tree and the tree is only safe to read there. It also keeps the common case - a visible
    /// window waiting for its own paint - at one marshalled round trip.
    /// </para>
    /// <para>
    /// An application that is not running has no loop, so there is no UI thread to marshal to and
    /// nothing else touching the tree: the calling thread is the only reader, and settles in place. A
    /// tick is dispatched there only if that thread is the one that owns the UI, which is what
    /// <see cref="IFrameRequestManager"/> requires and throws for.
    /// </para>
    /// </remarks>
    private static int RenderIfNeeded(CommandContext context, bool force)
    {
        Application application = context.Application;

        if (application.IsRunning)
        {
            int rendered = 0;

            application.Backend.Invoke(
                () =>
                {
                    if (force || !context.Renderer.AnyWindowCanPaint())
                    {
                        rendered = RenderAll(context, tick: true);
                    }
                },
                synchronous: true);

            return rendered;
        }

        if (force || !context.Renderer.AnyWindowCanPaint())
        {
            return RenderAll(context, tick: application.CheckAccess());
        }

        return 0;
    }

    /// <summary>
    /// Renders every window that can be rendered, and disposes the pixels it did not need.
    /// </summary>
    /// <param name="context">The session's context.</param>
    /// <param name="tick">
    /// True to run the application's frame-request handlers once first. It is false only when the caller
    /// cannot be on the UI thread, which is the one thing those handlers may not run on.
    /// </param>
    /// <remarks>
    /// <b>A forced settle ticks, then renders, and the order is the reason it is useful.</b> A minimised
    /// window's frame clock is paused, so an animation has stopped where it was: the tick is what moves
    /// it, and the render is what shows where it got to. Rendered first, the frame would be the state
    /// the pause left behind and the tick would have achieved nothing.
    /// </remarks>
    private static int RenderAll(CommandContext context, bool tick)
    {
        if (tick)
        {
            Tick(context.Application);
        }

        List<ForcedFrame> frames = context.Renderer.RenderAll();

        try
        {
            return frames.Count;
        }
        finally
        {
            foreach (ForcedFrame frame in frames)
            {
                frame.Dispose();
            }
        }
    }

    /// <summary>
    /// Runs each window's frame-request handlers once, now, so an animation whose clock has paused
    /// advances by the real time that has passed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The jump is the correct answer, not a defect.</b> A handler measures the gap itself with a
    /// <see cref="TimeProvider"/>, so a forced tick after a pause advances the animation by the whole
    /// pause. One forced tick is not one frame interval, and treating the jump as a bug would put the
    /// animation back out of step with the clock it is driven from.
    /// </para>
    /// <para>
    /// <b>The manager is optional and its absence is not a failure.</b> Core registers none, the headless
    /// backend registers none, and an application with no frame facility has no animation to advance:
    /// the render still paints whatever state it is in. That is why this asks rather than reaching into
    /// anything, and why a window without one is skipped rather than reported.
    /// </para>
    /// </remarks>
    private static void Tick(Application application)
    {
        foreach (Window window in application.Windows)
        {
            if (window.IsClosed)
            {
                continue;
            }

            if (window.Services.GetService(typeof(IFrameRequestManager)) is IFrameRequestManager manager)
            {
                manager.ForceTick();
            }
        }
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