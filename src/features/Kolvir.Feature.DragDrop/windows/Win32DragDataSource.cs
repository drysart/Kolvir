using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kolvir.Backend.Win32;

namespace Kolvir.Feature.DragDrop;

/// <summary>
/// Hand-built COM <c>IDataObject</c> for an outbound Windows drag with delayed rendering.
/// </summary>
internal sealed unsafe class Win32DragDataSource
{
    private const int VtableOffset = 0;
    private const int RefCountOffset = 1;
    private const int HandleOffset = 2;
    private const int ObjectSize = 3;
    private const int VtableSlots = 12;

    private static readonly object VtableGate = new();
    private static nint* s_vtable;

    private static readonly uint HtmlFormatId = Win32DropNativeMethods.RegisterClipboardFormatW("HTML Format");
    private static readonly uint TextHtmlId = Win32DropNativeMethods.RegisterClipboardFormatW("text/html");
    private static readonly uint RtfId = Win32DropNativeMethods.RegisterClipboardFormatW("Rich Text Format");
    private static readonly uint UriListId = Win32DropNativeMethods.RegisterClipboardFormatW("text/uri-list");
    private static readonly uint UrlWId = Win32DropNativeMethods.RegisterClipboardFormatW("UniformResourceLocatorW");
    private static readonly uint PngId = Win32DropNativeMethods.RegisterClipboardFormatW("PNG");
    private static readonly uint PreferredDropEffectId = Win32DropNativeMethods.RegisterClipboardFormatW("Preferred DropEffect");
    private static readonly uint TokenId = Win32DropNativeMethods.RegisterClipboardFormatW(DragDropSourceRegistry.WindowsTokenFormat);

    private readonly DataObject _data;
    private readonly DragDropEffects _allowedEffects;
    private readonly string _token;
    private readonly List<FormatOffer> _offers = [];
    private readonly Dictionary<ushort, FormatOffer> _byId = [];

    private nint* _object;
    private bool _released;

    private enum FormatKind
    {
        UnicodeText,
        AnsiText,
        CfHtml,
        TextHtml,
        Rtf,
        Png,
        Dib,
        FileDrop,
        UriList,
        UrlW,
        Custom,
        Token,
        PreferredDropEffect,
    }

    private sealed record FormatOffer(ushort Id, string Name, FormatKind Kind, DataFormat? Format = null);

    private Win32DragDataSource(DataObject data, DragDropEffects allowedEffects, string token)
    {
        _data = data;
        _allowedEffects = allowedEffects;
        _token = token;
        BuildOffers();
    }

    internal static Win32DragDataSource Create(
        DataObject data,
        DragDropEffects allowedEffects,
        string token)
    {
        var instance = new Win32DragDataSource(data, allowedEffects, token);
        instance.CreateNative();
        return instance;
    }

    internal IntPtr NativePointer => _object is null ? IntPtr.Zero : (IntPtr)_object;

    internal IReadOnlyList<string> FormatNames => [.. _offers.Select(offer => offer.Name)];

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

    private void CreateNative()
    {
        var handle = GCHandle.Alloc(this, GCHandleType.Normal);
        var comObject = (nint*)NativeMemory.Alloc(ObjectSize, (nuint)sizeof(nint));
        comObject[VtableOffset] = (nint)Vtable();
        comObject[RefCountOffset] = 1;
        comObject[HandleOffset] = GCHandle.ToIntPtr(handle);
        _object = comObject;
    }

