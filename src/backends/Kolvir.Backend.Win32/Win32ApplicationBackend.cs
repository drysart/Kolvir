using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Kolvir.Backend.Win32;

/// <summary>
/// The Windows backend for <see cref="Application"/>: a Win32 message loop, Win32 windows and
/// the Win32 clipboard and appearance services.
/// </summary>
/// <remarks>
/// <para>
/// The loop is a plain <c>GetMessage</c>/<c>DispatchMessage</c> pair, except that it also owns a
/// <b>message-only window</b> (<c>HWND_MESSAGE</c>). That window is the wake-up channel: a
/// callback queued by <see cref="Invoke"/> posts <c>WM_APP_INVOKE</c> to it, so the loop drains the
/// queue instead of leaving it parked until some unrelated input arrives. Being a real window, it
/// keeps receiving those messages inside a nested modal loop as well, which is what
/// <see cref="IDialogService"/> needs.
/// </para>
/// <para>
/// Pick the backend with <c>#if</c>; there is no reflection anywhere in this assembly, so it stays
/// trimming and NativeAOT safe.
/// </para>
/// </remarks>
public sealed class Win32ApplicationBackend : IApplicationBackend, IWin32AccelerationTarget
{
    private Action<object, SecondInstanceEventArgs>? _secondInstance;
    private const string MessageWindowClass = "Kolvir.MessageWindow";

    private readonly Queue<Action> _pending = new();
    private readonly List<Win32WindowBackend> _windows = new();
    private readonly List<ITimerBackend> _timers = new();
    private readonly List<Action> _clipboardChanged = new();
    private readonly object _gate = new();
    private bool _clipboardListening;

    private NativeMethods.WndProc? _messageProc;
    private IntPtr _moduleHandle;
    private IntPtr _hwndMessage;
    private InstanceLock? _instanceLock;
    private bool _classRegistered;
    private bool _comInitialized;
    private int _uiThreadId;

    /// <summary>
    /// Shows context menus with <c>TrackPopupMenuEx</c> even on Windows 11, which otherwise gets
    /// the rounded, themed popup. Useful for comparing the two presentations by eye.
    /// </summary>
    public bool ForceClassicMenus { get; set; }

    /// <summary>The application this backend belongs to, or null before <see cref="Initialize"/>.</summary>
    public Application? Application { get; private set; }

    /// <summary>
    /// The Windows light/dark preference, as the application will see it.
    /// </summary>
    /// <remarks>
    /// Exposed because the palette sometimes has to be right before an <see
    /// cref="Application"/> exists: the harness's headless <c>--render</c> mode paints through
    /// the headless backend, which installs no system theme, so the host applies this one itself.
    /// </remarks>
    public ISystemTheme SystemTheme { get; } = new Win32SystemTheme();

    /// <summary>
    /// True when the UI thread is in a single-threaded COM apartment, which the shell's file
    /// dialogs require. False means <see cref="IDialogService.OpenFile"/> and friends will
    /// refuse rather than hang; see <see cref="InitializeCom"/>.
    /// </summary>
    internal bool IsSingleThreadedApartment { get; private set; }

    /// <summary>
    /// The platform calls the frame clock makes: the wait that paces it and the questions its gate
    /// asks.
    /// </summary>
    /// <remarks>
    /// Internal and defaulted to the real DWM one, so no application can substitute a fake while the
    /// headless tests can answer without a compositor. It is read when the container is built, which
    /// is why a machine with composition off simply never registers a frame manager.
    /// </remarks>
    internal IWin32FrameInterop FrameInterop { get; set; } = Win32FrameInterop.Instance;

    /// <inheritdoc />
    public void Initialize(Application application)
    {
        ArgumentNullException.ThrowIfNull(application);

        Application = application;
        _uiThreadId = Environment.CurrentManagedThreadId;

        var options = application.Options;

        if (options.AttachConsole)
        {
            NativeMethods.AttachConsole(NativeMethods.AttachParentProcess);
        }

        ApplyDpiAwareness(options.DpiAwareness);

        IsSingleThreadedApartment = InitializeCom();

        Win32ContextMenuPresenter.ForceClassicMenu = ForceClassicMenus;

        EnsureMessageWindow();
    }

    /// <inheritdoc />
    public int Run()
    {
        _uiThreadId = Environment.CurrentManagedThreadId;

        if (!EnsureMessageWindow())
        {
            return -1;
        }

        return Pump();
    }

