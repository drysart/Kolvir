namespace Kolvir.Backend.Win32;

/// <summary>
/// Decides whether a move of the window needs the present ladder run again.
/// </summary>
/// <remarks>
/// <para>
/// The comparison is by monitor handle rather than by the window's rectangle, because two panels side
/// by side at the same resolution have the same rectangle and only the handle tells them apart.
/// </para>
/// <para>
/// This is a type rather than three lines in the window backend because the thing it exists for is a
/// number: a drag across a seam must produce one renegotiation, not one per move message, and that is
/// only a claim until something can count it. The handles a drag would produce can be fed to it
/// without a window, so the count is a measurement rather than an assertion.
/// </para>
/// </remarks>
internal sealed class Win32PresentMoveGate
{
    private IntPtr _monitor;

    /// <summary>How many moves have changed the monitor, and so asked for the ladder.</summary>
    public int Renegotiations { get; private set; }

    /// <summary>The monitor the ladder was last decided for.</summary>
    public IntPtr Monitor => _monitor;

    /// <summary>Records the monitor without asking for anything, and forgets the count.</summary>
    public void Reset(IntPtr monitor)
    {
        _monitor = monitor;
        Renegotiations = 0;
    }

    /// <summary>
    /// Returns true when this move is a change of monitor. Every move within one display returns
    /// false, which is what makes a drag cost nothing until it lands somewhere else.
    /// </summary>
    public bool Move(IntPtr monitor)
    {
        if (monitor == _monitor)
        {
            return false;
        }

        _monitor = monitor;
        Renegotiations++;
        return true;
    }
}
