using System.Runtime.InteropServices;

namespace Kolvir.Feature.Automation;

/// <summary>
/// A window's image through ScreenCaptureKit, which is the only capture path that works here.
/// </summary>
/// <remarks>
/// <para>
/// <b>The deprecated call was measured, and it is not adequate on this macOS.</b> <c>CGWindowListCreateImage</c>
/// is obsoleted in the macOS 15 SDK - a C file that calls it does not compile against the macOS 27 SDK -
/// and on macOS 27.2 it does still exist and does still return an image. But for a window whose content is
/// a layer the application presents itself, it returns an image whose bytes are <em>all zero</em> to the
/// process that owns that window, and the compositor's copy of the same rectangle is zeros too. Measured
/// on the sample, three ways at once: the same window read by another process has content, the same
/// rectangle read by <c>screencapture</c> has content, and the owning process gets zeros from both. So the
/// deprecated path cannot take a picture of the window this feature exists to photograph, and no
/// amount of cropping, flag-tweaking or drawing into a context fixes a buffer that arrived empty.
/// </para>
/// <para>
/// <b>ScreenCaptureKit does work, measured the same way on the same window:</b> 2560 by 1656 pixels at the
/// display's backing scale, 99.98% of its bytes non-zero, in the process that owns the window. It is also
/// what Apple's own header points at, so the choice is made by both the measurement and the direction of
/// the platform.
/// </para>
/// <para>
/// <b>It is asynchronous and Objective-C, so this is the one file in the feature that talks to the runtime.</b>
/// Two calls are needed and both take a completion block: the window list, and the screenshot itself.
/// Blocks are hand-built - a <c>stack</c> block literal is a four-word struct whose last word is the
/// descriptor - because the alternative is a C function pointer, which is a different ABI and would crash.
/// The delegate behind each block stays rooted until the call completes, and the two <c>ManualResetEventSlim</c>
/// waits are bounded, so a platform that never answers is an error rather than a hang.
/// </para>
/// <para>
/// <b>Nothing here is reflection.</b> <c>objc_getClass</c> and <c>sel_registerName</c> are string lookups
/// into the Objective-C runtime's own tables - the documented way an unbound caller reaches a class - and
/// every message is a <c>DllImport</c> of <c>objc_msgSend</c> with the argument shape that message takes.
/// </para>
/// </remarks>
internal static class ScreenCaptureKit
{
    /// <summary>What a capture attempt produced.</summary>
    internal enum Failure
    {
        /// <summary>The image was taken.</summary>
        None,

        /// <summary>This macOS has no ScreenCaptureKit, so there is no way to capture a window at all.</summary>
        Unavailable,

        /// <summary>The window is not in the shareable list, which is what a hidden window looks like.</summary>
        NoWindow,

        /// <summary>Shareable content did not arrive in time.</summary>
        TimedOut,

        /// <summary>The capture itself failed or produced nothing.</summary>
        CaptureFailed,
    }

