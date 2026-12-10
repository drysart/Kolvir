using System.Runtime.InteropServices;

namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// A sink that keeps every block it is given, so a test can assert on the samples a graph produced.
/// </summary>
/// <remarks>
/// It always has room unless a test says otherwise, so the realtime path under test never suspends:
/// the driver's fast path is taken every time and no asynchronous machinery is involved in a test at
/// all. That is what makes these tests deterministic without a clock, a thread or a wait.
/// </remarks>
internal sealed class RecordingSink : IPlatformSink
{
    private readonly List<byte[]> _blocks = [];
    private int _remaining;

    /// <summary>Why no stream could be opened, which a test sets to exercise the failure path.</summary>
    public string? Failure { get; set; }

    /// <summary>A measured latency, when a test wants the context to report one.</summary>
    public TimeSpan? OutputLatency { get; init; }

    /// <summary>The rate the context opened this sink at.</summary>
    public int Rate { get; init; }

    /// <summary>How many channels the context opened this sink at.</summary>
    public int Channels { get; init; }

    /// <summary>What the platform said the device mixes to, passed down by the engine.</summary>
    public ChannelLayout? Layout { get; init; }

    /// <summary>Every block written, in order.</summary>
    public IReadOnlyList<byte[]> Blocks => _blocks;

    /// <summary>How many blocks have been written.</summary>
    public int BlockCount => _blocks.Count;

    /// <summary>True once <see cref="Start"/> has been called.</summary>
    public bool Started { get; private set; }

    /// <summary>Makes the sink report a failed stream after this many more blocks, as a dead device does.</summary>
    /// <param name="blocks">How many blocks it still accepts.</param>
    public void FailAfter(int blocks) => _remaining = blocks + 1;

    public void Start() => Started = true;

    public bool TryWrite(ReadOnlyMemory<byte> block)
    {
        if (_remaining > 0 && --_remaining == 0)
        {
            Failure = "the device went away";
            return false;
        }

        _blocks.Add(block.ToArray());
        return true;
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> block, CancellationToken cancellationToken) =>
        new(TryWrite(block) ? Task.CompletedTask : Task.FromException(new InvalidOperationException("no room")));

    public void Stop()
    {
    }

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

    /// <summary>One channel of everything written, de-interleaved.</summary>
    /// <param name="channel">The channel to take.</param>
    public float[] Channel(int channel)
    {
        var interleaved = Floats();
        int channels = Math.Max(1, Channels);
        var samples = new float[interleaved.Length / channels];

        for (int frame = 0; frame < samples.Length; frame++)
        {
            samples[frame] = interleaved[(frame * channels) + channel];
        }

        return samples;
    }
}

/// <summary>One processor that allocates, which the debug guard is supposed to catch.</summary>
internal sealed class AllocatingProcessor : AudioProcessor
{
    public override TimeSpan TailTime => TimeSpan.Zero;

    public override void Process(in AudioQuantum quantum) => _ = new object();
}

/// <summary>One processor that allocates exactly once, on the first quantum the guard measures.</summary>
/// <remarks>
/// The guard tolerates a single quantum's allocation and fails the second in a row, because the
/// runtime makes one-off ones of its own. This is the processor that proves the tolerated half: the
/// third quantum is the first one measured, so its allocation has to be held rather than reported.
/// </remarks>
internal sealed class AllocatingOnceProcessor : AudioProcessor
{
    private int _quanta;

    public override TimeSpan TailTime => TimeSpan.Zero;

    public override void Process(in AudioQuantum quantum)
    {
        if (++_quanta == 3)
        {
            _ = new object();
        }
    }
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
    /// <param name="managed">
    /// True to render through the walk whatever the default names. A test that builds a bare core, or that
    /// compares a graph it built itself against the walk, is a test about the walk and has to say so.
    /// </param>
    public static (AudioContext Context, RecordingSink Sink) Realtime(
        int sampleRate = 48_000,
        int channels = 1,
        bool managed = false)
    {
        var sink = new RecordingSink { Rate = sampleRate, Channels = channels };
        var context = new AudioContext(
            new AudioContextOptions { SampleRate = sampleRate, ChannelCount = channels },
            created => new RealtimeDriver(created, manual: true, () => sink),
            managed
                ? created => new GraphRenderer(created, created.SampleRate, created.ChannelCount)
                : null);

        return (context, sink);
    }

    /// <summary>Renders a number of two-quantum blocks on the calling thread.</summary>
    /// <param name="context">The context to pump.</param>
    /// <param name="blocks">How many blocks.</param>
    public static void Pump(AudioContext context, int blocks) =>
        ((RealtimeDriver)context.Driver).Pump(blocks);

    /// <summary>Renders enough two-quantum blocks to cover a duration at the context's rate.</summary>
    /// <param name="context">The context to pump.</param>
    /// <param name="duration">How much audio to render.</param>
    public static void PumpFor(AudioContext context, TimeSpan duration)
    {
        int frames = (int)Math.Ceiling(duration.TotalSeconds * context.SampleRate);
        int blocks = (frames + (AudioGraphConstants.QuantaPerBlock * AudioGraphConstants.FramesPerQuantum) - 1) /
            (AudioGraphConstants.QuantaPerBlock * AudioGraphConstants.FramesPerQuantum);

        Pump(context, blocks);
    }
}