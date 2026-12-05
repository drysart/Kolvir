using System.Text;
using System.Text.Json;
using SkiaSharp;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// What <c>hello</c> says about <c>native</c> on macOS under each of the four permission states, and
/// what a <c>native</c> request is refused with when a permission is missing.
/// </summary>
/// <remarks>
/// <para>
/// <b>The probes are injected, because a unit test must not ask TCC anything.</b> The two platform calls -
/// <c>AXIsProcessTrusted</c> and <c>CGPreflightScreenCaptureAccess</c> - answer for the process that runs
/// them, so a test that called them would assert this machine's permission state rather than the policy,
/// and would pass on a developer's Mac and on a runner that has neither grant. The policy is
/// <see cref="MacNativePolicy"/>, it takes two booleans, and these cases are its four combinations.
/// </para>
/// <para>
/// <b>What is asserted is the structured block, not the prose.</b> A client switches on
/// <c>native.input.available</c> and on the error code; the one prose fact that is checked is the thing
/// the message exists for - that it names the System Settings pane a person has to open, and which
/// permission lives there. A test that pinned whole sentences would report an improvement in wording as a
/// regression.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("Automation")]
public sealed class NativeCapabilityTests
{
    [TestMethod]
    public void NativeIsAvailableOnlyWhenBothPermissionsAreGranted()
    {
        Assert.AreEqual(true, ReadModes(accessibility: true, screenRecording: true).Native, "both granted");
        Assert.AreEqual(false, ReadModes(accessibility: true, screenRecording: false).Native, "capture refused");
        Assert.AreEqual(false, ReadModes(accessibility: false, screenRecording: true).Native, "input refused");
        Assert.AreEqual(false, ReadModes(accessibility: false, screenRecording: false).Native, "neither");
    }

    [TestMethod]
    public void TheTwoHalvesFollowTheTwoPermissionsIndependently()
    {
        ModesBlock inputOnly = ReadModes(accessibility: true, screenRecording: false);

        Assert.IsTrue(inputOnly.Input, "Accessibility is granted, so a click can be posted");
        Assert.IsFalse(inputOnly.Screenshots, "Screen Recording is not, so a capture cannot be taken");

        ModesBlock shotsOnly = ReadModes(accessibility: false, screenRecording: true);

        Assert.IsFalse(shotsOnly.Input, "Accessibility is not granted, so a click would be a no-op");
        Assert.IsTrue(shotsOnly.Screenshots, "Screen Recording is granted, so a capture can be taken");
    }

    [TestMethod]
    public void ARefusedHalfNamesItsPermissionAndThePaneThatGrantsIt()
    {
        ModesBlock neither = ReadModes(accessibility: false, screenRecording: false);

        StringAssert.Contains(neither.InputReason!, "Accessibility", "input's refusal names its permission");
        StringAssert.Contains(neither.InputReason!, "Privacy & Security", "and the Settings hierarchy");
        StringAssert.Contains(neither.InputReason!, "Accessibility", "and the pane, which is the same word");

        StringAssert.Contains(neither.ScreenshotReason!, "Screen Recording", "the capture's refusal names its permission");
        StringAssert.Contains(neither.ScreenshotReason!, "Privacy & Security", "and the Settings hierarchy");

        // The pane macOS 15 renamed, named as both so a reader on either release finds it.
        StringAssert.Contains(neither.ScreenshotReason!, "Screen & System Audio Recording");
    }

    [TestMethod]
    public void AReasonIsNullForAHalfThatCanRun()
    {
        ModesBlock both = ReadModes(accessibility: true, screenRecording: true);

        Assert.IsNull(both.InputReason, "nothing to explain about a half that works");
        Assert.IsNull(both.ScreenshotReason);
        Assert.IsNull(both.Reason, "and nothing to explain about native as a whole");
    }

    [TestMethod]
    public void NativeAsAWholeExplainsTheHalfThatIsMissing()
    {
        ModesBlock inputOnly = ReadModes(accessibility: true, screenRecording: false);

        Assert.IsNotNull(inputOnly.Reason, "native as a whole is unavailable while one half is");
        StringAssert.Contains(
            inputOnly.Reason!,
            "Screen Recording",
            "and the sentence is the missing half's, not the working one's");
    }

    [TestMethod]
    public void BothMissingHalvesAreExplainedOnce()
    {
        // The portable build reports one reason for both halves, and it must not say it twice.
        IPlatformInput platform = new TestPlatform(supported: false, NativeAvailability.Both(false, "There is no path here."));

        ModesBlock modes = ReadModes(platform);

        Assert.AreEqual("There is no path here.", modes.Reason, "one sentence, not the same one joined to itself");
    }

    [TestMethod]
    public void AModeTheBuildHasIsOfferedEvenWhenNoPermissionIsGranted()
    {
        // The distinction the block exists to make: `available` is what this build implements, and a
        // macOS with neither grant still implements native - it is this process that may not use it, which
        // is native_unavailable rather than mode_not_supported.
        ModesBlock neither = ReadModes(accessibility: false, screenRecording: false);

        Assert.IsTrue(neither.Available.Contains("native"), "the build has the mode");
        Assert.IsFalse(neither.Native, "this process cannot perform it yet");
        CollectionAssert.Contains(neither.Available.ToList(), "virtual", "and virtual is always there");
    }

    [TestMethod]
    public void ABuildWithNoNativePathReportsBothHalvesUnavailable()
    {
        IPlatformInput platform = new TestPlatform(
            supported: false,
            NativeAvailability.Both(false, "This build has no native input path."));

        ModesBlock modes = ReadModes(platform);

        Assert.IsFalse(modes.Native);
        Assert.IsFalse(modes.Input);
        Assert.IsFalse(modes.Screenshots);
        Assert.IsFalse(modes.Available.Contains("native"), "a build with no path does not offer the mode");
        Assert.AreEqual("none", modes.Mechanism);
    }

