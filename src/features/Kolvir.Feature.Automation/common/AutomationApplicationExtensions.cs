namespace Kolvir.Feature.Automation;

/// <summary>
/// The one-line opt-in.
/// </summary>
/// <remarks>
/// The spelling an application uses: <c>application.UseAutomation(new AutomationOptions(4711))</c>.
/// It is a plain forward to <see cref="AutomationServer.Attach"/> so the feature reads like the
/// other registrations an application makes, without a second entry point to keep in step.
/// </remarks>
public static class AutomationApplicationExtensions
{
    /// <summary>
    /// Makes <paramref name="application"/> scriptable over TCP.
    /// </summary>
    /// <param name="application">The application to drive.</param>
    /// <param name="options">Where to listen, and under what terms.</param>
    /// <returns>The server, which stops the listener when disposed.</returns>
    /// <exception cref="ArgumentNullException">Either argument is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// The options name an address the feature will not bind without being told to.
    /// </exception>
    public static AutomationServer UseAutomation(this Application application, AutomationOptions options) =>
        AutomationServer.Attach(application, options);
}
