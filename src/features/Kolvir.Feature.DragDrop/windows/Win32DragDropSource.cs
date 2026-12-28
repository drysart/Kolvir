using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kolvir.Feature.DragDrop;

/// <summary>
/// Hand-built COM <c>IDropSource</c> that bridges OLE's drag feedback and continue queries to
/// <see cref="DragDropSourceSession"/>.
/// </summary>
internal sealed unsafe class Win32DragDropSource
{
    private const int VtableOffset = 0;
    private const int RefCountOffset = 1;
    private const int HandleOffset = 2;
    private const int ObjectSize = 3;
    private const int VtableSlots = 5;

    private static readonly object VtableGate = new();
    private static nint* s_vtable;

    private readonly DragDropSourceSession _session;
    private nint* _object;
    private bool _released;

    private Win32DragDropSource(DragDropSourceSession session) => _session = session;

    internal static Win32DragDropSource Create(DragDropSourceSession session)
    {
        var instance = new Win32DragDropSource(session);
        var handle = GCHandle.Alloc(instance, GCHandleType.Normal);
        var comObject = (nint*)NativeMemory.Alloc(ObjectSize, (nuint)sizeof(nint));
        comObject[VtableOffset] = (nint)Vtable();
        comObject[RefCountOffset] = 1;
        comObject[HandleOffset] = GCHandle.ToIntPtr(handle);
        instance._object = comObject;
        return instance;
    }

    internal IntPtr NativePointer => _object is null ? IntPtr.Zero : (IntPtr)_object;

    internal void ReleaseObject()
    {
        if (_released)
        {
            return;
        }

        _released = true;
        var comObject = _object;
        _object = null;
        if (comObject is not null)
        {
            ReleaseCore(comObject);
        }
    }

    private static nint* Vtable()
    {
        if (s_vtable is not null)
        {
            return s_vtable;
        }

        lock (VtableGate)
        {
            if (s_vtable is null)
            {
                var table = (nint*)NativeMemory.Alloc(VtableSlots, (nuint)sizeof(nint));
                table[0] = (nint)(delegate* unmanaged[MemberFunction]<void*, Guid*, void**, int>)&QueryInterface;
                table[1] = (nint)(delegate* unmanaged[MemberFunction]<void*, uint>)&AddRef;
                table[2] = (nint)(delegate* unmanaged[MemberFunction]<void*, uint>)&Release;
                table[3] = (nint)(delegate* unmanaged[MemberFunction]<void*, int, uint, int>)&QueryContinueDragCallback;
                table[4] = (nint)(delegate* unmanaged[MemberFunction]<void*, uint, int>)&GiveFeedbackCallback;
                s_vtable = table;
            }
        }

        return s_vtable;
    }

    private static Win32DragDropSource? FromSelf(void* self) =>
        GCHandle.FromIntPtr(((nint*)self)[HandleOffset]).Target as Win32DragDropSource;

    private static uint AddRefCore(void* self)
    {
        var comObject = (nint*)self;
        comObject[RefCountOffset]++;
        return (uint)comObject[RefCountOffset];
    }

    private static uint ReleaseCore(void* self)
    {
        var comObject = (nint*)self;
        comObject[RefCountOffset]--;
        var count = (uint)comObject[RefCountOffset];
        if (count == 0)
        {
            var instance = FromSelf(self);
            if (instance is not null)
            {
                instance._object = null;
            }

            GCHandle.FromIntPtr(comObject[HandleOffset]).Free();
            NativeMemory.Free(comObject);
        }

        return count;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int QueryInterface(void* self, Guid* interfaceId, void** result)
    {
        if (result is null)
        {
            return Win32DropNativeMethods.EPointer;
        }

        *result = null;
        if (interfaceId is null)
        {
            return Win32DropNativeMethods.EInvalidArgument;
        }

        if (*interfaceId != Win32DropInterfaces.DropSourceId && *interfaceId != Win32DropInterfaces.UnknownId)
        {
            return Win32DropNativeMethods.ENoInterface;
        }

        *result = self;
        AddRefCore(self);
        return Win32DropNativeMethods.SOk;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static uint AddRef(void* self) => AddRefCore(self);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static uint Release(void* self) => ReleaseCore(self);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int QueryContinueDragCallback(void* self, int escapePressed, uint keyState)
    {
        try
        {
            var instance = FromSelf(self);
            if (instance is null)
            {
                return Win32DropNativeMethods.SCancel;
            }

            var modifiers = ModifiersOf(keyState);
            var escape = escapePressed != 0;
            var action = instance._session.QueryContinueDrag(
                escape,
                modifiers,
                instance._session.AllowedEffects & EffectFromKeyState(keyState));

            if (action == DragDropAction.Cancel)
            {
                return Win32DropNativeMethods.SCancel;
            }

            if (action == DragDropAction.Drop)
            {
                return Win32DropNativeMethods.SDrop;
            }

            if (escape)
            {
                return Win32DropNativeMethods.SCancel;
            }

            var buttons = keyState
                & (Win32DropNativeMethods.MkLButton | Win32DropNativeMethods.MkRButton | Win32DropNativeMethods.MkMButton);
            return buttons == 0
                ? Win32DropNativeMethods.SDrop
                : Win32DropNativeMethods.SOk;
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
            return Win32DropNativeMethods.SOk;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GiveFeedbackCallback(void* self, uint effect)
    {
        try
        {
            var instance = FromSelf(self);
            if (instance is null)
            {
                return Win32DropNativeMethods.SUseDefaultCursors;
            }

            instance._session.GiveFeedback((DragDropEffects)effect, null, Modifiers.None);
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
        }

        // The OLE default cursor set reflects the effect; a custom cursor is not implemented yet.
        return Win32DropNativeMethods.SUseDefaultCursors;
    }

    private static Modifiers ModifiersOf(uint keyState)
    {
        var modifiers = Modifiers.None;
        if ((keyState & Win32DropNativeMethods.MkShift) != 0)
        {
            modifiers |= Modifiers.Shift;
        }

        if ((keyState & Win32DropNativeMethods.MkControl) != 0)
        {
            modifiers |= Modifiers.Control;
        }

        if ((keyState & Win32DropNativeMethods.MkAlt) != 0)
        {
            modifiers |= Modifiers.Alt;
        }

        return modifiers;
    }

    private static DragDropEffects EffectFromKeyState(uint keyState) =>
        (DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
}
