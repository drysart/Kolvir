using System.Runtime.InteropServices;
using SkiaSharp;

namespace Kolvir.Feature.Automation;

/// <summary>
/// The macOS half of input and screenshots: CoreGraphics events posted at the HID tap, and a capture of
/// the window by its CoreGraphics window number.
/// </summary>
/// <remarks>
/// <para>
/// <b>Every event is a CoreGraphics event, posted where the hardware's own queue starts.</b>
/// <c>CGEventCreateMouseEvent</c>, <c>CGEventCreateKeyboardEvent</c> and
/// <c>CGEventCreateScrollWheelEvent</c> posted at <c>kCGHIDEventTap</c> are what a device driver would
/// have produced: the window manager, the focus chain and every global hotkey table see them, which is
/// the whole difference between this mode and <c>virtual</c>. Nothing here synthesizes through AppKit, so
/// nothing here needs a run loop of its own or a view.
/// </para>
/// <para>
/// <b>The coordinates are the trap, and <see cref="MacCoordinateSpace"/> is where they are explained.</b>
/// In short: a request's point is logical client pixels, CoreGraphics wants global display points with the
/// main display's top-left as the origin, and AppKit's own geometry is bottom-left-origin and grows up.
/// The conversion is one addition once the client area's origin is known, because both ends of that
/// addition are points; the backing scale enters only where pixels do, in a capture's dimensions and in
/// the <c>screen</c> figure a reply reports.
/// </para>
/// <para>
/// <b>Two permissions gate the two halves, and both fail silently.</b> Accessibility for input and Screen
/// Recording for a capture - <see cref="MacNativePolicy"/> has the details and the refusal sentences. This
/// class asks before it acts, because there is no return value to check afterwards: a <c>CGEventPost</c>
/// without Accessibility succeeds and does nothing, and a capture without Screen Recording returns an
/// empty image rather than an error.
/// </para>
/// </remarks>
internal sealed class MacPlatformInput : IPlatformInput
{
    /// <summary>
    /// How long two presses count as a double click, in milliseconds.
    /// </summary>
    /// <remarks>
    /// <c>NSEvent.doubleClickInterval</c>'s default, and not read from it because reading it needs AppKit
    /// and this half does not link AppKit at all. The click count is carried in the event, which is how
    /// the window server tells an application that a press is the second of two.
    /// </remarks>
    private const long DoubleClickMilliseconds = 500;

    /// <summary>How far apart two presses may be and still be a double click, in points.</summary>
    private const float DoubleClickSlop = 2f;

    private readonly Func<bool?> _accessibility;
    private readonly Func<bool?> _screenRecording;

    /// <summary>The button currently held, so a move during a drag is the platform's drag event.</summary>
    private MouseButtons _held;

    private long _lastClickAt;
    private SKPoint _lastClickPoint;
    private int _clickCount;

    /// <summary>Creates the macOS half, with the two TCC probes injectable.</summary>
    /// <param name="accessibility">Whether Accessibility is granted; the platform call when null.</param>
    /// <param name="screenRecording">Whether Screen Recording is granted; the platform call when null.</param>
    /// <remarks>
    /// The probes are parameters rather than constants so a harness on a real Mac can drive the refusal
    /// paths - the four permission combinations - without revoking a permission from the machine it is
    /// running on. The suite that runs everywhere does not construct this class at all; it asserts the
    /// policy in <see cref="MacNativePolicy"/>, which is where the words and the decisions live.
    /// </remarks>
    internal MacPlatformInput(Func<bool?>? accessibility = null, Func<bool?>? screenRecording = null)
    {
        _accessibility = accessibility ?? MacNativeMethods.TryIsAccessibilityTrusted;
        _screenRecording = screenRecording ?? MacNativeMethods.TryIsScreenRecordingGranted;
    }

    /// <inheritdoc />
    public bool Supported => OperatingSystem.IsMacOS();

    /// <inheritdoc />
    public string? UnsupportedReason =>
        Supported
            ? null
            : "This assembly is the macOS build of the feature and is not loaded on " + HostPlatform.Name
              + ", so there is no native input path here.";

    /// <inheritdoc />
    public string Mechanism => Supported ? MacNativePolicy.Mechanism : "none";

    /// <inheritdoc />
    public NativeAvailability Availability => MacNativePolicy.Compute(_accessibility(), _screenRecording());

