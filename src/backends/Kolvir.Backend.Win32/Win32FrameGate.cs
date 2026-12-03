namespace Kolvir.Backend.Win32;

/// <summary>
/// Whether a window can show a frame: the handle the platform last reported, and the two DWM
/// answers D10's failure table names.
/// </summary>
/// <remarks>
/// <para>
/// The gate is a question, not a stored answer. The handle is republished whenever the window is
/// shown or its native window is replaced - the phase the backend raises after a replacement, when
/// everything bound to the old handle has let go - and forgotten when the window closes, so nothing
/// here keeps answering about a window that is gone. Visibility is never cached: minimised and
/// cloaked are asked again every frame, which is what makes "a minimised window stops" true rather
/// than hoped for, and what resumes delivery on restoration without any re-attachment.
/// </para>
/// <para>
/// The handle is written on the UI thread and read on the frame thread, so it goes through
/// <see cref="Interlocked"/> and <see cref="Volatile"/>: a republished handle is seen by the next
/// frame, and a value the JIT happened to keep in a register is not among the possible answers.
/// </para>
/// </remarks>
internal sealed class Win32FrameGate(IWin32FrameInterop interop)
{
    private long _handle;

    /// <summary>
    /// Points the gate at <paramref name="handle"/>. A registration made before the window exists
    /// starts with a zero handle, and a recreation re-registers the live one through here.
    /// </summary>
    internal void Rebind(IntPtr handle) => Interlocked.Exchange(ref _handle, handle.ToInt64());

    /// <summary>Forgets the handle, so every question asked about this window from now on is refused.</summary>
    internal void Forget() => Interlocked.Exchange(ref _handle, 0);

    /// <summary>True when there is a window to ask about and it is neither minimised nor cloaked.</summary>
    internal bool IsOpen
    {
        get
        {
            var handle = Volatile.Read(ref _handle);

            if (handle == 0)
            {
                return false;
            }

            var hwnd = new IntPtr(handle);

            return !interop.IsMinimized(hwnd) && !interop.IsCloaked(hwnd);
        }
    }
}
