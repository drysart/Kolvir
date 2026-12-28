namespace Kolvir.Feature.DragDrop;

/// <summary>
/// Names one representation of the content being dragged or dropped.
/// </summary>
/// <remarks>
/// A format is a name plus, for the formats the library understands, a shape every backend knows
/// how to move between applications. <see cref="DataFormats"/> holds the well-known ones;
/// <see cref="DataFormats.Custom"/> names anything else, which stays inside the process
/// because no backend can describe it to another application.
/// </remarks>
public readonly struct DataFormat : IEquatable<DataFormat>
{
    private readonly string? _name;

    /// <summary>Names a format. Two formats are the same when their names match.</summary>
    /// <param name="name">The format name. Compared case-insensitively.</param>
    public DataFormat(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _name = name;
    }

    /// <summary>The format's name, or the empty string for an uninitialized value.</summary>
    public string Name => _name ?? string.Empty;

    /// <inheritdoc />
    public bool Equals(DataFormat other) =>
        string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is DataFormat other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Name);

    /// <inheritdoc />
    public override string ToString() => Name;

    /// <summary>
    /// True when both describe the same format name, which is compared case-insensitively.
    /// </summary>
    public static bool operator ==(DataFormat left, DataFormat right) => left.Equals(right);

    /// <summary>True when the two do not describe the same format name.</summary>
    public static bool operator !=(DataFormat left, DataFormat right) => !left.Equals(right);
}

/// <summary>The data formats the library itself understands.</summary>
/// <remarks>
/// <para>
/// The well-known formats are the ones a backend can carry between applications: plain text, an
/// HTML fragment, RTF, an image, web and file URIs, and local or promised files. Their shapes match
/// the canonical <see cref="ClipboardFormats"/> model where one exists: HTML is always a fragment
/// with any Windows CF_HTML envelope removed, and images are always PNG on read.
/// </para>
/// <para>
/// Anything else named with <see cref="Custom"/> carries raw bytes for a platform format the
/// library has no typed model for. A format reached through a platform drag (for example a
/// registered Windows format, a macOS pasteboard type or a GTK MIME type) is readable the same way
/// as an in-process object.
/// </para>
/// </remarks>
public static class DataFormats
{
    /// <summary>Plain text. The value is a <see cref="string"/>.</summary>
    public static DataFormat Text { get; } = new("Text");

    /// <summary>An HTML fragment, without any Windows CF_HTML envelope. The value is a <see cref="string"/>.</summary>
    public static DataFormat Html { get; } = new("Html");

    /// <summary>Rich Text Format bytes or text. The typed getter returns a <see cref="string"/>.</summary>
    public static DataFormat Rtf { get; } = new("Rtf");

    /// <summary>An image encoded as PNG. Other native image forms are converted to PNG on read.</summary>
    public static DataFormat ImagePng { get; } = new("ImagePng");

    /// <summary>
    /// Dragged or dropped local files. The value is a <see cref="string"/> array of absolute paths.
    /// </summary>
    public static DataFormat FileDrop { get; } = new("FileDrop");

    /// <summary>
    /// An RFC 2483 <c>text/uri-list</c> of absolute URIs, including <c>http(s):</c> and
    /// <c>file:</c> entries. The value is a <see cref="string"/> array.
    /// </summary>
    public static DataFormat UriList { get; } = new("UriList");

    /// <summary>
    /// Virtual or promised files. The value is a <see cref="DroppedFile"/> array; real dropped files
    /// stay available through <see cref="FileDrop"/>.
    /// </summary>
    public static DataFormat FilePromise { get; } = new("FilePromise");

    /// <summary>Names a format the library does not understand, for raw bytes or in-process drags.</summary>
    /// <param name="name">The format name.</param>
    public static DataFormat Custom(string name) => new(name);
}