    /// <summary>How long either asynchronous call is given before it is called a failure.</summary>
    /// <remarks>
    /// Generous against a busy machine and far short of a hang: both calls answer in milliseconds on an
    /// idle one. A timeout is reported rather than retried, because a second wait would hide the first.
    /// </remarks>
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Captures <paramref name="windowNumber"/> at <paramref name="width"/> by <paramref name="height"/>
    /// pixels.
    /// </summary>
    /// <param name="windowNumber">The CoreGraphics window number.</param>
    /// <param name="width">The output width in pixels.</param>
    /// <param name="height">The output height in pixels.</param>
    /// <param name="context">The bitmap context the image was drawn into, which the caller releases.</param>
    /// <param name="pixels">That context's rows, <paramref name="width"/> by four bytes each.</param>
    /// <param name="failure">Why it failed, when it did.</param>
    /// <param name="detail">The platform's own words when it gave any, for a message.</param>
    /// <returns>True when <paramref name="pixels"/> holds a picture.</returns>
    /// <remarks>
    /// The pixels are this build's own copy by the time this returns: the capture is drawn while the
    /// filter and content that keep its surface alive are still held, which is the only place that can be
    /// done safely.
    /// </remarks>
    internal static bool TryCapture(
        uint windowNumber,
        int width,
        int height,
        out IntPtr context,
        out IntPtr pixels,
        out Failure failure,
        out string? detail)
    {
        context = IntPtr.Zero;
        pixels = IntPtr.Zero;
        detail = null;

        IntPtr shareableClass = Objc.GetClass("SCShareableContent");
        IntPtr screenshotClass = Objc.GetClass("SCScreenshotManager");

        if (shareableClass == IntPtr.Zero || screenshotClass == IntPtr.Zero)
        {
            failure = Failure.Unavailable;
            return false;
        }

        IntPtr content = CopyShareableContent(out failure, out detail);

        if (content == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            IntPtr window = FindWindow(content, windowNumber);

            if (window == IntPtr.Zero)
            {
                failure = Failure.NoWindow;
                return false;
            }

            IntPtr filterClass = Objc.GetClass("SCContentFilter");
            IntPtr configurationClass = Objc.GetClass("SCStreamConfiguration");

            if (filterClass == IntPtr.Zero || configurationClass == IntPtr.Zero)
            {
                failure = Failure.Unavailable;
                return false;
            }

            IntPtr filter = Objc.SendPtrPtr(
                Objc.SendPtr(filterClass, Objc.Selector("alloc")),
                Objc.Selector("initWithDesktopIndependentWindow:"),
                window);

            if (filter == IntPtr.Zero)
            {
                failure = Failure.CaptureFailed;
                detail = "SCContentFilter would not accept the window";
                return false;
            }

            try
            {
                IntPtr configuration = Objc.SendPtr(configurationClass, Objc.Selector("alloc"));
                configuration = Objc.SendPtr(configuration, Objc.Selector("init"));

                if (configuration == IntPtr.Zero)
                {
                    failure = Failure.CaptureFailed;
                    detail = "SCStreamConfiguration would not be created";
                    return false;
                }

                try
                {
                    // The size is the caller's, so the crop arithmetic downstream still applies: the
                    // image is the window's frame at the display's backing scale, not a 1920 by 1080
                    // default the configuration would otherwise pick.
                    Objc.SendVoidNuint(configuration, Objc.Selector("setWidth:"), (nuint)width);
                    Objc.SendVoidNuint(configuration, Objc.Selector("setHeight:"), (nuint)height);

                    if (!TryScreenshot(screenshotClass, filter, configuration, out IntPtr image, out failure, out detail))
                    {
                        return false;
                    }

                    // Drawn here, with the filter and the content still alive, and not by the caller:
                    // the image's bytes live in a surface those two keep alive, so drawing it after they
                    // have been released is a use-after-free. It showed up as an intermittent
                    // SIGSEGV inside CGContextDrawImage on a paravirtual macOS display, roughly one
                    // capture in three, and never in the process that had just drawn the window.
                    try
                    {
                        context = MacNativeMethods.CreateBitmapContext(width, height, out pixels);

                        if (context == IntPtr.Zero || pixels == IntPtr.Zero)
                        {
                            failure = Failure.CaptureFailed;
                            detail = $"CoreGraphics would not make a {width} by {height} bitmap";
                            return false;
                        }

                        MacNativeMethods.DrawImage(context, image, width, height);

                        return true;
                    }
                    finally
                    {
                        MacNativeMethods.ReleaseImage(image);
                    }
                }
                finally
                {
                    Objc.Release(configuration);
                }
            }
            finally
            {
                Objc.Release(filter);
            }
        }
        finally
        {
            Objc.Release(content);
        }
    }

