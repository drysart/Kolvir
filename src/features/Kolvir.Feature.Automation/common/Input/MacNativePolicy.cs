namespace Kolvir.Feature.Automation;

/// <summary>
/// What macOS requires before either half of <c>native</c> can run, and what to tell a person who has
/// not granted it.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is portable code on purpose.</b> The policy - which permission each half needs, which pane
/// grants it, and what the refusal says - is arithmetic and words, not platform calls, so it lives in
/// <c>common/</c> and is asserted by the suite that runs on every CI leg. Only the two probes that
/// answer "is it granted" are P/Invoke, and they live in <c>macos/</c>. That split is what lets the
/// permission combinations be tested by injecting two booleans instead of granting TCC to a test
/// process.
/// </para>
/// <para>
/// <b>Both permissions fail silently, which is the reason this feature exists.</b> Posting a
/// <c>CGEvent</c> without Accessibility returns no error and does nothing observable; capturing a window
/// without Screen Recording returns an empty or black frame rather than failing. Neither shows up as an
/// exception, and neither can be distinguished from a working call by its return value - so the only
/// honest thing a build can do is ask before it acts and say what is missing when it says no.
/// </para>
/// <para>
/// <b>A grant does not reach a process that is already running.</b> TCC is consulted when the process
/// starts for Accessibility, so the message says to relaunch the application rather than leaving a
/// person toggling a checkbox that appears to do nothing.
/// </para>
/// </remarks>
internal static class MacNativePolicy
{
    /// <summary>The pane that grants Accessibility, where input's permission lives.</summary>
    internal const string AccessibilityPane = "System Settings > Privacy & Security > Accessibility";

    /// <summary>
    /// The pane that grants Screen Recording, where the capture's permission lives.
    /// </summary>
    /// <remarks>
    /// Named as macOS 15 and later name it. macOS 14 and earlier call the same pane "Screen Recording",
    /// and the sentence below carries both so a reader on either finds it.
    /// </remarks>
    internal const string ScreenRecordingPane =
        "System Settings > Privacy & Security > Screen & System Audio Recording (\"Screen Recording\" on macOS 14 and earlier)";

    /// <summary>Why input cannot run when Accessibility has not been granted.</summary>
    internal const string AccessibilityMissing =
        "macOS has not granted this process Accessibility, which input needs: without it a posted "
        + "CGEvent returns no error and nothing observable happens, so a click would look delivered and "
        + "do nothing. Grant it in " + AccessibilityPane + " by adding the application's binary, then "
        + "relaunch the application - a grant made while it is running does not reach it.";

    /// <summary>Why a capture cannot run when Screen Recording has not been granted.</summary>
    internal const string ScreenRecordingMissing =
        "macOS has not granted this process Screen Recording, which a capture needs: without it a "
        + "capture of a window this process does not own comes back empty or black rather than failing, "
        + "so a screenshot would be a black PNG that looks like the window. Grant it in "
        + ScreenRecordingPane + " by adding the application's binary, then relaunch the application.";

    /// <summary>Why input is unavailable when macOS could not be asked at all.</summary>
    internal const string AccessibilityUnknown =
        "This macOS did not answer whether the process has Accessibility - the platform call this build "
        + "uses for it is missing or would not load - so input is reported unavailable rather than "
        + "assumed. Check " + AccessibilityPane + " if it is granted and this keeps happening, and "
        + "report it: it means this build is older than the macOS it is running on.";

    /// <summary>Why a capture is unavailable when macOS could not be asked at all.</summary>
    internal const string ScreenRecordingUnknown =
        "This macOS did not answer whether the process has Screen Recording - the platform call this "
        + "build uses for it is missing or would not load - so a capture is reported unavailable rather "
        + "than assumed. Check " + ScreenRecordingPane + " if it is granted and this keeps happening, "
        + "and report it: it means this build is older than the macOS it is running on.";

    /// <summary>
    /// The availability macOS has with the two permissions in <paramref name="accessibility"/> and
    /// <paramref name="screenRecording"/>.
    /// </summary>
    /// <remarks>
    /// The four combinations are the four states a person can be in, and each gets its own answer: both
    /// granted is a working <c>native</c>; neither is two sentences naming two panes; and either one
    /// alone leaves exactly that half working, which is the state a report has to be able to describe
    /// rather than round off to "unavailable".
    /// </remarks>
    internal static NativeAvailability Compute(bool accessibility, bool screenRecording) =>
        Compute((bool?)accessibility, screenRecording);

    /// <summary>
    /// The same answer when a probe may not have answered at all, which is a third state.
    /// </summary>
    /// <param name="accessibility">True granted, false not granted, null not answered.</param>
    /// <param name="screenRecording">True granted, false not granted, null not answered.</param>
    /// <remarks>
    /// A probe that fails - a macOS that no longer exports the symbol, a framework that would not load -
    /// is reported as "could not be determined" rather than as "not granted". The two are different
    /// facts and they lead a person to different places: one is a checkbox, the other is a bug in this
    /// build.
    /// </remarks>
    internal static NativeAvailability Compute(bool? accessibility, bool? screenRecording) => new(
        Facet(accessibility, AccessibilityMissing, AccessibilityUnknown),
        Facet(screenRecording, ScreenRecordingMissing, ScreenRecordingUnknown));

    private static NativeFacet Facet(bool? granted, string missing, string unknown) => granted switch
    {
        true => NativeFacet.Yes,
        false => NativeFacet.No(missing),
        null => NativeFacet.No(unknown),
    };

    /// <summary>The mechanism <c>hello</c> names for a macOS build that has the path.</summary>
    internal const string Mechanism = "CGEventPost and ScreenCaptureKit (CoreGraphics)";
}
