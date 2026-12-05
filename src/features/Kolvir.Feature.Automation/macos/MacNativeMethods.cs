using System.Runtime.InteropServices;
using SkiaSharp;

namespace Kolvir.Feature.Automation;

/// <summary>
/// The CoreGraphics, CoreFoundation and ApplicationServices entry points the macOS half uses.
/// </summary>
/// <remarks>
/// <para>
/// <b>Plain C, no bindings, and no Objective-C here.</b> Every call in this file is a C function in a
/// framework the process already loads, so it is <c>[DllImport]</c> over blittable structs exactly as the
/// Windows half is. The one place this layer does reach the Objective-C runtime - ScreenCaptureKit, and
/// therefore the capture - is <c>ScreenCaptureKit.cs</c>, kept separate so that this file's claim stays
/// true and the interop is in one reviewable place.
/// </para>
/// <para>
/// <b>Every symbol is named explicitly, and that is not decoration.</b> macOS spells these in mixed case,
/// and a <c>DllImport</c> without an entry point looks up the <em>method's</em> name - so a
/// <c>CGEventPost</c> declared as <c>CgEventPost</c> compiles and fails at the first call with
/// "Unable to find an entry point". That is exactly how this layer's first run on a Mac reported
/// <c>hello</c> as an internal error, and the explicit <c>EntryPoint</c> on every declaration is the
/// repair.
/// </para>
/// </remarks>
internal static class MacNativeMethods
{
    // CoreGraphics event types, from CGEventTypes.h.
    internal const uint LeftMouseDown = 1;
    internal const uint LeftMouseUp = 2;
    internal const uint RightMouseDown = 3;
    internal const uint RightMouseUp = 4;
    internal const uint MouseMoved = 5;
    internal const uint LeftMouseDragged = 6;
    internal const uint RightMouseDragged = 7;
    internal const uint KeyDown = 10;
    internal const uint KeyUp = 11;
    internal const uint FlagsChanged = 12;
    internal const uint OtherMouseDown = 25;
    internal const uint OtherMouseUp = 26;
    internal const uint OtherMouseDragged = 27;

    /// <summary><c>kCGHIDEventTap</c>: where a synthesized event enters the queue the hardware uses.</summary>
    internal const uint HidEventTap = 0;

    /// <summary><c>kCGEventSourceStateHIDSystemState</c>: the source a real device reports.</summary>
    internal const uint HidSystemState = 1;

    /// <summary><c>kCGMouseEventClickState</c>: the field that makes a second press a double click.</summary>
    internal const uint MouseEventClickState = 1;

    /// <summary><c>kCGScrollWheelEventIsContinuous</c>: true for a pixel-unit scroll, as a trackpad's is.</summary>
    internal const uint ScrollWheelEventIsContinuous = 88;

    /// <summary><c>kCGScrollEventUnitPixel</c>: the unit a delta in logical pixels is posted in.</summary>
    internal const uint ScrollEventUnitPixel = 0;

    /// <summary><c>kCGEventFlagMaskShift</c>.</summary>
    internal const ulong FlagShift = 0x00020000;

    /// <summary><c>kCGEventFlagMaskControl</c>.</summary>
    internal const ulong FlagControl = 0x00040000;

    /// <summary><c>kCGEventFlagMaskAlternate</c>, which is Option on a Mac keyboard.</summary>
    internal const ulong FlagAlternate = 0x00080000;

    /// <summary><c>kCGWindowListOptionAll</c>: every window, on screen or not.</summary>
    internal const uint WindowListAll = 0;

    /// <summary><c>kCFNumberSInt32Type</c>.</summary>
    private const int NumberSInt32 = 3;

    /// <summary><c>kCFStringEncodingUTF8</c>.</summary>
    private const uint StringEncodingUtf8 = 0x08000100;

