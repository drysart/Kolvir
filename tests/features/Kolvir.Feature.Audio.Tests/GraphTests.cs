using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The graph itself: what it renders, what it refuses to be wired into, and what it does when a node
/// misbehaves.
/// </summary>
/// <remarks>
/// Rendering is stepped, never waited for: an offline context is rendered by one loop on the test's
/// own thread, and a realtime context is pumped a block at a time by <see cref="TestGraph.Pump"/>.
/// Nothing here sleeps, reads a clock, or depends on how fast the machine is.
/// </remarks>
[TestClass]
public sealed class GraphTests
{
    private const int Rate = 48_000;

    [TestMethod]
    public void AGainOfAConstantRendersTheProductInEveryFrame()
    {
        using var context = new OfflineAudioContext(1, 256, Rate);
        var source = new ConstantSourceNode(context);
        source.Start();
        var gain = new GainNode(context);

        source.Offset.Value = 1f;
        gain.Gain.Value = 0.25f;
        source.Connect(gain).Connect(context.Destination);

        using var rendered = context.RenderToBuffer();
        var samples = rendered.GetChannelData(0);

        for (int frame = 0; frame < samples.Length; frame++)
        {
            Assert.AreEqual(0.25f, samples[frame], 0f, $"frame {frame}");
        }
    }

    [TestMethod]
    public void AConstantSourceRendersItsOffset()
    {
        using var context = new OfflineAudioContext(1, 128, Rate);
        var source = new ConstantSourceNode(context);
        source.Start();

        source.Offset.Value = 0.75f;
        source.Connect(context.Destination);

        using var rendered = context.RenderToBuffer();
        var samples = rendered.GetChannelData(0);

        Assert.AreEqual(0.75f, samples[0], 0f);
        Assert.AreEqual(0.75f, samples[^1], 0f);
    }

    [TestMethod]
    public void AnOfflineRenderIsExactlyTheLengthItWasAskedFor()
    {
        using var context = new OfflineAudioContext(1, 300, Rate);
        var source = new ConstantSourceNode(context);
        source.Start();

        source.Connect(context.Destination);

        using var rendered = context.RenderToBuffer();

        Assert.AreEqual(300, rendered.Length, "a quantum boundary is not a reason to render more than asked");
    }

    [TestMethod]
    public void StartRenderingReturnsTheSameBufferTheSynchronousLoopProduces()
    {
        using var context = new OfflineAudioContext(1, 200, Rate);
        var source = new ConstantSourceNode(context);
        source.Start();

        source.Offset.Value = 0.5f;
        source.Connect(context.Destination);

        using var rendered = context.StartRenderingAsync().GetAwaiter().GetResult();

        Assert.AreEqual(200, rendered.Length);
        Assert.AreEqual(0.5f, rendered.GetChannelData(0)[199], 0f);
    }

    [TestMethod]
    public void AMonoSourceBecomesEveryChannelOfAStereoDestination()
    {
        using var context = new OfflineAudioContext(2, 128, Rate);
        var source = new ConstantSourceNode(context);
        source.Start();

        source.Offset.Value = 0.5f;
        source.Connect(context.Destination);

        using var rendered = context.RenderToBuffer();

        Assert.AreEqual(0.5f, rendered.GetChannelData(0)[64], 0f);
        Assert.AreEqual(0.5f, rendered.GetChannelData(1)[64], 0f, "the destination is where mono becomes stereo");
    }

    [TestMethod]
    public void AStereoBufferKeepsBothChannelsAtTheDestination()
    {
        // The destination is where a one-channel source becomes two identical channels, which is what
        // makes this a stereo test rather than a volume one: before a buffer source declared the
        // width of its own content, its output port was mono, only the left plane left it, and the
        // destination spread that plane across both speakers - so every stereo file played mono.
        using var context = new OfflineAudioContext(2, 128, Rate);
        using var buffer = new AudioBuffer(2, 128, Rate);

        buffer.GetChannelData(0).Fill(0.5f);
        buffer.GetChannelData(1).Fill(-0.25f);

        var source = new AudioBufferSourceNode(context, buffer);
        source.Start();
        source.Connect(context.Destination);

        using var rendered = context.RenderToBuffer();

        Assert.AreEqual(0.5f, rendered.GetChannelData(0)[64], 0f, "the left plane is the left channel");
        Assert.AreEqual(-0.25f, rendered.GetChannelData(1)[64], 0f, "and the right plane is the right channel");
    }