    /// <inheritdoc />
    /// <remarks>
    /// Windows has no single-instance mechanism of its own, so this is
    /// <see cref="InstanceLock"/>. The foreground permission is handed out first: the process
    /// the user just started is the one allowed to say who may take the foreground, so it has to do
    /// so before it finds out whether it is the second instance.
    /// </remarks>
    public bool TryClaimSingleInstance()
    {
        NativeMethods.AllowSetForegroundWindow(NativeMethods.AsfwAny);

        _instanceLock = InstanceLock.Acquire(
            Application?.InstanceKey ?? nameof(Application),
            Application?.Options.ResolveCommandLine() ?? []);

        if (_instanceLock is null)
        {
            return false;
        }

        _instanceLock.AddSecondInstanceHandler((_, e) => _secondInstance?.Invoke(this, e));
        return true;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The handler is never run and is not stored: Windows activates a window from the shell
    /// itself, so the backend has no re-activation to report. The token still removes it, which
    /// keeps the contract uniform for a caller that subscribes to every backend the same way.
    /// </remarks>
    public IDisposable AddActivatedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        return new HandlerToken<Action<object>>(RemoveActivatedHandler, handler);
    }

    /// <inheritdoc />
    public void RemoveActivatedHandler(Action<object> handler) => ArgumentNullException.ThrowIfNull(handler);

    /// <inheritdoc />
    public IDisposable AddSecondInstanceHandler(Action<object, SecondInstanceEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _secondInstance += handler;
        return new HandlerToken<Action<object, SecondInstanceEventArgs>>(RemoveSecondInstanceHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddSecondInstanceHandler"/> added.</summary>
    public void RemoveSecondInstanceHandler(Action<object, SecondInstanceEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _secondInstance -= handler;
    }

    /// <inheritdoc />
    public bool HasPendingWork
    {
        get
        {
            lock (_gate)
            {
                return _pending.Count > 0;
            }
        }
    }

    /// <inheritdoc />
    public void Quit(int exitCode)
    {
        if (_hwndMessage != IntPtr.Zero)
        {
            NativeMethods.PostMessageW(_hwndMessage, NativeMethods.WmAppQuit, new IntPtr(exitCode), IntPtr.Zero);
            return;
        }

        // No message window yet, so nothing can be posted: end the calling thread's own queue.
        NativeMethods.PostQuitMessage(exitCode);
    }

    /// <inheritdoc />
    public void Invoke(Action action, bool synchronous)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (synchronous && Environment.CurrentManagedThreadId == _uiThreadId)
        {
            action();
            return;
        }

        if (!synchronous)
        {
            lock (_gate)
            {
                _pending.Enqueue(action);
            }

            Wake();
            return;
        }

        using var completed = new ManualResetEventSlim();
        ExceptionDispatchInfo? failure = null;

        lock (_gate)
        {
            _pending.Enqueue(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    failure = ExceptionDispatchInfo.Capture(ex);
                }
                finally
                {
                    completed.Set();
                }
            });
        }

