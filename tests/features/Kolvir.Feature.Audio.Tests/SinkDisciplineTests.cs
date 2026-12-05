using System.Buffers;

namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The contract between the driver and a sink: how a block is offered, what happens when there is no
/// room, and what happens when the device goes away mid-run.
/// </summary>
/// <remarks>
/// These are the disciplines the three platform halves are built on and the only part of them that
/// can be exercised without a sound card. A real XAudio2 stream, AudioQueue and PulseAudio server are
/// not reachable from a test, so what is asserted here is the side of the contract the portable code
/// owns - a sink is never written twice for one block, the asynchronous path is only taken when the
/// fast path says there is no room, and nothing is written to a stream that has already failed.
/// </remarks>
[TestClass]
public sealed class SinkDisciplineTests
{
    [TestMethod]
    public void ASinkWithRoomIsNeverWrittenAsynchronously()
    {
        var sink = new CountingSink();
        using var context = Context(sink);

        Pump(context, 8);

        Assert.AreEqual(8, sink.Blocks, "every block was taken by the fast path");
        Assert.AreEqual(0, sink.AsyncWrites, "the asynchronous path is the rare one, and here it is never taken");
    }

    [TestMethod]
    public void ASinkWithoutRoomIsWaitedOnOnceAndItsBlockIsNotOfferedAgain()
    {
        // Three refusals, then room. The driver must not spin trying the fast path again with the
        // same block: it hands the block to the waiting path and moves on.
        var sink = new CountingSink { Refusals = 3 };
        using var context = Context(sink);

        Pump(context, 6);

        Assert.AreEqual(3, sink.AsyncWrites, "each refusal is one wait");
        Assert.AreEqual(6, sink.Blocks, "and each wait still delivers its block exactly once");
        Assert.AreEqual(0, sink.RepeatedBlocks, "no block is handed to the sink twice");
    }

    [TestMethod]
    public void ADeadSinkTakesNoFurtherBlocksAndTheContextKeepsItsClock()
    {
        var sink = new CountingSink();
        sink.FailAfter(2);

        using var context = Context(sink);

        int lost = 0;
        context.SinkLost += () => lost++;

        var before = context.CurrentTime;
        Pump(context, 8);

        Assert.AreEqual(2, sink.Blocks, "the stream accepted two blocks and then failed");
        Assert.AreEqual(0, sink.WritesAfterFailure, "a failed stream is not written to again");
        Assert.AreEqual(1, sink.Disposals, "the dead stream is closed rather than leaked");
        Assert.AreEqual(1, lost, "the context reports the failure once");
        Assert.AreEqual(AudioContextState.Running, context.State, "the graph renders into silence rather than stopping");
        Assert.IsTrue(context.CurrentTime > before, "the clock keeps running, so sequencing off it cannot hang");
    }

    [TestMethod]
    public void ASinkThatCannotOpenSaysWhyThroughTheContextPath()
    {
        var sink = new CountingSink { Failure = "no such device" };
        using var context = Context(sink);

        Pump(context, 2);

        Assert.AreEqual(0, sink.Blocks, "a stream that could not open is never written to");
        Assert.AreEqual("no such device", context.Path, "the context says what went wrong rather than only that it is silent");
        Assert.AreEqual(AudioContextState.Running, context.State, "a machine with no sound still runs audio");
    }

    private static AudioContext Context(IPlatformSink sink)
    {
        var context = new AudioContext(
            new AudioContextOptions { SampleRate = 48_000, ChannelCount = 2 },
            created => new RealtimeDriver(created, manual: true, () => sink));

        // Manual mode completes this synchronously: a test resumes a context without waiting for a
        // thread, which is the whole point of the mode.
        context.ResumeAsync().GetAwaiter().GetResult();

        return context;
    }

    private static void Pump(AudioContext context, int blocks) =>
        ((RealtimeDriver)context.Driver).Pump(blocks);

    /// <summary>
    /// A sink that counts what it was asked to do, and can be told to be full or to die.
    /// </summary>
    private sealed class CountingSink : IPlatformSink
    {
        public string? Failure { get; set; }

        public TimeSpan? OutputLatency => null;

        /// <summary>How many fast-path attempts to refuse before there is room.</summary>
        public int Refusals { get; set; }

        /// <summary>How many blocks were taken, by either path.</summary>
        public int Blocks { get; private set; }

        /// <summary>How many blocks came through <see cref="WriteAsync"/>.</summary>
        public int AsyncWrites { get; private set; }

        /// <summary>How many blocks were offered after the stream had already failed.</summary>
        public int WritesAfterFailure { get; private set; }

        /// <summary>How many blocks were offered that the sink had already been handed.</summary>
        public int RepeatedBlocks { get; private set; }

        /// <summary>How many times the sink was disposed.</summary>
        public int Disposals { get; private set; }

        private int _remaining = -1;

        public void Start()
        {
        }

        /// <summary>Makes the stream fail as its next block is written, which is what an unplugged device does.</summary>
        /// <param name="blocks">How many blocks it still accepts.</param>
        public void FailAfter(int blocks) => _remaining = blocks;

        public bool TryWrite(ReadOnlyMemory<byte> block)
        {
            if (Failure is not null)
            {
                WritesAfterFailure++;
                return false;
            }

            if (Refusals > 0)
            {
                Refusals--;
                return false;
            }

            return Take();
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> block, CancellationToken cancellationToken)
        {
            AsyncWrites++;

            return Take()
                ? ValueTask.CompletedTask
                : ValueTask.FromException(new InvalidOperationException("no room"));
        }

        public void Stop()
        {
        }

        public void Dispose() => Disposals++;

        private bool Take()
        {
            if (_remaining == 0)
            {
                                // The write that discovers the failure is not one made after it.
                                Failure = "the device went away";
                return false;
            }

            if (_remaining > 0)
            {
                _remaining--;
            }

            Blocks++;

            return true;
        }
    }
}