    [TestMethod]
    public void FanInIsSummedBeforeTheNodeThatReceivesIt()
    {
        using var context = new OfflineAudioContext(1, 128, Rate);
        var first = new ConstantSourceNode(context);
        first.Start();
        var second = new ConstantSourceNode(context);
        second.Start();
        var gain = new GainNode(context);

        first.Offset.Value = 0.25f;
        second.Offset.Value = 0.25f;
        first.Connect(gain);
        second.Connect(gain);
        gain.Connect(context.Destination);

        using var rendered = context.RenderToBuffer();

        Assert.AreEqual(0.5f, rendered.GetChannelData(0)[0], 1e-6f);
    }

    [TestMethod]
    public void AGainRampIsAppliedFrameByFrameRatherThanPerBlock()
    {
        var (context, sink) = TestGraph.Realtime();

        try
        {
            var source = new ConstantSourceNode(context);
            source.Start();
            var gain = new GainNode(context);

            source.Offset.Value = 1f;
            gain.Gain.SetValueAtTime(0f, 0.0);
            gain.Gain.LinearRampToValueAtTime(1f, 0.5);
            source.Connect(gain).Connect(context.Destination);

            context.ResumeAsync().GetAwaiter().GetResult();
            TestGraph.Pump(context, blocks: 1);

            var samples = sink.Floats();

            Assert.IsTrue(sink.Started, "the sink is started when the context starts running");
            Assert.AreEqual(256, samples.Length, "one block is two quanta");
            Assert.AreEqual(0f, samples[0], 1e-6f);
            Assert.AreEqual(64f / 24_000f, samples[64], 1e-6f);
            Assert.AreEqual(255f / 24_000f, samples[255], 1e-6f);
        }
        finally
        {
            context.Dispose();
        }
    }

    [TestMethod]
    public void CurrentTimeCountsFramesRendered()
    {
        var (context, _) = TestGraph.Realtime();

        try
        {
            Assert.AreEqual(0d, context.CurrentTime, "a suspended context has rendered nothing");

            context.ResumeAsync().GetAwaiter().GetResult();
            TestGraph.Pump(context, blocks: 2);

            Assert.AreEqual(512d / Rate, context.CurrentTime, 1e-9, "two blocks are 512 frames");
        }
        finally
        {
            context.Dispose();
        }
    }

    [TestMethod]
    public void DisconnectingSilencesTheChain()
    {
        using var context = new OfflineAudioContext(1, 128, Rate);
        var source = new ConstantSourceNode(context);
        source.Start();
        var gain = new GainNode(context);

        source.Offset.Value = 1f;
        source.Connect(gain).Connect(context.Destination);
        source.Disconnect(gain);

        using var rendered = context.RenderToBuffer();

        Assert.AreEqual(0f, rendered.GetChannelData(0)[0], 0f);
    }

    [TestMethod]
    public void ConnectingACycleIsRefused()
    {
        using var context = new AudioContext();
        var first = new GainNode(context);
        var second = new GainNode(context);

        first.Connect(second);

        Assert.ThrowsExactly<InvalidOperationException>(() => second.Connect(first));
    }

    [TestMethod]
    public void ConnectingANodeFromAnotherContextIsRefused()
    {
        using var context = new AudioContext();
        using var other = new AudioContext();
        var source = new GainNode(context);
        var foreign = new GainNode(other);

        Assert.ThrowsExactly<ArgumentException>(() => source.Connect(foreign));
    }

    [TestMethod]
    public void AnOutOfRangePortIsRefused()
    {
        using var context = new AudioContext();
        var source = new GainNode(context);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => source.Connect(context.Destination, output: 3));
    }

    [TestMethod]
    public void DisconnectingSomethingThatIsNotConnectedIsANoOp()
    {
        using var context = new AudioContext();
        var source = new GainNode(context);
        var destination = new GainNode(context);

        source.Disconnect(destination);

        Assert.AreEqual(0, context.DroppedCommands);
    }

