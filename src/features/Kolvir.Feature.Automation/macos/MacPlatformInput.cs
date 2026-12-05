namespace Kolvir.Feature.Automation;

/// <summary>
/// The macOS half of input and screenshots, in a build that does not implement it.
/// </summary>
/// <remarks>
/// <para>
/// <b>This layer is Windows-only for native input and screenshots, and macOS says so rather than
/// falling back to virtual.</b> `CGEventPost` and `CGWindowListCreateImage` are what this would be
/// built on, and neither is here yet; answering a <c>native</c> request by synthesizing at the Kolvir
/// level instead would give a script a result from a different world than the one it asked for, which
/// is precisely the confusion the mode field exists to prevent. So <see cref="Supported"/> is false
/// and the refusal names macOS.
/// </para>
/// <para>
/// Nothing calls a member that would throw, because <see cref="Get"/> is asked first: the command
/// checks <see cref="Supported"/> and answers <c>mode_not_supported</c> with
/// <see cref="UnsupportedReason"/> before any of them is reached.
/// </para>
/// </remarks>
internal sealed class MacPlatformInput : IPlatformInput
{
    public bool Supported => false;

    public string? UnsupportedReason =>
        "Native input and screenshots are not implemented for macOS in this build; layer 4 delivers "
        + "them on Windows first. The Apple path is CGEventPost for input and CGWindowListCreateImage "
        + "for a capture, and neither is here yet. Send \"mode\":\"virtual\" - it needs no display and "
        + "no permission to synthesize input.";

    public string Mechanism => "none";

    public NativeScreenPoint MovePointer(Window window, SkiaSharp.SKPoint client) => throw Refused();

    public void Button(MouseButtons button, bool down) => throw Refused();

    public void Wheel(float detents) => throw Refused();

    public void KeyEvent(Key key, Modifiers modifiers, bool down) => throw Refused();

    public void Text(string text) => throw Refused();

    public SkiaSharp.SKBitmap Capture(Window window) => throw Refused();

    private AutomationCommandException Refused() => new(AutomationErrorCodes.ModeNotSupported, UnsupportedReason!);
}

/// <summary>The one platform half this build has, named where the command can find it.</summary>
/// <remarks>
/// One folder of <c>windows/</c>, <c>macos/</c> and <c>linux/</c> is compiled into any given framework,
/// and each declares this class - so the portable code names <see cref="Current"/> and never has to
/// know which one it got. The naming convention is the contract, and a platform that forgot it fails
/// at compile time on that platform.
/// </remarks>
internal static class PlatformInput
{
    /// <summary>The platform half compiled into this build.</summary>
    public static IPlatformInput Current { get; } = new MacPlatformInput();
}
