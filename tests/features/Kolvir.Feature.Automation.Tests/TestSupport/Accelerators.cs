namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// The accelerator text a menu item reports, which is the platform's rather than the protocol's.
/// </summary>
/// <remarks>
/// <see cref="MenuItem.ShortcutDisplayText"/> is built from
/// <see cref="Shortcut.DisplayText"/>, and that spells the modifier the way the platform does: a
/// primary accelerator is <c>Cmd</c> on macOS and <c>Ctrl</c> everywhere else. The window layer
/// reports that text as it is, because a script reading a menu on a Mac is looking at what the user
/// is looking at; a test that asserted <c>Ctrl</c> everywhere would be asserting the Windows
/// spelling of a portable fact.
/// </remarks>
internal static class Accelerators
{
    /// <summary>The text <paramref name="key"/> shows as a primary accelerator on this platform.</summary>
    public static string Of(string key) => OperatingSystem.IsMacOS() ? $"Cmd+{key}" : $"Ctrl+{key}";
}
