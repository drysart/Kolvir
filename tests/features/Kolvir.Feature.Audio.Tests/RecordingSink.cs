using System.Runtime.InteropServices;

namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// A sink that keeps every block it is given, so a test can assert on the samples a graph produced.
/// </summary>
/// <remarks>
/// It always has room, so the realtime path under test never suspends: the driver's fast path is
/// taken every time and no asynchronous machinery is involved in a test at all. That is what makes
/// these tests deterministic without a clock, a thread or a wait.
/// </remarks>
internal sealed class RecordingSink : IPlatformSink
{
    private readonly List<byte[]> _blocks = [];

    /// <summary>Why no stream could be opened, which a test sets to exercise the failure path.</summary>
    public string? Failure { get; init; }

    /// <summary>A measured latency, when a test wants the context to report one.</summary>
    public TimeSpan? OutputLatency { get; init; }

    /// <summary>Every block written, in order.</summary>
    public IReadOnlyList<byte[]> Blocks => _blocks;

    /// <summary>True once <see cref="Start"/> has been called.</summary>
    public bool Started { get; private set; }

    public void Start() => Started = true;

    public bool TryWrite(ReadOnlyMemory<byte> block)
    {
        _blocks.Add(block.ToArray());
        return true;
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> block, CancellationToken cancellationToken)
    {
        TryWrite(block);
        return ValueTask.CompletedTask;
    }

    public void Stop() => Started = false;

    public void Dispose()
    {
    }

    /// <summary>Every sample written, block by block, interleaved by channel.</summary>
    public float[] Floats()
    {
        int total = 0;

        foreach (var block in _blocks)
        {
            total += block.Length;
        }

        var bytes = new byte[total];
        int offset = 0;

        foreach (var block in _blocks)
        {
            block.CopyTo(bytes, offset);
            offset += block.Length;
        }

        return MemoryMarshal.Cast<byte, float>(bytes).ToArray();
    }
}

/// <summary>One processor that allocates, which the debug guard is supposed to catch.</summary>
internal sealed class AllocatingProcessor : AudioProcessor
{
    public override TimeSpan TailTime => TimeSpan.Zero;

    public override void Process(in AudioQuantum quantum) => _ = new object();
}

/// <summary>One processor that throws, which the renderer is supposed to contain.</summary>
internal sealed class ThrowingProcessor : AudioProcessor
{
    public override TimeSpan TailTime => TimeSpan.Zero;

    public override void Process(in AudioQuantum quantum) =>
        throw new InvalidOperationException("this processor is a deliberate mistake");
}

/// <summary>The contexts these tests render through, built so that nothing races.</summary>
internal static class TestGraph
{
    /// <summary>A realtime context whose driver only renders when the test asks it to.</summary>
    /// <param name="sampleRate">The rate to render at.</param>
    /// <param name="channels">How many channels the output has.</param>
    public static (AudioContext Context, RecordingSink Sink) Realtime(int sampleRate = 48_000, int channels = 1)
    {
        var sink = new RecordingSink();
        var context = new AudioContext(
            new AudioContextOptions { SampleRate = sampleRate, ChannelCount = channels },
            created => new RealtimeDriver(created, manual: true, () => sink));

        return (context, sink);
    }

    /// <summary>Renders a number of two-quantum blocks on the calling thread.</summary>
    /// <param name="context">The context to pump.</param>
    /// <param name="blocks">How many blocks.</param>
    public static void Pump(AudioContext context, int blocks) =>
        ((RealtimeDriver)context.Driver).Pump(blocks);
}
