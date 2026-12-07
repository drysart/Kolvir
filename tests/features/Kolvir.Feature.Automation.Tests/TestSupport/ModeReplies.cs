using System.Text.Json;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// The <c>modes</c> block of <c>hello</c>, and the assertion a refusal for an unavailable mode gets.
/// </summary>
/// <remarks>
/// <para>
/// These exist so that a test about modes asserts the two things a client actually reads - the status
/// code and the structured block - rather than sentences. Prose changes when someone improves the
/// wording, and a test that pinned the wording would report that improvement as a regression while
/// telling a client nothing about whether the behaviour it depends on still holds. It is also how a
/// case-sensitive substring check came to pass on one platform and fail on another.
/// </para>
/// <para>
/// One sentence fragment is still load-bearing, and only one: a refusal names the platform it cannot
/// perform the mode on, so a person reading it knows where to run the request instead. That is checked
/// against <c>hello</c>'s own <c>platform</c> field, case-insensitively, which is the narrowest possible
/// prose assertion for it.
/// </para>
/// </remarks>
internal static class ModeReplies
{
    /// <summary>
    /// What <c>hello</c> says about the modes this build performs.
    /// </summary>
    /// <param name="Default">The mode a request that says nothing gets.</param>
    /// <param name="Available">The modes a request may name.</param>
    /// <param name="Native">Whether the <c>native</c> block says the mode is available.</param>
    /// <param name="Platform">The platform named in the block.</param>
    /// <param name="Reason">Why native is unavailable, or null when it is available.</param>
    /// <param name="Mechanism">What native would use, or <c>none</c>.</param>
    internal readonly record struct Modes(
        string Default,
        IReadOnlyList<string> Available,
        bool Native,
        string Platform,
        string? Reason,
        string Mechanism);

    /// <summary>Asks the harness's own server what modes it has.</summary>
    internal static Modes Read(ProtocolHarness harness)
    {
        ArgumentNullException.ThrowIfNull(harness);

        return Read(harness.Send("""{"id":"modes","cmd":"hello"}"""));
    }

    /// <summary>Reads the block out of a <c>hello</c> reply line.</summary>
    internal static Modes Read(string? hello)
    {
        using JsonDocument reply = ProtocolHarness.Json(hello);

        JsonElement modes = reply.RootElement.GetProperty("result").GetProperty("modes");
        JsonElement native = modes.GetProperty("native");

        return new Modes(
            modes.GetProperty("default").GetString() ?? string.Empty,
            [.. modes.GetProperty("available").EnumerateArray().Select(mode => mode.GetString() ?? string.Empty)],
            native.GetProperty("available").GetBoolean(),
            native.GetProperty("platform").GetString() ?? string.Empty,
            native.GetProperty("reason").ValueKind == JsonValueKind.Null
                ? null
                : native.GetProperty("reason").GetString(),
            native.GetProperty("mechanism").GetString() ?? string.Empty);
    }

    /// <summary>
    /// Asserts that an error is the refusal this build's modes imply, and that its sentence names the
    /// platform.
    /// </summary>
    internal static void AssertRefused(JsonElement error, Modes modes)
    {
        // Which refusal this is follows the modes the session published, because they are the same
        // question asked in advance: a build with no native path refuses the mode itself, and a
        // platform that has the path but will not let this process use it - macOS without the input
        // or screen permission - refuses it as unavailable. The difference is the one a client has
        // to act on: the first never works here, the second works once a person grants it.
        string expected = modes.Native
            ? AutomationErrorCodes.NativeUnavailable
            : AutomationErrorCodes.ModeNotSupported;

        Assert.AreEqual(
            expected,
            error.GetProperty("code").GetString(),
            "the code is what a client dispatches on, and the whole point of publishing the modes");

        string message = error.GetProperty("message").GetString() ?? string.Empty;

        Assert.IsFalse(
            string.IsNullOrWhiteSpace(message),
            "a refusal explains itself rather than answering with a bare code");

        // The one prose fact the format contracts to, and the reason it is asserted at all: a refusal
        // for a platform that cannot do the mode names that platform, so the reader learns where the
        // request would work. A refusal that is about this process rather than the platform - macOS
        // without the permission, or with no window in the window server - names that instead, because
        // the platform is not the fact the reader has to act on. Everything else is the writer's business.
        if (expected == AutomationErrorCodes.ModeNotSupported)
        {
            Assert.IsTrue(
                message.Contains(modes.Platform, StringComparison.OrdinalIgnoreCase),
                $"the refusal names the platform \"{modes.Platform}\": {message}");
        }
    }
}
