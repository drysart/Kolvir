using System.Runtime.InteropServices;
using SkiaSharp;

namespace Kolvir.Feature.Automation;

/// <summary>Which operating system this process is on, named the way the protocol names it.</summary>
/// <remarks>
/// Read from the runtime rather than from the folder the code was compiled in, and the two are not
/// always the same: on Windows this package also builds its portable <c>net10.0</c> assembly, which
/// compiles the <c>linux/</c> folder and can be loaded on Windows by a suite that targets
/// <c>net10.0</c>. A reason string that named the wrong platform would be worse than no reason, so
/// the platform half reports the platform the process is really on and the portable half reports both
/// facts.
/// </remarks>
internal static class HostPlatform
{
    /// <summary><c>windows</c>, <c>macos</c>, <c>linux</c> or <c>other</c>.</summary>
    public static string Name { get; } =
        OperatingSystem.IsWindows() ? "windows"
        : OperatingSystem.IsMacOS() ? "macos"
        : OperatingSystem.IsLinux() ? "linux"
        : "other";

    /// <summary>The operating system description, from <see cref="RuntimeInformation"/>.</summary>
    public static string Description => RuntimeInformation.OSDescription;
}

/// <summary>A point in physical screen pixels, which is what a native input reply reports.</summary>
/// <param name="X">The physical horizontal position on the desktop.</param>
/// <param name="Y">The physical vertical position on the desktop.</param>
/// <remarks>
/// <para>
/// Reported back in every native input reply, so a script can see the conversion rather than trust
/// it. It is the one number in this layer that is neither logical nor window-relative, which is
/// exactly why it is named rather than implied.
/// </para>
/// <para>
/// <b>Both platforms report pixels, and they are reached differently.</b> Windows asks
/// <c>ClientToScreen</c> for a physical virtual-desktop pixel directly. macOS posts a point in
/// CoreGraphics' global display space, which is in points, so the point is multiplied by the window's
/// backing scale before it is reported - a 2x display gives twice the number the platform was handed,
/// which is what keeps <c>screen</c> in one unit across the two. The fields are floats rather than ints
/// because a point that is not on a whole-point boundary is a real position on macOS, and the number
/// reported must be the number used rather than a rounded version of it.
/// </para>
/// </remarks>
internal readonly record struct NativeScreenPoint(float X, float Y);

/// <summary>
/// The platform half of input and screenshots: the part that has to reach the operating system.
/// </summary>
/// <remarks>
/// <para>
/// Written once in <c>common/</c> and implemented in each platform folder, which is the layout
/// `FEATURE-COST-POLICY.md` section 4 describes and the one <c>Kolvir.Feature.Audio</c> and
/// <c>Kolvir.Feature.DragDrop</c> already use. Everything above this line - which control a click is
/// addressed to, what a drag's steps are, how a shot is chunked onto the wire, what the modes are
/// called - is ordinary portable code, so only the calls that must reach the platform live here.
/// </para>
/// <para>
/// <b>Every member is called on the UI thread.</b> Not because <c>SendInput</c> needs one - it does
/// not - but because reading a window's handle, its scale factor and its client rectangle does, and
/// doing the conversion beside the call it belongs to is how the two stay in step. A native
/// operation therefore runs inside <see cref="UiThread"/> and this interface never has to know it.
/// </para>
/// <para>
/// <b>Failure is a refusal, not an exception out of the platform.</b> A member that cannot do what it
/// was asked throws <see cref="AutomationCommandException"/> with the code the client should switch
/// on and a message naming the platform facility that said no. That keeps a headless window, a
/// minimised window and a missing driver three different answers rather than one stack trace.
/// </para>
/// <para>
/// <b>A mode that is not implemented is reported, never approximated.</b>
/// <see cref="Supported"/> is false for a build with no native path, and
/// <see cref="UnsupportedReason"/> says which build and which platform - so <c>hello</c> can publish
/// the answer before a script has to discover it by failing.
/// </para>
/// </remarks>
internal interface IPlatformInput
{
    /// <summary>True when this build can synthesize native input and capture a window natively.</summary>
    bool Supported { get; }

    /// <summary>Why <see cref="Supported"/> is false, or null when it is true.</summary>
    string? UnsupportedReason { get; }

    /// <summary>The platform facility behind <see cref="Supported"/>, in a few words.</summary>
    /// <remarks>
    /// "<c>SendInput and PrintWindow</c>", or "<c>none</c>". It is what <c>hello</c> reports as the
    /// mechanism, so a transcript says how the input was delivered rather than only that it was.
    /// </remarks>
    string Mechanism { get; }

    /// <summary>
    /// Whether each half of <c>native</c> can run <em>right now</em>, given the permissions this
    /// process has.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Read on every request rather than cached at construction, because both permissions on macOS can
    /// be granted while the process runs and a build that cached "no" would keep refusing after the
    /// grant. It is a probe of two cheap platform calls, not a state machine.
    /// </para>
    /// <para>
    /// Windows and Linux answer both halves the same way: Windows because it needs no permission at all,
    /// Linux because it has no path to permit. macOS answers them separately, because Accessibility and
    /// Screen Recording are separate grants and a person can hold one without the other - see
    /// <see cref="MacNativePolicy"/>.
    /// </para>
    /// </remarks>
    NativeAvailability Availability { get; }

    /// <summary>Moves the real pointer to a point given in the window's logical client pixels.</summary>
    /// <param name="window">The window whose client space <paramref name="client"/> is in.</param>
    /// <param name="client">The point, in logical client pixels - the unit <c>virtual</c> takes too.</param>
    /// <returns>The physical screen point the platform was told to move to.</returns>
    NativeScreenPoint MovePointer(Window window, SKPoint client);

    /// <summary>Presses or releases a button at wherever the pointer already is.</summary>
    /// <param name="button">The button.</param>
    /// <param name="down">True to press, false to release.</param>
    /// <remarks>
    /// Deliberately at the pointer rather than at a point, because that is what the platform's own
    /// event is: a click is a move followed by a press and a release, and a drag interleaves moves
    /// with them. Splitting it this way keeps the sequencing in one place for both modes.
    /// </remarks>
    void Button(MouseButtons button, bool down);

    /// <summary>Turns the wheel at the pointer's current position.</summary>
    /// <param name="detents">Whole wheel notches; positive scrolls toward the start of the content.</param>
    void Wheel(float detents);

    /// <summary>Presses or releases a key.</summary>
    /// <param name="key">The key.</param>
    /// <param name="modifiers">The modifiers held with it.</param>
    /// <param name="down">True to press, false to release.</param>
    void KeyEvent(Key key, Modifiers modifiers, bool down);

    /// <summary>Types text through the platform's unicode input path.</summary>
    /// <param name="text">The characters to type.</param>
    void Text(string text);

    /// <summary>Captures the window's client area as the compositor shows it.</summary>
    /// <param name="window">The window to capture.</param>
    /// <returns>Its client area, in physical pixels.</returns>
    /// <remarks>
    /// The client area rather than the whole window, so both modes frame the same thing: a virtual
    /// shot paints the control tree, which is the client area, and a native one that included the
    /// platform's title bar would be a picture a script cannot compare with anything.
    /// </remarks>
    SKBitmap Capture(Window window);
}