#if DEBUG
    [TestMethod]
    public void ANodesAllocationIsCaughtByTheDebugGuard()
    {
        // The walk's guard, and the walk's message: a bare core has no description, so it cannot be
        // built natively at all. The same promise under the native renderer is a different assertion -
        // see TheAllocationGuardCoversTheApplicationsOwnCode.
        var (context, _) = TestGraph.Realtime(managed: true);

        try
        {
            var destination = ((IAudioNodeInternal)context.Destination).Core;
            var node = new AudioNodeCore(
                context,
                "AllocatingNode",
                1,
                1,
                new AllocatingProcessor(),
                [],
                ChannelCountMode.Max,
                1);

            node.Connect(destination, 0, 0);

            var failure = Assert.ThrowsExactly<InvalidOperationException>(() => TestGraph.Pump(context, blocks: 2));
            StringAssert.Contains(failure.Message, "AllocatingNode");
        }
        finally
        {
            context.Dispose();
        }
    }

    [TestMethod]
    public void OneQuantumThatAllocatedIsNotAFaultUntilTheNextOne()
    {
        // The other half of the guard's rule. A node that allocates while rendering does it every
        // quantum, so the second one is still the first chance to catch a regression - but a single
        // quantum can allocate for reasons that are the runtime's rather than the node's, and has:
        // the first quanta of a graph were measured at 368 bytes of binary-type resolution, and CI
        // has produced a 1224-byte one on a stream source that renders from a ring and calls
        // nothing that allocates. This processor allocates in the third quantum, which is the first
        // one the guard measures, and in none after it.
        var (context, _) = TestGraph.Realtime(managed: true);

        try
        {
            var destination = ((IAudioNodeInternal)context.Destination).Core;
            var node = new AudioNodeCore(
                context,
                "OnceAllocatingNode",
                1,
                1,
                new AllocatingOnceProcessor(),
                [],
                ChannelCountMode.Max,
                1);

            node.Connect(destination, 0, 0);

            // Two blocks is four quanta, and the guard starts at the third, so this covers the
            // allocation and the quantum after it. A third block says it stays quiet.
            TestGraph.Pump(context, blocks: 2);
            TestGraph.Pump(context, blocks: 1);
        }
        finally
        {
            context.Dispose();
        }
    }
#endif

    [TestMethod]
    public void AThrowingProcessorIsSilencedAndTakenOutOfTheGraph()
    {
        // "Taken out of the graph" is the walk's answer: it drops the node from the order and stops
        // calling it. A core built with no description only exists on the walk, so this says so.
        var (context, sink) = TestGraph.Realtime(managed: true);

        try
        {
            var destination = ((IAudioNodeInternal)context.Destination).Core;
            var broken = new AudioNodeCore(
                context,
                "ThrowingNode",
                1,
                1,
                new ThrowingProcessor(),
                [],
                ChannelCountMode.Max,
                1);

            broken.Connect(destination, 0, 0);

            var source = new ConstantSourceNode(context);
            source.Start();
            source.Offset.Value = 0.5f;
            source.Connect(context.Destination);

            context.ResumeAsync().GetAwaiter().GetResult();
            TestGraph.Pump(context, blocks: 2);

            Assert.AreEqual(1, context.Renderer.FaultCount, "one fault, not one per quantum");
            StringAssert.Contains(context.Renderer.LastFault!, "ThrowingNode");
            Assert.AreEqual(0.5f, sink.Floats()[^1], 1e-6f, "the rest of the graph keeps rendering");
        }
        finally
        {
            context.Dispose();
        }
    }

    [TestMethod]
    public void AFullRingDropsTheNewestCommandAndCountsIt()
    {
        var (context, _) = TestGraph.Realtime();

        try
        {
            for (int i = 0; i < CommandRing.Capacity + 8; i++)
            {
                context.Renderer.Commands.TryEnqueue(GraphCommand.Do(static _ => { }, context));
            }

            Assert.IsTrue(context.DroppedCommands > 0, "a render thread with no room must not block and must not throw");
        }
        finally
        {
            context.Dispose();
        }
    }

    [TestMethod]
    public void AClosedContextRefusesToRenderAgain()
    {
        var (context, _) = TestGraph.Realtime();
        var source = new ConstantSourceNode(context);
        source.Start();

        context.ResumeAsync().GetAwaiter().GetResult();
        context.CloseAsync().GetAwaiter().GetResult();

        Assert.AreEqual(AudioContextState.Closed, context.State);
        Assert.ThrowsExactly<ObjectDisposedException>(() => source.Connect(context.Destination));
        context.Dispose();
    }

    [TestMethod]
    public void AContextWithAThreadStartsAndStopsOnDemand()
    {
        // The only test that runs the real driver, and it waits on transitions rather than on the
        // clock: a resume completes when the thread has rendered something, and a suspend completes
        // when the thread has stopped, so neither assertion depends on how fast the machine is.
        using var context = new AudioContext();

        Assert.AreEqual(AudioContextState.Suspended, context.State);

        context.ResumeAsync().GetAwaiter().GetResult();

        Assert.AreEqual(AudioContextState.Running, context.State);
        Assert.IsTrue(context.CurrentTime > 0, "a running context has rendered at least one quantum");

        context.SuspendAsync().GetAwaiter().GetResult();

        Assert.AreEqual(AudioContextState.Suspended, context.State);

        double frozen = context.CurrentTime;
        Assert.AreEqual(frozen, context.CurrentTime, "a suspended context does not advance");

        context.CloseAsync().GetAwaiter().GetResult();

        Assert.AreEqual(AudioContextState.Closed, context.State);

        context.ResumeAsync().GetAwaiter().GetResult();

        Assert.AreEqual(
            AudioContextState.Closed,
            context.State,
            "a resume that arrives after a close is a no-op rather than a reopened context");
    }
}
