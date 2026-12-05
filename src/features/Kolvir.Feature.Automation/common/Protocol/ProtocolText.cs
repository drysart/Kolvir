using System.Text;

namespace Kolvir.Feature.Automation;

/// <summary>The UTF-8 encoding every line on the wire is written and read with.</summary>
/// <remarks>
/// Invalid bytes are decoded to U+FFFD rather than rejected, so a line that is not valid UTF-8
/// becomes <see cref="AutomationErrorCodes.MalformedJson"/> when it fails to parse as JSON. That is
/// one error path for a client to reason about instead of two.
/// </remarks>
internal static class ProtocolText
{
    internal static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    /// <summary>The name <c>hello</c> reports for a session in <paramref name="mode"/>.</summary>
    internal static string ModeName(AutomationInputMode mode) =>
        mode == AutomationInputMode.Native ? "native" : "virtual";
}
