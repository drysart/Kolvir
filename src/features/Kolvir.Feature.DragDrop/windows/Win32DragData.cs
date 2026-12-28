using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text;
using Kolvir.Backend.Win32;

namespace Kolvir.Feature.DragDrop;

/// <summary>
/// The lazy, COM-backed source behind a Win32 drag's <see cref="DataObject"/>.
/// </summary>
/// <remarks>
/// <para>
/// The shell hands the drop target a borrowed <c>IDataObject</c> pointer and owns that reference
/// for the whole drag. This type takes one reference of its own - so the object stays alive while
/// handlers read it on demand - and releases exactly that reference when the drag ends. Every
/// <c>GetData</c> call takes and releases its own <c>STGMEDIUM</c>, leaving the shell's reference
/// count untouched.
/// </para>
/// <para>
/// The formats offered by the source are captured once at drag enter so <see cref="Formats"/> and
/// <see cref="DataObject.Contains"/> answer without calling <c>GetData</c>. The actual bytes are read
/// only when a handler asks for a representation, then cached by the owning <see cref="DataObject"/>.
/// </para>
/// </remarks>
internal sealed unsafe class Win32DragData : IDataObjectSource
{
    private static readonly uint HtmlFormatId = Win32DropNativeMethods.RegisterClipboardFormatW("HTML Format");
    private static readonly uint TextHtmlId = Win32DropNativeMethods.RegisterClipboardFormatW("text/html");
    private static readonly uint UriListId = Win32DropNativeMethods.RegisterClipboardFormatW("text/uri-list");
    private static readonly uint UrlWId = Win32DropNativeMethods.RegisterClipboardFormatW("UniformResourceLocatorW");
    private static readonly uint RtfId = Win32DropNativeMethods.RegisterClipboardFormatW("Rich Text Format");
    private static readonly uint TextRtfId = Win32DropNativeMethods.RegisterClipboardFormatW("text/rtf");
    private static readonly uint ApplicationRtfId = Win32DropNativeMethods.RegisterClipboardFormatW("application/rtf");
    private static readonly uint PngId = Win32DropNativeMethods.RegisterClipboardFormatW("PNG");
    private static readonly uint JfifId = Win32DropNativeMethods.RegisterClipboardFormatW("JFIF");
    private static readonly uint FileDescriptorWId = Win32DropNativeMethods.RegisterClipboardFormatW("FileGroupDescriptorW");
    private static readonly uint FileDescriptorId = Win32DropNativeMethods.RegisterClipboardFormatW("FileGroupDescriptor");
    private static readonly uint FileContentsId = Win32DropNativeMethods.RegisterClipboardFormatW("FileContents");
    private static readonly uint TokenId = Win32DropNativeMethods.RegisterClipboardFormatW(DragDropSourceRegistry.WindowsTokenFormat);

    private static readonly (uint Id, string Name)[] KnownRegisteredFormats =
    [
        (HtmlFormatId, "HTML Format"),
        (TextHtmlId, "text/html"),
        (UriListId, "text/uri-list"),
        (UrlWId, "UniformResourceLocatorW"),
        (RtfId, "Rich Text Format"),
        (TextRtfId, "text/rtf"),
        (ApplicationRtfId, "application/rtf"),
        (PngId, "PNG"),
        (JfifId, "JFIF"),
        (FileDescriptorWId, "FileGroupDescriptorW"),
        (FileDescriptorId, "FileGroupDescriptor"),
        (FileContentsId, "FileContents"),
        (TokenId, DragDropSourceRegistry.WindowsTokenFormat),
    ];

