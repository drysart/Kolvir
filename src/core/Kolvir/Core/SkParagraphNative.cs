using System.Runtime.InteropServices;
using System.Text;

namespace Kolvir;

/// <summary>
/// P/Invoke bindings to the companion <c>kolvir_skparagraph</c> native library and the
/// per-thread font collection it owns.
/// </summary>
/// <remarks>
/// SkiaSharp ships no SkParagraph bindings and its native Skia build has neither SkParagraph nor
/// HarfBuzz/ICU compiled in. The companion library fills that gap, pinned to the same Skia revision
/// and exposing a pointer-free C ABI. Everything here is internal: RichLabel uses it when the
/// library can be loaded and falls back to its fragment layout when it cannot.
/// </remarks>
internal static class SkParagraphNative
{
    internal const uint SupportedAbiVersion = 2;

    private const string ImportName = "kolvir_skparagraph";

    private static readonly object Gate = new();
    private static bool _tried;
    private static bool _available;
    private static IntPtr _library;
    private static string? _diagnostic;

    [ThreadStatic]
    private static IntPtr _collection;
    [ThreadStatic]
    private static int _collectionEpoch = -1;

    /// <summary>True when the companion library loaded and reported the ABI this build expects.</summary>
    internal static bool IsAvailable
    {
        get
        {
            EnsureProbed();
            return _available;
        }
    }

    /// <summary>Why the companion library cannot be used, or null when it can.</summary>
    internal static string? Diagnostic
    {
        get
        {
            EnsureProbed();
            return _diagnostic;
        }
    }

    /// <summary>The native library file name for the current platform.</summary>
    internal static string NativeFileName =>
        OperatingSystem.IsWindows() ? "kolvir_skparagraph.dll"
        : OperatingSystem.IsMacOS() ? "libkolvir_skparagraph.dylib"
        : "libkolvir_skparagraph.so";

    private static void EnsureProbed()
    {
        if (_tried)
        {
            return;
        }

        lock (Gate)
        {
            if (_tried)
            {
                return;
            }

            _tried = true;
            try
            {
                NativeLibrary.SetDllImportResolver(typeof(SkParagraphNative).Assembly, ResolveImport);

                var candidate = FindLibraryPath();
                if (candidate is not null)
                {
                    _library = NativeLibrary.Load(candidate);
                }
                else if (!NativeLibrary.TryLoad(ImportName, typeof(SkParagraphNative).Assembly, null, out _library))
                {
                    _diagnostic = $"Could not find {NativeFileName} beside the application or under runtimes/<rid>/native.";
                    return;
                }

                uint version = ksp_abi_version();
                if (version != SupportedAbiVersion)
                {
                    _diagnostic = $"kolvir_skparagraph ABI {version} does not match the expected ABI {SupportedAbiVersion}.";
                    return;
                }

                string? info = Marshal.PtrToStringUTF8(ksp_build_info());
                if (string.IsNullOrEmpty(info))
                {
                    _diagnostic = "kolvir_skparagraph returned no build information.";
                    return;
                }

                _available = true;
                _diagnostic = null;
            }
            catch (Exception exception)
            {
                _diagnostic = exception.Message;
                _available = false;
            }
        }
    }

    private static IntPtr ResolveImport(string name, System.Reflection.Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(name, ImportName, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(name, NativeFileName, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(name, Path.GetFileNameWithoutExtension(NativeFileName), StringComparison.OrdinalIgnoreCase))
        {
            return IntPtr.Zero;
        }

        if (_library != IntPtr.Zero)
        {
            return _library;
        }

        EnsureProbed();
        return _library;
    }

    private static string? FindLibraryPath()
    {
        string baseDirectory = AppContext.BaseDirectory;
        string local = Path.Combine(baseDirectory, NativeFileName);
        if (File.Exists(local))
        {
            return local;
        }

        var rid = RuntimeInformation.RuntimeIdentifier;
        string ridPath = Path.Combine(baseDirectory, "runtimes", rid, "native", NativeFileName);
        if (File.Exists(ridPath))
        {
            return ridPath;
        }

        // Native AOT and single-file publishes embed the library and ICU data, and the build
        // assets register them through this environment variable before any RichLabel is built.
        string? configured = Environment.GetEnvironmentVariable("KOLVIR_SKPARAGRAPH_LIBRARY");
        if (!string.IsNullOrEmpty(configured) && File.Exists(configured))
        {
            return configured;
        }

        return TryExtractEmbedded();
    }

    private static string? TryExtractEmbedded()
    {
        var assembly = System.Reflection.Assembly.GetEntryAssembly();
        if (assembly is null)
        {
            return null;
        }

        using var nativeArchive = assembly.GetManifestResourceStream($"Kolvir.Native.{NativeFileName}.gz");
        if (nativeArchive is null)
        {
            return null;
        }

        string directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kolvir",
            "native",
            $"skp-{assembly.GetName().Version}-{nativeArchive.Length:x}");
        string path = Path.Combine(directory, NativeFileName);
        Directory.CreateDirectory(directory);
        if (!File.Exists(path))
        {
            Extract(nativeArchive, path);
        }

        using var icuArchive = assembly.GetManifestResourceStream("Kolvir.Native.icudtl.dat.gz");
        if (icuArchive is not null)
        {
            string icuPath = Path.Combine(directory, "icudtl.dat");
            if (!File.Exists(icuPath))
            {
                Extract(icuArchive, icuPath);
            }
        }

        return path;
    }

