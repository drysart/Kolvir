using System.Runtime.InteropServices;

namespace Kolvir.Backend.Win32;

/// <summary>The real <see cref="IWin32FrameInterop"/>: DWM and <c>user32</c>, and nothing else.</summary>
/// <remarks>
/// <para>
/// <see cref="IsFlushAvailable"/> probes the export rather than assuming it, because the failure the
/// design names is a <c>DwmFlush</c> that is not there: a <c>DllImport</c> whose entry point is
/// missing throws on the first call, and the first call is on the frame thread, where an exception
/// has nowhere to go. Probing before the clock is registered turns that into the timer instead.
/// </para>
/// <para>
/// The window queries are made from the frame thread. <c>IsIconic</c> and
/// <c>DwmGetWindowAttribute</c> are both reads of window state that Win32 allows from any thread;
/// the handle they are given is published by the UI thread and may be destroyed under them, and
/// DWM's refusal to answer about a dead handle is what the gate reads as "refuse".
/// </para>
/// </remarks>
internal sealed class Win32FrameInterop : IWin32FrameInterop
{
    private const string DwmApi = "dwmapi.dll";
    private const string FlushEntryPoint = "DwmFlush";

    private readonly Lazy<bool> _flushAvailable = new(ProbeFlush);

    /// <summary>The one instance an application uses; the interface is what a test substitutes.</summary>
    internal static Win32FrameInterop Instance { get; } = new();

    /// <inheritdoc />
    public bool IsCompositionEnabled => NativeMethods.IsDwmCompositionEnabled;

    /// <inheritdoc />
    public bool IsFlushAvailable => _flushAvailable.Value;

    /// <inheritdoc />
    public bool WaitForFrame() => NativeMethods.DwmFlush() == 0;

    /// <inheritdoc />
    public bool IsMinimized(IntPtr hwnd) => NativeMethods.IsIconic(hwnd);

    /// <inheritdoc />
    public bool IsCloaked(IntPtr hwnd) => NativeMethods.IsWindowCloaked(hwnd);

    private static bool ProbeFlush()
    {
        if (!NativeLibrary.TryLoad(DwmApi, out var module))
        {
            return false;
        }

        try
        {
            return NativeLibrary.TryGetExport(module, FlushEntryPoint, out _);
        }
        finally
        {
            NativeLibrary.Free(module);
        }
    }
}