    [TestMethod]
    public void AProbeThatDidNotAnswerIsReportedRatherThanAssumed()
    {
        // A macOS that no longer exports the probe is a third state, not "not granted": the reason says
        // it could not be determined and still names the pane, so a person is not sent to a checkbox that
        // would change nothing.
        NativeAvailability unknown = MacNativePolicy.Compute((bool?)null, null);

        Assert.IsFalse(unknown.Input.Available);
        Assert.IsFalse(unknown.Screenshots.Available);
        StringAssert.Contains(unknown.Input.Reason!, "did not answer");
        StringAssert.Contains(unknown.Input.Reason!, "Accessibility");
        StringAssert.Contains(unknown.Screenshots.Reason!, "Screen Recording");

        // And one half answering is not lost because the other did not.
        NativeAvailability half = MacNativePolicy.Compute(true, null);

        Assert.IsTrue(half.Input.Available, "Accessibility answered yes, so input is available");
        Assert.IsFalse(half.Screenshots.Available, "and the capture's probe did not answer");
    }

    [TestMethod]
    public void ANativeRequestWithoutItsPermissionIsRefusedWithThePaneRatherThanPerformed()
    {
        NativeAvailability availability = MacNativePolicy.Compute(accessibility: true, screenRecording: false);

        // The half that can run is not refused...
        InputModes.RequireFacility(AutomationInputMode.Native, "input", availability.Input, "input");

        // ...and the half that cannot is, with the code that says "not yet" rather than "not here".
        AutomationCommandException refused = Assert.ThrowsExactly<AutomationCommandException>(
            () => InputModes.RequireFacility(
                AutomationInputMode.Native,
                "shot",
                availability.Screenshots,
                "a screenshot"));

        Assert.AreEqual(AutomationErrorCodes.NativeUnavailable, refused.Code);
        StringAssert.Contains(refused.Message, "Screen Recording");
        StringAssert.Contains(refused.Message, "Privacy & Security");
        StringAssert.Contains(refused.Message, "virtual", "and says which mode does work here");
    }

    [TestMethod]
    public void AVirtualRequestIsNeverRefusedForAPermission()
    {
        NativeAvailability none = MacNativePolicy.Compute(accessibility: false, screenRecording: false);

        InputModes.RequireFacility(AutomationInputMode.Virtual, "input", none.Input, "input");
        InputModes.RequireFacility(AutomationInputMode.Virtual, "shot", none.Screenshots, "a screenshot");
    }

    /// <summary>Reads <c>hello</c>'s <c>modes</c> block for a platform half built from two booleans.</summary>
    private static ModesBlock ReadModes(bool accessibility, bool screenRecording) =>
        ReadModes(new TestPlatform(supported: true, MacNativePolicy.Compute(accessibility, screenRecording)));

    /// <summary>Writes the block the way <c>hello</c> writes it, and reads it back.</summary>
    /// <remarks>
    /// Through the serialiser rather than through the record, so the field names and the null-versus-
    /// absent question are asserted as a client sees them: <c>available</c>, <c>input</c>, <c>screenshots</c>
    /// and a <c>reason</c> that is present whatever it holds.
    /// </remarks>
    private static ModesBlock ReadModes(IPlatformInput platform)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            InputModes.WriteCapabilities(writer, AutomationInputMode.Virtual, platform);
            writer.WriteEndObject();
        }

        using JsonDocument document = JsonDocument.Parse(Encoding.UTF8.GetString(stream.ToArray()));
        JsonElement native = document.RootElement.GetProperty("modes").GetProperty("native");
        JsonElement input = native.GetProperty("input");
        JsonElement screenshots = native.GetProperty("screenshots");

        return new ModesBlock(
            [.. document.RootElement.GetProperty("modes").GetProperty("available")
                .EnumerateArray().Select(mode => mode.GetString() ?? string.Empty)],
            native.GetProperty("available").GetBoolean(),
            Reason(native),
            native.GetProperty("mechanism").GetString() ?? string.Empty,
            input.GetProperty("available").GetBoolean(),
            Reason(input),
            screenshots.GetProperty("available").GetBoolean(),
            Reason(screenshots));
    }

    private static string? Reason(JsonElement block) =>
        block.GetProperty("reason").ValueKind == JsonValueKind.Null
            ? null
            : block.GetProperty("reason").GetString();

    /// <summary>What <c>hello</c> says about modes, read back out of its own reply.</summary>
    private sealed record ModesBlock(
        IReadOnlyList<string> Available,
        bool Native,
        string? Reason,
        string Mechanism,
        bool Input,
        string? InputReason,
        bool Screenshots,
        string? ScreenshotReason);

    /// <summary>A platform half with an answer and no behaviour, for asserting the block.</summary>
    private sealed class TestPlatform(bool supported, NativeAvailability availability) : IPlatformInput
    {
        public bool Supported => supported;

        public string? UnsupportedReason => supported ? null : "This build has no native input path.";

        public string Mechanism => supported ? "CGEventPost and ScreenCaptureKit (CoreGraphics)" : "none";

        public NativeAvailability Availability => availability;

        public NativeScreenPoint MovePointer(Window window, SKPoint client) => throw new NotSupportedException();

        public void Button(MouseButtons button, bool down) => throw new NotSupportedException();

        public void Wheel(float detents) => throw new NotSupportedException();

        public void KeyEvent(Key key, Modifiers modifiers, bool down) => throw new NotSupportedException();

        public void Text(string text) => throw new NotSupportedException();

        public SKBitmap Capture(Window window) => throw new NotSupportedException();
    }
}
