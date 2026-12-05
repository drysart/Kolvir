namespace Kolvir.Feature.Automation;

/// <summary>What the application calls itself, as far as the protocol is concerned.</summary>
internal static class ApplicationIdentity
{
    /// <summary>
    /// The application's name: the one it was configured with, and failing that the key it took its
    /// process-wide slot with.
    /// </summary>
    /// <remarks>
    /// This is the same resolution <see cref="Application.InstanceKey"/> uses, minus the entry
    /// assembly fallback it has already applied, so `hello` and `app` name the application the same
    /// way the rest of the process does.
    /// </remarks>
    public static string Name(Application application)
    {
        ArgumentNullException.ThrowIfNull(application);

        return string.IsNullOrWhiteSpace(application.Options.ApplicationName)
            ? application.InstanceKey
            : application.Options.ApplicationName!;
    }
}
