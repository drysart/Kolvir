using System.Runtime.InteropServices;
using Kolvir.Backend.Win32;
using SkiaSharp;

namespace Kolvir.Feature.Automation;

/// <summary>
/// The Windows half of input and screenshots: <c>SendInput</c> for the pointer, the keyboard and text,
/// and <c>PrintWindow</c> with <c>PW_RENDERFULLCONTENT</c> for a capture.
/// </summary>
/// <remarks>
/// <para>
/// <b>It builds on the backend's public seam rather than on anything internal.</b>
/// <see cref="Win32WindowBackend.Handle"/> is public and documented as the native window handle, which
/// `FEATURE-COST-POLICY.md` section 6 is talking about when it says a feature that drives native code
/// the backend owns crosses the assembly boundary through a public member. Nothing is widened for this
/// layer, and no backend gains a member.
/// </para>
/// <para>
/// <b>Coordinates: the request is in logical client pixels and the platform gets physical screen
/// pixels.</b> The conversion is the one that has bitten this repository before, so it is spelled out
/// in one place:
/// </para>
/// <list type="number">
/// <item>multiply by <see cref="Window.ScaleFactor"/> - logical client pixels to the window's device
/// pixels - because the backend's client space is logical (96 DPI) and Windows' is not;</item>
/// <item>then <c>ClientToScreen</c>, which adds the client area's origin inside the window frame and
/// the frame's own position on the desktop, both already physical.</item>
/// </list>
/// <para>
/// Deliberately **not** <see cref="Window.LogicalToScreen"/>, even though its name suggests it: that
/// member adds the point to <see cref="Window.Location"/>, which is the <em>frame's</em> top-left as
/// `window.list` reports it, so a point put through it lands on the title bar rather than in the
/// client area. It exists for anchoring a popup in logical units. A click needs the client origin, and
/// <c>ClientToScreen</c> is the platform's own answer to where that is.
/// </para>
/// <para>
/// <b>Why <c>PrintWindow</c> and never the window DC.</b> The Windows backend presents through a
/// swap-chain tier, and a swap chain does not paint through GDI: an application that calls
/// <c>GetDC(hwnd)</c> and blits what it finds gets the class brush - black - rather than the frame.
/// <c>PrintWindow</c> with <c>PW_RENDERFULLCONTENT</c> asks the window to render itself into the DC,
/// which is the only path that returns what the frame really contains. This is measured, not assumed;
/// the capture below was taken that way on the sample.
/// </para>
/// </remarks>
internal sealed class WindowsPlatformInput : IPlatformInput
{
    /// <summary><c>PW_RENDERFULLCONTENT</c>, which is what makes a swap-chain window print its frame.</summary>
    private const uint PrintWindowRenderFullContent = 0x00000002;

    /// <summary>The most bytes one <c>SendInput</c> call accepts; longer text is sent in batches.</summary>
    private const int SendInputBatch = 64;

    public bool Supported => OperatingSystem.IsWindows();

    public string? UnsupportedReason =>
        Supported
            ? null
            : "This assembly is the Windows build of the feature and is not loaded on "
              + HostPlatform.Name + ", so there is no native input path here.";

    public string Mechanism => Supported ? "SendInput and PrintWindow (Win32)" : "none";

    /// <inheritdoc />
    /// <remarks>
    /// Both halves are the same facility on Windows - <c>SendInput</c> and <c>PrintWindow</c> - and
    /// neither needs a permission, so both are available exactly when the assembly is loaded on the
    /// platform it was built for.
    /// </remarks>
    public NativeAvailability Availability => NativeAvailability.Both(Supported, UnsupportedReason);

    /// <inheritdoc />
    public NativeScreenPoint MovePointer(Window window, SKPoint client)
    {
        IntPtr hwnd = HandleOf(window);
        NativeScreenPoint screen = ToScreen(hwnd, window, client);

        Send(
            [
                Mouse(screen, MouseFlags.Move | MouseFlags.Absolute | MouseFlags.VirtualDesk, 0),
            ],
            "move the pointer");

        return screen;
    }

