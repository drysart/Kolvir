using SkiaSharp;

namespace Kolvir.Feature.DragDrop;

/// <summary>
/// The payload of a drag: one or more representations of the same content, so that a target can
/// read the one it understands best.
/// </summary>
/// <remarks>
/// <para>
/// Values are typed by format: <see cref="DataFormats.Text"/> and
/// <see cref="DataFormats.Html"/> hold a <see cref="string"/>, <see cref="DataFormats.ImagePng"/>
/// holds PNG bytes, <see cref="DataFormats.FileDrop"/> and <see cref="DataFormats.UriList"/> hold
/// <see cref="string"/> arrays, and a custom format holds raw bytes or whatever the application
/// stored there.
/// </para>
/// <para>
/// A platform drag hands this object a lazy source: <see cref="Formats"/> and
/// <see cref="Contains"/> report what the source advertised without reading it, and each
/// representation is fetched only when a handler asks for it, then cached for the drag. The same
/// object can also be built eagerly in managed code, which is what <see cref="FromText"/>,
/// <see cref="FromFiles"/> and the setters do.
/// </para>
/// </remarks>
public sealed class DataObject
{
    private readonly Dictionary<DataFormat, object> _data = [];
    private readonly List<DataFormat> _order = [];
    private readonly HashSet<DataFormat> _formats = [];
    private readonly HashSet<DataFormat> _resolved = [];
    private readonly IDataObjectSource? _source;
    private bool _released;

    /// <summary>Creates an empty data object.</summary>
    public DataObject()
    {
    }

    /// <summary>Creates a data object that carries plain text.</summary>
    /// <param name="text">The text.</param>
    public DataObject(string text) => SetText(text);

    internal DataObject(IDataObjectSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _source = source;

        foreach (var format in source.Formats)
        {
            AddFormat(format);
        }
    }

    /// <summary>The formats this object can produce, in no particular order.</summary>
    public IReadOnlyCollection<DataFormat> Formats => _order;

    /// <summary>True when there is nothing to drop.</summary>
    public bool IsEmpty => _formats.Count == 0;

    /// <summary>True when <paramref name="format"/> can be read.</summary>
    /// <param name="format">The format to look for.</param>
    public bool Contains(DataFormat format) => _formats.Contains(format);

    /// <summary>Reads the raw value of a format, or null when the format is absent.</summary>
    /// <param name="format">The format to read.</param>
    public object? GetData(DataFormat format)
    {
        if (_data.TryGetValue(format, out var value))
        {
            return value;
        }

        if (_source is null || _released || !_formats.Contains(format) || !_resolved.Add(format))
        {
            return null;
        }

        object? read;
        try
        {
            read = _source.Read(format);
        }
        catch (Exception)
        {
            // Drag data comes from another application; a source that refuses or fails a read
            // simply has nothing for that representation.
            read = null;
        }

        if (read is not null)
        {
            _data[format] = read;
        }

        return read;
    }

    /// <summary>Adds or replaces one representation. A null value removes it.</summary>
    /// <param name="format">The format to write.</param>
    /// <param name="value">The value, or null to remove the format.</param>
    public void SetData(DataFormat format, object? value)
    {
        if (value is null)
        {
            _data.Remove(format);
            _resolved.Remove(format);
            _formats.Remove(format);
            _order.Remove(format);
        }
        else
        {
            AddFormat(format);
            _data[format] = value;
        }
    }

    /// <summary>The text, or null when the object carries none.</summary>
    public string? GetText() => GetData(DataFormats.Text) as string;

    /// <summary>Sets the text. A null value removes it.</summary>
    /// <param name="text">The text.</param>
    public void SetText(string? text) => SetData(DataFormats.Text, text);

    /// <summary>The HTML fragment, or null when the object carries none.</summary>
    public string? GetHtml() => GetData(DataFormats.Html) as string;

    /// <summary>Sets the HTML fragment. A null value removes it.</summary>
    /// <param name="html">The fragment.</param>
    public void SetHtml(string? html) => SetData(DataFormats.Html, html);

    /// <summary>The RTF document, or null when the object carries none.</summary>
    public string? GetRtf()
    {
        return GetData(DataFormats.Rtf) switch
        {
            string text => text,
            byte[] bytes => System.Text.Encoding.UTF8.GetString(bytes),
            _ => null,
        };
    }

    /// <summary>Sets the RTF document. A null value removes it.</summary>
    /// <param name="rtf">The RTF text.</param>
    public void SetRtf(string? rtf) => SetData(DataFormats.Rtf, rtf);

    /// <summary>The PNG image bytes, or null when the object carries no image.</summary>
    public byte[]? GetImagePng() => GetData(DataFormats.ImagePng) as byte[];

    /// <summary>Sets the image from PNG bytes. A null or empty array removes it.</summary>
    /// <param name="png">The PNG bytes.</param>
    public void SetImagePng(byte[]? png)
    {
        if (png is { Length: > 0 })
        {
            SetData(DataFormats.ImagePng, (byte[])[.. png]);
        }
        else
        {
            SetData(DataFormats.ImagePng, null);
        }
    }

    /// <summary>
    /// Decodes the PNG image. The caller owns the returned bitmap and must dispose it.
    /// </summary>
    /// <returns>The decoded bitmap, or null when the object carries no valid image.</returns>
    public SKBitmap? GetImage()
    {
        var png = GetImagePng();
        if (png is null)
        {
            return null;
        }

        try
        {
            return SKBitmap.Decode(png);
        }
        catch (Exception)
        {
            // Image bytes come from another application; invalid data must not crash.
            return null;
        }
    }