    /// <inheritdoc />
    public NativeScreenPoint MovePointer(Window window, SKPoint client)
    {
        MacWindow entry = Locate(window);
        SKPoint global = Global(entry, window, client);

        IntPtr source = Source();

        try
        {
            MacNativeMethods.PostMouse(
                source,
                _held switch
                {
                    MouseButtons.Right => MacNativeMethods.RightMouseDragged,
                    MouseButtons.Middle => MacNativeMethods.OtherMouseDragged,
                    MouseButtons.Left => MacNativeMethods.LeftMouseDragged,
                    _ => MacNativeMethods.MouseMoved,
                },
                global,
                ButtonNumber(_held),
                clickState: 1);
        }
        finally
        {
            MacNativeMethods.Release(source);
        }

        return Pixels(global, window.ScaleFactor);
    }

    /// <inheritdoc />
    public void Button(MouseButtons button, bool down)
    {
        IntPtr source = Source();

        try
        {
            SKPoint point = MacNativeMethods.PointerLocation(source);

            if (down)
            {
                _clickCount = NextClickCount(point);
                _held = button;
            }

            MacNativeMethods.PostMouse(
                source,
                (button, down) switch
                {
                    (MouseButtons.Right, true) => MacNativeMethods.RightMouseDown,
                    (MouseButtons.Right, false) => MacNativeMethods.RightMouseUp,
                    (MouseButtons.Middle, true) => MacNativeMethods.OtherMouseDown,
                    (MouseButtons.Middle, false) => MacNativeMethods.OtherMouseUp,
                    (_, true) => MacNativeMethods.LeftMouseDown,
                    (_, false) => MacNativeMethods.LeftMouseUp,
                },
                point,
                ButtonNumber(button),
                down ? _clickCount : Math.Max(1, _clickCount));

            if (!down)
            {
                _held = MouseButtons.None;
            }
        }
        finally
        {
            MacNativeMethods.Release(source);
        }
    }

    /// <inheritdoc />
    public void Wheel(float detents)
    {
        int pixels = (int)MathF.Round(detents * UiHost.WheelPixelsPerDetent);

        if (pixels == 0)
        {
            return;
        }

        IntPtr source = Source();

        try
        {
            MacNativeMethods.PostWheel(source, pixels);
        }
        finally
        {
            MacNativeMethods.Release(source);
        }
    }

