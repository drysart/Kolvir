using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Kolvir.Backend.Win32;

namespace Kolvir.Feature.DragDrop;

/// <summary>
/// The OLE drop target of one Win32 window: the COM object the shell calls into while something is
/// dragged over the window, translated into the control tree's drag and drop events.
/// </summary>
/// <remarks>
/// <para>
/// The shell owns the drag, not this process, so there is no message loop involvement: everything
/// arrives as COM calls on the UI thread, in the window's single-threaded apartment. That is why
/// every entry point has to swallow its own exceptions rather than let them unwind into native
/// frames.
/// </para>
/// <para>
/// The COM object is laid out by hand instead of being handed to <c>ComWrappers</c>: a small block
/// of unmanaged memory holding the vtable pointer, the reference count and a handle back to this
/// instance, fronted by a vtable of <see cref="UnmanagedCallersOnlyAttribute"/> entry points. Those
/// entry points are real native code addresses, which is what Control Flow Guard demands of an
/// indirect call made by the shell, and building the vtable directly keeps the whole thing working
/// under NativeAOT.
/// </para>
/// </remarks>
internal sealed unsafe class Win32DropTarget : IDropTarget
{
    private const int VtableOffset = 0;
    private const int RefCountOffset = 1;
    private const int HandleOffset = 2;
    private const int ObjectSize = 3;
    private const int VtableSlots = 7;

    private static readonly object VtableGate = new();

    private static nint* s_vtable;

    private readonly Win32WindowBackend _window;
    private readonly DragDropRouter _router;

    private nint* _object;
    private DataObject? _data;
    private bool _ownsData;
    private DragDropEffects _allowedEffects;

    // The borrowed pointer DragEnter was handed, kept only so DragOver - which receives no data
    // object at all - can sample the same object's reference count. Nothing is ever released
    // through it: the shell owns the reference for the whole drag.
    private IntPtr _dataObject;

