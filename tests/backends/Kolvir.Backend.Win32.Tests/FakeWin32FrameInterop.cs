namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// The platform behind <see cref="IWin32FrameInterop"/>, answered by hand: composition on or off,
/// a wait the test releases one frame at a time, and a gate whose answers a test sets.
/// </summary>
/// <remarks>
/// <para>
/// The wait is not a <c>DwmFlush</c>, so this is what makes the clock, the gate and the registration
/// testable on a machine with no compositor - which is the promise section 9 of the design makes.
/// Nothing here is asserted about cadence: a fake's interval is the test's, and cadence is the one
/// thing only a real display can prove.
/// </para>
/// <para>
/// The wait returns on a short timeout so the loop is never stuck where a stop cannot reach it: a
/// real <c>DwmFlush</c> returns in a frame's time for the same reason, and the join on the last
/// release relies on that.
/// </para>
/// </remarks>
internal sealed class FakeWin32FrameInterop : IWin32FrameInterop
{
    private readonly ManualResetEventSlim _waiting = new();
    private readonly SemaphoreSlim _frames = new(0);
    private readonly List<IntPtr> _gateHandles = [];
    private readonly List<int> _threadIds = [];
    private int _waits;

    /// <summary>True when DWM is composing; the design's registration gate.</summary>
    public bool IsCompositionEnabled { get; init; } = true;

    /// <summary>True when <c>DwmFlush</c> exists; the other registration gate.</summary>
    public bool IsFlushAvailable { get; init; } = true;

    /// <summary>True to make the wait report failure, which is a compositor that went away.</summary>
    public bool FailWait { get; set; }

    /// <summary>What <see cref="IsMinimized"/> answers.</summary>
    public bool Minimized { get; set; }

    /// <summary>What <see cref="IsCloaked"/> answers.</summary>
    public bool Cloaked { get; set; }

    /// <summary>How many waits the loop has made.</summary>
    public int Waits => Volatile.Read(ref _waits);

    /// <summary>The threads that have waited, one entry per wait.</summary>
    public IReadOnlyList<int> WaiterThreadIds
    {
        get
        {
            lock (_gateHandles)
            {
                return _threadIds.ToArray();
            }
        }
    }

    /// <summary>The handles the gate has asked about, in order.</summary>
    public IReadOnlyList<IntPtr> GateHandles
    {
        get
        {
            lock (_gateHandles)
            {
                return _gateHandles.ToArray();
            }
        }
    }

    /// <summary>The handle the gate asked about last, or zero when it has asked about none.</summary>
    public IntPtr LastGateHandle => GateHandles.Count == 0 ? IntPtr.Zero : GateHandles[^1];

    /// <summary>Waits until the loop has entered a wait at least once.</summary>
    public bool WaitEntered(int milliseconds = 2000) => _waiting.Wait(milliseconds);

    /// <summary>Lets one wait return as a frame.</summary>
    public void ShowFrame() => _frames.Release();

    /// <inheritdoc />
    public bool WaitForFrame()
    {
        Interlocked.Increment(ref _waits);

        lock (_gateHandles)
        {
            _threadIds.Add(Environment.CurrentManagedThreadId);
        }

        _waiting.Set();
        _frames.Wait(TimeSpan.FromMilliseconds(2));

        return !FailWait;
    }

    /// <inheritdoc />
    public bool IsMinimized(IntPtr hwnd)
    {
        RecordHandle(hwnd);
        return Minimized;
    }

    /// <inheritdoc />
    public bool IsCloaked(IntPtr hwnd)
    {
        RecordHandle(hwnd);
        return Cloaked;
    }

    private void RecordHandle(IntPtr hwnd)
    {
        lock (_gateHandles)
        {
            _gateHandles.Add(hwnd);
        }
    }
}