    private static readonly HashSet<string> MappedNativeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CF_UNICODETEXT",
        "CF_TEXT",
        "CF_HDROP",
        "CF_DIB",
        "CF_DIBV5",
        "HTML Format",
        "text/html",
        "text/uri-list",
        "UniformResourceLocatorW",
        "Rich Text Format",
        "text/rtf",
        "application/rtf",
        "PNG",
        "JFIF",
        "FileGroupDescriptorW",
        "FileGroupDescriptor",
        "FileContents",
        DragDropSourceRegistry.WindowsTokenFormat,
    };

    private readonly IComDataObject _com;
    private readonly Dictionary<string, uint> _nativeIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<DataFormat, string> _customFormats = [];
    private readonly List<DataFormat> _formats = [];
    private bool _disposed;

    private Win32DragData(IComDataObject com)
    {
        _com = com;

        foreach (var (id, name) in EnumerateOfferings(com))
        {
            AddNative(id, name);
        }

        BuildFormats();
    }

    /// <summary>
    /// Takes our own reference to <paramref name="dataObject"/> and wraps it. Returns null when
    /// the pointer is null or does not expose <c>IDataObject</c>.
    /// </summary>
    internal static Win32DragData? TryCreate(IntPtr dataObject)
    {
        if (dataObject == IntPtr.Zero)
        {
            return null;
        }

        if (Marshal.AddRef(dataObject) <= 0)
        {
            return null;
        }

        IComDataObject? com;
        try
        {
            com = UniqueComInterfaceMarshaller<IComDataObject>.ConvertToManaged((void*)dataObject);
        }
        catch (Exception)
        {
            Marshal.Release(dataObject);
            return null;
        }

        if (com is null)
        {
            Marshal.Release(dataObject);
            return null;
        }

        try
        {
            return new Win32DragData(com);
        }
        catch (Exception)
        {
            if ((object)com is ComObject wrapper)
            {
                wrapper.FinalRelease();
            }

            return null;
        }
    }

    /// <summary>
    /// Resolves the in-process token on a dropped native data object to its live payload, if the
    /// token belongs to an active local drag. The probe's own COM reference is released before
    /// returning; the caller owns the live object for the route and must not release it.
    /// </summary>
    internal static DataObject? TryResolveLive(IntPtr dataObject)
    {
        if (dataObject == IntPtr.Zero)
        {
            return null;
        }

        var source = TryCreate(dataObject);
        if (source is null)
        {
            return null;
        }

        try
        {
            if (!source.TryGetBytes(TokenId, -1, out var bytes) || bytes is null)
            {
                return null;
            }

            var token = DragDataConversions.DecodeUtf8(bytes);
            return DragDropSourceRegistry.TryResolve(token, out var live) ? live : null;
        }
        finally
        {
            source.Dispose();
        }
    }

    /// <inheritdoc />
    public IReadOnlyCollection<DataFormat> Formats => _formats;

    /// <inheritdoc />
    public object? Read(DataFormat format)
    {
        if (_disposed)
        {
            return null;
        }

        if (format == DataFormats.Text)
        {
            return ReadText();
        }

        if (format == DataFormats.Html)
        {
            return ReadHtml();
        }

        if (format == DataFormats.Rtf)
        {
            return ReadRtf();
        }

        if (format == DataFormats.ImagePng)
        {
            return ReadImagePng();
        }

        if (format == DataFormats.FileDrop)
        {
            return ReadFileDrop();
        }

        if (format == DataFormats.UriList)
        {
            return ReadUriList();
        }

        if (format == DataFormats.FilePromise)
        {
            return ReadFilePromises();
        }

        if (_customFormats.TryGetValue(format, out var nativeName)
            && _nativeIds.TryGetValue(nativeName, out var nativeId)
            && TryGetBytes(nativeId, -1, out var raw))
        {
            return raw;
        }

        return null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // The COM wrapper owns the reference taken in TryCreate; releasing it returns that one
        // reference and leaves the shell's own reference untouched.
        if ((object)_com is ComObject wrapper)
        {
            wrapper.FinalRelease();
        }
    }

    private void AddNative(uint id, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        if (!_nativeIds.ContainsKey(name))
        {
            _nativeIds[name] = id;
        }
    }

    private void BuildFormats()
    {
        bool Has(string name) => _nativeIds.ContainsKey(name);
        bool HasId(uint id) => _nativeIds.Values.Contains(id);

        var text = Has("CF_UNICODETEXT") || Has("CF_TEXT");
        var html = Has("HTML Format") || Has("text/html");
        var rtf = Has("Rich Text Format") || Has("text/rtf") || Has("application/rtf");
        var image = Has("PNG") || Has("JFIF") || HasId(Win32DropNativeMethods.CfDibV5) || HasId(Win32DropNativeMethods.CfDib);
        var files = Has("CF_HDROP") || Has("text/uri-list");
        var promises = Has("FileGroupDescriptorW") || Has("FileGroupDescriptor");
        var uriList = Has("text/uri-list") || Has("UniformResourceLocatorW") || html || Has("CF_HDROP");

        Order(DataFormats.Text, text);
        Order(DataFormats.Html, html);
        Order(DataFormats.Rtf, rtf);
        Order(DataFormats.ImagePng, image);
        Order(DataFormats.FileDrop, files);
        Order(DataFormats.FilePromise, promises);
        Order(DataFormats.UriList, uriList);

        foreach (var name in _nativeIds.Keys)
        {
            if (MappedNativeNames.Contains(name))
            {
                continue;
            }

            var format = DataFormats.Custom(name);
            _customFormats[format] = name;
            Order(format, true);
        }
    }

    private void Order(DataFormat format, bool present)
    {
        if (present && !_formats.Contains(format))
        {
            _formats.Add(format);
        }
    }

    private static List<(uint Id, string Name)> EnumerateOfferings(IComDataObject com)
    {
        var found = new List<(uint Id, string Name)>();
        var seen = new HashSet<uint>();

        void Add(uint id, string? name)
        {
            if (!string.IsNullOrEmpty(name) && seen.Add(id))
            {
                found.Add((id, name));
            }
        }

        // Enumeration sees every format the source offers, including application-specific ones.
        // The enumerator is called through its own vtable, the same way the drop target is built by
        // hand, so no generated COM marshaller is involved for a pointer the shell owns.
        try
        {
            if (com.EnumFormatEtc(Win32DropNativeMethods.DatadirGet, out var enumerator) == Win32DropNativeMethods.SOk
                && enumerator != IntPtr.Zero)
            {
                try
                {
                    for (var i = 0; i < 256; i++)
                    {
                        if (NextFormat(enumerator, out var fmt, out var fetched) != Win32DropNativeMethods.SOk
                            || fetched == 0)
                        {
                            break;
                        }

                        if (fmt.dwAspect != Win32DropInterfaces.DvAspectContent || fmt.lindex != -1)
                        {
                            continue;
                        }

                        Add(fmt.cfFormat, NameOfFormat(fmt.cfFormat));
                    }
                }
                catch (Exception)
                {
                    // Enumeration is best effort; the known probes below still run.
                }
                finally
                {
                    Marshal.Release(enumerator);
                }
            }
        }
        catch (Exception)
        {
            // Some data objects do not implement EnumFormatEtc.
        }

        // Always probe the formats the feature understands: a source may implement GetData without
        // a working enumerator.
        void Probe(uint id, string name)
        {
            if (!seen.Contains(id) && IsAvailable(com, id))
            {
                Add(id, name);
            }
        }

        Probe(Win32DropNativeMethods.CfUnicodeText, "CF_UNICODETEXT");
        Probe(Win32DropNativeMethods.CfText, "CF_TEXT");
        Probe(Win32DropNativeMethods.CfHDrop, "CF_HDROP");
        Probe(Win32DropNativeMethods.CfDib, "CF_DIB");
        Probe(Win32DropNativeMethods.CfDibV5, "CF_DIBV5");

        foreach (var (id, name) in KnownRegisteredFormats)
        {
            Probe(id, name);
        }

        return found;
    }

    private static unsafe int NextFormat(IntPtr enumerator, out FORMATETC format, out uint fetched)
    {
        var vtable = *(nint**)enumerator;
        var next = (delegate* unmanaged[MemberFunction]<void*, uint, FORMATETC*, uint*, int>)vtable[3];
        FORMATETC local = default;
        uint count = 0;
        var hr = next((void*)enumerator, 1, &local, &count);
        format = local;
        fetched = count;
        return hr;
    }

    private static bool IsAvailable(IComDataObject com, uint id)
    {
        foreach (var tymed in (ReadOnlySpan<uint>)[Win32DropNativeMethods.TymedHGlobal, Win32DropNativeMethods.TymedIStream])
        {
            try
            {
                if (com.QueryGetData(FormatOf(id, tymed, -1)) == Win32DropNativeMethods.SOk)
                {
                    return true;
                }
            }
            catch (Exception)
            {
                // Treat a failing query as unavailable.
            }
        }

        return false;
    }

    private static string? NameOfFormat(uint cfFormat)
    {
        return cfFormat switch
        {
            Win32DropNativeMethods.CfText => "CF_TEXT",
            Win32DropNativeMethods.CfDib => "CF_DIB",
            Win32DropNativeMethods.CfUnicodeText => "CF_UNICODETEXT",
            Win32DropNativeMethods.CfHDrop => "CF_HDROP",
            Win32DropNativeMethods.CfDibV5 => "CF_DIBV5",
            >= 0xC000 => RegisteredFormatName(cfFormat),
            _ => null,
        };
    }

    private static string? RegisteredFormatName(uint cfFormat)
    {
        var buffer = new char[256];
        var length = Win32DropNativeMethods.GetClipboardFormatNameW(cfFormat, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, length) : null;
    }

    private string? ReadText()
    {
        if (_nativeIds.ContainsKey("CF_UNICODETEXT")
            && TryGetBytes(Win32DropNativeMethods.CfUnicodeText, -1, out var wide)
            && wide is { Length: > 0 })
        {
            var text = Encoding.Unicode.GetString(wide).TrimEnd('\0');
            if (text.Length > 0)
            {
                return text;
            }
        }

        if (_nativeIds.ContainsKey("CF_TEXT")
            && TryGetBytes(Win32DropNativeMethods.CfText, -1, out var narrow)
            && narrow is { Length: > 0 })
        {
            var text = Encoding.UTF8.GetString(narrow).TrimEnd('\0');
            if (text.Length > 0)
            {
                return text;
            }
        }

        return null;
    }

    private string? ReadHtml()
    {
        if (_nativeIds.ContainsKey("HTML Format")
            && TryGetBytes(HtmlFormatId, -1, out var cfHtml)
            && cfHtml is { Length: > 0 })
        {
            return DragDataConversions.HtmlFragment(cfHtml);
        }

        if (_nativeIds.ContainsKey("text/html")
            && TryGetBytes(TextHtmlId, -1, out var html)
            && html is { Length: > 0 })
        {
            return DragDataConversions.HtmlFragment(DragDataConversions.DecodeUtf8(html));
        }

        return null;
    }

    private string? ReadRtf()
    {
        uint[] candidates = [RtfId, TextRtfId, ApplicationRtfId];
        foreach (var id in candidates)
        {
            if (TryGetBytes(id, -1, out var bytes) && bytes is { Length: > 0 })
            {
                return DragDataConversions.DecodeUtf8(bytes);
            }
        }

        return null;
    }

    private byte[]? ReadImagePng()
    {
        if (TryGetBytes(PngId, -1, out var png) && png is { Length: > 0 })
        {
            return DragDataConversions.NormalizeImagePng(png);
        }

        if (TryGetBytes(JfifId, -1, out var jpeg) && jpeg is { Length: > 0 })
        {
            return DragDataConversions.NormalizeImagePng(jpeg);
        }

        if (TryGetBytes(Win32DropNativeMethods.CfDibV5, -1, out var dibV5) && dibV5 is { Length: > 0 })
        {
            return Win32Clipboard.ConvertDibToPng(dibV5);
        }

        if (TryGetBytes(Win32DropNativeMethods.CfDib, -1, out var dib) && dib is { Length: > 0 })
        {
            return Win32Clipboard.ConvertDibToPng(dib);
        }

        return null;
    }

    private string[]? ReadFileDrop()
    {
        if (_nativeIds.ContainsKey("CF_HDROP"))
        {
            var files = ReadDropFiles();
            if (files.Length > 0)
            {
                return files;
            }
        }

        if (_nativeIds.ContainsKey("text/uri-list")
            && TryGetBytes(UriListId, -1, out var uriBytes)
            && DragDataConversions.DecodeUtf8(uriBytes) is { } uriText)
        {
            var files = DragDataConversions.ParseFileList(uriText);
            if (files.Length > 0)
            {
                return files;
            }
        }

        return null;
    }

    private string[]? ReadUriList()
    {
        if (_nativeIds.ContainsKey("text/uri-list")
            && TryGetBytes(UriListId, -1, out var uriBytes)
            && DragDataConversions.DecodeUtf8(uriBytes) is { } uriText)
        {
            var uris = DragDataConversions.ParseUriList(uriText);
            if (uris.Length > 0)
            {
                return uris;
            }
        }

        if (_nativeIds.ContainsKey("UniformResourceLocatorW")
            && TryGetBytes(UrlWId, -1, out var urlBytes)
            && urlBytes is { Length: > 0 })
        {
            var url = Encoding.Unicode.GetString(urlBytes).TrimEnd('\0').Trim();
            if (url.Length > 0)
            {
                return [url];
            }
        }

        if (_nativeIds.ContainsKey("CF_HDROP"))
        {
            var files = ReadDropFiles();
            if (files.Length > 0)
            {
                return DragDataConversions.FileUrisFromPaths(files);
            }
        }

        if (_nativeIds.ContainsKey("HTML Format")
            && TryGetBytes(HtmlFormatId, -1, out var htmlBytes)
            && htmlBytes is { Length: > 0 }
            && DragDataConversions.HtmlSourceUrl(htmlBytes) is { Length: > 0 } sourceUrl)
        {
            return [sourceUrl];
        }

        if (_nativeIds.ContainsKey("text/html")
            && TryGetBytes(TextHtmlId, -1, out var html)
            && html is { Length: > 0 }
            && DragDataConversions.HtmlSourceUrl(html) is { Length: > 0 } htmlSourceUrl)
        {
            return [htmlSourceUrl];
        }

        return null;
    }

    private DroppedFile[]? ReadFilePromises()
    {
        var descriptorId = 0u;
        var wide = false;

        if (_nativeIds.ContainsKey("FileGroupDescriptorW"))
        {
            descriptorId = FileDescriptorWId;
            wide = true;
        }
        else if (_nativeIds.ContainsKey("FileGroupDescriptor"))
        {
            descriptorId = FileDescriptorId;
        }

        if (descriptorId == 0 || !TryGetBytes(descriptorId, -1, out var bytes) || bytes is not { Length: >= 4 })
        {
            return null;
        }

        var count = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4));
        var entrySize = wide ? 592 : 332;
        var available = (bytes.Length - 4) / entrySize;
        var items = (int)Math.Min(count, (uint)Math.Min(available, 1024));

        if (items <= 0)
        {
            return null;
        }

        var files = new List<DroppedFile>(items);
        for (var index = 0; index < items; index++)
        {
            var offset = 4 + index * entrySize;
            var entry = bytes.AsSpan(offset, entrySize);
            var flags = BinaryPrimitives.ReadUInt32LittleEndian(entry[0..4]);
            var high = BinaryPrimitives.ReadUInt32LittleEndian(entry[64..68]);
            var low = BinaryPrimitives.ReadUInt32LittleEndian(entry[68..72]);
            var nameSpan = entry[72..];

            string? name;
            if (wide)
            {
                var text = Encoding.Unicode.GetString(nameSpan);
                var terminator = text.IndexOf('\0');
                name = terminator >= 0 ? text[..terminator] : text;
            }
            else
            {
                var text = Encoding.UTF8.GetString(nameSpan);
                var terminator = text.IndexOf('\0');
                name = terminator >= 0 ? text[..terminator] : text;
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                name = $"dropped-file-{index + 1}";
            }

            var length = (flags & 0x40) != 0 ? ((long)high << 32) | low : (long?)null;
            var capturedIndex = index;
            files.Add(new DroppedFile(
                name,
                length: length,
                openRead: () => OpenPromisedFile(capturedIndex)));
        }

        return [.. files];
    }

    private Stream OpenPromisedFile(int index)
    {
        if (_disposed || !TryGetBytes(FileContentsId, index, out var bytes) || bytes is null)
        {
            throw new IOException("The dragged file is no longer available.");
        }

        return new MemoryStream(bytes, writable: false);
    }

    private string[] ReadDropFiles()
    {
        var format = FormatOf(Win32DropNativeMethods.CfHDrop, Win32DropNativeMethods.TymedHGlobal, -1);
        if (_com.GetData(format, out var medium) != Win32DropNativeMethods.SOk)
        {
            return [];
        }

        try
        {
            if (medium.Handle == IntPtr.Zero)
            {
                return [];
            }

            var count = Win32DropNativeMethods.DragQueryFileW(
                medium.Handle,
                Win32DropInterfaces.DragQueryFileCount,
                null,
                0);
            if (count == 0 || count > 4096)
            {
                return [];
            }

            var files = new string[count];
            var found = 0;
            for (uint index = 0; index < count; index++)
            {
                var length = Win32DropNativeMethods.DragQueryFileW(medium.Handle, index, null, 0);
                if (length == 0)
                {
                    continue;
                }

                var buffer = new char[length + 1];
                if (Win32DropNativeMethods.DragQueryFileW(medium.Handle, index, buffer, (uint)buffer.Length) == 0)
                {
                    continue;
                }

                files[found++] = new string(buffer, 0, (int)length);
            }

            return found == count ? files : files[..found];
        }
        finally
        {
            Win32DropNativeMethods.ReleaseStgMedium(ref medium);
        }
    }

    private bool TryGetBytes(uint id, int lindex, out byte[]? bytes)
    {
        bytes = null;
        if (_disposed)
        {
            return false;
        }

        foreach (var tymed in (ReadOnlySpan<uint>)[Win32DropNativeMethods.TymedHGlobal, Win32DropNativeMethods.TymedIStream])
        {
            try
            {
                if (_com.GetData(FormatOf(id, tymed, lindex), out var medium) != Win32DropNativeMethods.SOk)
                {
                    continue;
                }

                try
                {
                    bytes = MediumToBytes(ref medium);
                }
                finally
                {
                    Win32DropNativeMethods.ReleaseStgMedium(ref medium);
                }

                if (bytes is not null)
                {
                    return true;
                }
            }
            catch (Exception)
            {
                // Try the next medium; a source may refuse one rendering and offer another.
            }
        }

        return false;
    }

    private static byte[]? MediumToBytes(ref Win32DropNativeMethods.STGMEDIUM medium)
    {
        if (medium.Tymed == Win32DropNativeMethods.TymedHGlobal && medium.Handle != IntPtr.Zero)
        {
            var size = Win32DropNativeMethods.GlobalSize(medium.Handle);
            if (size == 0 || size > (nuint)DragDataConversions.MaxMaterializedBytes)
            {
                return null;
            }

            var pointer = Win32DropNativeMethods.GlobalLock(medium.Handle);
            if (pointer == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var copy = new byte[(int)size];
                Marshal.Copy(pointer, copy, 0, copy.Length);
                return copy;
            }
            finally
            {
                Win32DropNativeMethods.GlobalUnlock(medium.Handle);
            }
        }

        if (medium.Tymed == Win32DropNativeMethods.TymedIStream && medium.Handle != IntPtr.Zero)
        {
            return ReadStream(medium.Handle);
        }

        return null;
    }

    private static byte[]? ReadStream(IntPtr stream)
    {
        if (stream == IntPtr.Zero)
        {
            return null;
        }

        var vtable = *(nint**)stream;
        if (vtable is null)
        {
            return null;
        }

        try
        {
            var read = (delegate* unmanaged[MemberFunction]<void*, byte*, uint, uint*, int>)vtable[3];
            var buffer = new byte[64 * 1024];
            using var memory = new MemoryStream();

            fixed (byte* bufferPointer = buffer)
            {
                while (true)
                {
                    uint got = 0;
                    var hr = read((void*)stream, bufferPointer, (uint)buffer.Length, &got);
                    if (hr < 0)
                    {
                        return null;
                    }

                    if (got == 0)
                    {
                        break;
                    }

                    if (memory.Length + got > DragDataConversions.MaxMaterializedBytes)
                    {
                        return null;
                    }

                    memory.Write(buffer, 0, (int)got);
                }
            }

            return memory.ToArray();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static FORMATETC FormatOf(uint clipboardFormat, uint tymed, int lindex) =>
        new()
        {
            cfFormat = (ushort)clipboardFormat,
            dwAspect = Win32DropInterfaces.DvAspectContent,
            lindex = lindex,
            tymed = tymed,
        };
}
