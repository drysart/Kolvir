using System.Diagnostics.CodeAnalysis;

namespace Kolvir;

/// <summary>
/// Whether this application's published image carries the high-dynamic-range present path at all.
/// </summary>
/// <remarks>
/// <para>
/// <b>A build switch, not a preference.</b> This decides whether the code exists in the image. The
/// runtime preference - <see cref="HdrPreference"/> on a window - decides whether a window that has
/// the code uses it. They are different questions, and conflating them is how an application ends up
/// with a preference that reads as though it works while the code behind it was trimmed away.
/// </para>
/// <para>
/// <b>The default is off, and it ships in Kolvir's own build assets</b>
/// (<c>buildTransitive/Kolvir.targets</c>), so an application that does nothing publishes the stripped
/// image and pays nothing. Turning it on is one property in the application's project file. That is
/// the same rule <c>ApplicationOptions.FontFamily</c> states: a default the library can choose for
/// everybody belongs in the library's build assets, and the opt-in belongs to the application.
/// </para>
/// <para>
/// <b>With the switch off the value is a constant at publish time</b>, so
/// <see cref="AppContext.TryGetSwitch"/> cannot turn it on at run time and a deferred
/// <c>Enable()</c> call is not a viable opt-in. That is the trade the build property makes, and it is
/// the reason the opt-in is a line in a project file rather than a line in <c>Main</c>.
/// </para>
/// <para>
/// <b>Compile time is unaffected.</b> An application that leaves the switch off still compiles
/// against the same public API, still sets <see cref="HdrPreference"/>, and still reads
/// <see cref="PresentState"/>; only the published image differs, and the preference resolves to
/// <see cref="HdrPreference.SdrOnly"/>'s behaviour because nothing above the SDR rung is present.
/// </para>
/// </remarks>
internal static class KolvirHdrFeature
{
    /// <summary>
    /// True when the HDR present path is in this image.
    /// </summary>
    /// <remarks>
    /// The literal and <c>AppContext.TryGetSwitch</c> are both required as written: the trimmer
    /// recognises exactly this shape, substitutes the property to the value from the runtime
    /// configuration, and folds every branch it guards. Moving the string into a constant or wrapping
    /// the call defeats the substitution silently, and the image simply keeps the code.
    /// </remarks>
    [FeatureSwitchDefinition("Kolvir.Hdr")]
    internal static bool IsEnabled =>
        AppContext.TryGetSwitch("Kolvir.Hdr", out bool enabled) && enabled;
}
