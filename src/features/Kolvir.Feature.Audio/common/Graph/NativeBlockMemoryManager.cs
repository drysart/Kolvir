namespace Kolvir.Feature.Audio;

using System.Buffers;

/// <summary>
/// A <see cref="MemoryManager{T}"/> over the interleaved block, so a sink's
/// <c>ReadOnlyMemory&lt;byte&gt;</c> points into native memory rather than at a managed array.
/// </summary>
/// <remarks>
/// The sink's signature takes memory rather than a span because a write may be awaited, and a span
/// cannot cross an await. Memory over storage the garbage collector does not move needs a memory
/// manager to produce it, and this is that adapter: it exists so that the decision to keep every
/// buffer in native memory does not have to be unmade at the sink.
/// </remarks>
internal sealed unsafe class NativeBlockMemoryManager : MemoryManager<byte>
{
    private float* _pointer;
    private int _length;

    /// <summary>Wraps one block of native memory.</summary>
    /// <param name="pointer">The first byte of the block.</param>
    /// <param name="length">How many bytes it holds.</param>
    public NativeBlockMemoryManager(float* pointer, int length)
    {
        _pointer = pointer;
        _length = length;
    }

    /// <inheritdoc/>
    public override Span<byte> GetSpan() =>
        _pointer is null ? default : new Span<byte>(_pointer, _length);

    /// <inheritdoc/>
    public override MemoryHandle Pin(int elementIndex = 0) =>
        new(_pointer + elementIndex);

    /// <inheritdoc/>
    public override void Unpin()
    {
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        _pointer = null;
        _length = 0;
    }
}
