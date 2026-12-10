namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// Nodes describing themselves, and a native graph built out of those descriptions.
/// </summary>
/// <remarks>
/// This is the half of the switchover that runs on the application's thread: a node says what it is,
/// and a native graph constructs it. The point of the cases is that the description is not decoration
/// - the same node classes, with their parameters scheduled exactly as an application would, produce
/// the same block through the native graph as through the managed walk.
/// </remarks>
[TestClass]
public sealed class NativeAudioGraphTests
{
    private const int Rate = 48_000;

    [TestMethod]
    public void TheNodesTheGraphPageBuildsDescribeThemselves()
    {
        // The demo's own node set, because it is the first one that has to run natively. A node with
        // no description would be a node the native renderer has to refuse, so this is the row that
        // says the refusal is not the normal case.
        using var context = new AudioContext(new AudioContextOptions { SampleRate = Rate, ChannelCount = 2 });

        Assert.AreEqual(
            KolvirAudioAbi.NodeGain,
            Core(new GainNode(context)).Native?.Kind,
            "a gain");

        Assert.AreEqual(
            KolvirAudioAbi.NodeConstant,
            Core(new ConstantSourceNode(context)).Native?.Kind,
            "a constant source");

        Assert.AreEqual(
            KolvirAudioAbi.NodeBiquad,
            Core(new BiquadFilterNode(context)).Native?.Kind,
            "a biquad");

        Assert.AreEqual(
            KolvirAudioAbi.NodeOscillator,
            Core(new OscillatorNode(context)).Native?.Kind,
            "an oscillator");

        var analyser = Core(new AnalyserNode(context)).Native;

        Assert.AreEqual(KolvirAudioAbi.NodeAnalyser, analyser?.Kind, "an analyser");
        Assert.AreEqual(
            2048,
            ((AnalyserNodeSpec)analyser!).Size,
            "and it carries the transform it was built with, which is not the kind's business");
    }

    [TestMethod]
    public void ADescribedGraphRendersTheSameAsTheWalkedOne()
    {
        // The assertion the whole description exists for. One context builds the nodes once; the
        // native graph is built from their descriptions before anything is scheduled, which is the
        // order a renderer builds in - attach the sinks, then let the application automate.
        var sink = new RecordingSink { Rate = Rate, Channels = 1 };

        using var context = new AudioContext(
            new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 },
            created => new RealtimeDriver(created, manual: true, () => sink));

        var source = new ConstantSourceNode(context);
        var gain = new GainNode(context);

        using var native = NativeAudioGraph.Create(Rate, 1);

        int nativeSource = native.Build(Core(source));
        int nativeGain = native.Build(Core(gain));

        Assert.IsTrue(native.Connect(nativeSource, 0, nativeGain, 0), "constant into gain");
        Assert.IsTrue(native.Connect(nativeGain, 0, NativeAudioGraph.Destination, 0), "gain to the destination");

        // From here on the application schedules as it always does: the parameters forward to the
        // native graph and keep their own timeline, which is what the walked side renders.
        const double rampEnd = 128.0 / Rate;

        source.Offset.Value = 0.5f;
        gain.Gain.SetValueAtTime(0f, 0.0);
        gain.Gain.LinearRampToValueAtTime(1f, rampEnd);

        source.Connect(gain).Connect(context.Destination);
        source.Start();

        context.ResumeAsync().GetAwaiter().GetResult();
        TestGraph.Pump(context, 2);

        var walked = sink.Floats();
        var rendered = new float[walked.Length];

        native.Render(rendered.AsSpan(0, 256));
        native.Render(rendered.AsSpan(256, 256));

        CollectionAssert.AreEqual(walked, rendered, "a described graph against the walked one");

        // And it is not two silences agreeing: the ramp is over by frame 128, so the rest of the
        // block is a half at full gain.
        Assert.AreEqual(0.5f, rendered[200], 0f, "the sound is there, not just the agreement");

        Assert.AreEqual(512L, native.FramesRendered, "and the native clock counted the same frames");
    }

    [TestMethod]
    public void ANodeWithNoDescriptionIsRefusedRatherThanGuessedAt()
    {
        // A worklet is the one node whose construction is a callback rather than numbers, so it is the
        // one with no description yet. Building it has to fail at the call: a native renderer that
        // guessed would render the wrong node, which is the bug this port exists to make impossible.
        using var context = new AudioContext(new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 });
        var worklet = new AudioWorkletNode<NoopProcessor>(context, static () => new NoopProcessor());

        Assert.IsNull(Core(worklet).Native, "a worklet has no description yet");

        using var native = NativeAudioGraph.Create(Rate, 1);

        var refusal = Assert.ThrowsExactly<NotSupportedException>(() => native.Build(Core(worklet)));

        StringAssert.Contains(refusal.Message, "no native description", "and it says why");
    }

    private static AudioNodeCore Core(IAudioNode node) => ((IAudioNodeInternal)node).Core;

    /// <summary>A processor that writes nothing, for the node that exists to be refused.</summary>
    private sealed class NoopProcessor : AudioProcessor
    {
        public override TimeSpan TailTime => TimeSpan.Zero;

        public override void Process(in AudioQuantum quantum)
        {
        }
    }
}
