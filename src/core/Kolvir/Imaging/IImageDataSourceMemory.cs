namespace Kolvir;

/// <summary>
/// Optional companion interface for an <see cref="IImageDataSource"/> that knows how much decoded
/// pixel memory it holds - for example an animated source holding every frame.
/// </summary>
/// <remarks>
/// A source that does not implement this is accounted for as one frame at its natural size:
/// <c>width * height * 4</c> bytes. This is an estimate for budgeting, not an exact measurement.
/// </remarks>
public interface IImageDataSourceMemory
{
    /// <summary>Approximate bytes of decoded pixel memory the source currently holds.</summary>
    long DecodedByteSize { get; }
}