    /// <summary>Creates the drop target of a window.</summary>
    /// <param name="window">The window the target belongs to.</param>
    /// <param name="router">The router that turns what the shell reports into control events.</param>
    public Win32DropTarget(Win32WindowBackend window, DragDropRouter router)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(router);
        _window = window;
        _router = router;
    }

    /// <summary>Registers the target with the window, so the shell starts sending it drags.</summary>
    /// <param name="hwnd">The native handle of the window.</param>
    /// <returns><see langword="true"/> when the window now accepts drops.</returns>
    public bool Register(IntPtr hwnd)
    {
        if (_object is not null)
        {
            return true;
        }

        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        // Registration fails with CO_E_NOTINITIALIZED unless OLE has put this thread into an
        // apartment. WinForms only does that for its own clipboard and drag support, so a window
        // created by this backend has to ask for it. The call is idempotent per thread and reports
        // S_FALSE once the apartment exists.
        Win32DropNativeMethods.OleInitialize(IntPtr.Zero);

        var instance = GCHandle.Alloc(this, GCHandleType.Normal);
        var comObject = (nint*)NativeMemory.Alloc(ObjectSize, (nuint)sizeof(nint));
        comObject[VtableOffset] = (nint)Vtable();
        comObject[RefCountOffset] = 1;
        comObject[HandleOffset] = GCHandle.ToIntPtr(instance);
        _object = comObject;

        var registerHr = Win32DropNativeMethods.RegisterDragDrop(hwnd, (IntPtr)comObject);
        if (registerHr == Win32DropNativeMethods.SOk)
        {
            return true;
        }

        // Registration fails when the thread is not in a single-threaded apartment, or when the
        // window already has a target. Either way the window simply never sees a drop, which is a
        // degraded but working application.
        ReleaseObject();
        return false;
    }

    /// <summary>Unregisters the target, which must happen before the window is destroyed.</summary>
    /// <param name="hwnd">The native handle of the window.</param>
    public void Revoke(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero)
        {
            Win32DropNativeMethods.RevokeDragDrop(hwnd);
        }

        ReleaseObject();
        ReleaseData();
        _dataObject = IntPtr.Zero;
        _allowedEffects = DragDropEffects.None;
    }

    /// <summary>Drops the reference this object holds on its own COM object.</summary>
    private void ReleaseObject()
    {
        if (_object is null)
        {
            return;
        }

        var comObject = _object;
        _object = null;
        ReleaseCore(comObject);
    }

    /// <inheritdoc />
    public int DragEnter(IntPtr dataObject, uint keyState, Win32DropNativeMethods.POINT point, ref uint effect)
    {
        try
        {
            ReleaseData();
            _dataObject = dataObject;
            _allowedEffects = (DragDropEffects)effect;
            _data = CreateDataObject(dataObject, out _ownsData);

            // Sampled after the source is wrapped, so the count reflects the one owned reference
            // this target keeps for the drag; reading a representation later leaves the count alone.
            Win32DropReferenceTrace.Record(Win32DropReferenceTrace.EnterEvent, dataObject);

            effect = _data is null
                ? Win32DropNativeMethods.DropEffectNone
                : (uint)_router.DragEnter(
                    _window.ScreenToLogical(point.X, point.Y),
                    _data,
                    _allowedEffects,
                    ModifiersOf(keyState));
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
            ReleaseData();
            effect = Win32DropNativeMethods.DropEffectNone;
        }

        return Win32DropNativeMethods.SOk;
    }

    /// <inheritdoc />
    public int DragOver(uint keyState, Win32DropNativeMethods.POINT point, ref uint effect)
    {
        try
        {
            Win32DropReferenceTrace.Record(Win32DropReferenceTrace.OverEvent, _dataObject);

            if (_data is null)
            {
                effect = Win32DropNativeMethods.DropEffectNone;
            }
            else
            {
                // OLE seeds pdwEffect on DragOver with the effect the target last returned, not
                // with what the source allows. The source's mask is kept from DragEnter so a
                // modifier that asks for another allowed action is not clamped to the old answer.
                effect = (uint)_router.DragOver(
                    _window.ScreenToLogical(point.X, point.Y),
                    _data,
                    _allowedEffects,
                    ModifiersOf(keyState));
            }
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
            effect = Win32DropNativeMethods.DropEffectNone;
        }

        return Win32DropNativeMethods.SOk;
    }

    /// <inheritdoc />
    public int DragLeave()
    {
        try
        {
            _router.DragLeave();
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
        }

        ReleaseData();
        _dataObject = IntPtr.Zero;
        _allowedEffects = DragDropEffects.None;
        return Win32DropNativeMethods.SOk;
    }

    /// <inheritdoc />
    public int Drop(IntPtr dataObject, uint keyState, Win32DropNativeMethods.POINT point, ref uint effect)
    {
        DataObject? dropData = null;
        var dropOwned = false;
        try
        {
            // The data object handed to Drop is the authority: a source is allowed to have replaced
            // it since DragEnter. It is wrapped lazily, like the one from DragEnter.
            dropData = dataObject != IntPtr.Zero ? CreateDataObject(dataObject, out dropOwned) : null;
            var data = dropData ?? _data;

            // The second conversion of this pointer, sampled so the page can tell it apart from the
            // one at DragEnter. It is where the defect used to show first: the cached marshaller
            // released the borrowed reference on this path instead of at finalization.
            Win32DropReferenceTrace.Record(Win32DropReferenceTrace.DropEvent, dataObject);

            var allowed = _allowedEffects != DragDropEffects.None
                ? _allowedEffects
                : (DragDropEffects)effect;

            effect = data is null
                ? Win32DropNativeMethods.DropEffectNone
                : (uint)_router.DragDrop(
                    _window.ScreenToLogical(point.X, point.Y),
                    data,
                    allowed,
                    ModifiersOf(keyState));
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
            effect = Win32DropNativeMethods.DropEffectNone;
        }
        finally
        {
            if (dropOwned && dropData is not null && !ReferenceEquals(dropData, _data))
            {
                // Only a native wrapper is ours to release; a live in-process payload is owned by
                // its drag session and must stay usable by the application.
                dropData.Release();
            }

            ReleaseData();
            _dataObject = IntPtr.Zero;
            _allowedEffects = DragDropEffects.None;
        }

        return Win32DropNativeMethods.SOk;
    }

    /// <summary>Returns the vtable shared by every drop target in the process, building it once.</summary>
    /// <remarks>
    /// The slot order is <c>IUnknown</c> followed by the four <c>IDropTarget</c> methods, which is
    /// the order the shell dispatches by. The table lives in unmanaged memory for the lifetime of
    /// the process, so the entries never move.
    /// </remarks>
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
                table[3] = (nint)(delegate* unmanaged[MemberFunction]<void*, nint, uint, Win32DropNativeMethods.POINT, uint*, int>)&DragEnterCallback;
                table[4] = (nint)(delegate* unmanaged[MemberFunction]<void*, uint, Win32DropNativeMethods.POINT, uint*, int>)&DragOverCallback;
                table[5] = (nint)(delegate* unmanaged[MemberFunction]<void*, int>)&DragLeaveCallback;
                table[6] = (nint)(delegate* unmanaged[MemberFunction]<void*, nint, uint, Win32DropNativeMethods.POINT, uint*, int>)&DropCallback;
                s_vtable = table;
            }
        }

        return s_vtable;
    }

    /// <summary>Recovers the managed target a COM call was made on.</summary>
    private static Win32DropTarget? FromSelf(void* self) =>
        GCHandle.FromIntPtr(((nint*)self)[HandleOffset]).Target as Win32DropTarget;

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

        if (*interfaceId != Win32DropInterfaces.DropTargetId && *interfaceId != Win32DropInterfaces.UnknownId)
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
    private static int DragEnterCallback(
        void* self,
        nint dataObject,
        uint keyState,
        Win32DropNativeMethods.POINT point,
        uint* effect)
    {
        var target = FromSelf(self);
        if (target is null)
        {
            return Win32DropNativeMethods.EPointer;
        }

        var requested = effect is null ? 0u : *effect;
        var result = target.DragEnter(dataObject, keyState, point, ref requested);

        if (effect is not null)
        {
            *effect = requested;
        }

        return result;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int DragOverCallback(
        void* self,
        uint keyState,
        Win32DropNativeMethods.POINT point,
        uint* effect)
    {
        var target = FromSelf(self);
        if (target is null)
        {
            return Win32DropNativeMethods.EPointer;
        }

        var requested = effect is null ? 0u : *effect;
        var result = target.DragOver(keyState, point, ref requested);

        if (effect is not null)
        {
            *effect = requested;
        }

        return result;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int DragLeaveCallback(void* self)
    {
        var target = FromSelf(self);
        return target is null ? Win32DropNativeMethods.EPointer : target.DragLeave();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int DropCallback(
        void* self,
        nint dataObject,
        uint keyState,
        Win32DropNativeMethods.POINT point,
        uint* effect)
    {
        var target = FromSelf(self);
        if (target is null)
        {
            return Win32DropNativeMethods.EPointer;
        }

        var requested = effect is null ? 0u : *effect;
        var result = target.Drop(dataObject, keyState, point, ref requested);

        if (effect is not null)
        {
            *effect = requested;
        }

        return result;
    }

    /// <summary>Maps the <c>MK_*</c> bits of a drag notification onto the library's modifiers.</summary>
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

    /// <summary>Wraps a borrowed <c>IDataObject</c> in a lazy data object, or resolves a live token.</summary>
    /// <remarks>
    /// The source takes one reference of its own and releases exactly that when the drag ends, so
    /// the shell's borrowed reference is never touched. A local token resolves to the drag
    /// session's live object instead, which must not be released by the target.
    /// </remarks>
    private static DataObject? CreateDataObject(IntPtr dataObject, out bool owned)
    {
        var live = Win32DragData.TryResolveLive(dataObject);
        if (live is not null)
        {
            owned = false;
            return live;
        }

        var source = Win32DragData.TryCreate(dataObject);
        owned = source is not null;
        return source is null ? null : DataObject.FromSource(source);
    }

    /// <summary>Releases the drag's data object and its platform source, if any.</summary>
    private void ReleaseData()
    {
        var data = _data;
        var owned = _ownsData;
        _data = null;
        _ownsData = false;
        if (owned)
        {
            data?.Release();
        }
    }
}