    /// <summary>
    /// The maximum UTF-16 units one keyboard event carries.
    /// </summary>
    /// <remarks>
    /// The platform's own limit on <c>CGEventKeyboardSetUnicodeString</c>: a longer string is truncated,
    /// not refused, so text is posted in slices of this size. The request is still one request and the
    /// reply still reports one character count - this is the platform's chunking, not the protocol's.
    /// </remarks>
    internal const int UnicodeUnitsPerEvent = 20;

    /// <summary>
    /// Whether this process may synthesize input, which is the Accessibility grant.
    /// </summary>
    /// <remarks>
    /// Null when this macOS did not answer - the symbol is gone, or the framework would not load. That is
    /// a third state and not a false one: "not granted" and "could not be asked" are different facts, and
    /// a build that reported the second as the first would send a person to a checkbox that changes
    /// nothing.
    /// </remarks>
    internal static bool? TryIsAccessibilityTrusted() => Ask(AxIsProcessTrusted);

    /// <summary>
    /// Whether this process may capture another application's window, which is the Screen Recording
    /// grant.
    /// </summary>
    /// <remarks>
    /// The preflight form, deliberately: it answers the question without asking the person. The
    /// requesting form (<c>CGRequestScreenCaptureAccess</c>) raises a modal dialog, and a modal dialog
    /// arriving during an automated run is a hang rather than a prompt - the same reasoning that keeps
    /// the listener on loopback so Windows raises no firewall prompt.
    /// </remarks>
    internal static bool? TryIsScreenRecordingGranted() => Ask(CgPreflightScreenCaptureAccess);

    /// <summary>One boolean probe, with "this macOS does not export it" answered as null.</summary>
    /// <remarks>
    /// <c>EntryPointNotFoundException</c> is the one to expect: macOS spells these symbols in mixed case
    /// and a call that names one wrongly fails at the first call rather than at build time, which is
    /// exactly how this layer's first run on a Mac reported <c>hello</c> as an internal error.
    /// </remarks>
    private static bool? Ask(Func<bool> probe)
    {
        try
        {
            return probe();
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
        catch (DllNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Makes an event source shaped like a real device's, or zero when the platform refuses.</summary>
    internal static IntPtr CreateSource() => CgEventSourceCreate(HidSystemState);

    /// <summary>The current pointer position, in global display points.</summary>
    internal static SKPoint PointerLocation(IntPtr source)
    {
        IntPtr current = CgEventCreate(source);

        if (current == IntPtr.Zero)
        {
            return default;
        }

        try
        {
            CGPoint point = CgEventGetLocation(current);
            return new SKPoint((float)point.X, (float)point.Y);
        }
        finally
        {
            CfRelease(current);
        }
    }

    /// <summary>Posts a mouse event of <paramref name="type"/> at <paramref name="point"/>.</summary>
    /// <param name="source">The event source.</param>
    /// <param name="type">One of the <c>CGEventType</c> mouse values.</param>
    /// <param name="point">The position, in global display points.</param>
    /// <param name="button">0 left, 1 right, 2 middle.</param>
    /// <param name="clickState">Which press of a multiple click this is: 1 for a single one.</param>
    internal static void PostMouse(IntPtr source, uint type, SKPoint point, uint button, int clickState)
    {
        IntPtr created = CgEventCreateMouseEvent(
            source,
            type,
            new CGPoint { X = point.X, Y = point.Y },
            button);

        if (created == IntPtr.Zero)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.NativeUnavailable,
                "CoreGraphics returned no event, so the pointer position could not be posted.");
        }

        try
        {
            if (clickState > 1)
            {
                // What the window server sets on the second press of a double click. Without it AppKit
                // reads two separate clicks however close together they arrive, because the count is
                // carried in the event rather than inferred from the timing by the application.
                CgEventSetIntegerValueField(created, MouseEventClickState, clickState);
            }

            CgEventPost(HidEventTap, created);
        }
        finally
        {
            CfRelease(created);
        }
    }

    /// <summary>Posts a key event for a virtual key code.</summary>
    internal static void PostKey(IntPtr source, ushort virtualKey, bool keyDown, ulong flags)
    {
        IntPtr created = CgEventCreateKeyboardEvent(source, virtualKey, keyDown);

        if (created == IntPtr.Zero)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.NativeUnavailable,
                "CoreGraphics returned no key event, so the key could not be posted.");
        }

