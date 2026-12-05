using System.Diagnostics;

namespace Kolvir.Feature.Audio;

/// <summary>
/// The sink that consumes a block and produces nothing: the silent machine, and the context that
/// has no device yet.
/// </summary>
/// <remarks>
/// <para>
/// A null sink has infinite room, so <see cref="TryWrite"/> always takes the block. What it spends
/// instead of copying is <b>time</b>: it waits out each block's wall-clock duration, so that
/// <see cref="AudioContext.CurrentTime"/> advances at the rate the audio would have - which is what
/// makes a machine with no sound behave exactly like one with sound, and what lets an application
/// that sequences sounds off the context keep working on a build machine.
/// </para>
/// <para>
/// The wait is computed from an absolute deadline rather than from a fixed interval, so a late
/// block does not make the clock run slow: the next block is due when the frame count says it is,
/// whatever the scheduler did in between.
/// </para>
/// </remarks>
internal sealed class NullSink : IPlatformSink
{
    private readonly int _bytesPerFrame;
    private readonly int _sampleRate;
    private long _startTimestamp;
    private long _frames;
    private readonly bool _paced;
    private bool _pacing;
    private bool _started;

    /// <summary>Builds a sink that paces itself and discards.</summary>
    /// <param name="sampleRate">The rate the blocks are at, in Hz.</param>
    /// <param name="channels">How many channels each frame has.</param>
    /// <param name="paced">
    /// Whether it spends each block's time. A context driven by hand - a test, or a render that is
    /// being stepped - has no device to pace against, and waiting would only make it slow.
    /// </param>
    public NullSink(int sampleRate, int channels, bool paced = true)
    {
        _sampleRate = sampleRate;
        _bytesPerFrame = Math.Max(1, channels * sizeof(float));
        _paced = paced;
    }

    /// <inheritdoc/>
    public string? Failure => null;

    /// <inheritdoc/>
    public TimeSpan? OutputLatency => null;

    /// <inheritdoc/>
    public void Start() => _started = true;

    /// <inheritdoc/>
    public bool TryWrite(ReadOnlyMemory<byte> block)
    {
        _frames += block.Length / _bytesPerFrame;
        Pace();
        return true;
    }

    /// <inheritdoc/>
    public ValueTask WriteAsync(ReadOnlyMemory<byte> block, CancellationToken cancellationToken)
    {
        TryWrite(block);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public void Stop() => _started = false;

    /// <inheritdoc/>
    public void Dispose()
    {
    }

    private void Pace()
    {
        if (!_started || !_paced)
        {
            return;
        }

        if (!_pacing)
        {
            _pacing = true;
            _startTimestamp = Stopwatch.GetTimestamp();
            return;
        }

        double target = (double)_frames / _sampleRate;
        double elapsed = (double)(Stopwatch.GetTimestamp() - _startTimestamp) / Stopwatch.Frequency;
        double remaining = target - elapsed;

        if (remaining <= 0)
        {
            return;
        }

        int milliseconds = (int)(remaining * 1000);

        if (milliseconds > 0)
        {
            Thread.Sleep(milliseconds);
        }
    }
}
