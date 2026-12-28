using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using SkiaSharp;

namespace Kolvir.Backend.Gtk4;

/// <summary>
/// The GTK4 clipboard. GDK writes are synchronous; reads are asynchronous and are driven by pumping
/// the default main context until the selection owner (or Wayland data source) replies, with a
/// deadline so a stuck owner cannot hang the UI.
/// </summary>
/// <remarks>
/// <para>
/// The GirCore binding exposes only text reads as tasks, so this class calls the GDK clipboard read
/// and GIO stream functions directly for the rest of the MIME formats. The library names are
/// resolved per platform the same way GirCore resolves its own bindings.
/// </para>
/// <para>
/// Text, HTML, RTF, PNG, files and application-specific MIME types are mapped onto the same
/// canonical names as the other backends. File lists are published in both the freedesktop
/// <c>text/uri-list</c> form and the <c>x-special/gnome-copied-files</c> form GNOME file managers
/// understand.
/// </para>
/// </remarks>
internal sealed class Gtk4Clipboard : IClipboard
{
    private const int ReadTimeoutMs = 2000;
    private const nuint ReadChunkSize = 64 * 1024;
    private const ulong MaxReadBytes = 64UL * 1024UL * 1024UL;

    private static readonly string[] TextMimeTypes = ["text/plain;charset=utf-8", "text/plain"];
    private static readonly string[] HtmlMimeTypes = ["text/html"];
    private static readonly string[] RtfMimeTypes = ["text/rtf", "application/rtf"];
    private static readonly string[] FileListMimeTypes = ["text/uri-list", "x-special/gnome-copied-files"];
    private static readonly string[] ImageMimeTypes =
    [
        "image/png",
        "image/jpeg",
        "image/tiff",
        "image/bmp",
        "image/webp",
        "image/gif",
    ];

    private static readonly ConcurrentDictionary<nint, ReadOperation> Operations = new();
    private static readonly ReadCallback ReadReadyCallback = OnReadReady;
    private static readonly ReadCallback ReadBytesCallback = OnReadBytesReady;
    private static int _nextReadId;

    private readonly object _changedGate = new();
    private Action<object>? _changed;
    private Gdk.Clipboard? _watchedClipboard;

    static Gtk4Clipboard() => NativeLibrary.SetDllImportResolver(typeof(Gtk4Clipboard).Assembly, ResolveLibrary);

    internal static IntPtr CreateContentProviderForBytes(string mimeType, IntPtr bytes) =>
        GdkContentProviderNewForBytes(mimeType, bytes);

    internal static IntPtr CreateContentProviderUnion(IntPtr[] providers, nuint count) =>
        GdkContentProviderNewUnion(providers, count);

    internal static void UnrefObject(IntPtr instance) => GObjectUnref(instance);

    public IDisposable AddChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (_changedGate)
        {
            _changed += handler;
            EnsureWatching();
        }

