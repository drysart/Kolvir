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
/// The wait is on <see cref="FrameClock"/>, which counts the frames the application's own windows
/// painted. The request first asks the UI thread to repaint, because a script that has just changed
/// something and an application that has gone idle both look the same from here: without that
/// request, a `sync` against a quiescent window would wait for a frame nothing was going to
/// produce. The repaint request is queued rather than waited for, so the UI thread is never blocked
/// by the very client that is waiting on it.
/// </para>
/// <para>
/// <b>A window the platform will not paint is rendered instead of waited for.</b> A minimised,
/// hidden or otherwise unpaintable window produces no frame at all, so waiting would spend the whole
/// timeout to report that a write which succeeded had not finished. When no window is in a state
/// where the platform would paint it, this ticks the application's frame handlers once and then
/// renders the tree itself - see <see cref="ForcedRenderer"/> - and answers with <c>painted</c> and
/// <c>forced</c> so a client can tell a real frame from a rendered one. A client may also ask for
/// that with <c>"force": true</c>, which renders whether or not a window could have painted. An
/// application with no window at all still waits rather than rendering nothing, because a window may
/// yet be created.
/// </para>
/// <para>
/// <b>A timeout that is genuine is still a timeout.</b> A window that is visible, unminimised and
/// simply not painting is something going wrong, and that answers
/// <see cref="AutomationErrorCodes.SyncTimeout"/> - the distinction between "the platform was never
/// going to paint" and "the application did not paint" is the point of having two paths.
/// </para>
/// </remarks>
internal static class SyncCommand
{
    internal const string Name = "sync";

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        TimeSpan timeout = ReadTimeout(context, request);
        bool force = ReadForce(request);

        int painted = Settle(context, force);

        if (painted > 0)
        {
            WriteForced(result, context.Frames.Count);
            return;
        }

        // Asked to render and there was nothing to render at. A client that asked explicitly is
        // owed the reason rather than a timeout that says the application was slow, which it was not.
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
    /// Renders instead of waiting when a window the platform will not paint has asked for a settle,
    /// and returns how many windows it produced a frame for.
    /// </summary>
    /// <param name="context">The session's context.</param>
    /// <param name="force">True when the request asked to render regardless of visibility.</param>
    /// <returns>The number of forced frames, which is zero when the caller should wait instead.</returns>
    /// <remarks>
    /// <para>
    /// The decision and the render are one call on the UI thread rather than two, because both read
    /// the window tree and the tree is only safe to read there. It also keeps the common case - a
    /// visible window waiting for its own paint - at one marshalled round trip.
    /// </para>
    /// <para>
    /// An application that is not running has no loop, so there is no UI thread to marshal to and
    /// nothing else touching the tree: the calling thread is the only reader, and settles in place.
    /// That is a test harness or a client that connected during startup, and waiting out a timeout
    /// there would report a slow application that does not exist. A tick is dispatched there only if
    /// that thread is the one that owns the UI, which is what <see cref="IFrameRequestManager"/>
    /// requires and throws for.
    /// </para>
    /// </remarks>
    private static int Settle(CommandContext context, bool force)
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
                        rendered = Render(context, tick: true);
                    }
                },
                synchronous: true);

            return rendered;
        }

        if (force || !context.Renderer.AnyWindowCanPaint())
        {
            return Render(context, tick: application.CheckAccess());
        }

        return 0;
    }

    /// <summary>
    /// Renders every window that can be rendered, and disposes the pixels it did not need.
    /// </summary>
    /// <param name="context">The session's context.</param>
    /// <param name="tick">
    /// True to run the application's frame-request handlers once first. It is false only when the
    /// caller cannot be on the UI thread, which is the one thing those handlers may not run on.
    /// </param>
    /// <remarks>
    /// <b>A forced settle ticks, then renders, and the order is the reason it is useful.</b> A
    /// minimised window's frame clock is paused, so an animation has stopped where it was: the tick
    /// is what moves it, and the render is what shows where it got to. Rendered first, the frame
    /// would be the state the pause left behind and the tick would have achieved nothing.
    /// </remarks>
    private static int Render(CommandContext context, bool tick)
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
    /// <param name="application">The application whose windows to tick. It must own the UI thread.</param>
    /// <remarks>
    /// <para>
    /// <b>The jump is the correct answer, not a defect.</b> A handler measures the gap itself with a
    /// <see cref="TimeProvider"/>, so a forced tick after a pause advances the animation by the whole
    /// pause. One forced tick is not one frame interval, and treating the jump as a bug would put the
    /// animation back out of step with the clock it is driven from.
    /// </para>
    /// <para>
    /// <b>The manager is optional and its absence is not a failure.</b> Core registers none, the
    /// headless backend registers none, and an application with no frame facility has no animation to
    /// advance: the render below still paints whatever state it is in. That is why this asks rather
    /// than reaching into anything, and why a window without one is skipped rather than reported.
    /// </para>
    /// <para>
    /// <b>This is core's capability, not this feature's.</b> Only the manager that holds the handlers
    /// can dispatch them, so the dispatch rule - the UI thread, no dispatch from inside a dispatch -
    /// lives in <see cref="IFrameRequestManager.ForceTick"/> and throws rather than being worked
    /// around here.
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

    private static TimeSpan ReadTimeout(CommandContext context, JsonElement request)
    {
        TimeSpan timeout = context.Options.SyncTimeout;

        if (!request.TryGetProperty("timeoutMs", out JsonElement timeoutElement)
            || timeoutElement.ValueKind == JsonValueKind.Null)
        {
            return timeout;
        }

        if (timeoutElement.ValueKind != JsonValueKind.Number
            || !timeoutElement.TryGetInt32(out int milliseconds)
            || milliseconds < 0)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"timeoutMs\" is a whole number of milliseconds, zero or greater.");
        }

        return TimeSpan.FromMilliseconds(Math.Min(milliseconds, AutomationProtocol.MaxSyncTimeoutMs));
    }

    private static bool ReadForce(JsonElement request)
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
    /// The answer to a request this command rendered for, which says so: a client that cannot tell a
    /// real frame from a rendered one cannot tell a run that happened on screen from one that did
    /// not.
    /// </summary>
    private static void WriteForced(Utf8JsonWriter result, long frame)
    {
        result.WriteStartObject();
        result.WriteNumber("frame", frame);
        result.WriteBoolean("painted", true);
        result.WriteBoolean("forced", true);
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