    private void BuildOffers()
    {
        void Add(uint id, string name, FormatKind kind, DataFormat? format = null)
        {
            if (id == 0 || id > ushort.MaxValue || _byId.ContainsKey((ushort)id))
            {
                return;
            }

            var offer = new FormatOffer((ushort)id, name, kind, format);
            _offers.Add(offer);
            _byId[offer.Id] = offer;
        }

        if (_data.Contains(DataFormats.Text))
        {
            Add(Win32DropNativeMethods.CfUnicodeText, "CF_UNICODETEXT", FormatKind.UnicodeText);
            Add(Win32DropNativeMethods.CfText, "CF_TEXT", FormatKind.AnsiText);
        }

        if (_data.Contains(DataFormats.Html))
        {
            Add(HtmlFormatId, "HTML Format", FormatKind.CfHtml);
            Add(TextHtmlId, "text/html", FormatKind.TextHtml);
        }

        if (_data.Contains(DataFormats.Rtf))
        {
            Add(RtfId, "Rich Text Format", FormatKind.Rtf);
        }

        if (_data.Contains(DataFormats.ImagePng))
        {
            Add(PngId, "PNG", FormatKind.Png);
            Add(Win32DropNativeMethods.CfDib, "CF_DIB", FormatKind.Dib);
        }

        if (_data.Contains(DataFormats.FileDrop))
        {
            Add(Win32DropNativeMethods.CfHDrop, "CF_HDROP", FormatKind.FileDrop);
        }

        if (_data.Contains(DataFormats.UriList))
        {
            Add(UriListId, "text/uri-list", FormatKind.UriList);
            Add(UrlWId, "UniformResourceLocatorW", FormatKind.UrlW);
        }

        foreach (var format in _data.Formats)
        {
            if (format == DataFormats.Text
                || format == DataFormats.Html
                || format == DataFormats.Rtf
                || format == DataFormats.ImagePng
                || format == DataFormats.FileDrop
                || format == DataFormats.UriList
                || format == DataFormats.FilePromise)
            {
                continue;
            }

            if (_data.GetBytes(format) is not { Length: > 0 })
            {
                continue;
            }

            var id = Win32DropNativeMethods.RegisterClipboardFormatW(format.Name);
            Add(id, format.Name, FormatKind.Custom, format);
        }

        Add(TokenId, DragDropSourceRegistry.WindowsTokenFormat, FormatKind.Token);
        Add(PreferredDropEffectId, "Preferred DropEffect", FormatKind.PreferredDropEffect);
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
                table[3] = (nint)(delegate* unmanaged[MemberFunction]<void*, FORMATETC*, Win32DropNativeMethods.STGMEDIUM*, int>)&GetDataCallback;
                table[4] = (nint)(delegate* unmanaged[MemberFunction]<void*, FORMATETC*, Win32DropNativeMethods.STGMEDIUM*, int>)&GetDataHereCallback;
                table[5] = (nint)(delegate* unmanaged[MemberFunction]<void*, FORMATETC*, int>)&QueryGetDataCallback;
                table[6] = (nint)(delegate* unmanaged[MemberFunction]<void*, FORMATETC*, FORMATETC*, int>)&GetCanonicalFormatEtcCallback;
                table[7] = (nint)(delegate* unmanaged[MemberFunction]<void*, FORMATETC*, Win32DropNativeMethods.STGMEDIUM*, int, int>)&SetDataCallback;
                table[8] = (nint)(delegate* unmanaged[MemberFunction]<void*, uint, void**, int>)&EnumFormatEtcCallback;
                table[9] = (nint)(delegate* unmanaged[MemberFunction]<void*, FORMATETC*, uint, void*, uint*, int>)&DAdviseCallback;
                table[10] = (nint)(delegate* unmanaged[MemberFunction]<void*, uint, int>)&DUnadviseCallback;
                table[11] = (nint)(delegate* unmanaged[MemberFunction]<void*, void**, int>)&EnumDAdviseCallback;
                s_vtable = table;
            }
        }

        return s_vtable;
    }

    private static Win32DragDataSource? FromSelf(void* self) =>
        GCHandle.FromIntPtr(((nint*)self)[HandleOffset]).Target as Win32DragDataSource;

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

        if (*interfaceId != Win32DropInterfaces.DataObjectId && *interfaceId != Win32DropInterfaces.UnknownId)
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
    private static int GetDataCallback(void* self, FORMATETC* format, Win32DropNativeMethods.STGMEDIUM* medium)
    {
        if (medium is null)
        {
            return Win32DropNativeMethods.EPointer;
        }

        *medium = default;
        if (format is null)
        {
            return Win32DropNativeMethods.EPointer;
        }

        try
        {
            var instance = FromSelf(self);
            if (instance is null)
            {
                return Win32DropNativeMethods.EPointer;
            }

            var result = instance.GetData(*format, out var allocated);
            *medium = allocated;
            return result;
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
            return Win32DropNativeMethods.EFail;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetDataHereCallback(
        void* self,
        FORMATETC* format,
        Win32DropNativeMethods.STGMEDIUM* medium) => Win32DropNativeMethods.ENotImpl;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int QueryGetDataCallback(void* self, FORMATETC* format)
    {
        if (format is null)
        {
            return Win32DropNativeMethods.EPointer;
        }

        try
        {
            var instance = FromSelf(self);
            return instance is null
                ? Win32DropNativeMethods.EPointer
                : instance.QueryGetData(*format);
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
            return Win32DropNativeMethods.EFail;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int GetCanonicalFormatEtcCallback(void* self, FORMATETC* formatIn, FORMATETC* formatOut)
    {
        if (formatOut is null)
        {
            return Win32DropNativeMethods.EPointer;
        }

        if (formatIn is not null)
        {
            *formatOut = *formatIn;
            formatOut->ptd = IntPtr.Zero;
        }

        return Win32DropNativeMethods.ENotImpl;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int SetDataCallback(
        void* self,
        FORMATETC* format,
        Win32DropNativeMethods.STGMEDIUM* medium,
        int release) => Win32DropNativeMethods.ENotImpl;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int EnumFormatEtcCallback(void* self, uint direction, void** result)
    {
        if (result is null)
        {
            return Win32DropNativeMethods.EPointer;
        }

        *result = null;
        if (direction != Win32DropNativeMethods.DatadirGet)
        {
            return Win32DropNativeMethods.ENotImpl;
        }

        try
        {
            var instance = FromSelf(self);
            if (instance is null)
            {
                return Win32DropNativeMethods.EPointer;
            }

            var formats = instance._offers
                .Select(offer => new FORMATETC
                {
                    cfFormat = offer.Id,
                    ptd = IntPtr.Zero,
                    dwAspect = Win32DropInterfaces.DvAspectContent,
                    lindex = -1,
                    tymed = Win32DropNativeMethods.TymedHGlobal | Win32DropNativeMethods.TymedIStream,
                })
                .ToArray();
            *result = (void*)Win32FormatEnumerator.Create(formats);
            return Win32DropNativeMethods.SOk;
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
            return Win32DropNativeMethods.EFail;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int DAdviseCallback(
        void* self,
        FORMATETC* format,
        uint advise,
        void* sink,
        uint* connection) => Win32DropNativeMethods.OleEAdviseNotSupported;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int DUnadviseCallback(void* self, uint connection) =>
        Win32DropNativeMethods.OleEAdviseNotSupported;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static int EnumDAdviseCallback(void* self, void** result)
    {
        if (result is not null)
        {
            *result = null;
        }

        return Win32DropNativeMethods.OleEAdviseNotSupported;
    }

    private int QueryGetData(FORMATETC format)
    {
        if (format.dwAspect != Win32DropInterfaces.DvAspectContent)
        {
            return Win32DropNativeMethods.DvEAspect;
        }

        if (format.lindex != -1)
        {
            return Win32DropNativeMethods.DvEFormatEtc;
        }

        if ((format.tymed & (Win32DropNativeMethods.TymedHGlobal | Win32DropNativeMethods.TymedIStream)) == 0)
        {
            return Win32DropNativeMethods.DvETymed;
        }

        return _byId.ContainsKey(format.cfFormat)
            ? Win32DropNativeMethods.SOk
            : Win32DropNativeMethods.DvEFormatEtc;
    }

    private int GetData(FORMATETC format, out Win32DropNativeMethods.STGMEDIUM medium)
    {
        medium = default;
        var check = QueryGetData(format);
        if (check != Win32DropNativeMethods.SOk)
        {
            return check;
        }

        if (!_byId.TryGetValue(format.cfFormat, out var offer))
        {
            return Win32DropNativeMethods.DvEFormatEtc;
        }

        byte[]? bytes;
        try
        {
            bytes = Render(offer);
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
            bytes = null;
        }

        if (bytes is null || bytes.Length == 0)
        {
            return Win32DropNativeMethods.DvEFormatEtc;
        }

        var preferred = format.tymed & Win32DropNativeMethods.TymedHGlobal;
        if (preferred != 0 && TryAllocateHGlobal(bytes, out medium))
        {
            return Win32DropNativeMethods.SOk;
        }

        if ((format.tymed & Win32DropNativeMethods.TymedIStream) != 0 && TryAllocateStream(bytes, out medium))
        {
            return Win32DropNativeMethods.SOk;
        }

        return Win32DropNativeMethods.EFail;
    }

    private byte[]? Render(FormatOffer offer) => offer.Kind switch
    {
        FormatKind.UnicodeText => _data.GetText() is { } text
            ? DragSourceEncoders.EncodeUtf16Z(text)
            : null,
        FormatKind.AnsiText => _data.GetText() is { } text
            ? [.. Encoding.Latin1.GetBytes(text + "\0")]
            : null,
        FormatKind.CfHtml => _data.GetHtml() is { } html
            ? DragSourceEncoders.EncodeCfHtml(html)
            : null,
        FormatKind.TextHtml => _data.GetHtml() is { } html
            ? DragSourceEncoders.EncodeUtf8Z(html)
            : null,
        FormatKind.Rtf => _data.GetRtf() is { } rtf
            ? DragSourceEncoders.EncodeUtf8Z(rtf)
            : null,
        FormatKind.Png => _data.GetImagePng(),
        FormatKind.Dib => _data.GetImagePng() is { } png
            ? Win32Clipboard.ConvertPngToDib(png)
            : null,
        FormatKind.FileDrop => _data.GetFiles() is { Length: > 0 } files
            ? DragSourceEncoders.EncodeDropFiles(files)
            : null,
        FormatKind.UriList => _data.GetUris() is { Length: > 0 } uris
            ? DragSourceEncoders.EncodeUriList(uris)
            : null,
        FormatKind.UrlW => _data.GetUris() is { Length: 1 } uris
            ? DragSourceEncoders.EncodeUtf16Z(uris[0])
            : null,
        FormatKind.Custom when offer.Format is { } format => _data.GetBytes(format),
        FormatKind.Token => DragSourceEncoders.EncodeUtf8Z(_token),
        FormatKind.PreferredDropEffect => BitConverter.GetBytes(
            DragSourceEncoders.PreferredDropEffect(_allowedEffects)),
        _ => null,
    };

    private static bool TryAllocateHGlobal(byte[] bytes, out Win32DropNativeMethods.STGMEDIUM medium)
    {
        medium = default;
        var handle = Win32DropNativeMethods.GlobalAlloc(
            Win32DropNativeMethods.GmemMoveable | Win32DropNativeMethods.GmemZeroInit,
            (nuint)bytes.Length);
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        var pointer = Win32DropNativeMethods.GlobalLock(handle);
        if (pointer == IntPtr.Zero)
        {
            Win32DropNativeMethods.GlobalFree(handle);
            return false;
        }

        try
        {
            Marshal.Copy(bytes, 0, pointer, bytes.Length);
        }
        finally
        {
            Win32DropNativeMethods.GlobalUnlock(handle);
        }

        medium = new Win32DropNativeMethods.STGMEDIUM
        {
            Tymed = Win32DropNativeMethods.TymedHGlobal,
            Handle = handle,
        };
        return true;
    }

    private static bool TryAllocateStream(byte[] bytes, out Win32DropNativeMethods.STGMEDIUM medium)
    {
        medium = default;
        var hr = Win32DropNativeMethods.CreateStreamOnHGlobal(IntPtr.Zero, true, out var stream);
        if (hr < 0 || stream == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var vtable = *(nint**)stream;
            var write = (delegate* unmanaged[MemberFunction]<void*, byte*, uint, uint*, int>)vtable[4];
            uint written;
            int writeHr;
            fixed (byte* pointer = bytes)
            {
                writeHr = write((void*)stream, pointer, (uint)bytes.Length, &written);
            }

            if (writeHr < 0 || written != bytes.Length)
            {
                ReleaseStream(stream);
                return false;
            }

            // The stream is returned at its beginning so every consumer sees the payload.
            var seek = (delegate* unmanaged[MemberFunction]<void*, long, int, ulong*, int>)vtable[5];
            ulong position;
            if (seek((void*)stream, 0, 0, &position) < 0)
            {
                ReleaseStream(stream);
                return false;
            }

            medium = new Win32DropNativeMethods.STGMEDIUM
            {
                Tymed = Win32DropNativeMethods.TymedIStream,
                Handle = stream,
            };
            return true;
        }
        catch (Exception)
        {
            ReleaseStream(stream);
            return false;
        }
    }

    private static void ReleaseStream(IntPtr stream)
    {
        if (stream == IntPtr.Zero)
        {
            return;
        }

        var vtable = *(nint**)stream;
        var release = (delegate* unmanaged[MemberFunction]<void*, uint>)vtable[2];
        release((void*)stream);
    }
}