        return new HandlerToken<Action<object>>(RemoveChangedHandler, handler);
    }

    public void RemoveChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (_changedGate)
        {
            _changed -= handler;

            if (_changed is null)
            {
                StopWatching();
            }
        }
    }

    public string? GetText()
    {
        try
        {
            var clipboard = Gdk.Display.GetDefault()?.GetClipboard();
            if (clipboard is null)
            {
                return null;
            }

            var result = ReadMime(clipboard, TextMimeTypes);
            return result is null || result.Data.Length == 0 ? null : Encoding.UTF8.GetString(result.Data);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void SetText(string? text) => Write(ClipboardContent.FromText(text));

    public string? GetHtml()
    {
        try
        {
            var clipboard = Gdk.Display.GetDefault()?.GetClipboard();
            if (clipboard is null)
            {
                return null;
            }

            var result = ReadMime(clipboard, HtmlMimeTypes);
            return result is null || result.Data.Length == 0 ? null : Encoding.UTF8.GetString(result.Data);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void SetHtml(string? text, string? html) => Write(ClipboardContent.FromHtml(text, html));

    public void Clear()
    {
        try
        {
            var clipboard = Gdk.Display.GetDefault()?.GetClipboard();
            if (clipboard is not null)
            {
                GdkClipboardSetContent(clipboard.Handle.DangerousGetHandle(), IntPtr.Zero);
            }
        }
        catch (Exception)
        {
            // Losing the clipboard is not worth taking the application down for.
        }
    }

    public ClipboardContent Read()
    {
        try
        {
            var clipboard = Gdk.Display.GetDefault()?.GetClipboard();
            return clipboard is null ? ClipboardContent.Empty : ReadContent(clipboard);
        }
        catch (Exception)
        {
            return ClipboardContent.Empty;
        }
    }

    public void Write(ClipboardContent content)
    {
        ArgumentNullException.ThrowIfNull(content);

        try
        {
            var clipboard = Gdk.Display.GetDefault()?.GetClipboard();
            if (clipboard is null)
            {
                return;
            }

            WriteContent(clipboard, content);
        }
        catch (Exception)
        {
            // The previous contents stay on the clipboard; do not take the application down for a
            // clipboard that refused the write.
        }
    }

    public IReadOnlyList<string> GetFormats()
    {
        try
        {
            var clipboard = Gdk.Display.GetDefault()?.GetClipboard();
            return clipboard is null ? [] : ReadFormats(clipboard);
        }
        catch (Exception)
        {
            return [];
        }
    }

    public bool Contains(string format)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            return false;
        }

        var canonical = ClipboardFormats.Normalize(format);
        if (canonical == ClipboardFormats.ImagePng && ClipboardHasImage(Gdk.Display.GetDefault()?.GetClipboard()))
        {
            return true;
        }

        foreach (var available in GetFormats())
        {
            if (string.Equals(available, canonical, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static ClipboardContent ReadContent(Gdk.Clipboard clipboard)
    {
        var content = ClipboardContent.Empty;

        if (ReadMime(clipboard, TextMimeTypes) is { Data.Length: > 0 } text)
        {
            var value = Encoding.UTF8.GetString(text.Data);
            if (value.Length > 0)
            {
                content = content.WithText(value);
            }
        }

        if (ReadMime(clipboard, HtmlMimeTypes) is { Data.Length: > 0 } html)
        {
            var value = Encoding.UTF8.GetString(html.Data);
            if (value.Length > 0)
            {
                content = content.WithHtml(value);
            }
        }

        if (ReadMime(clipboard, RtfMimeTypes) is { Data.Length: > 0 } rtf)
        {
            content = content.WithData(ClipboardFormats.Rtf, rtf.Data);
        }

        if (ReadImagePng(clipboard) is { Length: > 0 } png)
        {
            content = content.WithImagePng(png);
        }

        if (ReadMime(clipboard, FileListMimeTypes) is { Data.Length: > 0 } fileList)
        {
            var paths = ClipboardFileList.Parse(fileList.Data);
            if (paths.Count > 0)
            {
                content = content.WithFiles(paths);
            }
        }

        foreach (var mime in GetClipboardMimeTypes(clipboard))
        {
            if (string.IsNullOrWhiteSpace(mime) || !mime.Contains('/'))
            {
                continue;
            }

            var canonical = ClipboardFormats.Normalize(mime);
            if (IsStandardFormat(canonical) || IsImageMime(mime))
            {
                continue;
            }

            if (ReadMime(clipboard, [mime]) is { Data.Length: > 0 } custom)
            {
                content = content.WithData(canonical, custom.Data);
            }
        }

        return content;
    }

    private static void WriteContent(Gdk.Clipboard clipboard, ClipboardContent content)
    {
        var clipboardPointer = clipboard.Handle.DangerousGetHandle();
        if (content.IsEmpty)
        {
            GdkClipboardSetContent(clipboardPointer, IntPtr.Zero);
            return;
        }

        var providers = new List<IntPtr>();

        void AddProvider(string mimeType, byte[] data)
        {
            if (data.Length == 0)
            {
                return;
            }

            using var bytes = GLib.Bytes.New(data);
            var provider = GdkContentProviderNewForBytes(mimeType, bytes.Handle.DangerousGetHandle());
            if (provider != 0)
            {
                providers.Add(provider);
            }
        }

        if (content.TryGetData(ClipboardFormats.Text, out var text))
        {
            AddProvider("text/plain;charset=utf-8", text);
        }

        if (content.TryGetData(ClipboardFormats.Html, out var html))
        {
            AddProvider("text/html", html);
        }

        if (content.TryGetData(ClipboardFormats.Rtf, out var rtf))
        {
            AddProvider("text/rtf", rtf);
            AddProvider("application/rtf", rtf);
        }

        if (content.TryGetData(ClipboardFormats.ImagePng, out var png))
        {
            AddProvider("image/png", png);
        }

        if (content.GetFiles() is { Count: > 0 } files)
        {
            AddProvider("text/uri-list", ClipboardFileList.Encode(files));
            AddProvider("x-special/gnome-copied-files", ClipboardFileList.EncodeGnomeCopiedFiles(files));
        }
        else if (content.TryGetData(ClipboardFormats.FileList, out var uriList))
        {
            AddProvider("text/uri-list", uriList);
        }

        foreach (var format in content.Formats)
        {
            if (IsStandardFormat(format) || !content.TryGetData(format, out var data))
            {
                continue;
            }

            AddProvider(format, data);
        }

        if (providers.Count == 0)
        {
            GdkClipboardSetContent(clipboardPointer, IntPtr.Zero);
            return;
        }

        var root = providers.Count == 1
            ? providers[0]
            : GdkContentProviderNewUnion([.. providers], (nuint)providers.Count);

        if (root == 0)
        {
            foreach (var provider in providers)
            {
                GObjectUnref(provider);
            }

            return;
        }

        try
        {
            GdkClipboardSetContent(clipboardPointer, root);
        }
        finally
        {
            GObjectUnref(root);
        }
    }

    private static IReadOnlyList<string> ReadFormats(Gdk.Clipboard clipboard)
    {
        var formats = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string format)
        {
            if (seen.Add(format))
            {
                formats.Add(format);
            }
        }

        var contentFormats = clipboard.GetFormats();
        if (contentFormats is not null)
        {
            using (contentFormats)
            {
                if (contentFormats.ContainGtype(Gdk.Texture.GetGType()))
                {
                    Add(ClipboardFormats.ImagePng);
                }

                foreach (var mime in contentFormats.GetMimeTypes(out _) ?? [])
                {
                    if (string.IsNullOrWhiteSpace(mime))
                    {
                        continue;
                    }

                    if (IsImageMime(mime))
                    {
                        Add(ClipboardFormats.ImagePng);
                        continue;
                    }

                    var canonical = ClipboardFormats.Normalize(mime);
                    if (IsStandardFormat(canonical) || mime.Contains('/'))
                    {
                        Add(canonical);
                    }
                }
            }
        }

        return formats;
    }

    private static bool ClipboardHasImage(Gdk.Clipboard? clipboard)
    {
        if (clipboard is null)
        {
            return false;
        }

        try
        {
            var formats = clipboard.GetFormats();
            if (formats is null)
            {
                return false;
            }

            using (formats)
            {
                if (formats.ContainGtype(Gdk.Texture.GetGType()))
                {
                    return true;
                }

                foreach (var mime in formats.GetMimeTypes(out _) ?? [])
                {
                    if (IsImageMime(mime))
                    {
                        return true;
                    }
                }
            }
        }
        catch (Exception)
        {
            // No clipboard formats.
        }

        return false;
    }

    private static string[] GetClipboardMimeTypes(Gdk.Clipboard? clipboard)
    {
        if (clipboard is null)
        {
            return [];
        }

        try
        {
            var formats = clipboard.GetFormats();
            if (formats is null)
            {
                return [];
            }

            using (formats)
            {
                return formats.GetMimeTypes(out _) ?? [];
            }
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static byte[]? ReadImagePng(Gdk.Clipboard clipboard)
    {
        if (ReadMime(clipboard, ImageMimeTypes) is not { Data.Length: > 0 } image)
        {
            return null;
        }

        if (IsPng(image.Data))
        {
            return image.Data;
        }

        try
        {
            using var bitmap = SKBitmap.Decode(image.Data);
            if (bitmap is null)
            {
                return null;
            }

            using var skImage = SKImage.FromBitmap(bitmap);
            using var encoded = skImage.Encode(SKEncodedImageFormat.Png, 100);
            return encoded?.ToArray();
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static ReadResult? ReadMime(Gdk.Clipboard clipboard, string[] mimeTypes) =>
        ReadMimeCore(clipboard.Handle.DangerousGetHandle(), isDrop: false, mimeTypes);

    /// <summary>
    /// Reads one drag payload through GDK using the same bounded async pattern as a clipboard read.
    /// </summary>
    /// <param name="drop">The <c>GdkDrop</c> handle the drag is over.</param>
    /// <param name="mimeTypes">The MIME types to try, in preference order.</param>
    /// <returns>The bytes read, or null when the source refused, timed out or exceeded the cap.</returns>
    internal static byte[]? ReadDropMime(IntPtr drop, string[] mimeTypes)
    {
        var result = ReadMimeCore(drop, isDrop: true, mimeTypes);
        return result is { Data.Length: > 0 } ? result.Data : null;
    }

    private static ReadResult? ReadMimeCore(IntPtr source, bool isDrop, string[] mimeTypes)
    {
        var id = (nint)Interlocked.Increment(ref _nextReadId);
        var operation = new ReadOperation(source, isDrop);
        Operations[id] = operation;

        IntPtr arguments = IntPtr.Zero;
        try
        {
            arguments = AllocateMimeArray(mimeTypes);
            if (isDrop)
            {
                GdkDropReadAsync(
                    operation.Source,
                    arguments,
                    0,
                    IntPtr.Zero,
                    ReadReadyCallback,
                    (IntPtr)id);
            }
            else
            {
                GdkClipboardReadAsync(
                    operation.Source,
                    arguments,
                    0,
                    IntPtr.Zero,
                    ReadReadyCallback,
                    (IntPtr)id);
            }
        }
        catch (Exception)
        {
            Operations.TryRemove(id, out _);
            return null;
        }
        finally
        {
            if (arguments != IntPtr.Zero)
            {
                FreeMimeArray(arguments, mimeTypes.Length);
            }
        }

        if (!PumpUntilComplete(operation.Completion.Task))
        {
            operation.Abandoned = true;
            return null;
        }

        Operations.TryRemove(id, out _);
        return operation.Completion.Task.Status == TaskStatus.RanToCompletion
            ? operation.Completion.Task.Result
            : null;
    }

    private static IntPtr AllocateMimeArray(string[] mimeTypes)
    {
        var array = Marshal.AllocHGlobal(IntPtr.Size * (mimeTypes.Length + 1));

        for (var i = 0; i < mimeTypes.Length; i++)
        {
            Marshal.WriteIntPtr(array, i * IntPtr.Size, Marshal.StringToCoTaskMemUTF8(mimeTypes[i]));
        }

        Marshal.WriteIntPtr(array, mimeTypes.Length * IntPtr.Size, IntPtr.Zero);
        return array;
    }

    private static void FreeMimeArray(IntPtr array, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var pointer = Marshal.ReadIntPtr(array, i * IntPtr.Size);
            if (pointer != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(pointer);
            }
        }

        Marshal.FreeHGlobal(array);
    }

    private static void OnReadReady(IntPtr sourceObject, IntPtr result, IntPtr userData)
    {
        var id = (nint)userData;
        if (!Operations.TryGetValue(id, out var operation) || operation.Finished)
        {
            return;
        }

        try
        {
            IntPtr stream;
            IntPtr mimePointer;
            IntPtr error;
            if (operation.IsDrop)
            {
                stream = GdkDropReadFinish(operation.Source, result, out mimePointer, out error);
            }
            else
            {
                stream = GdkClipboardReadFinish(operation.Source, result, out mimePointer, out error);
            }

            if (error != IntPtr.Zero)
            {
                GErrorFree(error);
            }

            if (stream == IntPtr.Zero)
            {
                CompleteRead(id, operation, null);
                return;
            }

            operation.Stream = stream;
            if (mimePointer != IntPtr.Zero)
            {
                operation.MimeType = Marshal.PtrToStringUTF8(mimePointer);
            }

            if (operation.Abandoned)
            {
                CleanUpAbandoned(id, operation);
                return;
            }

            GInputStreamReadBytesAsync(
                stream,
                ReadChunkSize,
                0,
                IntPtr.Zero,
                ReadBytesCallback,
                userData);
        }
        catch (Exception)
        {
            CompleteRead(id, operation, null);
        }
    }

    private static void OnReadBytesReady(IntPtr sourceObject, IntPtr result, IntPtr userData)
    {
        var id = (nint)userData;
        if (!Operations.TryGetValue(id, out var operation) || operation.Finished)
        {
            return;
        }

        var bytes = IntPtr.Zero;
        try
        {
            bytes = GInputStreamReadBytesFinish(operation.Stream, result, out var error);
            if (error != IntPtr.Zero)
            {
                GErrorFree(error);
                CompleteRead(id, operation, null);
                return;
            }

            if (bytes == IntPtr.Zero)
            {
                CompleteRead(id, operation, operation.Data.ToArray());
                return;
            }

            var data = GBytesGetData(bytes, out var size);
            if (data != IntPtr.Zero && size > 0)
            {
                if ((ulong)operation.Data.Length + (ulong)size > MaxReadBytes)
                {
                    CompleteRead(id, operation, null);
                    return;
                }

                var chunk = new byte[(int)size];
                Marshal.Copy(data, chunk, 0, chunk.Length);
                operation.Data.Write(chunk, 0, chunk.Length);
            }

            if (operation.Abandoned)
            {
                CleanUpAbandoned(id, operation);
                return;
            }

            if (size == 0)
            {
                CompleteRead(id, operation, operation.Data.ToArray());
                return;
            }

            GInputStreamReadBytesAsync(
                operation.Stream,
                ReadChunkSize,
                0,
                IntPtr.Zero,
                ReadBytesCallback,
                userData);
        }
        catch (Exception)
        {
            CompleteRead(id, operation, null);
        }
        finally
        {
            if (bytes != IntPtr.Zero)
            {
                GBytesUnref(bytes);
            }
        }
    }

    private static void CompleteRead(nint id, ReadOperation operation, byte[]? data)
    {
        if (operation.Finished)
        {
            return;
        }

        operation.Finished = true;
        Operations.TryRemove(id, out _);

        if (operation.Stream != IntPtr.Zero)
        {
            var stream = operation.Stream;
            operation.Stream = IntPtr.Zero;
            GObjectUnref(stream);
        }

        operation.Completion.TrySetResult(
            data is null ? null : new ReadResult(data, operation.MimeType));
    }

    private static void CleanUpAbandoned(nint id, ReadOperation operation)
    {
        if (operation.Finished)
        {
            return;
        }

        operation.Finished = true;
        Operations.TryRemove(id, out _);

        if (operation.Stream != IntPtr.Zero)
        {
            var stream = operation.Stream;
            operation.Stream = IntPtr.Zero;
            GObjectUnref(stream);
        }
    }

    private static bool PumpUntilComplete(Task task)
    {
        var context = GLib.MainContext.Default();
        var deadline = Environment.TickCount64 + ReadTimeoutMs;

        while (!task.IsCompleted)
        {
            if (Environment.TickCount64 > deadline)
            {
                return false;
            }

            context.Iteration(true);
        }

        return true;
    }

    private static bool IsImageMime(string mime) => ImageMimeTypes.Contains(mime, StringComparer.OrdinalIgnoreCase);

    private static bool IsPng(byte[] data) =>
        data.Length >= 8
        && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47
        && data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A;

    private static bool IsStandardFormat(string canonical) =>
        canonical is ClipboardFormats.Text
            or ClipboardFormats.Html
            or ClipboardFormats.Rtf
            or ClipboardFormats.ImagePng
            or ClipboardFormats.FileList;

    private static IntPtr ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        string[]? candidates = libraryName switch
        {
            "kolvir-gtk" =>
            [
                "libgtk-4.so.1",
                "libgtk-4.so.0",
                "libgtk-4.so",
                "libgtk-4.1.dylib",
                "libgtk-4.0.dylib",
                "libgtk-4.dylib",
                "libgtk-4-1.dll",
                "libgtk-4-0.dll",
                "libgtk-4.dll",
            ],
            "kolvir-gio" =>
            [
                "libgio-2.0.so.0",
                "libgio-2.0.so",
                "libgio-2.0.0.dylib",
                "libgio-2.0.dylib",
                "libgio-2.0-0.dll",
            ],
            "kolvir-glib" =>
            [
                "libglib-2.0.so.0",
                "libglib-2.0.so",
                "libglib-2.0.0.dylib",
                "libglib-2.0.dylib",
                "libglib-2.0-0.dll",
            ],
            "kolvir-gobject" =>
            [
                "libgobject-2.0.so.0",
                "libgobject-2.0.so",
                "libgobject-2.0.0.dylib",
                "libgobject-2.0.dylib",
                "libgobject-2.0-0.dll",
            ],
            _ => null,
        };

        if (candidates is null)
        {
            return IntPtr.Zero;
        }

        foreach (var candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, assembly, searchPath, out var handle))
            {
                return handle;
            }
        }

        return IntPtr.Zero;
    }

    private void EnsureWatching()
    {
        if (_watchedClipboard is not null)
        {
            return;
        }

        try
        {
            var clipboard = Gdk.Display.GetDefault()?.GetClipboard();
            if (clipboard is null)
            {
                return;
            }

            clipboard.OnChanged += OnClipboardChanged;
            _watchedClipboard = clipboard;
        }
        catch (Exception)
        {
            // No display; nothing to watch yet.
        }
    }

    private void StopWatching()
    {
        if (_watchedClipboard is null)
        {
            return;
        }

        try
        {
            _watchedClipboard.OnChanged -= OnClipboardChanged;
        }
        catch (Exception)
        {
            // The display went away with the application.
        }

        _watchedClipboard = null;
    }

    private void OnClipboardChanged(Gdk.Clipboard sender, EventArgs args)
    {
        Action<object>? handlers;

        lock (_changedGate)
        {
            handlers = _changed;
        }

        handlers?.Invoke(this);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReadCallback(IntPtr sourceObject, IntPtr result, IntPtr userData);

    private sealed class ReadOperation
    {
        public ReadOperation(IntPtr source, bool isDrop)
        {
            Source = source;
            IsDrop = isDrop;
        }

        public IntPtr Source { get; }

        public bool IsDrop { get; }

        public MemoryStream Data { get; } = new();

        public TaskCompletionSource<ReadResult?> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IntPtr Stream { get; set; }

        public string? MimeType { get; set; }

        public bool Abandoned { get; set; }

        public bool Finished { get; set; }
    }

    internal sealed record ReadResult(byte[] Data, string? MimeType);

    [DllImport("kolvir-gtk", EntryPoint = "gdk_clipboard_read_async", CallingConvention = CallingConvention.Cdecl)]
    private static extern void GdkClipboardReadAsync(
        IntPtr clipboard,
        IntPtr mimeTypes,
        int ioPriority,
        IntPtr cancellable,
        ReadCallback callback,
        IntPtr userData);

    [DllImport("kolvir-gtk", EntryPoint = "gdk_clipboard_read_finish", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr GdkClipboardReadFinish(
        IntPtr clipboard,
        IntPtr result,
        out IntPtr outMimeType,
        out IntPtr error);

    [DllImport("kolvir-gtk", EntryPoint = "gdk_drop_read_async", CallingConvention = CallingConvention.Cdecl)]
    private static extern void GdkDropReadAsync(
        IntPtr drop,
        IntPtr mimeTypes,
        int ioPriority,
        IntPtr cancellable,
        ReadCallback callback,
        IntPtr userData);

    [DllImport("kolvir-gtk", EntryPoint = "gdk_drop_read_finish", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr GdkDropReadFinish(
        IntPtr drop,
        IntPtr result,
        out IntPtr outMimeType,
        out IntPtr error);

    [DllImport("kolvir-gtk", EntryPoint = "gdk_clipboard_set_content", CallingConvention = CallingConvention.Cdecl)]
    private static extern int GdkClipboardSetContent(IntPtr clipboard, IntPtr provider);

    [DllImport("kolvir-gtk", EntryPoint = "gdk_content_provider_new_for_bytes", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr GdkContentProviderNewForBytes(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string mimeType,
        IntPtr bytes);

    [DllImport("kolvir-gtk", EntryPoint = "gdk_content_provider_new_union", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr GdkContentProviderNewUnion(IntPtr[] providers, nuint count);

    [DllImport("kolvir-gio", EntryPoint = "g_input_stream_read_bytes_async", CallingConvention = CallingConvention.Cdecl)]
    private static extern void GInputStreamReadBytesAsync(
        IntPtr stream,
        nuint count,
        int ioPriority,
        IntPtr cancellable,
        ReadCallback callback,
        IntPtr userData);

    [DllImport("kolvir-gio", EntryPoint = "g_input_stream_read_bytes_finish", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr GInputStreamReadBytesFinish(IntPtr stream, IntPtr result, out IntPtr error);

    [DllImport("kolvir-glib", EntryPoint = "g_bytes_get_data", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr GBytesGetData(IntPtr bytes, out nuint size);

    [DllImport("kolvir-glib", EntryPoint = "g_bytes_unref", CallingConvention = CallingConvention.Cdecl)]
    private static extern void GBytesUnref(IntPtr bytes);

    [DllImport("kolvir-glib", EntryPoint = "g_error_free", CallingConvention = CallingConvention.Cdecl)]
    private static extern void GErrorFree(IntPtr error);

    [DllImport("kolvir-gobject", EntryPoint = "g_object_unref", CallingConvention = CallingConvention.Cdecl)]
    private static extern void GObjectUnref(IntPtr instance);
}