    /// <summary>The shareable content, or zero with the reason in <paramref name="failure"/>.</summary>
    private static IntPtr CopyShareableContent(out Failure failure, out string? detail)
    {
        failure = Failure.None;
        detail = null;

        IntPtr shareableClass = Objc.GetClass("SCShareableContent");
        IntPtr captured = IntPtr.Zero;
        IntPtr error = IntPtr.Zero;

        using var waiter = new ManualResetEventSlim(false);
        using Block block = Block.Create(
            (_, content, failureReason) =>
            {
                captured = content == IntPtr.Zero ? IntPtr.Zero : Objc.Retain(content);
                error = failureReason == IntPtr.Zero ? IntPtr.Zero : Objc.Retain(failureReason);
                waiter.Set();
            });

        Objc.SendVoidByteBytePtr(
            shareableClass,
            Objc.Selector("getShareableContentExcludingDesktopWindows:onScreenWindowsOnly:completionHandler:"),
            0,
            1,
            block.Handle);

        if (!waiter.Wait(Deadline))
        {
            failure = Failure.TimedOut;
            detail = "SCShareableContent did not answer";
            return IntPtr.Zero;
        }

        if (captured == IntPtr.Zero)
        {
            failure = Failure.CaptureFailed;
            detail = error == IntPtr.Zero ? null : Objc.Description(error);
            Objc.Release(error);
            return IntPtr.Zero;
        }

        Objc.Release(error);
        return captured;
    }