    private static void Extract(Stream archive, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = $"{path}.{Environment.ProcessId:x}.tmp";
        try
        {
            using (var file = File.Create(temporary))
            using (var gzip = new System.IO.Compression.GZipStream(archive, System.IO.Compression.CompressionMode.Decompress))
            {
                gzip.CopyTo(file);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    /// <summary>The native font collection owned by the calling thread for the current font epoch.</summary>
    internal static IntPtr GetCollection()
    {
        if (!IsAvailable)
        {
            return IntPtr.Zero;
        }

        int epoch = FontManager.Epoch;
        if (_collection != IntPtr.Zero && _collectionEpoch == epoch)
        {
            return _collection;
        }

        if (_collection != IntPtr.Zero)
        {
            ksp_font_collection_destroy(_collection);
            _collection = IntPtr.Zero;
        }

        long profileStart = RichLabel.ProfileTimings ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        IntPtr collection = ksp_font_collection_create();
        if (collection == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        try
        {
            RegisterFaces(collection);
        }
        catch
        {
            ksp_font_collection_destroy(collection);
            throw;
        }

        if (RichLabel.ProfileTimings)
        {
            System.Threading.Interlocked.Add(
                ref RichLabel.ProfileCollectionCreateTicks,
                System.Diagnostics.Stopwatch.GetTimestamp() - profileStart);
            System.Threading.Interlocked.Increment(ref RichLabel.ProfileCollectionCreateCount);
        }

        _collection = collection;
        _collectionEpoch = epoch;
        return collection;
    }

    private static void RegisterFaces(IntPtr collection)
    {
        foreach (var family in FontRegistry.Current.Families)
        {
            byte[] familyBytes = Encoding.UTF8.GetBytes(family.FamilyName);
            GCHandle familyHandle = GCHandle.Alloc(familyBytes, GCHandleType.Pinned);
            try
            {
                foreach (var face in family.Faces)
                {
                    byte[] data = face.Data.ToArray();
                    GCHandle dataHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
                    try
                    {
                        ksp_font_collection_register_face(
                            collection,
                            familyHandle.AddrOfPinnedObject(),
                            (nuint)familyBytes.Length,
                            dataHandle.AddrOfPinnedObject(),
                            (nuint)data.Length,
                            face.Weight,
                            face.Italic ? 1 : 0);
                    }
                    finally
                    {
                        dataHandle.Free();
                    }
                }
            }
            finally
            {
                familyHandle.Free();
            }
        }
    }

    /// <summary>Creates a paragraph builder; the caller owns it and destroys it with <see cref="ksp_builder_destroy"/>.</summary>
    internal static IntPtr CreateBuilder(
        IntPtr collection,
        string defaultFamily,
        float defaultFontSize,
        int textAlign,
        float lineSpacing)
    {
        byte[] family = Encoding.UTF8.GetBytes(defaultFamily);
        GCHandle handle = GCHandle.Alloc(family, GCHandleType.Pinned);
        try
        {
            return ksp_builder_create(
                collection,
                handle.AddrOfPinnedObject(),
                (nuint)family.Length,
                defaultFontSize,
                textAlign,
                lineSpacing);
        }
        finally
        {
            handle.Free();
        }
    }

    internal static bool AddText(IntPtr builder, ushort[] text, KspTextStyle style, string family)
    {
        byte[] familyBytes = Encoding.UTF8.GetBytes(family);
        GCHandle handle = GCHandle.Alloc(familyBytes, GCHandleType.Pinned);
        GCHandle textHandle = GCHandle.Alloc(text, GCHandleType.Pinned);
        try
        {
            return ksp_builder_add_text(
                builder,
                textHandle.AddrOfPinnedObject(),
                (nuint)text.Length,
                ref style,
                handle.AddrOfPinnedObject(),
                (nuint)familyBytes.Length) != 0;
        }
        finally
        {
            textHandle.Free();
            handle.Free();
        }
    }

    internal static bool AddText(
        IntPtr builder,
        IntPtr text,
        int textLength,
        KspTextStyle style,
        IntPtr family,
        int familyLength) =>
        ksp_builder_add_text(builder, text, (nuint)textLength, ref style, family, (nuint)familyLength) != 0;

    [StructLayout(LayoutKind.Sequential)]
    internal struct KspTextStyle
    {
        public uint StructSize;
        public float FontSize;
        public int Weight;
        public int Italic;
        public uint Color;
        public int Underline;
        public int Strikethrough;
        public float BaselineShift;
        public float LetterSpacing;
        public float WordSpacing;
        public float HeightMultiplier;
        public int HeightOverride;
        public int HalfLeading;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KspParagraphMetrics
    {
        public float Width;
        public float Height;
        public float LongestLine;
        public float MinIntrinsicWidth;
        public float MaxIntrinsicWidth;
        public float AlphabeticBaseline;
        public float IdeographicBaseline;
        public int LineCount;
        public int ExceededMaxLines;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KspLineMetrics
    {
        public uint Start;
        public uint End;
        public uint EndExcludingWhitespace;
        public uint EndIncludingNewline;
        public int HardBreak;
        public float Ascent;
        public float Descent;
        public float Height;
        public float Width;
        public float Left;
        public float Baseline;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KspRect
    {
        public float Left;
        public float Top;
        public float Right;
        public float Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KspGlyphInfo
    {
        public KspRect Bounds;
        public uint RangeStart;
        public uint RangeEnd;
        public int IsRtl;
        public int IsEllipsis;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KspPaintRunInfo
    {
        public int TypefaceId;
        public int GlyphCount;
        public uint Color;
        public float FontSize;
        public float ScaleX;
        public float SkewX;
        public float OriginX;
        public float OriginY;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KspTypefaceInfo
    {
        public int Id;
        public int Weight;
        public int Width;
        public int Slant;
        public int RegisteredAlias;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KspBuffer
    {
        public IntPtr Data;
        public nuint Size;
    }

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern uint ksp_abi_version();

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern IntPtr ksp_build_info();

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern long ksp_debug_live_paragraph_count();

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern IntPtr ksp_font_collection_create();

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void ksp_font_collection_destroy(IntPtr collection);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void ksp_font_collection_set_default_family(IntPtr collection, IntPtr family, nuint familyLength);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_font_collection_register_face(
        IntPtr collection,
        IntPtr family,
        nuint familyLength,
        IntPtr data,
        nuint dataLength,
        int weight,
        int italic);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void ksp_font_collection_clear_asset_faces(IntPtr collection);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void ksp_font_collection_set_system_fallback(IntPtr collection, int enable);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern IntPtr ksp_builder_create(
        IntPtr collection,
        IntPtr defaultFamily,
        nuint defaultFamilyLength,
        float defaultFontSize,
        int textAlign,
        float lineSpacing);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void ksp_builder_destroy(IntPtr builder);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_builder_add_text(
        IntPtr builder,
        IntPtr text,
        nuint textLength,
        ref KspTextStyle style,
        IntPtr family,
        nuint familyLength);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_builder_add_placeholder(IntPtr builder, float width, float height, int alignment);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern IntPtr ksp_builder_build(IntPtr builder);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void ksp_paragraph_destroy(IntPtr paragraph);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void ksp_paragraph_layout(IntPtr paragraph, float maxWidth);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_paragraph_get_metrics(IntPtr paragraph, out KspParagraphMetrics metrics);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_paragraph_get_line_metrics(IntPtr paragraph, int index, out KspLineMetrics metrics);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_paragraph_get_line_metrics_all(
        IntPtr paragraph,
        [Out] KspLineMetrics[] metrics,
        nuint capacity);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_paragraph_get_placeholder_rects(IntPtr paragraph, [Out] KspRect[]? rects, nuint capacity);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_paragraph_get_rects_for_range(
        IntPtr paragraph,
        uint start,
        uint end,
        int heightStyle,
        [Out] KspRect[]? rects,
        nuint capacity);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_paragraph_get_glyph_position_at_coordinate(
        IntPtr paragraph,
        float x,
        float y,
        out int position,
        out int affinity);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_paragraph_get_closest_glyph_info(
        IntPtr paragraph,
        float x,
        float y,
        out KspGlyphInfo info);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_paragraph_paint_to_picture(IntPtr paragraph, out KspBuffer buffer);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void ksp_buffer_free(ref KspBuffer buffer);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_paragraph_record_paint(IntPtr paragraph);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_paragraph_get_paint_run_count(IntPtr paragraph);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_paragraph_get_paint_run_info(IntPtr paragraph, int index, out KspPaintRunInfo info);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_paragraph_copy_paint_run_glyphs(IntPtr paragraph, int index, [Out] ushort[]? glyphs, nuint capacity);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_paragraph_copy_paint_run_positions(
        IntPtr paragraph,
        int index,
        [Out] float[]? xs,
        [Out] float[]? ys,
        nuint capacity);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_paragraph_get_paint_rect_count(IntPtr paragraph);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_paragraph_get_paint_rect(IntPtr paragraph, int index, out KspRect rect, out uint color);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_paragraph_get_paint_line_count(IntPtr paragraph);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_paragraph_get_paint_line(
        IntPtr paragraph,
        int index,
        out float x0,
        out float y0,
        out float x1,
        out float y1,
        out uint color,
        out float strokeWidth);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_paragraph_get_typeface_count(IntPtr paragraph);

    [DllImport(ImportName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ksp_paragraph_get_typeface_info(
        IntPtr paragraph,
        int index,
        out KspTypefaceInfo info,
        [Out] byte[]? familyUtf8,
        nuint familyCapacity,
        out nuint familySize);
}
