namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The queue between an application thread and the render thread, as an application sees it.
/// </summary>
/// <remarks>
/// <para>
/// Everything that changes a native graph goes through this queue: adding a node, making an edge,
/// setting a parameter. So these are the tests that would fail if the queue lost a command, applied one
/// twice, or let the two threads corrupt each other - and the last of them does exactly that, on two
/// real threads, because a single-threaded test cannot say anything about a race.
/// </para>
/// <para>
/// What a mutation is *not* is immediate. A command becomes a change at the next quantum boundary, which
/// is the property that makes the graph a graph a listener heard all of rather than half of.
/// </para>
/// </remarks>
[TestClass]
public sealed class CommandRingTests
{
    private const int SampleRate = 48_000;
    private const int Frames = 512;

    [TestMethod]
    public void AChangeWaitsForAQuantumBoundary()
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = Create();

        var source = graph.AddNode(KolvirAudioAbi.NodeConstant);
        graph.Connect(source, KolvirAudioGraph.Destination);
        graph.SetValue(source, KolvirAudioAbi.NodeParam, 0.5f);
        graph.StartSource(source, 0.0);

        Assert.AreEqual(4u, graph.PendingCommands, "the node, the edge, the value and the start are all queued");

        var output = new float[Frames];
        graph.Render(output);

        Assert.AreEqual(0u, graph.PendingCommands, "the quantum applied them");
        Assert.AreEqual(0.5f, output[0], 1e-7f, "and the value is what the node writes");
    }

    [TestMethod]
    public void ACommandNamingANodeThatDoesNotExistIsRefusedRatherThanGuessedAt()
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = Create();
        var source = graph.AddNode(KolvirAudioAbi.NodeConstant);

        // The edge is queued, so the control side cannot reject it; the render side refuses it and
        // counts it, which is the difference between "dropped under load" and "asked for nonsense".
        Assert.IsTrue(graph.Connect(source, 99), "the queue took it");

        var output = new float[Frames];
        graph.Render(output);

        Assert.AreEqual(1UL, graph.RefusedCommands, "the render thread refused it");
        Assert.AreEqual(0UL, graph.DroppedCommands, "and it was not a queue overflow");
    }

    [TestMethod]
    public void AFullQueueDropsAndCountsRatherThanGrowing()
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = Create();
        var source = graph.AddNode(KolvirAudioAbi.NodeConstant);

        // The registration already sits in the queue, and the queue holds 255 of its 256 slots - the
        // last one is the marker that makes "empty" and "full" different states.
        var occupied = graph.PendingCommands;
        var room = 255u - occupied;

        var accepted = 0u;

        for (var i = 0; i < room + 50u; i++)
        {
            if (graph.SetValue(source, KolvirAudioAbi.NodeParam, 0.5f))
            {
                accepted++;
            }
        }

        // Beyond its capacity the newest command is dropped and counted, which is what a render thread
        // with a deadline must do rather than blocking on the caller.
        Assert.AreEqual(room, accepted, "what the queue had room for");
        Assert.AreEqual(50UL, graph.DroppedCommands, "and every refusal was counted");
    }

    [TestMethod]
    public void AnApplicationThreadCanScheduleWhileTheRenderThreadRenders()
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = Create();

        var source = graph.AddNode(KolvirAudioAbi.NodeConstant);
        var gain = graph.AddNode(KolvirAudioAbi.NodeGain);

        graph.Connect(source, gain);
        graph.Connect(gain, KolvirAudioGraph.Destination);
        graph.SetValue(source, KolvirAudioAbi.NodeParam, 1.0f);
        graph.SetValue(gain, KolvirAudioAbi.NodeParam, 0.5f);

        var finished = 0;
        long dropped = 0;

        var application = new Thread(() =>
        {
            for (var i = 0; i < 20_000; i++)
            {
                // Many of the writes are refused, because this thread assigns twenty thousand times
                // against a handful of quanta. A refusal is the queue working, not the queue failing.
                if (!graph.SetValue(gain, KolvirAudioAbi.NodeParam, (i % 100) / 200.0f))
                {
                    Interlocked.Increment(ref dropped);
                }
            }

            Volatile.Write(ref finished, 1);
        });

        application.Start();

        var output = new float[Frames];

        while (Volatile.Read(ref finished) == 0)
        {
            graph.Render(output);
        }

        application.Join();

        // What a race would look like: a torn walk, a plane read half-written, a node that lost its
        // kind. Every frame has to be a number a constant through a gain in [0, 1] could produce.
        for (var frame = 0; frame < Frames; frame++)
        {
            Assert.IsTrue(float.IsFinite(output[frame]), $"frame {frame} was not a number");
            Assert.IsTrue(
                output[frame] >= 0f && output[frame] <= 1f,
                $"frame {frame} was {output[frame]}, which no gain in [0, 1] can produce");
        }

        Assert.AreEqual(
            graph.DroppedCommands,
            unchecked((ulong)dropped),
            "the drop count the caller saw and the count the graph reports have to agree");
        Assert.AreEqual(0UL, graph.RefusedCommands, "nothing was asked for that does not exist");
    }

    private static KolvirAudioGraph Create()
    {
        var graph = KolvirAudioGraph.Create(SampleRate, 1, nodeCapacity: 16);
        Assert.IsNotNull(graph, "the graph took its options");

        return graph;
    }
}
