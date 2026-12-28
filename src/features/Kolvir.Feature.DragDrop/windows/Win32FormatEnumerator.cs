using System.Runtime.InteropServices;

namespace Kolvir.Feature.DragDrop;

/// <summary>
/// Hand-built <c>IEnumFORMATETC</c> returned by an outbound data object's <c>EnumFormatEtc</c>.
/// </summary>
internal sealed unsafe class Win32FormatEnumerator
{
    private const int VtableOffset = 0;
    private const int RefCountOffset = 1;
    private const int HandleOffset = 2;
    private const int ObjectSize = 3;
    private const int VtableSlots = 7;

    private static readonly object VtableGate = new();
    private static nint* s_vtable;

    private readonly FORMATETC[] _formats;
    private int _index;
    private nint* _object;

    private Win32FormatEnumerator(FORMATETC[] formats, int index)
    {
        _formats = formats;
        _index = index;
    }

    internal static IntPtr Create(FORMATETC[] formats, int index = 0)
    {
        var instance = new Win32FormatEnumerator(formats, index);
        var handle = GCHandle.Alloc(instance, GCHandleType.Normal);
        var comObject = (nint*)NativeMemory.Alloc(ObjectSize, (nuint)sizeof(nint));
        comObject[VtableOffset] = (nint)Vtable();
        comObject[RefCountOffset] = 1;
        comObject[HandleOffset] = GCHandle.ToIntPtr(handle);
        instance._object = comObject;
        return (IntPtr)comObject;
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
                table[3] = (nint)(delegate* unmanaged[MemberFunction]<void*, uint, FORMATETC*, uint*, int>)&Next;
                table[4] = (nint)(delegate* unmanaged[MemberFunction]<void*, uint, int>)&Skip;
                table[5] = (nint)(delegate* unmanaged[MemberFunction]<void*, int>)&Reset;
                table[6] = (nint)(delegate* unmanaged[MemberFunction]<void*, void**, int>)&Clone;
                s_vtable = table;
            }
        }

        return s_vtable;
    }

    private static Win32FormatEnumerator? FromSelf(void* self) =>
        GCHandle.FromIntPtr(((nint*)self)[HandleOffset]).Target as Win32FormatEnumerator;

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
            instance?._object = null;
            GCHandle.FromIntPtr(comObject[HandleOffset]).Free();
            NativeMemory.Free(comObject);
        }

        return count;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvMemberFunction)])]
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

        if (*interfaceId != Win32DropInterfaces.EnumFormatEtcId && *interfaceId != Win32DropInterfaces.UnknownId)
        {
            return Win32DropNativeMethods.ENoInterface;
        }

        *result = self;
        AddRefCore(self);
        return Win32DropNativeMethods.SOk;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvMemberFunction)])]
    private static uint AddRef(void* self) => AddRefCore(self);

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvMemberFunction)])]
    private static uint Release(void* self) => ReleaseCore(self);

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvMemberFunction)])]
    private static int Next(void* self, uint count, FORMATETC* formats, uint* fetched)
    {
        var instance = FromSelf(self);
        if (formats is null || (count > 1 && fetched is null))
        {
            return Win32DropNativeMethods.EInvalidArgument;
        }

        var copied = 0u;
        if (instance is not null)
        {
            while (copied < count && instance._index < instance._formats.Length)
            {
                formats[(int)copied] = instance._formats[instance._index++];
                copied++;
            }
        }

        if (fetched is not null)
        {
            *fetched = copied;
        }

        return copied == count ? Win32DropNativeMethods.SOk : 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvMemberFunction)])]
    private static int Skip(void* self, uint count)
    {
        var instance = FromSelf(self);
        if (instance is null)
        {
            return 1;
        }

        var next = Math.Min(instance._formats.Length, instance._index + (int)Math.Min(count, int.MaxValue));
        var skipped = next - instance._index;
        instance._index = next;
        return skipped == count ? Win32DropNativeMethods.SOk : 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvMemberFunction)])]
    private static int Reset(void* self)
    {
        var instance = FromSelf(self);
        if (instance is not null)
        {
            instance._index = 0;
        }

        return Win32DropNativeMethods.SOk;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvMemberFunction)])]
    private static int Clone(void* self, void** clone)
    {
        if (clone is null)
        {
            return Win32DropNativeMethods.EPointer;
        }

        *clone = null;
        var instance = FromSelf(self);
        if (instance is null)
        {
            return Win32DropNativeMethods.EPointer;
        }

        *clone = (void*)Create(instance._formats, instance._index);
        return Win32DropNativeMethods.SOk;
    }
}