        try
        {
            if (flags != 0)
            {
                CgEventSetFlags(created, flags);
            }

            CgEventPost(HidEventTap, created);
        }
        finally
        {
            CfRelease(created);
        }
    }

    /// <summary>
    /// Posts a modifier press or release, which is a <c>kCGEventFlagsChanged</c> event on the modifier's
    /// own key.
    /// </summary>
    /// <remarks>
    /// A modifier is not a flag set on a key event only: the platform's own modifier state - what
    /// <c>CGEventSource</c> reports and what a global hotkey table compares against - changes when a
    /// <c>flagsChanged</c> event for that key is posted. So the same thing Windows does by pressing the
    /// real modifier key happens here by posting the event a real press produces, with the accumulated
    /// flags in it.
    /// </remarks>
    internal static void PostFlagsChanged(IntPtr source, ushort virtualKey, ulong flags)
    {
        IntPtr created = CgEventCreateKeyboardEvent(source, virtualKey, keyDown: true);

        if (created == IntPtr.Zero)
        {
            return;
        }

        try
        {
            // `CGEventSetType` is how a keyboard event becomes the modifier-state event a real press
            // produces; there is no separate constructor for it, and this is the documented way.
            CgEventSetType(created, FlagsChanged);
            CgEventSetFlags(created, flags);
            CgEventPost(HidEventTap, created);
        }
        finally
        {
            CfRelease(created);
        }
    }

    /// <summary>Posts the characters of <paramref name="units"/> as one keyboard event.</summary>
    /// <remarks>
    /// <c>CGEventKeyboardSetUnicodeString</c> on a key event rather than one event per character, so a
    /// paragraph is a handful of events rather than a thousand and the text is independent of the keyboard
    /// layout and of the modifiers that happen to be down.
    /// </remarks>
    internal static void PostText(IntPtr source, ushort[] units)
    {
        ArgumentNullException.ThrowIfNull(units);

        if (units.Length == 0)
        {
            return;
        }

        for (int pass = 0; pass < 2; pass++)
        {
            bool down = pass == 0;
            IntPtr created = CgEventCreateKeyboardEvent(source, 0, down);

            if (created == IntPtr.Zero)
            {
                throw new AutomationCommandException(
                    AutomationErrorCodes.NativeUnavailable,
                    "CoreGraphics returned no key event, so the text could not be posted.");
            }

            try
            {
                CgEventKeyboardSetUnicodeString(created, (nuint)units.Length, units);
                CgEventPost(HidEventTap, created);
            }
            finally
            {
                CfRelease(created);
            }
        }
    }

    /// <summary>Posts a scroll of <paramref name="pixels"/> logical pixels.</summary>
    /// <remarks>
    /// <b>Pixels rather than lines, so the distance is the protocol's.</b> The protocol's <c>delta</c> is
    /// in logical pixels and a notch is <see cref="UiHost.WheelPixelsPerDetent"/> of them, which is the
    /// same accounting Windows uses. A line unit would deliver whatever this platform thinks a line is -
    /// the AppKit backend measures it at 15 points, which is neither 48 pixels nor a constant any client
    /// could predict - and the reply's <c>delta</c> would stop describing what was delivered. A
    /// pixel-unit event is what a trackpad sends, and the macOS backend reads it as points, so a native
    /// wheel lands the same distance a virtual one does.
    /// </remarks>
    internal static void PostWheel(IntPtr source, int pixels)
    {
        IntPtr created = CgEventCreateScrollWheelEvent(source, ScrollEventUnitPixel, 1, pixels);

        if (created == IntPtr.Zero)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.NativeUnavailable,
                "CoreGraphics returned no scroll event, so the wheel could not be turned.");
        }

        try
        {
            CgEventSetIntegerValueField(created, ScrollWheelEventIsContinuous, 1);
            CgEventPost(HidEventTap, created);
        }
        finally
        {
            CfRelease(created);
        }
    }

    /// <summary>
    /// The window list, as the platform reports it: numbers, owners, layers and frames.
    /// </summary>
    /// <remarks>
    /// A <c>CFArray</c> of <c>CFDictionary</c>, which the caller must release. The keys are
    /// <c>CFString</c>s whose contents are the <c>kCGWindow…</c> names, so they are built here from
    /// those names rather than imported as externs - one fewer symbol to depend on, and the names are
    /// part of the documented dictionary format either way.
    /// </remarks>
    internal static IntPtr CopyWindowList() => CgWindowListCopyWindowInfo(WindowListAll, 0);

    /// <summary>The number of entries in a window list.</summary>
    internal static nint WindowCount(IntPtr list) => CfArrayGetCount(list);

    /// <summary>One entry of a window list.</summary>
    internal static IntPtr WindowAt(IntPtr list, nint index) => CfArrayGetValueAtIndex(list, index);

    /// <summary>
    /// A dictionary's value for a key, or zero when it has none.
    /// </summary>
    /// <remarks>
    /// The key is created and released per lookup, because the alternative is a static that leaks one
    /// string per distinct key for the life of the process. A window list is walked once per request,
    /// so this is a handful of allocations on a path that is about to post input.
    /// </remarks>
    internal static IntPtr DictionaryValue(IntPtr dictionary, string key)
    {
        IntPtr name = CfStringCreate(key);

        if (name == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        try
        {
            return CfDictionaryGetValue(dictionary, name);
        }
        finally
        {
            CfRelease(name);
        }
    }

    /// <summary>An integer out of a <c>CFNumber</c>, or null when the value is not one.</summary>
    internal static int? Integer(IntPtr number)
    {
        if (number == IntPtr.Zero || CfGetTypeId(number) != CfNumberGetTypeId())
        {
            return null;
        }

        return CfNumberGetValue(number, NumberSInt32, out int value) ? value : null;
    }

    /// <summary>A rectangle out of a <c>CFDictionary</c> of the window server's own form, or null.</summary>
    internal static SKRect? Rectangle(IntPtr dictionary)
    {
        if (dictionary == IntPtr.Zero
            || !CgRectMakeWithDictionaryRepresentation(dictionary, out CGRect rect))
        {
            return null;
        }

        return new SKRect(
            (float)rect.Origin.X,
            (float)rect.Origin.Y,
            (float)(rect.Origin.X + rect.Size.Width),
            (float)(rect.Origin.Y + rect.Size.Height));
    }

    /// <summary>A <c>CFBoolean</c>'s value, or null when the value is not one.</summary>
    internal static bool? Boolean(IntPtr value)
    {
        if (value == IntPtr.Zero || CfGetTypeId(value) != CfBooleanGetTypeId())
        {
            return null;
        }

        return CfBooleanGetValue(value);
    }

    /// <summary>The image's width in pixels.</summary>
    internal static int ImageWidth(IntPtr image) => (int)CgImageGetWidth(image);

    /// <summary>The image's height in pixels.</summary>
    internal static int ImageHeight(IntPtr image) => (int)CgImageGetHeight(image);

    /// <summary>
    /// A bitmap context this build can read pixels out of, or zero when the platform will not make one.
    /// </summary>
    /// <param name="width">The context's width in pixels.</param>
    /// <param name="height">The context's height in pixels.</param>
    /// <param name="pixels">Where the context keeps its rows: <paramref name="width"/> by four bytes each.</param>
    /// <remarks>
    /// <para>
    /// <b>Drawing the image beats reading the platform's own bytes, and the measurement is why.</b> A
    /// window whose backing store is an IOSurface hands back a <c>CGDataProvider</c> that
    /// <c>CGDataProviderCopyData</c> copies as <em>zeros</em> for the process that owns the window - which
    /// is the only process a feature like this runs in - while the same window captured from another
    /// process reads back with content. The bytes are not missing; they are not readable that way. Drawing
    /// the image into a context this build owns asks CoreGraphics to resolve it, which is the operation
    /// that works, and it also normalizes the pixel format to one this layer knows: 32-bit BGRA,
    /// premultiplied, byte-order 32-little, which is exactly what <c>SKBitmap</c> takes.
    /// </para>
    /// <para>
    /// The context's row zero is the top of the drawn rectangle, and the copy in the caller takes it that
    /// way; the two agree because both are CoreGraphics' own convention for a bitmap it owns.
    /// </para>
    /// </remarks>
    internal static IntPtr CreateBitmapContext(int width, int height, out IntPtr pixels)
    {
        pixels = IntPtr.Zero;

        IntPtr space = CgColorSpaceCreateDeviceRGB();

        if (space == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        try
        {
            IntPtr context = CgBitmapContextCreate(
                IntPtr.Zero,
                (nuint)width,
                (nuint)height,
                8,
                (nuint)(width * 4),
                space,
                BitmapPremultipliedFirst);

            if (context != IntPtr.Zero)
            {
                pixels = CgBitmapContextGetData(context);
            }

            return context;
        }
        finally
        {
            CgColorSpaceRelease(space);
        }
    }

    /// <summary>Draws an image into a context, filling it exactly.</summary>
    internal static void DrawImage(IntPtr context, IntPtr image, int width, int height) =>
        CgContextDrawImage(
            context,
            new CGRect { Origin = new CGPoint { X = 0, Y = 0 }, Size = new CGSize { Width = width, Height = height } },
            image);

    /// <summary>Releases a <c>CGContext</c>.</summary>
    internal static void ReleaseContext(IntPtr context)
    {
        if (context != IntPtr.Zero)
        {
            CgContextRelease(context);
        }
    }

    /// <summary>
    /// <c>kCGImageAlphaPremultipliedFirst | kCGBitmapByteOrder32Little</c>: BGRA in memory, which is what
    /// <see cref="SKBitmap"/> reads as <c>Bgra8888</c>.
    /// </summary>
    /// <remarks>
    /// The alpha value is 2 and not 1: <c>kCGImageAlphaPremultipliedFirst</c> is the second constant in its
    /// enumeration, where 1 is <c>kCGImageAlphaPremultipliedLast</c>. Getting it wrong by one swaps red
    /// and blue in every capture, which is exactly what the first version of this did - a visibly blue
    /// picture of a dark window - and is not a bug any unit test could have caught.
    /// </remarks>
    private const uint BitmapPremultipliedFirst = 2u | (2u << 12);

    /// <summary>Releases anything CoreFoundation handed back.</summary>
    internal static void Release(IntPtr value)
    {
        if (value != IntPtr.Zero)
        {
            CfRelease(value);
        }
    }

    /// <summary>Releases a <c>CGImage</c>.</summary>
    internal static void ReleaseImage(IntPtr image)
    {
        if (image != IntPtr.Zero)
        {
            CgImageRelease(image);
        }
    }

    private static IntPtr CfStringCreate(string value) => CfStringCreateWithCString(IntPtr.Zero, value, StringEncodingUtf8);

    [StructLayout(LayoutKind.Sequential)]
    internal struct CGPoint
    {
        public double X;
        public double Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CGSize
    {
        public double Width;
        public double Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CGRect
    {
        public CGPoint Origin;
        public CGSize Size;
    }

    [DllImport("/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices", EntryPoint = "AXIsProcessTrusted")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool AxIsProcessTrusted();

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGPreflightScreenCaptureAccess")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool CgPreflightScreenCaptureAccess();

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGEventSourceCreate")]
    private static extern IntPtr CgEventSourceCreate(uint stateId);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGEventCreate")]
    private static extern IntPtr CgEventCreate(IntPtr source);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGEventGetLocation")]
    private static extern CGPoint CgEventGetLocation(IntPtr @event);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGEventCreateMouseEvent")]
    private static extern IntPtr CgEventCreateMouseEvent(IntPtr source, uint type, CGPoint point, uint button);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGEventCreateKeyboardEvent")]
    private static extern IntPtr CgEventCreateKeyboardEvent(
        IntPtr source,
        ushort virtualKey,
        [MarshalAs(UnmanagedType.U1)] bool keyDown);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGEventCreateScrollWheelEvent")]
    private static extern IntPtr CgEventCreateScrollWheelEvent(
        IntPtr source,
        uint units,
        uint wheelCount,
        int wheel1);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGEventKeyboardSetUnicodeString")]
    private static extern void CgEventKeyboardSetUnicodeString(
        IntPtr @event,
        nuint length,
        ushort[] characters);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGEventSetFlags")]
    private static extern void CgEventSetFlags(IntPtr @event, ulong flags);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGEventSetType")]
    private static extern void CgEventSetType(IntPtr @event, uint type);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGEventSetIntegerValueField")]
    private static extern void CgEventSetIntegerValueField(IntPtr @event, uint field, long value);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGEventPost")]
    private static extern void CgEventPost(uint tap, IntPtr @event);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGWindowListCopyWindowInfo")]
    private static extern IntPtr CgWindowListCopyWindowInfo(uint option, uint relativeTo);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGImageGetWidth")]
    private static extern nuint CgImageGetWidth(IntPtr image);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGImageGetHeight")]
    private static extern nuint CgImageGetHeight(IntPtr image);

[DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGImageRelease")]
    private static extern void CgImageRelease(IntPtr image);

[DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGColorSpaceCreateDeviceRGB")]
    private static extern IntPtr CgColorSpaceCreateDeviceRGB();

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGColorSpaceRelease")]
    private static extern void CgColorSpaceRelease(IntPtr space);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGBitmapContextCreate")]
    private static extern IntPtr CgBitmapContextCreate(
        IntPtr data,
        nuint width,
        nuint height,
        nuint bitsPerComponent,
        nuint bytesPerRow,
        IntPtr space,
        uint bitmapInfo);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGBitmapContextGetData")]
    private static extern IntPtr CgBitmapContextGetData(IntPtr context);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGContextDrawImage")]
    private static extern void CgContextDrawImage(IntPtr context, CGRect rect, IntPtr image);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGContextRelease")]
    private static extern void CgContextRelease(IntPtr context);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics", EntryPoint = "CGRectMakeWithDictionaryRepresentation")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool CgRectMakeWithDictionaryRepresentation(IntPtr dictionary, out CGRect rect);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFRelease")]
    private static extern void CfRelease(IntPtr value);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFStringCreateWithCString")]
    private static extern IntPtr CfStringCreateWithCString(IntPtr allocator, string value, uint encoding);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFDictionaryGetValue")]
    private static extern IntPtr CfDictionaryGetValue(IntPtr dictionary, IntPtr key);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFArrayGetCount")]
    private static extern nint CfArrayGetCount(IntPtr array);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFArrayGetValueAtIndex")]
    private static extern IntPtr CfArrayGetValueAtIndex(IntPtr array, nint index);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFNumberGetValue")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool CfNumberGetValue(IntPtr number, int type, out int value);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFGetTypeID")]
    private static extern nint CfGetTypeId(IntPtr value);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFNumberGetTypeID")]
    private static extern nint CfNumberGetTypeId();

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFBooleanGetValue")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool CfBooleanGetValue(IntPtr value);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", EntryPoint = "CFBooleanGetTypeID")]
    private static extern nint CfBooleanGetTypeId();

}
