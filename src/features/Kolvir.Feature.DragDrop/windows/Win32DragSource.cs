using System.Runtime.InteropServices;
using Kolvir.Backend.Win32;

namespace Kolvir.Feature.DragDrop;

/// <summary>Chooses the Win32 outbound platform adapter for feature common code.</summary>
internal static class PlatformDragDropSource
{
    internal static IDragDropSourcePlatform Instance { get; } = new Win32DragSourcePlatform();
}

internal sealed class Win32DragSourcePlatform : IDragDropSourcePlatform
{
    public bool TrySchedule(DragDropSourceSession session)
    {
        if (session.Window.Backend is not Win32WindowBackend backend)
        {
            return false;
        }

        // The call must happen while a native pointer message is being dispatched, and a press
        // must still be in flight. The actual start is deferred to the dispatch boundary.
        if (!Win32DragDispatch.InDispatch
            || !Win32DragDispatch.IsPointerMessage(Win32DragDispatch.CurrentMessage)
            || !backend.HasActivePress)
        {
            return false;
        }

        return Win32DragDispatch.TryQueue(() => Win32DragSource.Start(session, backend));
    }
}

/// <summary>Runs the OLE drag loop for one Win32 source session.</summary>
internal static class Win32DragSource
{
    internal static void Start(DragDropSourceSession session, Win32WindowBackend backend)
    {
        if (session.IsCompleted)
        {
            return;
        }

        if (session.Window.IsClosed
            || !ReferenceEquals(session.Control.Window, session.Window)
            || backend.IsNativeWindowGone)
        {
            session.CancelPending();
            return;
        }

        if (!session.TryBeginNativeStart())
        {
            return;
        }

        if (!backend.TryPrepareNativeDragStart())
        {
            session.Complete(DragDropEffects.None, canceled: true);
            return;
        }

        if (session.IsCompleted)
        {
            return;
        }

        Win32DragDataSource? dataSource = null;
        Win32DragDropSource? dropSource = null;
        try
        {
            Win32DropNativeMethods.OleInitialize(IntPtr.Zero);

            dataSource = Win32DragDataSource.Create(
                session.Data,
                session.AllowedEffects,
                session.Token);
            dropSource = Win32DragDropSource.Create(session);

            var hr = Win32DropNativeMethods.DoDragDrop(
                dataSource.NativePointer,
                dropSource.NativePointer,
                (uint)session.AllowedEffects,
                out var effect);

            if (hr < 0)
            {
                var error = Marshal.GetExceptionForHR(hr)
                    ?? new COMException("OLE DoDragDrop failed.", hr);
                session.Complete(DragDropEffects.None, canceled: true, error);
            }
            else
            {
                var finalEffect = (DragDropEffects)(effect & (uint)session.AllowedEffects);
                session.Complete(finalEffect, canceled: finalEffect == DragDropEffects.None);
            }
        }
        catch (Exception ex)
        {
            session.Complete(DragDropEffects.None, canceled: true, ex);
            Application.HandleNativeBoundary(ex);
        }
        finally
        {
            dropSource?.ReleaseObject();
            dataSource?.ReleaseObject();
        }
    }
}
