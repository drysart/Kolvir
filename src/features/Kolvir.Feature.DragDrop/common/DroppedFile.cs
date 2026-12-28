namespace Kolvir.Feature.DragDrop;

/// <summary>
/// One file a drag carries: either a real file on disk, described by its path, or a virtual file
/// the source renders on demand.
/// </summary>
/// <remarks>
/// Real files stay paths so a large drag never materializes its contents. Virtual files - the
/// promises browsers and mail clients offer - stream through <see cref="OpenRead"/> instead.
/// </remarks>
public sealed class DroppedFile
{
    private readonly Func<Stream>? _open;

    /// <summary>Describes one dropped file.</summary>
    /// <param name="name">The file name the source gave.</param>
    /// <param name="localPath">The absolute path on disk, or null for a virtual file.</param>
    /// <param name="length">The size in bytes, when the source reported one.</param>
    /// <param name="mediaType">The media type, when the source reported one.</param>
    /// <param name="openRead">Opens the contents of a virtual file.</param>
    public DroppedFile(
        string name,
        string? localPath = null,
        long? length = null,
        string? mediaType = null,
        Func<Stream>? openRead = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        LocalPath = localPath;
        Length = length;
        MediaType = mediaType;
        _open = openRead;
    }

    /// <summary>The file name the source gave.</summary>
    public string Name { get; }

    /// <summary>The absolute local path, or null for a virtual file.</summary>
    public string? LocalPath { get; }

    /// <summary>The size in bytes, when known.</summary>
    public long? Length { get; }

    /// <summary>The media type, when known.</summary>
    public string? MediaType { get; }

    /// <summary>True when the file has no local path and is rendered on demand.</summary>
    public bool IsVirtual => string.IsNullOrEmpty(LocalPath);

    /// <summary>Opens the file's contents for reading.</summary>
    /// <returns>A stream the caller owns and disposes.</returns>
    public Stream OpenRead()
    {
        if (!string.IsNullOrEmpty(LocalPath))
        {
            return File.OpenRead(LocalPath);
        }

        if (_open is not null)
        {
            return _open();
        }

        throw new InvalidOperationException($"The dropped file '{Name}' has no readable content.");
    }

    /// <summary>Describes a real file on disk from its absolute path.</summary>
    internal static DroppedFile FromPath(string path)
    {
        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(name))
        {
            name = path;
        }

        return new DroppedFile(name, localPath: path);
    }
}