    /// <summary>The files being dragged, or an empty array when there are none.</summary>
    public string[] GetFiles() => GetData(DataFormats.FileDrop) as string[] ?? [];

    /// <summary>Sets the files being dragged. An empty sequence removes the format.</summary>
    /// <param name="paths">Full paths of the files.</param>
    public void SetFiles(IEnumerable<string>? paths)
    {
        string[] files = paths is null
            ? []
            : [.. paths.Where(path => !string.IsNullOrEmpty(path))];
        SetData(DataFormats.FileDrop, files.Length == 0 ? null : files);
    }

    /// <summary>The absolute URIs the drag carries, or an empty array when there are none.</summary>
    public string[] GetUris() => GetData(DataFormats.UriList) as string[] ?? [];

    /// <summary>Sets the URI list. An empty sequence removes the format.</summary>
    /// <param name="uris">Absolute URIs.</param>
    public void SetUris(IEnumerable<string>? uris)
    {
        string[] values = uris is null
            ? []
            : [.. uris.Where(uri => !string.IsNullOrWhiteSpace(uri))];
        SetData(DataFormats.UriList, values.Length == 0 ? null : values);
    }

    /// <summary>
    /// The dropped files, including virtual or promised files. Real files are described by their
    /// absolute path; virtual files stream through <see cref="DroppedFile.OpenRead"/>.
    /// </summary>
    public IReadOnlyList<DroppedFile> GetFilesOrPromises()
    {
        if (GetData(DataFormats.FilePromise) is DroppedFile[] promises && promises.Length > 0)
        {
            return promises;
        }

        var files = GetFiles();
        if (files.Length == 0)
        {
            return [];
        }

        var entries = new List<DroppedFile>(files.Length);
        foreach (var path in files)
        {
            entries.Add(DroppedFile.FromPath(path));
        }

        return entries;
    }

    /// <summary>Reads a representation as raw bytes, converting text to UTF-8 when needed.</summary>
    /// <param name="format">The format to read.</param>
    /// <returns>The bytes, or null when the format is absent or has no byte form.</returns>
    public byte[]? GetBytes(DataFormat format)
    {
        return GetData(format) switch
        {
            byte[] bytes => bytes,
            string text => System.Text.Encoding.UTF8.GetBytes(text),
            _ => null,
        };
    }

    /// <summary>Sets a representation from raw bytes. A null or empty array removes it.</summary>
    /// <param name="format">The format to write.</param>
    /// <param name="bytes">The bytes.</param>
    public void SetBytes(DataFormat format, byte[]? bytes)
    {
        if (bytes is { Length: > 0 })
        {
            SetData(format, (byte[])[.. bytes]);
        }
        else
        {
            SetData(format, null);
        }
    }

    /// <summary>Creates a data object that carries only text.</summary>
    /// <param name="text">The text.</param>
    public static DataObject FromText(string text) => new(text);

    /// <summary>Creates a data object that carries plain text and an HTML fragment.</summary>
    /// <param name="text">The plain-text fallback, or null for HTML only.</param>
    /// <param name="html">The HTML fragment, or null for text only.</param>
    public static DataObject FromHtml(string? text, string? html)
    {
        var data = new DataObject();
        data.SetText(text);
        data.SetHtml(html);
        return data;
    }

    /// <summary>Creates a data object that carries a PNG image.</summary>
    /// <param name="png">The PNG bytes.</param>
    public static DataObject FromImagePng(byte[] png)
    {
        var data = new DataObject();
        data.SetImagePng(png);
        return data;
    }

    /// <summary>Creates a data object that carries a URI list.</summary>
    /// <param name="uris">The absolute URIs.</param>
    public static DataObject FromUris(IEnumerable<string> uris)
    {
        ArgumentNullException.ThrowIfNull(uris);
        var data = new DataObject();
        data.SetUris(uris);
        return data;
    }

    /// <summary>Creates a data object that carries only files.</summary>
    /// <param name="paths">Full paths of the files.</param>
    public static DataObject FromFiles(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        DataObject data = new();
        data.SetFiles(paths);
        return data;
    }

    /// <summary>Creates a data object backed by a platform source.</summary>
    internal static DataObject FromSource(IDataObjectSource source) => new(source);

    /// <summary>Releases the platform source, when there is one. Safe to call more than once.</summary>
    internal void Release()
    {
        if (_released)
        {
            return;
        }

        _released = true;

        if (_source is not null)
        {
            try
            {
                _source.Dispose();
            }
            catch (Exception)
            {
                // The drag is over; a source that fails to tear down must not escape.
            }
        }
    }

    private void AddFormat(DataFormat format)
    {
        if (_formats.Add(format))
        {
            _order.Add(format);
        }
    }
}

/// <summary>
/// The native-backed half of a <see cref="DataObject"/>: the formats a platform drag advertised and
/// a reader that fetches one representation on demand.
/// </summary>
internal interface IDataObjectSource : IDisposable
{
    /// <summary>The formats the source can provide. Reading them is not required to answer this.</summary>
    IReadOnlyCollection<DataFormat> Formats { get; }

    /// <summary>Reads one representation, or returns null when the source cannot produce it.</summary>
    object? Read(DataFormat format);
}
