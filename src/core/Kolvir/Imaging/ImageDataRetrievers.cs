namespace Kolvir;

/// <summary>The default recipe for a path load: read the path again and decode it.</summary>
/// <remarks>
/// It works with any <see cref="IImageDataFactory"/>: a factory's own path overload returns a
/// self-contained image, whose source is transferred to the waiting <see cref="ImageData"/>. The
/// decode runs on a pool thread, because it is file I/O and CPU work proportional to the image's
/// pixel count.
/// </remarks>
internal sealed class PathImageDataRetriever : IImageDataRetriever
{
    private readonly IImageDataFactory _factory;
    private readonly string _path;
    private readonly IImageFormatOptions? _options;

    internal PathImageDataRetriever(IImageDataFactory factory, string path, IImageFormatOptions? options)
    {
        _factory = factory;
        _path = path;
        _options = options;
    }

    public bool CanRetrieve => true;

    public ValueTask<ImageData> RetrieveAsync(ImageRetrievalContext context, CancellationToken cancellationToken) =>
        new(Task.Run(Load, cancellationToken));

    private ImageData Load() =>
        _factory is ImageDataFactory concrete
            ? concrete.LoadPathOneShot(_path, _options)
            : _factory.LoadFromPath(_path, _options);
}

/// <summary>The recipe for the <see cref="ImageResidency.Encoded"/> level: decode the retained
/// bytes again.</summary>
/// <remarks>
/// The bytes are the original encoded data, so decoding goes through the same factory and the same
/// format providers that produced the image in the first place. It participates in deduplication
/// and metadata checks through <see cref="ImageData"/> like every other retriever.
/// </remarks>
internal sealed class EncodedBytesImageDataRetriever : IImageDataRetriever
{
    private readonly IImageDataFactory _factory;
    private readonly byte[] _bytes;
    private readonly string? _extensionHint;
    private readonly IImageFormatOptions? _options;

    internal EncodedBytesImageDataRetriever(
        IImageDataFactory factory,
        byte[] bytes,
        string? extensionHint,
        IImageFormatOptions? options)
    {
        _factory = factory;
        _bytes = bytes;
        _extensionHint = extensionHint;
        _options = options;
    }

    public bool CanRetrieve => true;

    public ValueTask<ImageData> RetrieveAsync(ImageRetrievalContext context, CancellationToken cancellationToken) =>
        new(Task.Run(Decode, cancellationToken));

    private ImageData Decode() =>
        _factory is ImageDataFactory concrete
            ? concrete.LoadBytesOneShot(_bytes, _extensionHint, _options)
            : _factory.LoadFromBytes(_bytes, _options);
}