        Wake();
        completed.Wait();
        failure?.Throw();
    }

    /// <inheritdoc />
    public IWindowBackend CreateWindow(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        var backend = new Win32WindowBackend(this, window);

        lock (_gate)
        {
            _windows.Add(backend);
        }

        return backend;
    }

    /// <inheritdoc />
    public ITimerBackend CreateTimer(Action tick)
    {
        ArgumentNullException.ThrowIfNull(tick);

        var backend = new Win32TimerBackend(tick, ForgetTimer);

        lock (_gate)
        {
            _timers.Add(backend);
        }

        return backend;
    }

    /// <inheritdoc />
    public void RegisterServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<Win32Clipboard>();
        services.AddSingleton<IClipboard>(static provider => provider.GetRequiredService<Win32Clipboard>());
        services.AddSingleton<Win32Launcher>();
        services.AddSingleton<ILauncher>(static provider => provider.GetRequiredService<Win32Launcher>());
        services.AddSingleton(SystemTheme);
        services.AddSingleton(this);
        services.AddSingleton<IDialogService, Win32DialogService>();

        // The frame facility is application-wide, because DwmFlush waits on the desktop's
        // composition pass rather than on one window's display (D10), while the manager itself is
        // window-scoped: a window that never registers a handler never resolves one, and the thread
        // exists only while some window anywhere in the application has a handler.
        //
        // It is registered only when the compositor can pace it. DwmFlush returns immediately when
        // composition is off, so a worker looping on it would free-run; and a dwmapi that does not
        // export it would fail on the frame thread. Declining here leaves the window scope with no
        // manager, which is the fallback the scheduler already has - so "no manager" is the timer,
        // not a frozen animation (D10, D18).
        if (FrameInterop.IsCompositionEnabled && FrameInterop.IsFlushAvailable)
        {
            services.AddSingleton<IWin32FrameInterop>(FrameInterop);
            services.AddSingleton(provider =>
                new Win32FrameClock(provider.GetRequiredService<IWin32FrameInterop>()));
            services.AddWindowScoped<IFrameRequestManager>(static (window, provider) =>
                window.Backend is Win32WindowBackend backend
                    ? new Win32FrameRequestManager(
                        backend,
                        provider.GetRequiredService<Win32FrameClock>(),
                        provider.GetRequiredService<IWin32FrameInterop>())
                    : throw new InvalidOperationException(
                        "A Win32 frame request manager needs a Win32 window."));
        }

        // Over the CPU-only default the core registered: this backend can enumerate real GPUs, and it
        // owns the windows a switch has to rebuild.
        Acceleration = new Win32GpuAccelerationService(this);
        services.AddSingleton(Acceleration);
        services.AddSingleton<IGpuAccelerationService>(Acceleration);
    }

    /// <summary>
    /// What this process can draw with, shared by every window so that they all report into one answer.
    /// </summary>
    /// <remarks>
    /// Windows are created outside the container - the application asks its backend for each one - so the
    /// backend holds this rather than each window resolving its own copy. It is registered as a singleton
    /// as well, so an application reaching <see cref="IGpuAccelerationService"/> through
    /// <see cref="Application.Services"/> gets this same instance and sees what the windows report.
    /// </remarks>
    internal Win32GpuAccelerationService Acceleration { get; private set; } = new();

    /// <summary>
    /// Switches every open window to <paramref name="option"/>, which is what a live change of acceleration
    /// costs: one rebuilt drawing surface per window.
    /// </summary>
    /// <param name="option">The choice, already known to be one this machine offers.</param>
    /// <param name="reason">One sentence saying what happened. Never null.</param>
    /// <returns>True when every window is drawing with <paramref name="option"/> afterwards.</returns>
    /// <remarks>
    /// Windows are rebuilt one at a time and on their own thread: a Win32 window belongs to the thread that
    /// created it, so this only works when it is called from that thread - which is where a click handler
    /// runs. A window that refuses leaves the refusal's sentence in <paramref name="reason"/> and the
    /// earlier windows switched; with no window open at all the choice is simply recorded, and the next
    /// window starts with it.
    /// </remarks>
    bool IWin32AccelerationTarget.Apply(GpuAccelerationOption option, out string reason)
    {
        if (_windows.Count == 0)
        {
            reason = $"No window is open; {option.Name} will be used by the next one.";
            return true;
        }

        var choice = option.Kind == GpuAccelerationKind.Cpu
            ? Win32GfxChoice.Cpu
            : Win32GfxChoice.Only(TierOf(option.Kind), option.Device?.Key);

        reason = string.Empty;
        var all = true;

        // A copy: a window that closes itself while it is being switched must not resize the list under
        // the loop.
        foreach (var window in _windows.ToArray())
        {
            if (!window.TrySwitchAcceleration(choice, out var windowReason))
            {
                all = false;

                if (reason.Length == 0)
                {
                    reason = windowReason;
                }
            }
        }

        if (all)
        {
            reason = $"{_windows.Count} window(s) now using {option.Name}.";
        }

        return all;
    }

    /// <summary>Which tier serves a family, which is the only part of a choice a window understands.</summary>
    /// <param name="kind">The family.</param>
    private static Win32GfxTier TierOf(GpuAccelerationKind kind) => kind switch
    {
        GpuAccelerationKind.Direct3D12 => Win32GfxTier.Direct3D12,
        GpuAccelerationKind.Vulkan => Win32GfxTier.Vulkan,
        _ => Win32GfxTier.OpenGl,
    };

    /// <inheritdoc />
    public IReadOnlyList<Screen> GetScreens()
    {
        var screens = new List<Screen>();

        NativeMethods.EnumDisplayMonitors(
            IntPtr.Zero,
            IntPtr.Zero,
            (IntPtr monitor, IntPtr hdc, ref NativeMethods.RECT rect, IntPtr data) =>
            {
                screens.Add(ToScreen(monitor, rect));
                return true;
            },
            IntPtr.Zero);

        if (screens.Count == 0)
        {
            // No monitor would enumerate (session 0, a service): fall back to the work area so a
            // window still has somewhere to centre itself.
            var work = NativeMethods.GetPrimaryWorkArea();
            var scale = ScaleOf(NativeMethods.GetDpiForSystem());
            screens.Add(new Screen(
                ToLogical(work, scale),
                ToLogical(work, scale),
                scale,
                isPrimary: true,
                NativeMethods.GetRefreshRate(null)));
        }

        return screens;
    }

    /// <inheritdoc />
    public void RunApplicationHooks(ApplicationPhase phase, Application application)
    {
        // Empty on purpose: this backend declares no typed application hooks yet.
    }

    /// <inheritdoc />
    public void Shutdown()
    {
        ITimerBackend[] timers;

        lock (_gate)
        {
            timers = _timers.ToArray();
            _timers.Clear();
        }

        // A timer the UI forgot to dispose would otherwise keep a wait thread alive past the loop.
        foreach (var timer in timers)
        {
            timer.Dispose();
        }

        _instanceLock?.Dispose();
        _instanceLock = null;

        lock (_gate)
        {
            if (_clipboardListening && _hwndMessage != IntPtr.Zero)
            {
                NativeMethods.RemoveClipboardFormatListener(_hwndMessage);
                _clipboardListening = false;
            }

            _clipboardChanged.Clear();
            _pending.Clear();
            _windows.Clear();
        }

        if (_hwndMessage != IntPtr.Zero)
        {
            NativeMethods.DestroyWindow(_hwndMessage);
            _hwndMessage = IntPtr.Zero;
        }

        if (_classRegistered)
        {
            NativeMethods.UnregisterClassW(MessageWindowClass, _moduleHandle);
            _classRegistered = false;
        }

        if (_comInitialized)
        {
            NativeMethods.CoUninitialize();
            _comInitialized = false;
        }
    }

    /// <summary>The primary display, as <see cref="IWindowBackend.Screen"/> needs before a window exists.</summary>
    internal Screen PrimaryScreen
    {
        get
        {
            var screens = GetScreens();

            foreach (var screen in screens)
            {
                if (screen.IsPrimary)
                {
                    return screen;
                }
            }

            return screens[0];
        }
    }

    /// <summary>The display <paramref name="hwnd"/> is on, in logical units.</summary>
    internal static Screen ScreenForWindow(IntPtr hwnd)
    {
        var monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MonitorDefaultToNearest);

        if (monitor == IntPtr.Zero)
        {
            return ToScreen(IntPtr.Zero, new NativeMethods.RECT { Right = 1920, Bottom = 1080 });
        }

        var info = new NativeMethods.MONITORINFO { cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        var bounds = NativeMethods.GetMonitorInfoW(monitor, ref info) ? info.rcMonitor : default;
        return ToScreen(monitor, bounds);
    }

    /// <summary>
    /// Runs the loop until <paramref name="keepRunning"/> turns false, without returning to the
    /// caller of <see cref="Run"/>. This is what makes a modal window modal.
    /// </summary>
    internal void RunNestedLoop(Func<bool> keepRunning)
    {
        ArgumentNullException.ThrowIfNull(keepRunning);

        while (keepRunning())
        {
            // Peek without removing so WM_QUIT still takes the ordinary GetMessage path below;
            // an empty queue is the point at which the loop would block, so it is the one safe
            // place to offer idle work to the application.
            if (!NativeMethods.PeekMessageW(out _, IntPtr.Zero, 0, 0, NativeMethods.PmNoRemove))
            {
                Application?.RunIdle();
            }

            var result = NativeMethods.GetMessageW(out var message, IntPtr.Zero, 0, 0);

            if (result == 0)
            {
                // The modal window consumed the quit. Hand it back so the outer loop ends too
                // instead of resuming with no windows left.
                NativeMethods.PostQuitMessage((int)message.wParam);
                return;
            }

            if (result < 0)
            {
                return;
            }

            var handled = IsKeyHandledByUi(message);
            TraceKeyMessage(message, handled);

            if (handled)
            {
                PaintPendingWindows();
                continue;
            }

            Win32DragDispatch.Dispatch(ref message);
            PaintPendingWindows();
        }
    }

    /// <summary>Drops a window from the routing table. Called by <see cref="Win32WindowBackend.Dispose"/>.</summary>
    internal void RemoveWindow(Win32WindowBackend window)
    {
        lock (_gate)
        {
            _windows.Remove(window);
        }
    }

    private void ForgetTimer(ITimerBackend timer)
    {
        lock (_gate)
        {
            _timers.Remove(timer);
        }
    }

    private int Pump()
    {
        while (true)
        {
            if (!NativeMethods.PeekMessageW(out _, IntPtr.Zero, 0, 0, NativeMethods.PmNoRemove))
            {
                Application?.RunIdle();
            }

            var result = NativeMethods.GetMessageW(out var message, IntPtr.Zero, 0, 0);

            if (result == 0)
            {
                return (int)message.wParam;
            }

            if (result < 0)
            {
                return -1;
            }

            var handled = IsKeyHandledByUi(message);
            TraceKeyMessage(message, handled);

            if (handled)
            {
                PaintPendingWindows();
                continue;
            }

            Win32DragDispatch.Dispatch(ref message);
            PaintPendingWindows();
        }
    }

    /// <summary>
    /// Lets a window that still has a frame waiting paint it now when its display interval has
    /// passed.
    /// </summary>
    /// <remarks>
    /// <c>WM_PAINT</c> is the lowest-priority message Windows hands out, so when input messages
    /// arrive faster than the loop can drain them - a fast scrollbar drag, for one - it is never
    /// returned and nothing repaints until the input stops. The loop asks each window after every
    /// message whether it is due, and the window paints synchronously only when one is.
    /// </remarks>
    private void PaintPendingWindows()
    {
        int count = _windows.Count;

        if (count == 0)
        {
            return;
        }

        long now = System.Diagnostics.Stopwatch.GetTimestamp();

        // Descending so a window disposed while it paints cannot shift an index this loop has yet
        // to visit; the next message finishes any remainder.
        for (int i = count - 1; i >= 0; i--)
        {
            if (i < _windows.Count)
            {
                _windows[i].PaintPendingIfDue(now);
            }
        }
    }

    /// <summary>
    /// Logs the messages that decide whether a keystroke ever reaches the input method: the key itself
    /// and whether the library swallowed it before <c>TranslateMessage</c> could hand it over, the
    /// character that translation produced, and any character an input method produced itself. Those
    /// three lines separate "the input method was bypassed" from "the key never arrived", which a trace
    /// of the <c>WM_IME_*</c> messages alone cannot do.
    /// </summary>
    private static void TraceKeyMessage(in NativeMethods.MSG message, bool swallowed)
    {
        if (!Win32ImeLog.Enabled)
        {
            return;
        }

        switch (message.message)
        {
            case NativeMethods.WmKeyDown:
            case NativeMethods.WmSysKeyDown:
                Win32ImeLog.Write(
                    $"pump {(message.message == NativeMethods.WmKeyDown ? "WM_KEYDOWN" : "WM_SYSKEYDOWN")} "
                    + $"vk=0x{(int)message.wParam:X2} swallowed={swallowed}");
                break;

            case NativeMethods.WmChar:
            case NativeMethods.WmSysChar:
                Win32ImeLog.Write(
                    $"pump {(message.message == NativeMethods.WmChar ? "WM_CHAR" : "WM_SYSCHAR")} "
                    + DescribeCharacter((int)message.wParam));
                break;

            case NativeMethods.WmImeChar:
                Win32ImeLog.Write($"pump WM_IME_CHAR {DescribeCharacter((int)message.wParam)}");
                break;
        }
    }

    /// <summary>A character code with the character beside it when it has a visible form.</summary>
    private static string DescribeCharacter(int code) =>
        char.IsControl((char)code) ? $"char=0x{code:X4}" : $"char=0x{code:X4} '{(char)code}'";

    /// <summary>
    /// Swallowing the key here (instead of in a window procedure) keeps <c>TranslateMessage</c>
    /// from also turning it into a <c>WM_CHAR</c>, which would double up text input.
    /// </summary>
    /// <remarks>
    /// The repeat bit is part of the key message itself: bit 30 of <c>lParam</c>, the previous-key-state
    /// bit, which Win32 sets on every <c>WM_KEYDOWN</c> it generates for a key that is already held.
    /// The hosting window procedure has no other job with the message, so this is the one place the
    /// bit can be read on the way to the host.
    /// </remarks>
    private bool IsKeyHandledByUi(in NativeMethods.MSG message)
    {
        var isSystemKey = message.message == NativeMethods.WmSysKeyDown;

        if (message.message != NativeMethods.WmKeyDown && !isSystemKey)
        {
            return false;
        }

        // A key pressed with Alt held arrives as WM_SYSKEYDOWN rather than WM_KEYDOWN, which is how
        // menu mnemonics reach the UI at all. The handful the window manager owns still have to be
        // left alone, or Alt+F4 would stop closing the window.
        if (isSystemKey && IsReservedSystemKey(message.wParam))
        {
            return false;
        }

        return FindWindow(message.hwnd)?.TryHandleKeyDown(message.wParam, IsRepeatKeyDown(message.lParam)) == true;
    }

    /// <summary>
    /// True when a key message is the platform repeating a key that is already held: bit 30 of
    /// <c>lParam</c>, documented as the previous key state. Bit 31 - the transition state - is set as
    /// well on a key-up, which never reaches here because only the down messages are offered.
    /// </summary>
    private static bool IsRepeatKeyDown(IntPtr lParam) => (lParam.ToInt64() & 0x40000000L) != 0;

    /// <summary>True for the Alt combinations the shell owns rather than the application.</summary>
    private static bool IsReservedSystemKey(IntPtr wParam) => (int)wParam switch
    {
        NativeMethods.VkF4 or NativeMethods.VkTab or NativeMethods.VkSpace or NativeMethods.VkEscape => true,
        _ => false,
    };

    private Win32WindowBackend? FindWindow(IntPtr hwnd)
    {
        lock (_gate)
        {
            foreach (var window in _windows)
            {
                if (window.Handle == hwnd)
                {
                    return window;
                }
            }
        }

        return null;
    }

    private void Wake()
    {
        if (_hwndMessage != IntPtr.Zero)
        {
            NativeMethods.PostMessageW(_hwndMessage, NativeMethods.WmAppInvoke, IntPtr.Zero, IntPtr.Zero);
        }
    }

    /// <summary>
    /// Adds a handler that runs when Windows reports a clipboard change through
    /// <c>WM_CLIPBOARDUPDATE</c>. The listener is registered on the message-only window, and
    /// removed again when the last handler is dropped, so a process that never watches the
    /// clipboard carries no listener.
    /// </summary>
    internal IDisposable AddClipboardChangedHandler(Action handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (_gate)
        {
            _clipboardChanged.Add(handler);

            if (!_clipboardListening && _hwndMessage != IntPtr.Zero
                && NativeMethods.AddClipboardFormatListener(_hwndMessage))
            {
                _clipboardListening = true;
            }
        }

        return new HandlerToken<Action>(RemoveClipboardChangedHandler, handler);
    }

    internal void RemoveClipboardChangedHandler(Action handler)
    {
        lock (_gate)
        {
            if (!_clipboardChanged.Remove(handler))
            {
                return;
            }

            if (_clipboardChanged.Count == 0 && _clipboardListening)
            {
                if (_hwndMessage != IntPtr.Zero)
                {
                    NativeMethods.RemoveClipboardFormatListener(_hwndMessage);
                }

                _clipboardListening = false;
            }
        }
    }

    private void RaiseClipboardChanged()
    {
        Action[] handlers;

        lock (_gate)
        {
            handlers = [.. _clipboardChanged];
        }

        foreach (var handler in handlers)
        {
            handler();
        }
    }

    private void DrainPending()
    {
        while (true)
        {
            Action action;

            lock (_gate)
            {
                if (_pending.Count == 0)
                {
                    return;
                }

                action = _pending.Dequeue();
            }

            action();
        }
    }

    private bool EnsureMessageWindow()
    {
        if (_hwndMessage != IntPtr.Zero)
        {
            return true;
        }

        _moduleHandle = NativeMethods.GetModuleHandleW(null);
        _messageProc ??= MessageWindowProc;

        var windowClass = new NativeMethods.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_messageProc),
            hInstance = _moduleHandle,
            lpszClassName = MessageWindowClass,
        };

        if (NativeMethods.RegisterClassExW(ref windowClass) == 0)
        {
            return false;
        }

        _classRegistered = true;

        _hwndMessage = NativeMethods.CreateWindowExW(
            0,
            MessageWindowClass,
            string.Empty,
            0,
            0,
            0,
            0,
            0,
            NativeMethods.HwndMessage,
            IntPtr.Zero,
            _moduleHandle,
            IntPtr.Zero);

        return _hwndMessage != IntPtr.Zero;
    }

    private IntPtr MessageWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        switch (message)
        {
            case NativeMethods.WmAppInvoke:
                DrainPending();
                return IntPtr.Zero;

            case NativeMethods.WmAppQuit:
                DrainPending();
                NativeMethods.PostQuitMessage((int)wParam);
                return IntPtr.Zero;

            case NativeMethods.WmClipboardUpdate:
                RaiseClipboardChanged();
                return IntPtr.Zero;
        }

        return NativeMethods.DefWindowProcW(hwnd, message, wParam, lParam);
    }

    private static void ApplyDpiAwareness(DpiAwareness awareness)
    {
        var context = awareness switch
        {
            DpiAwareness.Unaware => NativeMethods.DpiAwarenessUnaware,
            DpiAwareness.System => NativeMethods.DpiAwarenessSystem,
            _ => NativeMethods.DpiAwarenessPerMonitorV2,
        };

        NativeMethods.SetProcessDpiAwarenessContext(context);
    }

    /// <summary>
    /// Claims the UI thread's COM apartment for the life of the application, and reports whether it
    /// ended up single-threaded.
    /// </summary>
    /// <remarks>
    /// The shell's file dialogs are in-proc COM objects that need a single-threaded apartment:
    /// <c>IFileDialog::Show</c> never returns on a multi-threaded one, and never even creates its
    /// window, which reads as an application that froze the moment the user asked for a file.
    /// <para>
    /// The apartment is decided before this can run - the runtime initializes the thread as MTA
    /// unless the entry point carries <see cref="STAThreadAttribute"/> - so this confirms the
    /// apartment rather than choosing it. <c>CoInitializeEx</c> fails with
    /// <c>RPC_E_CHANGED_MODE</c> on a thread that is already MTA, and no amount of COM calls
    /// afterwards can change it. When that happens the backend carries on: the clipboard and every
    /// window still work, and the file dialogs throw with an explanation instead of hanging.
    /// </para>
    /// </remarks>
    private bool InitializeCom()
    {
        var hr = NativeMethods.CoInitializeEx(IntPtr.Zero, NativeMethods.CoInitApartmentThreaded);

        // S_FALSE means the thread was already STA, which is the usual case: [STAThread] on Main
        // got there first. Either way one CoUninitialize balances this call.
        _comInitialized = hr is NativeMethods.SOk or NativeMethods.SFalse;
        return _comInitialized;
    }

    private static Screen ToScreen(IntPtr monitor, NativeMethods.RECT bounds)
    {
        var info = new NativeMethods.MONITORINFOEX { cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFOEX>() };
        var hasInfo = NativeMethods.GetMonitorInfoExW(monitor, ref info);

        if (hasInfo && info.rcMonitor.Right > info.rcMonitor.Left && info.rcMonitor.Bottom > info.rcMonitor.Top)
        {
            bounds = info.rcMonitor;
        }

        var work = hasInfo && info.rcWork.Right > info.rcWork.Left ? info.rcWork : bounds;
        var isPrimary = hasInfo && (info.dwFlags & NativeMethods.MonitorInfoPrimary) != 0;
        var scale = ScaleOf(monitor);
        var refreshRate = NativeMethods.GetRefreshRate(hasInfo ? info.szDevice : null);

        return new Screen(ToLogical(bounds, scale), ToLogical(work, scale), scale, isPrimary, refreshRate);
    }

    private static float ScaleOf(IntPtr monitor)
    {
        if (monitor != IntPtr.Zero &&
            NativeMethods.GetDpiForMonitor(monitor, NativeMethods.MdtEffectiveDpi, out var dpiX, out _) == 0 &&
            dpiX > 0)
        {
            return dpiX / 96f;
        }

        return ScaleOf(NativeMethods.GetDpiForSystem());
    }

    private static float ScaleOf(uint dpi) => dpi > 0 ? dpi / 96f : 1f;

    private static SKRect ToLogical(NativeMethods.RECT rect, float scale) =>
        new(rect.Left / scale, rect.Top / scale, rect.Right / scale, rect.Bottom / scale);
}
