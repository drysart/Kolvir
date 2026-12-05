using System.Buffers;

namespace Kolvir.Feature.Audio;

/// <summary>
/// One output stream: open it, hand it blocks, close it.
/// </summary>
/// <remarks>
/// <para>
/// This is the whole platform surface of the processing graph, and it is deliberately much smaller
/// than the per-voice surface it replaces. A sink does not loop, pause, change volume, report a
/// position or detect an end - the graph does all of that once, in portable code - it opens at a
/// rate and a channel count and takes interleaved float blocks.
/// </para>
/// <para>
/// <b>Writing never blocks.</b> <see cref="TryWrite"/> says whether there is room right now, and
/// <see cref="WriteAsync"/> is the path taken when there is not: a pending write is completed by
/// the platform's own completion signal, and cancelled rather than waited out when a context
/// closes. That is what keeps a closing context from inheriting an unbounded wait on a device that
/// has stopped answering, and it is what makes a future single render thread for every device a
/// scheduling change rather than a rewrite.
/// </para>
/// <para>
/// The memory a block is written from is native memory that the garbage collector does not move,
/// wrapped in a <see cref="MemoryManager{T}"/> so that a write can be awaited without copying.
/// </para>
/// </remarks>
internal interface IPlatformSink : IDisposable
{
    /// <summary>Why no stream could be opened, or null when one was.</summary>
    string? Failure { get; }

    /// <summary>The device's own latency, where the platform can measure it, and null where it cannot.</summary>
    TimeSpan? OutputLatency { get; }

    /// <summary>Starts consuming blocks, which is the moment the device begins to play.</summary>
    void Start();

    /// <summary>Writes one block if there is room for it now, without waiting.</summary>
    /// <param name="block">The interleaved float block: a whole number of quanta.</param>
    /// <returns>True when the block was taken, false when the caller must use <see cref="WriteAsync"/>.</returns>
    bool TryWrite(ReadOnlyMemory<byte> block);

    /// <summary>Writes one block, completing when the device has accepted it.</summary>
    /// <param name="block">The interleaved float block.</param>
    /// <param name="cancellationToken">Cancels a write that is no longer wanted.</param>
    /// <returns>A task that completes when the block is accepted or the write is cancelled.</returns>
    ValueTask WriteAsync(ReadOnlyMemory<byte> block, CancellationToken cancellationToken);

    /// <summary>Stops consuming blocks, without discarding what has already been written.</summary>
    void Stop();
}