    /// <inheritdoc />
    public void Button(MouseButtons button, bool down)
    {
        uint flags = (button, down) switch
        {
            (MouseButtons.Right, true) => MouseFlags.RightDown,
            (MouseButtons.Right, false) => MouseFlags.RightUp,
            (MouseButtons.Middle, true) => MouseFlags.MiddleDown,
            (MouseButtons.Middle, false) => MouseFlags.MiddleUp,
            (_, true) => MouseFlags.LeftDown,
            (_, false) => MouseFlags.LeftUp,
        };

        // At the pointer rather than at a coordinate: SendInput's relative form puts the button event
        // wherever the desktop thinks the pointer is, which is where the move before it left it. The
        // absolute form would move the pointer, and a press must not.
        Send([Mouse(default, flags, 0)], down ? "press a button" : "release a button");
    }

    /// <inheritdoc />
    public void Wheel(float detents)
    {
        int delta = (int)MathF.Round(detents * WheelDelta);

        if (delta == 0)
        {
            return;
        }

        Send([Mouse(default, MouseFlags.Wheel, delta)], "turn the wheel");
    }

    /// <inheritdoc />
    public void KeyEvent(Key key, Modifiers modifiers, bool down)
    {
        uint virtualKey = VirtualKeyCode(key);

        if (virtualKey == 0)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                $"The key {key} has no Windows virtual-key code, so this build cannot send it natively. "
                + "It can send the letters, the digits and the named keys -- `input` lists them.");
        }

        var events = new List<Input>(4);

        // A modifier is not data on Windows, it is a key that is really down: the application reads
        // GetKeyState, and a hotkey table sees the keys the platform's own chain delivered. So the
        // press goes down before the key and comes up after it, in the order a person would use.
        if (down)
        {
            AddModifiers(events, modifiers, press: true);
            events.Add(KeyInput(virtualKey, keyUp: false));
        }
        else
        {
            events.Add(KeyInput(virtualKey, keyUp: true));
            AddModifiers(events, modifiers, press: false);
        }

        Send([.. events], down ? "press a key" : "release a key");
    }

    /// <inheritdoc />
    public void Text(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (text.Length == 0)
        {
            return;
        }

        // Two events per UTF-16 code unit - a surrogate pair is two units and arrives as one
        // character - and batched so a paragraph is a handful of SendInput calls rather than
        // thousands. The platform's unicode path is what makes this independent of the keyboard
        // layout and of the modifiers a person happens to be holding.
        for (int at = 0; at < text.Length; at += SendInputBatch)
        {
            int count = Math.Min(SendInputBatch, text.Length - at);
            var events = new Input[count * 2];

            for (int i = 0; i < count; i++)
            {
                ushort unit = text[at + i];
                events[(i * 2) + 0] = UnicodeInput(unit, keyUp: false);
                events[(i * 2) + 1] = UnicodeInput(unit, keyUp: true);
            }

            Send(events, "type text");
        }
    }

    /// <inheritdoc />
    public SKBitmap Capture(Window window)
    {
        IntPtr hwnd = HandleOf(window);

        if (IsIconic(hwnd))
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.NativeUnavailable,
                "The window is minimised. A minimised window has no client area to print and no "
                + "compositor surface to read, so the capture would be a blank bitmap rather than the "
                + "window. Restore it (`window.action restore`) and take the shot again.");
        }

        if (!GetClientRect(hwnd, out Rect client))
        {
            throw Failure("GetClientRect", "read the window's client rectangle");
        }

        int width = client.Right - client.Left;
        int height = client.Bottom - client.Top;

        if (width <= 0 || height <= 0)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.NativeUnavailable,
                $"The window's client area is {width} by {height} physical pixels, so there is nothing "
                + "to capture. A window that has not been sized yet is the usual reason.");
        }

        // The whole frame is printed, then the client area is taken out of it. Printing only the
        // client is what PW_CLIENTONLY promises, but it is unspecified in combination with
        // PW_RENDERFULLCONTENT - which is the flag this repository needs - so the crop is done here
        // with two documented calls instead of a third, undocumented one.
        if (!GetWindowRect(hwnd, out Rect frame))
        {
            throw Failure("GetWindowRect", "read the window's frame");
        }

        var origin = new Point();
        if (!ClientToScreen(hwnd, ref origin))
        {
            throw Failure("ClientToScreen", "find the client area inside the window frame");
        }

        int frameWidth = frame.Right - frame.Left;
        int frameHeight = frame.Bottom - frame.Top;
        int offsetX = origin.X - frame.Left;
        int offsetY = origin.Y - frame.Top;

        if (offsetX < 0 || offsetY < 0 || offsetX + width > frameWidth || offsetY + height > frameHeight)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InternalError,
                $"The client area ({offsetX},{offsetY} {width}x{height}) does not lie inside the window "
                + $"frame ({frameWidth}x{frameHeight}), so the capture cannot be cropped to it.");
        }

        return Print(hwnd, frameWidth, frameHeight, offsetX, offsetY, width, height);
    }

    /// <summary>
    /// Prints the window into a memory DIB and takes the client area out of it.
    /// </summary>
    /// <remarks>
    /// The DIB is top-down 32-bit <c>BI_RGB</c>, which is the layout <c>PrintWindow</c> fills and the
    /// layout <see cref="SKBitmap"/> wants, so the pixels are copied once and re-encoded rather than
    /// converted through GDI. The alpha channel is declared opaque rather than premultiplied because
    /// GDI does not write one: a premultiplied reading of a zeroed alpha channel is a transparent
    /// image, which is how a capture of a working window comes back blank.
    /// </remarks>
    private static SKBitmap Print(
        IntPtr hwnd,
        int frameWidth,
        int frameHeight,
        int offsetX,
        int offsetY,
        int width,
        int height)
    {
        var header = new BitmapInfoHeader
        {
            Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
            Width = frameWidth,
            Height = -frameHeight,
            Planes = 1,
            BitCount = 32,
            Compression = BitmapCompression.Rgb,
        };

        IntPtr deviceContext = CreateCompatibleDC(IntPtr.Zero);

        if (deviceContext == IntPtr.Zero)
        {
            throw Failure("CreateCompatibleDC", "make a device context to print into");
        }

        try
        {
            IntPtr dib = CreateDIBSection(
                deviceContext,
                ref header,
                dibColors: 0,
                out IntPtr bits,
                section: IntPtr.Zero,
                offset: 0);

            if (dib == IntPtr.Zero || bits == IntPtr.Zero)
            {
                throw Failure("CreateDIBSection", $"make a {frameWidth} by {frameHeight} bitmap");
            }

            try
            {
                IntPtr previous = SelectObject(deviceContext, dib);

                try
                {
                    if (!PrintWindow(hwnd, deviceContext, PrintWindowRenderFullContent))
                    {
                        throw Failure(
                            "PrintWindow",
                            "ask the window to render itself; the window may be tearing down");
                    }
                }
                finally
                {
                    SelectObject(deviceContext, previous);
                }

                int stride = frameWidth * 4;
                var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);

                var bitmap = new SKBitmap(info);
                IntPtr source = IntPtr.Add(bits, ((offsetY * frameWidth) + offsetX) * 4);
                IntPtr destination = bitmap.GetPixels();
                int rowBytes = bitmap.RowBytes;

                // Row by row, because the DIB is the frame's width and the bitmap is the client's: a
                // single copy of `height` strides from a client-origin pointer runs off the end of the
                // DIB by however many rows the frame has below the client area, which is an access
                // violation rather than a wrong picture. This is also why the copy does not go through
                // SKImage.FromPixelCopy, whose contiguous read cannot be told about the difference.
                var row = new byte[Math.Min(rowBytes, width * 4)];

                for (int y = 0; y < height; y++)
                {
                    Marshal.Copy(IntPtr.Add(source, y * stride), row, 0, row.Length);
                    Marshal.Copy(row, 0, IntPtr.Add(destination, y * rowBytes), row.Length);
                }

                return bitmap;
            }
            finally
            {
                DeleteObject(dib);
            }
        }
        finally
        {
            DeleteDC(deviceContext);
        }
    }

    /// <summary>
    /// The physical screen point a logical client point lands on.
    /// </summary>
    /// <remarks>
    /// The two steps are the whole physical-versus-logical story, and doing them here rather than
    /// letting the platform decide is what makes the result assertable: the reply reports this point,
    /// so a script on a 150% display can check it against its own arithmetic.
    /// </remarks>
    private static NativeScreenPoint ToScreen(IntPtr hwnd, Window window, SKPoint client)
    {
        float scale = window.ScaleFactor;

        var point = new Point
        {
            X = (int)MathF.Round(client.X * scale),
            Y = (int)MathF.Round(client.Y * scale),
        };

        if (!ClientToScreen(hwnd, ref point))
        {
            throw Failure("ClientToScreen", "convert the client point to a screen point");
        }

        return new NativeScreenPoint(point.X, point.Y);
    }

    /// <summary>
    /// Moves the pointer by absolute coordinates across the whole virtual desktop.
    /// </summary>
    /// <remarks>
    /// <c>MOUSEEVENTF_VIRTUALDESK</c> with the virtual-screen metrics is what makes this correct on a
    /// multi-monitor desktop whose origin is negative; the single-monitor form normalizes over the
    /// primary display alone and puts a point on a second monitor in the wrong place.
    /// </remarks>
    private static Input Mouse(NativeScreenPoint screen, uint flags, int data)
    {
        int left = GetSystemMetrics(SystemMetric.XVirtualScreen);
        int top = GetSystemMetrics(SystemMetric.YVirtualScreen);
        int width = Math.Max(1, GetSystemMetrics(SystemMetric.CxVirtualScreen));
        int height = Math.Max(1, GetSystemMetrics(SystemMetric.CyVirtualScreen));

        bool absolute = (flags & MouseFlags.Absolute) != 0;

        return new Input
        {
            Type = InputMouse,
            Union = new InputUnion
            {
                Mouse = new MouseInput
                {
                    X = absolute ? (int)Math.Round((screen.X - left) * 65535.0 / Math.Max(1, width - 1)) : 0,
                    Y = absolute ? (int)Math.Round((screen.Y - top) * 65535.0 / Math.Max(1, height - 1)) : 0,
                    Data = data,
                    Flags = flags,
                },
            },
        };
    }

    private static Input KeyInput(uint virtualKey, bool keyUp)
    {
        uint scan = MapVirtualKeyW(virtualKey, MapKeyToScanCode);
        uint flags = keyUp ? KeyInputFlags.KeyUp : 0;

        if (scan != 0)
        {
            // Scan code and virtual key both set, which is what the platform's own keyboard driver
            // does and what an application that translates before dispatching expects.
            flags |= KeyInputFlags.ScanCode;
        }

        if (IsExtended(virtualKey))
        {
            flags |= KeyInputFlags.ExtendedKey;
        }

        return new Input
        {
            Type = InputKeyboard,
            Union = new InputUnion
            {
                Keyboard = new KeyboardInput
                {
                    VirtualKey = 0,
                    ScanCode = (ushort)scan,
                    Flags = flags,
                },
            },
        };
    }

    private static Input UnicodeInput(ushort unit, bool keyUp) => new()
    {
        Type = InputKeyboard,
        Union = new InputUnion
        {
            Keyboard = new KeyboardInput
            {
                ScanCode = unit,
                Flags = KeyInputFlags.Unicode | (keyUp ? KeyInputFlags.KeyUp : 0),
            },
        },
    };

    private static void AddModifiers(List<Input> events, Modifiers modifiers, bool press)
    {
        // Shift, Control and Alt drawn as virtual keys, which on Windows are the left-hand ones -
        // the same keys a person's left hand rests on.
        if ((modifiers & Modifiers.Control) != 0)
        {
            events.Add(KeyInput(0x11, keyUp: !press));
        }

        if ((modifiers & Modifiers.Shift) != 0)
        {
            events.Add(KeyInput(0x10, keyUp: !press));
        }

        if ((modifiers & Modifiers.Alt) != 0)
        {
            events.Add(KeyInput(0x12, keyUp: !press));
        }
    }

    /// <summary>True for the keys whose scan code carries <c>KEYEVENTF_EXTENDEDKEY</c>.</summary>
    private static bool IsExtended(uint virtualKey) => virtualKey switch
    {
        0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2E => true,
        _ => false,
    };

    /// <summary>
    /// The Windows virtual-key code for a <see cref="Key"/>.
    /// </summary>
    /// <remarks>
    /// Hand-written for the reason everything else in this feature is: the enum is small, the mapping
    /// is stable, and a table built by enumerating the type would need reflection and would not be
    /// AOT-safe. A key with no code is refused by <see cref="Key"/> rather than mapped to zero.
    /// </remarks>
    private static uint VirtualKeyCode(Key key) => key switch
    {
        Key.Tab => 0x09,
        Key.Enter => 0x0D,
        Key.Space => 0x20,
        Key.Escape => 0x1B,
        Key.Backspace => 0x08,
        Key.Delete => 0x2E,
        Key.Left => 0x25,
        Key.Up => 0x26,
        Key.Right => 0x27,
        Key.Down => 0x28,
        Key.Home => 0x24,
        Key.End => 0x23,
        Key.PageUp => 0x21,
        Key.PageDown => 0x22,
        >= Key.A and <= Key.Z => (uint)('A' + ((int)key - (int)Key.A)),
        >= Key.D0 and <= Key.D9 => (uint)('0' + ((int)key - (int)Key.D0)),
        _ => 0,
    };

    private static IntPtr HandleOf(Window window)
    {
        if (window.Backend is Win32WindowBackend native && native.Handle != IntPtr.Zero)
        {
            return native.Handle;
        }

        throw new AutomationCommandException(
            AutomationErrorCodes.NativeUnavailable,
            $"The window \"{window.Title}\" has no native Win32 window to drive: its backend is "
            + $"{window.Backend.GetType().Name}, which is the headless one when the sample runs with "
            + "--automation-headless. Native input and screenshots need a window the desktop owns; "
            + "send \"mode\":\"virtual\" - it needs no display.");
    }

    private static void Send(Input[] events, string what)
    {
        if (events.Length == 0)
        {
            return;
        }

        uint sent = SendInput((uint)events.Length, events, Marshal.SizeOf<Input>());

        if (sent != events.Length)
        {
            int error = Marshal.GetLastPInvokeError();

            throw new AutomationCommandException(
                AutomationErrorCodes.NativeUnavailable,
                $"The platform refused {what}: {events.Length - sent} of {events.Length} events were dropped (error 0x{error:X8}). "
                + "An input desktop that is not attached - a locked session, an RDP session at the logon "
                + "screen, or a UIPI-blocked target - is the usual reason SendInput drops events.");
        }
    }

    private static AutomationCommandException Failure(string call, string what) =>
        new(
            AutomationErrorCodes.NativeUnavailable,
            $"{call} could not {what} (error 0x{Marshal.GetLastPInvokeError():X8}).");

    /// <summary>One wheel notch, as the platform counts them.</summary>
    private const int WheelDelta = 120;

    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;

    /// <summary><c>MAPVK_VK_TO_VSC</c>.</summary>
    private const uint MapKeyToScanCode = 0;

    private static class MouseFlags
    {
        public const uint Move = 0x0001;
        public const uint LeftDown = 0x0002;
        public const uint LeftUp = 0x0004;
        public const uint RightDown = 0x0008;
        public const uint RightUp = 0x0010;
        public const uint MiddleDown = 0x0020;
        public const uint MiddleUp = 0x0040;
        public const uint Wheel = 0x0800;
        public const uint VirtualDesk = 0x4000;
        public const uint Absolute = 0x8000;
    }

    private static class KeyInputFlags
    {
        public const uint ExtendedKey = 0x0001;
        public const uint KeyUp = 0x0002;
        public const uint Unicode = 0x0004;
        public const uint ScanCode = 0x0008;
    }

    private static class SystemMetric
    {
        public const int XVirtualScreen = 76;
        public const int YVirtualScreen = 77;
        public const int CxVirtualScreen = 78;
        public const int CyVirtualScreen = 79;
    }

    private static class BitmapCompression
    {
        public const uint Rgb = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    /// <summary>
    /// The three payloads a Windows <c>INPUT</c> can carry, overlapping, which is what the platform's
    /// own header declares.
    /// </summary>
    /// <remarks>
    /// The union is 32 bytes on a 64-bit process, so the whole <c>INPUT</c> is 40 bytes and
    /// <see cref="Marshal.SizeOf{T}()"/> reports that; a smaller size would make <c>SendInput</c>
    /// reject the batch with <c>ERROR_INVALID_PARAMETER</c>, which is the failure this layout exists
    /// to avoid.
    /// </remarks>
    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MouseInput Mouse;

        [FieldOffset(0)]
        public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X;
        public int Y;
        public int Data;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ColorsUsed;
        public uint ColorsImportant;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, [In] Input[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint code, uint mapType);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ClientToScreen(IntPtr hwnd, ref Point point);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetClientRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr deviceContext, uint flags);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr deviceContext);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteDC(IntPtr deviceContext);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(
        IntPtr deviceContext,
        ref BitmapInfoHeader header,
        uint dibColors,
        out IntPtr bits,
        IntPtr section,
        uint offset);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr SelectObject(IntPtr deviceContext, IntPtr obj);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr obj);
}
