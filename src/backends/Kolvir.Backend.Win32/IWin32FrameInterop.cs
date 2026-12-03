namespace Kolvir.Backend.Win32;

/// <summary>
/// The five platform calls the Win32 frame clock is made of, behind an interface so the state
/// machine around them can be tested without a compositor.
/// </summary>
/// <remarks>
/// <para>
/// D10 makes <see cref="WaitForFrame"/> the clock: it blocks until DWM has composed the desktop's
/// next frame, which is the per-desktop answer premise 2 accepts on this platform.
/// <see cref="IsCompositionEnabled"/> and <see cref="IsFlushAvailable"/> are the two answers that
/// decide whether the clock may be registered at all, because a <c>DwmFlush</c> that returns
/// immediately would let a worker loop free-run. <see cref="IsMinimized"/> and
/// <see cref="IsCloaked"/> are the gate, asked before a frame is queued and again before it is
/// dispatched.
/// </para>
/// <para>
/// The seam exists for the same reason <see cref="IWin32ImeComposition"/> does: the shipped path
/// cannot be a fake - it is defaulted to <see cref="Win32FrameInterop.Instance"/>, and the interface
/// is internal - while the headless tests drive every branch of the clock, the gate and the
/// registration without a display. Calling the real one is what needs a desktop; nothing else here
/// does.
/// </para>
/// </remarks>
internal interface IWin32FrameInterop
{
    /// <summary>
    /// True while DWM is composing the desktop, which is what makes <see cref="WaitForFrame"/> a
    /// wait rather than an immediate return.
    /// </summary>
    bool IsCompositionEnabled { get; }

    /// <summary>True when <c>dwmapi.dll</c> exports <c>DwmFlush</c>.</summary>
    bool IsFlushAvailable { get; }

    /// <summary>Blocks until DWM has composed the next frame. False when the call failed.</summary>
    bool WaitForFrame();

    /// <summary>
    /// True while the window is minimised - the same <c>IsIconic</c> test the backend makes when it
    /// reports <see cref="WindowState.Minimized"/>.
    /// </summary>
    bool IsMinimized(IntPtr hwnd);

    /// <summary>
    /// True while the window is cloaked: on another virtual desktop, or otherwise unpainted by the
    /// compositor. A handle DWM will not answer about is reported as cloaked, so a window that has
    /// gone is refused rather than delivered to.
    /// </summary>
    bool IsCloaked(IntPtr hwnd);
}
