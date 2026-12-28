namespace Kolvir.Backend.Win32;

/// <summary>
/// Runs a Win32 message dispatch and gives feature code a single place to be serviced immediately
/// after the dispatch returns, before the loop fetches the next message.
/// </summary>
/// <remarks>
/// A pending outbound drag is tagged with the dispatch scope active when it was requested. An
/// unrelated nested loop dispatches messages with its own scope, so it cannot steal the request;
/// the loop that dispatched the initiating message services it as soon as that dispatch unwinds.
/// </remarks>
internal static class Win32DragDispatch
{
    [ThreadStatic]
    private static int s_currentScope;

    [ThreadStatic]
    private static int s_nextScope;

    [ThreadStatic]
    private static uint s_currentMessage;

    [ThreadStatic]
    private static Pending? s_pending;

    internal static bool InDispatch => s_currentScope != 0;

    internal static uint CurrentMessage => s_currentMessage;

    /// <summary>True for the pointer messages a drag may be started from.</summary>
    internal static bool IsPointerMessage(uint message) => message is
        NativeMethods.WmMouseMove
        or NativeMethods.WmLButtonDown
        or NativeMethods.WmLButtonDblClk
        or NativeMethods.WmRButtonDown
        or NativeMethods.WmRButtonDblClk
        or NativeMethods.WmMButtonDown
        or NativeMethods.WmMButtonDblClk;

    /// <summary>Queues <paramref name="start"/> for the dispatch boundary that is currently running.</summary>
    internal static bool TryQueue(Action start)
    {
        if (start is null || s_currentScope == 0 || s_pending is not null)
        {
            return false;
        }

        s_pending = new Pending(s_currentScope, start);
        return true;
    }

    /// <summary>
    /// Translates and dispatches one message, then services a request created by that dispatch.
    /// </summary>
    internal static void Dispatch(ref NativeMethods.MSG message)
    {
        var scope = ++s_nextScope;
        var previousScope = s_currentScope;
        var previousMessage = s_currentMessage;
        s_currentScope = scope;
        s_currentMessage = message.message;

        try
        {
            NativeMethods.TranslateMessage(ref message);
            NativeMethods.DispatchMessageW(ref message);
        }
        finally
        {
            s_currentScope = previousScope;
            s_currentMessage = previousMessage;
            Service(scope);
        }
    }

    private static void Service(int scope)
    {
        var pending = s_pending;
        if (pending is null || pending.Scope != scope)
        {
            return;
        }

        // Clear before invoking: the start may run OLE's nested loop, which dispatches more
        // messages and must not see this request again.
        s_pending = null;

        try
        {
            pending.Start();
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
        }
    }

    /// <summary>Clears any pending request; used by tests.</summary>
    internal static void ResetForTests()
    {
        s_pending = null;
        s_currentScope = 0;
        s_currentMessage = 0;
    }

    private sealed record Pending(int Scope, Action Start);
}
