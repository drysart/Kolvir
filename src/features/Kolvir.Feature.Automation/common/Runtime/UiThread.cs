namespace Kolvir.Feature.Automation;

/// <summary>
/// The one place a command is allowed to touch the application's windows from.
/// </summary>
/// <remarks>
/// <para>
/// <b>A window is UI-thread state.</b> <see cref="Application.Windows"/>, a
/// <see cref="Window"/>'s title, state and size, and everything under
/// <see cref="Window.Host"/> belong to the thread that runs the message loop; the socket
/// thread that answered the request owns none of it. Every read and every action in the window
/// layer therefore goes through here, and through <see cref="IApplicationBackend.Invoke"/>, which is
/// the only sanctioned way onto that thread. A command that reached a <see cref="Window"/> from the
/// connection's thread would be a data race with a paint, and the failure would show up somewhere
/// else entirely.
/// </para>
/// <para>
/// <b>Before the loop and after it there is no thread to marshal onto</b>, and a synchronous
/// <c>Invoke</c> would then wait for a pump that is never coming - a deadlock rather than an error.
/// Those two windows of time are handled by reading inline instead: with no loop running nothing
/// else is mutating the list, which is the same bargain <c>app</c> already makes for its screen
/// list, and it is what lets a client connect during startup and ask what exists.
/// </para>
/// <para>
/// The headless backend's <c>Invoke</c> runs a synchronous action inline on the calling thread - it
/// has no UI thread to hand it to - so a headless run is exercised through exactly the same calls
/// without a pump in the way. That is the backend's own documented behaviour, not a shortcut here.
/// </para>
/// </remarks>
internal static class UiThread
{
    /// <summary>Runs <paramref name="read"/> on the UI thread and returns what it produced.</summary>
    public static T Read<T>(Application application, Func<T> read)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(read);

        if (!application.IsRunning || application.IsExiting)
        {
            return read();
        }

        T value = default!;
        bool produced = false;

        application.Backend.Invoke(
            () =>
            {
                value = read();
                produced = true;
            },
            synchronous: true);

        return produced
            ? value
            : throw new AutomationCommandException(
                AutomationErrorCodes.InternalError,
                "The UI thread did not run the request.");
    }

    /// <summary>Runs <paramref name="action"/> on the UI thread and waits for it.</summary>
    public static void Run(Application application, Action action)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(action);

        if (!application.IsRunning || application.IsExiting)
        {
            action();
            return;
        }

        application.Backend.Invoke(action, synchronous: true);
    }
}
