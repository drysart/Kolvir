namespace Kolvir.Feature.Automation;

/// <summary>
/// The Linux half of input and screenshots, in a build that does not implement it.
/// </summary>
/// <remarks>
/// <para>
/// <b>This layer is Windows-only for native input and screenshots, and Linux says so rather than
/// falling back to virtual.</b> The XTest extension and a compositor-agnostic capture are what this
/// would be built on, and on a Wayland session there is no cross-compositor path at all yet. Answering a
/// <c>native</c> request by synthesizing at the Kolvir level instead would give a script a result from
/// a different world than the one it asked for.
/// </para>
/// <para>
/// <b>The reason names the platform the process is on, not the folder this file is in</b>, and the
/// two disagree in one real case: on Windows this package also builds its portable <c>net10.0</c>
/// assembly - which compiles this folder - and the suite that targets <c>net10.0</c> loads it there. A
/// message that said "not implemented for Linux" while running on Windows would send the reader
/// looking in the wrong place, so it says which of the two it is.
/// </para>
/// </remarks>
internal sealed class LinuxPlatformInput : IPlatformInput
{
    public bool Supported => false;

    public string? UnsupportedReason =>
        HostPlatform.Name == "linux"
            ? "Native input and screenshots are not implemented for Linux in this build; layer 4 "
              + "delivers them on Windows first. XTest for input has no Wayland equivalent, so a "
              + "portable Linux path is a design of its own rather than a translation. Send "
              + "\"mode\":\"virtual\" - it needs no display and no permission to synthesize input."
            : $"Native input is not available in this build: it was compiled as the portable (Linux) "
              + $"assembly of the feature, so it carries no native input path for {HostPlatform.Name} "
              + $"({HostPlatform.Description}). A Windows build of the package does, and it is the "
              + "net10.0-windows asset. Send \"mode\":\"virtual\" - it works everywhere.";

    public string Mechanism => "none";

    /// <inheritdoc />
    /// <remarks>
    /// The two halves fail for one reason on Linux - there is no path to permit - so both answer with
    /// the same sentence. It is <see cref="Supported"/> being false that makes this
    /// <c>mode_not_supported</c> rather than <c>native_unavailable</c>; this property exists so the
    /// <c>modes</c> block can be written from one type on every platform.
    /// </remarks>
    public NativeAvailability Availability => NativeAvailability.Both(Supported, UnsupportedReason);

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
    public static IPlatformInput Current { get; } = new LinuxPlatformInput();
}
