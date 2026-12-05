namespace Kolvir.Feature.Audio;

/// <summary>
/// A sink that never opened: it carries the reason and consumes nothing.
/// </summary>
/// <remarks>
/// The alternative would be throwing out of the platform half, which this feature refuses: a machine
/// without sound is a normal machine, and a context renders into silence with a diagnostic rather
/// than failing. It is also what makes "a device that vanished between enumeration and playback"
/// the same code path as "this machine has no sound at all".
/// </remarks>
internal sealed class FailedSink(string reason) : IPlatformSink
{
    /// <inheritdoc/>
    public string? Failure => reason;

    /// <inheritdoc/>
    public TimeSpan? OutputLatency => null;

    /// <inheritdoc/>
    public void Start()
    {
    }

    /// <inheritdoc/>
    public bool TryWrite(ReadOnlyMemory<byte> block) => false;

    /// <inheritdoc/>
    public ValueTask WriteAsync(ReadOnlyMemory<byte> block, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    /// <inheritdoc/>
    public void Stop()
    {
    }

    /// <inheritdoc/>
    public void Dispose()
    {
    }
}