    /// <summary>The <c>SCWindow</c> whose window number is <paramref name="windowNumber"/>, or zero.</summary>
    /// <remarks>
    /// One look, no retry. A window that has just been created or restored is not in this list until the
    /// window server has seen a frame from it, and the thing that produces that frame is the settle in
    /// <c>ShotCommand</c> - not a loop here, which would hold the UI thread that has to paint it. Measured
    /// on macOS 27.2: a first capture without the settle was refused at 480 ms, and the same request
    /// behind it returned 2560 by 1592 at 815 ms.
    /// </remarks>
    private static IntPtr FindWindow(IntPtr content, uint windowNumber)
    {
        IntPtr windows = Objc.SendPtr(content, Objc.Selector("windows"));

        if (windows == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        nuint count = Objc.SendNuint(windows, Objc.Selector("count"));

        for (nuint index = 0; index < count; index++)
        {
            IntPtr window = Objc.SendPtrNuint(windows, Objc.Selector("objectAtIndex:"), index);

            if (window != IntPtr.Zero
                && Objc.SendUInt(window, Objc.Selector("windowID")) == windowNumber)
            {
                return window;
            }
        }

        return IntPtr.Zero;
    }

    /// <summary>Asks for the image and waits for it, without holding a run loop it would need.</summary>
    private static bool TryScreenshot(
        IntPtr screenshotClass,
        IntPtr filter,
        IntPtr configuration,
        out IntPtr image,
        out Failure failure,
        out string? detail)
    {
        IntPtr captured = IntPtr.Zero;
        IntPtr error = IntPtr.Zero;

        using var waiter = new ManualResetEventSlim(false);
        using Block block = Block.Create(
            (_, result, failureReason) =>
            {
                captured = result == IntPtr.Zero ? IntPtr.Zero : Objc.Retain(result);
                error = failureReason == IntPtr.Zero ? IntPtr.Zero : Objc.Retain(failureReason);
                waiter.Set();
            });

        Objc.SendVoidPtrPtrPtr(
            screenshotClass,
            Objc.Selector("captureImageWithFilter:configuration:completionHandler:"),
            filter,
            configuration,
            block.Handle);

        if (!waiter.Wait(Deadline))
        {
            image = IntPtr.Zero;
            failure = Failure.TimedOut;
            detail = "SCScreenshotManager did not answer";
            return false;
        }

        if (captured == IntPtr.Zero)
        {
            image = IntPtr.Zero;
            failure = Failure.CaptureFailed;
            detail = error == IntPtr.Zero ? null : Objc.Description(error);
            Objc.Release(error);
            return false;
        }

        Objc.Release(error);
        image = captured;
        failure = Failure.None;
        detail = null;

        return true;
    }

    /// <summary>A hand-built Objective-C block with one completion handler, freed when it is disposed.</summary>
    /// <remarks>
    /// A block literal is <c>{isa, flags, reserved, invoke, descriptor}</c>. The isa is the address of the
    /// runtime's <c>_NSConcreteStackBlock</c> symbol, and the descriptor is <c>{reserved, size}</c> with no
    /// copy or dispose helpers - so the runtime's own <c>_Block_copy</c> mallocs and copies the literal
    /// when ScreenCaptureKit retains it, which is exactly the behaviour a stack literal has. The invoke
    /// pointer is a C function pointer, which is what <see cref="Marshal.GetFunctionPointerForDelegate{TDelegate}"/>
    /// produces, and the delegate is kept alive by this object for as long as the block exists.
    /// </remarks>
    private sealed class Block : IDisposable
    {
        private readonly IntPtr _literal;
        private readonly IntPtr _descriptor;
        private readonly Delegate _invoke;

        private Block(IntPtr literal, IntPtr descriptor, Delegate invoke)
        {
            _literal = literal;
            _descriptor = descriptor;
            _invoke = invoke;
        }

        /// <summary>The block itself, which is what a message that takes one is given.</summary>
        public IntPtr Handle => _literal;

        /// <summary>A block whose invocation is <paramref name="completion"/>.</summary>
        public static Block Create(Completion completion)
        {
            ArgumentNullException.ThrowIfNull(completion);

            var invoke = new Completion(completion);
            IntPtr function = Marshal.GetFunctionPointerForDelegate(invoke);
            IntPtr descriptor = Marshal.AllocHGlobal(Marshal.SizeOf<Descriptor>());
            IntPtr literal = Marshal.AllocHGlobal(Marshal.SizeOf<Literal>());

            Marshal.StructureToPtr(
                new Descriptor { Reserved = 0, Size = (nuint)Marshal.SizeOf<Literal>() },
                descriptor,
                fDeleteOld: false);

            Marshal.StructureToPtr(
                new Literal
                {
                    Isa = Objc.ConcreteStackBlock,
                    Flags = 0,
                    Reserved = 0,
                    Invoke = function,
                    Descriptor = descriptor,
                },
                literal,
                fDeleteOld: false);

            return new Block(literal, descriptor, invoke);
        }

        /// <summary>
        /// Keeps the block's memory, rather than freeing it, and says why.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>The framework's copy of a block points back at this literal's descriptor.</b>
        /// <c>_Block_copy</c> duplicates the literal into memory the runtime owns, but the descriptor - the
        /// struct that says how big the literal is and which helpers it has - is a pointer, not a copy, so
        /// freeing it here leaves a live copy pointing into freed memory. Nothing observable happens at the
        /// free; what happens is a segfault some other time, on whatever thread touches the corrupted heap
        /// next, which is exactly what this build hit: an intermittent crash in code that had just been
        /// through a capture, with the faulting frame in CoreGraphics in one run and in LaunchServices in
        /// the next.
        /// </para>
        /// <para>
        /// So the literal and its descriptor are one allocation each, once per capture, and they stay.
        /// Ninety-six bytes per capture is a leak this build accepts rather than a corruption it cannot
        /// reproduce on demand - and the alternative, refcounting blocks whose copy semantics are the
        /// platform's business, is a bug waiting for a customer instead of a leak waiting for a profiler.
        /// The delegate is kept alive for the same reason: the copy calls the function pointer this literal
        /// carries.
        /// </para>
        /// </remarks>
        public void Dispose() => GC.KeepAlive(_invoke);

        /// <summary>The block's invocation: the block, then the two arguments.</summary>
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void Completion(IntPtr block, IntPtr first, IntPtr second);

        [StructLayout(LayoutKind.Sequential)]
        private struct Literal
        {
            public IntPtr Isa;
            public int Flags;
            public int Reserved;
            public IntPtr Invoke;
            public IntPtr Descriptor;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Descriptor
        {
            public nuint Reserved;
            public nuint Size;
        }
    }

    /// <summary>The Objective-C runtime, as the handful of entry points this file needs.</summary>
    private static class Objc
    {
        /// <summary>The address of <c>_NSConcreteStackBlock</c>, which is the isa a stack literal uses.</summary>
        public static readonly IntPtr ConcreteStackBlock = ResolveStackBlock();

        public static IntPtr GetClass(string name) => ObjcGetClass(name);

        public static IntPtr Selector(string name) => SelRegisterName(name);

        public static IntPtr SendPtr(IntPtr receiver, IntPtr selector) => ObjcMsgSend(receiver, selector);

        public static IntPtr SendPtrPtr(IntPtr receiver, IntPtr selector, IntPtr argument) =>
            ObjcMsgSendPtr(receiver, selector, argument);

        public static IntPtr SendPtrNuint(IntPtr receiver, IntPtr selector, nuint argument) =>
            ObjcMsgSendNuintPtr(receiver, selector, argument);

        public static nuint SendNuint(IntPtr receiver, IntPtr selector) => ObjcMsgSendNuint(receiver, selector);

        public static uint SendUInt(IntPtr receiver, IntPtr selector) => ObjcMsgSendUInt(receiver, selector);

        public static void SendVoidNuint(IntPtr receiver, IntPtr selector, nuint argument) =>
            ObjcMsgSendVoidNuint(receiver, selector, argument);

        public static void SendVoidByteBytePtr(
            IntPtr receiver,
            IntPtr selector,
            byte first,
            byte second,
            IntPtr third) => ObjcMsgSendVoidByteBytePtr(receiver, selector, first, second, third);

        public static void SendVoidPtrPtrPtr(
            IntPtr receiver,
            IntPtr selector,
            IntPtr first,
            IntPtr second,
            IntPtr third) => ObjcMsgSendVoidPtrPtrPtr(receiver, selector, first, second, third);

        /// <summary>Adds one reference, for a value that has to outlive the callback that handed it over.</summary>
        public static IntPtr Retain(IntPtr value) => ObjcRetain(value);

        /// <summary>Drops one reference.</summary>
        public static void Release(IntPtr value)
        {
            if (value != IntPtr.Zero)
            {
                ObjcRelease(value);
            }
        }

        /// <summary>An object's <c>description</c>, or null when it has none to give.</summary>
        public static string? Description(IntPtr value)
        {
            IntPtr text = SendPtr(value, Selector("description"));

            return text == IntPtr.Zero ? null : Marshal.PtrToStringAnsi(Utf8(text));
        }

        /// <summary>The UTF-8 bytes of an <c>NSString</c>, as a pointer that lives until CoreFoundation frees it.</summary>
        private static IntPtr Utf8(IntPtr text) => ObjcMsgSendUtf8(text, SelRegisterName("UTF8String"));

        private static IntPtr ResolveStackBlock()
        {
            IntPtr handle = Dlopen("/usr/lib/libSystem.B.dylib", 2);

            return handle == IntPtr.Zero ? IntPtr.Zero : Dlsym(handle, "_NSConcreteStackBlock");
        }

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_getClass")]
        private static extern IntPtr ObjcGetClass(string name);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "sel_registerName")]
        private static extern IntPtr SelRegisterName(string name);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static extern IntPtr ObjcMsgSend(IntPtr receiver, IntPtr selector);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static extern IntPtr ObjcMsgSendPtr(IntPtr receiver, IntPtr selector, IntPtr argument);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static extern IntPtr ObjcMsgSendNuintPtr(IntPtr receiver, IntPtr selector, nuint argument);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static extern nuint ObjcMsgSendNuint(IntPtr receiver, IntPtr selector);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static extern uint ObjcMsgSendUInt(IntPtr receiver, IntPtr selector);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static extern void ObjcMsgSendVoidNuint(IntPtr receiver, IntPtr selector, nuint argument);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static extern void ObjcMsgSendVoidByteBytePtr(
            IntPtr receiver,
            IntPtr selector,
            byte first,
            byte second,
            IntPtr third);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static extern void ObjcMsgSendVoidPtrPtrPtr(
            IntPtr receiver,
            IntPtr selector,
            IntPtr first,
            IntPtr second,
            IntPtr third);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
        private static extern IntPtr ObjcMsgSendUtf8(IntPtr receiver, IntPtr selector);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_retain")]
        private static extern IntPtr ObjcRetain(IntPtr value);

        [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_release")]
        private static extern void ObjcRelease(IntPtr value);

        [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "dlopen")]
        private static extern IntPtr Dlopen(string path, int mode);

        [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "dlsym")]
        private static extern IntPtr Dlsym(IntPtr handle, string symbol);
    }
}
