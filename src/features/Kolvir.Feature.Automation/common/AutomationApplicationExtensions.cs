namespace Kolvir.Feature.Automation;

/// <summary>
/// The one-line opt-in.
/// </summary>
/// <remarks>
/// The spelling an application uses: <c>application.UseAutomation(new AutomationOptions(4711))</c>.
/// It is a plain forward to <see cref="AutomationServer.Attach(Application, AutomationOptions)"/> so the feature reads like the
/// other registrations an application makes, without a second entry point to keep in step.
/// </remarks>
public static class AutomationApplicationExtensions
{
    /// <summary>
    /// Makes <paramref name="application"/> scriptable over TCP, with a generated accessor set.
    /// </summary>
    /// <param name="application">The application to drive.</param>
    /// <param name="options">Where to listen, and under what terms.</param>
    /// <param name="accessors">
    /// The set the generator emitted for this application - <c>ControlAccessors.All</c> - or null to
    /// attach without control property and event access.
    /// </param>
    /// <returns>The server, which stops the listener when disposed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="application"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// The options name an address the feature will not bind without being told to.
    /// </exception>
    /// <remarks>
    /// This is the whole opt-in, and naming the accessors is the whole of the property and event
    /// configuration: <c>application.UseAutomation(options, ControlAccessors.All)</c>. There is no
    /// static registration and no module initializer, so an application that names nothing has no
    /// property access rather than a reflective one - which is what lets the feature stay AOT-clean.
    /// </remarks>
    public static AutomationServer UseAutomation(
        this Application application,
        AutomationOptions options,
        ControlAccessorSet? accessors) =>
        AutomationServer.Attach(application, options, accessors);

    /// <summary>
    /// Makes <paramref name="application"/> scriptable over TCP, without control accessors.
    /// </summary>
    /// <param name="application">The application to drive.</param>
    /// <param name="options">Where to listen, and under what terms.</param>
    /// <returns>The server, which stops the listener when disposed.</returns>
    /// <exception cref="ArgumentNullException">Either argument is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// The options name an address the feature will not bind without being told to.
    /// </exception>
    /// <remarks>
    /// The window commands work; every property and event command answers
    /// <see cref="AutomationErrorCodes.NoAccessors"/> and <c>hello</c> reports the same coverage gap up
    /// front.
    /// </remarks>
    public static AutomationServer UseAutomation(this Application application, AutomationOptions options) =>
        AutomationServer.Attach(application, options, accessors: null);
}