    /// <inheritdoc />
    public void KeyEvent(Key key, Modifiers modifiers, bool down)
    {
        if (VirtualKeyCode(key) is not { } code)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                $"The key {key} has no CoreGraphics virtual key code, so this build cannot send it "
                + "natively. It can send the letters, the digits and the named keys -- `input` lists them.");
        }

        ulong flags = Flags(modifiers);
        IntPtr source = Source();

        try
        {
            // A modifier is a key that is really down, not just a flag: the application reads
            // NSEvent.ModifierFlags, and a global hotkey table compares the flags an event carries.
            // So the presses go down before the key and come up after it, in the order a person uses.
            if (down)
            {
                PostModifiers(source, modifiers, flags);
                MacNativeMethods.PostKey(source, code, keyDown: true, flags);
            }
            else
            {
                MacNativeMethods.PostKey(source, code, keyDown: false, flags);
                PostModifiers(source, modifiers, 0);
            }
        }
        finally
        {
            MacNativeMethods.Release(source);
        }
    }

    /// <inheritdoc />
    public void Text(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (text.Length == 0)
        {
            return;
        }

        IntPtr source = Source();

        try
        {
            // One platform event per twenty code units, which is the platform's own limit, but one
            // request and one reply: the chunking is CoreGraphics'. Twenty is also a multiple of two, so
            // a surrogate pair is never split across two events.
            for (int at = 0; at < text.Length; at += MacNativeMethods.UnicodeUnitsPerEvent)
            {
                int count = Math.Min(MacNativeMethods.UnicodeUnitsPerEvent, text.Length - at);
                var units = new ushort[count];

                for (int i = 0; i < count; i++)
                {
                    units[i] = text[at + i];
                }

                MacNativeMethods.PostText(source, units);
            }
        }
        finally
        {
            MacNativeMethods.Release(source);
        }
    }

    /// <inheritdoc />
    public SKBitmap Capture(Window window)
    {
        if (_screenRecording() != true)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.NativeUnavailable,
                MacNativePolicy.ScreenRecordingMissing);
        }

        if (window.State == WindowState.Minimized)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.NativeUnavailable,
                "The window is minimised. A minimised macOS window is not drawn by the window server, so "
                + "the capture would be an empty image rather than the window. Restore it "
                + "(`window.action restore`) and take the shot again.");
        }

        MacWindow entry = Locate(window);

        float scale = window.ScaleFactor;
        int width = Math.Max(1, (int)MathF.Round(entry.Bounds.Width * scale));
        int height = Math.Max(1, (int)MathF.Round(entry.Bounds.Height * scale));

        if (!ScreenCaptureKit.TryCapture(
            entry.Number,
            width,
            height,
            out IntPtr context,
            out IntPtr pixels,
            out ScreenCaptureKit.Failure failure,
            out string? detail))
        {
            throw Refused(window, entry, failure, detail);
        }

        try
        {
            return Read(context, pixels, width, height, entry, window)
                ?? throw Refused(
                    window,
                    entry,
                    ScreenCaptureKit.Failure.CaptureFailed,
                    "and the image it produced is all zero bytes");
        }
        finally
        {
            MacNativeMethods.ReleaseContext(context);
        }
    }

    /// <summary>What a capture that produced nothing answers, naming the reason and where to fix it.</summary>
    private static AutomationCommandException Refused(
        Window window,
        MacWindow entry,
        ScreenCaptureKit.Failure failure,
        string? detail)
    {
        ArgumentNullException.ThrowIfNull(window);

        string reason = failure switch
        {
            ScreenCaptureKit.Failure.Unavailable =>
                "this macOS has no ScreenCaptureKit, which is the only capture path this build has. "
                + "ScreenCaptureKit arrives with macOS 14, and this build refuses rather than returning "
                + "a blank image from the deprecated call, which measured as producing exactly that.",

            ScreenCaptureKit.Failure.NoWindow =>
                $"ScreenCaptureKit's shareable list does not contain the window \"{window.Title}\", which "
                + "is what a hidden, minimised or fully off-display window looks like. Restore it "
                + "(`window.action restore`) and take the shot again.",

            ScreenCaptureKit.Failure.TimedOut =>
                $"ScreenCaptureKit did not answer in time ({detail}). The window server is busy or the "
                + "session has no display; the same request again usually succeeds.",

            _ =>
                $"ScreenCaptureKit refused to capture the window \"{window.Title}\""
                + (string.IsNullOrWhiteSpace(detail) ? string.Empty : $": {detail}")
                + ". Screen Recording is what a capture needs, and without it macOS answers with an empty "
                + "image rather than an error: check that the application is listed in "
                + MacNativePolicy.ScreenRecordingPane + ".",
        };

        return new AutomationCommandException(
            AutomationErrorCodes.NativeUnavailable,
            $"The {window.ClientSize.Width} by {window.ClientSize.Height} client area at "
            + $"{entry.Bounds.Left},{entry.Bounds.Top} could not be captured: {reason} Send "
            + "\"mode\":\"virtual\" - it paints the control tree and needs no window server at all.");
    }

    /// <summary>Turns a captured image into the client area's pixels, or null when it is empty.</summary>
    /// <param name="context">The bitmap context the capture drew into, released by the caller.</param>
    /// <param name="pixels">Its rows, four bytes each.</param>
    /// <param name="width">Its width in pixels.</param>
    /// <param name="height">Its height in pixels.</param>
    /// <param name="entry">The window server's entry for the window, which the crop is measured from.</param>
    /// <param name="window">The window, for the client size and for the refusal's arithmetic.</param>
    /// <remarks>
    /// The drawing has already happened - <see cref="ScreenCaptureKit.TryCapture"/> does it while the
    /// capture's filter and content are alive, because the image's bytes live in a surface those two keep
    /// alive and drawing after they were released is a use-after-free. What is left here is arithmetic
    /// over a rectangle this build owns.
    /// </remarks>
    private static SKBitmap? Read(
        IntPtr context,
        IntPtr pixels,
        int width,
        int height,
        MacWindow entry,
        Window window)
    {
        MacCaptureCrop crop = MacCoordinateSpace.CropClientArea(entry.Bounds, window.ClientSize, width, height);

        if (!crop.FrameMatches || crop.Width <= 0 || crop.Height <= 0)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.NativeUnavailable,
                $"The captured image ({width} by {height} pixels) is not the window's frame "
                + $"({entry.Bounds.Width} by {entry.Bounds.Height} points) at one scale, so the client area "
                + "cannot be taken out of it. A window resized between the lookup and the capture is the "
                + "usual reason; the same request again usually succeeds.");
        }

        {
            var info = new SKImageInfo(crop.Width, crop.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            var bitmap = new SKBitmap(info);
            IntPtr destination = bitmap.GetPixels();
            int stride = width * 4;
            int rowBytes = crop.Width * 4;
            var row = new byte[rowBytes];
            bool empty = true;

            for (int y = 0; y < crop.Height; y++)
            {
                Marshal.Copy(IntPtr.Add(pixels, ((crop.Top + y) * stride) + (crop.Left * 4)), row, 0, rowBytes);
                Marshal.Copy(row, 0, IntPtr.Add(destination, y * bitmap.RowBytes), rowBytes);

                // A window image whose bytes are all zero is not a picture of anything: the window server
                // writes nothing into it when the capture was refused. A genuinely black window still has
                // an opaque alpha channel, so this cannot mistake one for the other.
                if (empty && Array.IndexOf(row, (byte)1) >= 0)
                {
                    empty = false;
                }
            }

            if (empty)
            {
                bitmap.Dispose();
                return null;
            }

            return bitmap;
        }
    }

    /// <summary>
    /// The window server's entry for <paramref name="window"/>, or a refusal naming why there is none.
    /// </summary>
    private static MacWindow Locate(Window window)
    {
        MacWindowLookup lookup = MacWindowList.Find(window, out MacWindow entry);

        return lookup switch
        {
            MacWindowLookup.Found => entry,

            MacWindowLookup.Ambiguous => throw new AutomationCommandException(
                AutomationErrorCodes.NativeUnavailable,
                $"Two or more windows of this process are at {window.Location.X},{window.Location.Y} and "
                + $"{window.ClientSize.Width} points wide, so this build cannot say which of them the "
                + "request meant. Move one of them (`window.action location`) and ask again, or send "
                + "\"mode\":\"virtual\", which addresses the window rather than its position on a screen."),

            _ => throw new AutomationCommandException(
                AutomationErrorCodes.NativeUnavailable,
                $"The window server lists no window of this process at {window.Location.X},"
                + $"{window.Location.Y} with a client {window.ClientSize.Width} points wide, so there is "
                + "nothing for the platform to move a pointer to or capture. A window that has not been "
                + "shown, one on the headless backend - which owns no platform window at all - and a "
                + "window that is minimised or off every display all look like this. Show or restore it "
                + "(`window.action restore`, `window.action location`) and ask again; "
                + "\"mode\":\"virtual\" needs no window server."),
        };
    }

    /// <summary>The global display point a logical client point lands on.</summary>
    private static SKPoint Global(MacWindow entry, Window window, SKPoint client) =>
        MacCoordinateSpace.ClientToGlobal(
            MacCoordinateSpace.ClientOrigin(entry.Bounds, window.ClientSize),
            client);

    /// <summary>A global display point in the display's pixels, which is what a reply reports.</summary>
    /// <remarks>
    /// The one multiplication in the pointer path, and the only place the backing scale appears: the
    /// event carries points and the protocol's <c>screen</c> is in pixels, so a 2x display reports twice
    /// the number the platform was handed. A script comparing that against CoreGraphics' own geometry
    /// divides by its own display's scale, which is what <c>window.get</c>'s <c>scaleFactor</c> is for.
    /// </remarks>
    private static NativeScreenPoint Pixels(SKPoint global, float scale)
    {
        SKPoint pixels = MacCoordinateSpace.ToPixels(global, scale);

        return new NativeScreenPoint(pixels.X, pixels.Y);
    }

    /// <summary>An event source, or a refusal when the platform will not make one.</summary>
    private static IntPtr Source()
    {
        IntPtr source = MacNativeMethods.CreateSource();

        if (source == IntPtr.Zero)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.NativeUnavailable,
                "CoreGraphics would not create an event source, so nothing could be posted. A session "
                + "with no window server - a remote login with no logged-in desktop - is the usual reason.");
        }

        return source;
    }

    /// <summary>Posts the modifier keys <paramref name="modifiers"/> names, in a person's order.</summary>
    private static void PostModifiers(IntPtr source, Modifiers modifiers, ulong flags)
    {
        if ((modifiers & Modifiers.Control) != 0)
        {
            MacNativeMethods.PostFlagsChanged(source, 0x3B, flags);
        }

        if ((modifiers & Modifiers.Shift) != 0)
        {
            MacNativeMethods.PostFlagsChanged(source, 0x38, flags);
        }

        if ((modifiers & Modifiers.Alt) != 0)
        {
            MacNativeMethods.PostFlagsChanged(source, 0x3A, flags);
        }
    }

    /// <summary>The event flags a set of modifiers is posted with.</summary>
    private static ulong Flags(Modifiers modifiers)
    {
        ulong flags = 0;

        if ((modifiers & Modifiers.Shift) != 0)
        {
            flags |= MacNativeMethods.FlagShift;
        }

        if ((modifiers & Modifiers.Control) != 0)
        {
            flags |= MacNativeMethods.FlagControl;
        }

        if ((modifiers & Modifiers.Alt) != 0)
        {
            flags |= MacNativeMethods.FlagAlternate;
        }

        return flags;
    }

    /// <summary>
    /// Which press of a multiple click this one is, by the platform's own rule: another press at nearly
    /// the same place within the double-click interval continues the count.
    /// </summary>
    private int NextClickCount(SKPoint point)
    {
        long now = Environment.TickCount64;
        bool close = Math.Abs(point.X - _lastClickPoint.X) <= DoubleClickSlop
            && Math.Abs(point.Y - _lastClickPoint.Y) <= DoubleClickSlop;

        _clickCount = now - _lastClickAt <= DoubleClickMilliseconds && close
            ? Math.Min(_clickCount + 1, 3)
            : 1;

        _lastClickAt = now;
        _lastClickPoint = point;

        return _clickCount;
    }

    private static uint ButtonNumber(MouseButtons button) => button switch
    {
        MouseButtons.Right => 1,
        MouseButtons.Middle => 2,
        _ => 0,
    };

    /// <summary>
    /// The CoreGraphics virtual key code for a <see cref="Key"/>.
    /// </summary>
    /// <remarks>
    /// Hand-written, like the Windows half's table and for the same reason: the enum is small, the
    /// mapping is fixed by the platform's ANSI layout, and enumerating the type would need reflection.
    /// The letters and digits are the <em>ANSI positions</em>, not alphabetical order - A is 0x00, S is
    /// 0x01 and Z is 0x06 - which is exactly the sort of table worth writing out once and checking
    /// against a real keyboard rather than deriving from the alphabet.
    /// </remarks>
    private static ushort? VirtualKeyCode(Key key) => key switch
    {
        Key.A => 0x00,
        Key.S => 0x01,
        Key.D => 0x02,
        Key.F => 0x03,
        Key.H => 0x04,
        Key.G => 0x05,
        Key.Z => 0x06,
        Key.X => 0x07,
        Key.C => 0x08,
        Key.V => 0x09,
        Key.B => 0x0B,
        Key.Q => 0x0C,
        Key.W => 0x0D,
        Key.E => 0x0E,
        Key.R => 0x0F,
        Key.Y => 0x10,
        Key.T => 0x11,
        Key.O => 0x1F,
        Key.U => 0x20,
        Key.I => 0x22,
        Key.P => 0x23,
        Key.L => 0x25,
        Key.J => 0x26,
        Key.K => 0x28,
        Key.N => 0x2D,
        Key.M => 0x2E,
        Key.D1 => 0x12,
        Key.D2 => 0x13,
        Key.D3 => 0x14,
        Key.D4 => 0x15,
        Key.D5 => 0x17,
        Key.D6 => 0x16,
        Key.D7 => 0x1A,
        Key.D8 => 0x1C,
        Key.D9 => 0x19,
        Key.D0 => 0x1D,
        Key.Tab => 0x30,
        Key.Space => 0x31,
        Key.Enter => 0x24,
        Key.Escape => 0x35,
        Key.Backspace => 0x33,
        Key.Delete => 0x75,
        Key.Left => 0x7B,
        Key.Right => 0x7C,
        Key.Down => 0x7D,
        Key.Up => 0x7E,
        Key.Home => 0x73,
        Key.End => 0x77,
        Key.PageUp => 0x74,
        Key.PageDown => 0x79,
        _ => null,
    };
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
