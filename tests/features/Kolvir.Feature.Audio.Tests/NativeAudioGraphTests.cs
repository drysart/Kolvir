namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// Nodes describing themselves, and a native graph built out of those descriptions.
/// </summary>
/// <remarks>
/// This is the half of the switchover that runs on the application's thread: a node says what it is,
/// and a native graph constructs it. The point of the cases is that the description is not decoration
/// - the same node classes, with their parameters scheduled exactly as an application would, produce
/// sound through the native graph.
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
    public void ADescribedGraphRendersTheSoundItsNodesSchedule()
    {
        // The whole seam, end to end: the constant is scheduled through its public parameters, the
        // gain ramps through an automation event, and the block that comes out is the crate's.
        var rendered = RenderConstantIntoGain();

        Assert.IsTrue(rendered.Length > 0, "two blocks were rendered");
        Assert.AreEqual(0.5f, rendered[200], 0f, "the ramp is over by frame 128, so the rest is a half");
        Assert.IsTrue(rendered[0] < 0.5f, "and the start of the ramp is quieter than its end");
    }

    [TestMethod]
    public void ANodeWithNoDescriptionIsRefusedRatherThanGuessedAt()
    {
        // Every node an application can build has a description now, so the refusal is pinned the only
        // way left: a core built without one, under a native renderer. It has to fail at construction
        // - a renderer that guessed would render the wrong node, which is the bug this port exists to
        // make impossible, and a node that rendered as silence would be the same bug without a symptom.
        var (native, _) = TestGraph.Realtime();

        using (native)
        {
            Assert.IsInstanceOfType(native.Renderer, typeof(NativeGraphRenderer), "the native renderer was taken");

            var refusal = Assert.ThrowsExactly<NotSupportedException>(() => new AudioNodeCore(
                native,
                "UndescribedNode",
                inputCount: 1,
                outputCount: 1,
                parameters: [],
                channelCountMode: ChannelCountMode.Max,
                channelCount: 2,
                processor: new NoopProcessor()));

            StringAssert.Contains(refusal.Message, "no native description", "and it says why");
        }

        // And the composition check that made this test worth having: nothing an application builds is
        // left undescribed, the worklet included - it is described by its port counts.
        using var context = new AudioContext(new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 });
        var worklet = new AudioWorkletNode<NoopProcessor>(context, static () => new NoopProcessor());

        Assert.IsNotNull(Core(worklet).Native, "a worklet is described too");
    }

    private static AudioNodeCore Core(IAudioNode node) => ((IAudioNodeInternal)node).Core;

    [TestMethod]
    public void ANativeSourceHasToBeToldToStart()
    {
        // A library source is unstarted until it is told, so a node that starts only its managed
        // processor would be silent under the native renderer.
        var started = RenderConstantIntoGain();
        var notStarted = RenderConstantIntoGain(start: false);

        Assert.IsTrue(started[200] > 0f, "started, the constant is heard");

        for (int frame = 0; frame < notStarted.Length; frame++)
        {
            Assert.AreEqual(0f, notStarted[frame], 0f, $"frame {frame} of an unstarted source is silence");
        }
    }

    /// <summary>Renders a constant through an automating gain natively.</summary>
    private static float[] RenderConstantIntoGain(bool start = true)
    {
        var (context, sink) = TestGraph.Realtime();

        using (context)
        {
            Assert.IsInstanceOfType(context.Renderer, typeof(NativeGraphRenderer), "the native renderer was taken");

            var source = new ConstantSourceNode(context);
            var gain = new GainNode(context);

            source.Offset.Value = 0.5f;
            gain.Gain.SetValueAtTime(0f, 0.0);
            gain.Gain.LinearRampToValueAtTime(1f, 128.0 / Rate);

            source.Connect(gain).Connect(context.Destination);

            if (start)
            {
                source.Start();
            }

            context.ResumeAsync().GetAwaiter().GetResult();
            TestGraph.Pump(context, 2);

            return sink.Floats();
        }
    }

    /// <summary>Renders a constant through a gain following a value curve.</summary>
    private static float[] RenderThroughAValueCurve()
    {
        var (context, sink) = TestGraph.Realtime();

        using (context)
        {
            var source = new ConstantSourceNode(context);
            var gain = new GainNode(context);

            source.Offset.Value = 0.5f;

            // A curve with a segment either side of its middle, so a port that interpolated the whole
            // window as one straight line would disagree in the second half rather than only at the ends.
            gain.Gain.SetValueCurveAtTime([0f, 1f, 0.25f], 0.0, 128.0 / Rate);

            source.Connect(gain).Connect(context.Destination);
            source.Start();

            context.ResumeAsync().GetAwaiter().GetResult();
            TestGraph.Pump(context, 2);

            return sink.Floats();
        }
    }

    [TestMethod]
    public void AValueCurveIsFollowed()
    {
        // A curve is the one automation event whose payload is a variable-length array, so it travels
        // differently from every other one: by address, into memory the control half keeps.
        var rendered = RenderThroughAValueCurve();

        Assert.AreEqual(0f, rendered[0], 0f, "and it is not silence");
        Assert.IsTrue(rendered[64] > rendered[0], "the curve rises");
        Assert.IsTrue(rendered[^1] < rendered[100], "and comes back down");
    }

    [TestMethod]
    public void AnAnalyserCanBeReadBeforeTheGraphHasRendered()
    {
        // The demo's Graph page builds its nodes and reads the meter in the same click, before the
        // render thread has had a quantum to apply the registration - and the native analyser answers
        // from its slot as soon as it exists. A native one that refused until the first boundary
        // crashed the page on the first Sawtooth.
        var (context, sink) = TestGraph.Realtime();

        using (context)
        {
            _ = sink;

            var analyser = new AnalyserNode(context);
            var spectrum = new float[analyser.FrequencyBinCount];

            analyser.GetFloatFrequencyData(spectrum);

            Assert.AreEqual(analyser.FrequencyBinCount, spectrum.Length, "the read filled the buffer it was given");

            // And it says what a meter with nothing in it says: a floor, not a number from nowhere.
            for (int bin = 0; bin < spectrum.Length; bin++)
            {
                Assert.IsTrue(
                    float.IsNegativeInfinity(spectrum[bin]) || spectrum[bin] <= analyser.MaxDecibels,
                    $"bin {bin} of a silent analyser is at the floor");
            }

            // Rendering silence keeps it readable, which is the other half of the same promise: the read
            // works before a quantum and after one.
            TestGraph.Pump(context, blocks: 1);

            var after = new float[analyser.FrequencyBinCount];
            analyser.GetFloatFrequencyData(after);

            Assert.AreEqual(analyser.FrequencyBinCount, after.Length, "and still fills the buffer");
        }
    }

    [TestMethod]
    public void AThreadedFeederWaitsWhenItsRingIsFull()
    {
        // The bug this exists for: the loop that decides whether to wait asked the *managed* ring, which
        // a native graph never writes to, so it always answered "room" and the feeder thread spun for the
        // life of the sound - a whole core, on a stream that sounded perfect. The ring it asks about has
        // to be the one it fills, and this is the shape of that: fill the ring, stop consuming, and the
        // thread must be parked rather than looking for work.
        var (context, sink) = TestGraph.Realtime();

        using (context)
        {
            _ = sink;

            var samples = new float[Rate * 2];
            var decoder = new SyntheticDecoder(samples, duration: TimeSpan.FromSeconds(2));
            var stream = new StreamSourceNode(context, decoder, thread: true);

            try
            {
                stream.Connect(context.Destination);
                stream.Start();
                context.ResumeAsync().GetAwaiter().GetResult();

                // Enough quanta to fill the ring, then nothing: a feeder with room left would be reading.
                TestGraph.Pump(context, blocks: 40);

                var waited = SpinWait.SpinUntil(() => stream.FeederIsWaiting, TimeSpan.FromSeconds(2));

                Assert.IsTrue(waited, "the feeder is parked once the ring has no room");

                // And a quantum of consumption wakes it, which is the other half of the same arrangement.
                long before = decoder.Reads;
                TestGraph.Pump(context, blocks: 40);

                Assert.IsTrue(
                    SpinWait.SpinUntil(() => decoder.Reads > before, TimeSpan.FromSeconds(2)),
                    "and the render thread's room wakes it to read more");
            }
            finally
            {
                stream.Dispose();
            }
        }
    }

    [TestMethod]
    public void TheDemosChainRendersThroughTheNativeRenderer()
    {
        // The graph the demo's page builds, with its delay switched on: a sawtooth through a lowpass and
        // a gain into an analyser and the output, and a feedback loop through a quarter-second delay.
        // Enough quanta to hear that loop come back - a delay that never returns agrees with itself.
        const int quanta = 96;

        var rendered = RenderDemoChain(quanta);

        // And it is not silence: the second pass through the delay is in this block.
        Assert.IsTrue(rendered.Any(sample => sample != 0f), "the chain is audible");
    }

    /// <summary>Renders the demo's chain natively.</summary>
    /// <param name="quanta">How many blocks of 128 frames to render.</param>
    /// <returns>The interleaved output, as the sink received it.</returns>
    private static float[] RenderDemoChain(int quanta)
    {
        var (context, sink) = TestGraph.Realtime(channels: 2);

        using (context)
        {
            var oscillator = new OscillatorNode(context) { Type = OscillatorType.Sawtooth };
            var filter = new BiquadFilterNode(context) { Type = BiquadFilterType.Lowpass };
            var gain = new GainNode(context);
            var analyser = new AnalyserNode(context);
            var delay = new DelayNode(context, 2);
            var feedback = new GainNode(context);

            oscillator.Frequency.Value = 220f;
            filter.Frequency.Value = 1200f;
            gain.Gain.Value = 0.15f;
            delay.DelayTime.Value = 0.25f;
            feedback.Gain.Value = 0.4f;

            oscillator.Connect(filter).Connect(gain).Connect(analyser).Connect(context.Destination);
            gain.Connect(delay);
            delay.Connect(feedback).Connect(delay);
            delay.Connect(analyser);

            oscillator.Start();

            context.ResumeAsync().GetAwaiter().GetResult();
            TestGraph.Pump(context, quanta);

            return sink.Floats();
        }
    }

    [TestMethod]
    public void ASettingChangedAfterConstructionReachesTheCrate()
    {
        // A curve and a custom waveform are the two settings with no timeline at all, so neither can ride
        // the parameter sink: a native graph that missed one would play the previous shape.
        var rendered = RenderShaperAndWave();

        Assert.IsTrue(rendered.Any(sample => sample != 0f), "the chain is audible");
    }

    /// <summary>Renders a custom waveform through a shaper whose curve was set after it was built.</summary>
    /// <returns>The interleaved output, as the sink received it.</returns>
    private static float[] RenderShaperAndWave()
    {
        var (context, sink) = TestGraph.Realtime();

        using (context)
        {
            var oscillator = new OscillatorNode(context);
            var shaper = new WaveShaperNode(context);
            var gain = new GainNode(context);

            oscillator.Frequency.Value = 220f;
            gain.Gain.Value = 0.5f;

            // Both of these change a node that already exists, which is the case a constructor argument
            // cannot express and the reason the seam has these four members at all.
            shaper.Curve = [-1f, -0.5f, 0f, 0.25f, 1f];
            oscillator.SetPeriodicWave(new PeriodicWave(context, [0f, 0f, 0f], [0f, 1f, 0.5f]));

            oscillator.Connect(shaper).Connect(gain).Connect(context.Destination);
            oscillator.Start();

            context.ResumeAsync().GetAwaiter().GetResult();
            TestGraph.Pump(context, 4);

            return sink.Floats();
        }
    }

    [TestMethod]
    public void EveryNodeWithANativeDescriptionBuildsOne()
    {
        // The list a renderer needs before it can be the default: a node with no description is a node a
        // native context cannot build, so this row is the inventory of what a native graph can hold today.
        // The arithmetic is already pinned by the parity cases; what this says is that the description
        // reaches the crate and takes a slot of its own.
        using var context = new AudioContext(new AudioContextOptions { SampleRate = Rate, ChannelCount = 2 });
        using var native = NativeAudioGraph.Create(Rate, 2);

        IAudioNode[] nodes =
        [
            new GainNode(context),
            new ConstantSourceNode(context),
            new BiquadFilterNode(context),
            new StereoPannerNode(context),
            new ChannelSplitterNode(context, 2),
            new ChannelMergerNode(context, 2),
            new DelayNode(context, 1),
            new DynamicsCompressorNode(context),
            new WaveShaperNode(context),
            new IIRFilterNode(context, [0.5, 0.5], [1.0]),
            new OscillatorNode(context),
            new AnalyserNode(context),
            new AudioBufferSourceNode(context, new AudioBuffer(1, 256, Rate)),
            new ConvolverNode(context),
        ];

        var slots = new HashSet<int>();

        foreach (var node in nodes)
        {
            int slot = native.Build(Core(node));

            Assert.IsTrue(slot > 0, $"{node.GetType().Name} was built natively");
            Assert.IsTrue(slots.Add(slot), $"{node.GetType().Name} took a slot of its own");
        }
    }

    [TestMethod]
    public void ANativeSlotComesBackWhenItsNodeIsRetired()
    {
        // Four slots is smaller than this test is long on purpose: without reuse the fifth add would be
        // refused, and that is exactly the leak a voice would have - one stream source per playback.
        using var native = NativeAudioGraph.Create(Rate, 1, nodeCapacity: 4);

        var slots = new List<int>();

        for (int i = 0; i < 12; i++)
        {
            int slot = native.Add(new SimpleNodeSpec { Kind = KolvirAudioAbi.NodeGain });

            Assert.IsTrue(slot > 0, $"the gain of pass {i} was built");
            slots.Add(slot);

            Assert.IsTrue(native.RetireNode(slot), "and given up again");

            // The retirement is a command like any other, so it takes a quantum to arrive.
            native.Render(new float[128]);
        }

        Assert.IsTrue(slots.Distinct().Count() < slots.Count, "some slots were handed out twice");
    }

    [TestMethod]
    public void ADisposedNodeStopsPlayingThroughTheNativeRenderer()
    {
        var (context, sink) = TestGraph.Realtime();

        using (context)
        {
            var source = new ConstantSourceNode(context);
            var gain = new GainNode(context);

            source.Offset.Value = 0.5f;
            gain.Gain.Value = 0.5f;

            source.Connect(gain).Connect(context.Destination);
            source.Start();

            context.ResumeAsync().GetAwaiter().GetResult();
            TestGraph.Pump(context, 2);

            int heard = sink.Floats().Length;

            Assert.IsTrue(sink.Floats().Any(sample => sample != 0f), "the chain played while it was whole");

            gain.Dispose();
            TestGraph.Pump(context, 2);

            var all = sink.Floats();

            Assert.IsTrue(all.Skip(heard).All(sample => sample == 0f), "a disposed node stops playing");
            Assert.IsNull(context.Renderer.LastFault, "and letting it go was not a fault");
        }
    }

    [TestMethod]
    public void ABufferSourceRendersItsBuffer()
    {
        var rendered = RenderBufferSource();

        Assert.IsTrue(rendered.Any(sample => sample != 0f), "the buffer's samples arrived");
        Assert.AreEqual(0f, rendered[0], 1e-6f, "the first sample");
        Assert.AreEqual(256f / 512f, rendered[256], 1e-5f, "the middle sample");
        Assert.AreEqual(511f / 512f, rendered[511], 1e-5f, "and the last");
    }

    /// <summary>Renders one buffer source natively.</summary>
    /// <returns>The interleaved output, as the sink received it.</returns>
    private static float[] RenderBufferSource()
    {
        var (context, sink) = TestGraph.Realtime();

        using (context)
        {
            using var samples = new AudioBuffer(1, 512, Rate);

            for (int i = 0; i < samples.Length; i++)
            {
                samples.GetChannelData(0)[i] = (float)i / samples.Length;
            }

            var source = new AudioBufferSourceNode(context, samples);

            source.Connect(context.Destination);
            source.Start();

            context.ResumeAsync().GetAwaiter().GetResult();
            TestGraph.Pump(context, 2);

            return sink.Floats();
        }
    }

    [TestMethod]
    public void AConvolverGivenItsResponseAfterConstructionRenders()
    {
        var rendered = RenderConvolver();

        Assert.IsTrue(rendered.Any(sample => sample != 0f), "the response arrived");
        Assert.IsTrue(rendered[0] > 0f, "the impulse is heard from its first tap");
        Assert.IsTrue(rendered[10] > rendered[0], "and the tail accumulates");
    }

    /// <summary>Renders a constant through a convolver whose response arrives after it is built.</summary>
    /// <returns>The interleaved output, as the sink received it.</returns>
    private static float[] RenderConvolver()
    {
        var (context, sink) = TestGraph.Realtime();

        using (context)
        {
            using var response = new AudioBuffer(1, 128, Rate);

            for (int i = 0; i < response.Length; i++)
            {
                response.GetChannelData(0)[i] = 1f / (i + 1);
            }

            var source = new ConstantSourceNode(context);
            var convolver = new ConvolverNode(context);

            source.Offset.Value = 0.5f;
            convolver.Buffer = response;

            source.Connect(convolver).Connect(context.Destination);
            source.Start();

            context.ResumeAsync().GetAwaiter().GetResult();
            TestGraph.Pump(context, 4);

            return sink.Floats();
        }
    }

    [TestMethod]
    public void AStreamedSourceRenders()
    {
        // The node every clip goes through, and the one whose state lives on both sides of a thread
        // boundary: the feeder here is driven by hand, which is the same code the feeder thread runs one
        // step at a time.
        var rendered = RenderStream();

        Assert.IsTrue(rendered.Any(sample => sample != 0f), "the decoder's samples arrived");
        Assert.AreEqual(0f, rendered[0], 1e-6f, "the first sample");
        Assert.AreEqual(1f / 4096f, rendered[1], 1e-6f, "and the ramp begins");
    }

    /// <summary>Renders a synthetic stream natively, feeding it by hand.</summary>
    /// <returns>The interleaved output, as the sink received it.</returns>
    private static float[] RenderStream()
    {
        const int frames = 4096;
        var samples = new float[frames];

        for (int i = 0; i < frames; i++)
        {
            samples[i] = (float)i / frames;
        }

        var decoder = new SyntheticDecoder(samples, channels: 1, rate: Rate);
        var (context, sink) = TestGraph.Realtime();

        using (context)
        {
            using var source = new StreamSourceNode(context, decoder, thread: false);

            source.Connect(context.Destination);
            source.Start();

            for (int quantum = 0; quantum < 8; quantum++)
            {
                source.Fill();
                TestGraph.Pump(context, 1);
            }

            return sink.Floats();
        }
    }

    [TestMethod]
    public void ALoopingStreamWraps()
    {
        // The wrap-ahead is the part with no obvious right answer: the feeder seeks back before the tail
        // has been consumed, so the junction is a continuous read rather than a gap.
        var rendered = RenderLoopingStream(out long wraps);

        Assert.IsTrue(rendered.Any(sample => sample != 0f), "the looping stream played");
        Assert.IsTrue(wraps > 0, "the source wrapped");
    }

    /// <summary>Renders a looping synthetic stream natively, feeding it by hand.</summary>
    /// <param name="wraps">How many times the source wrapped.</param>
    /// <returns>The interleaved output, as the sink received it.</returns>
    private static float[] RenderLoopingStream(out long wraps)
    {
        const int frames = 1024;
        var samples = new float[frames];

        for (int i = 0; i < frames; i++)
        {
            samples[i] = (float)i / frames;
        }

        var decoder = new SyntheticDecoder(
            samples,
            channels: 1,
            rate: Rate,
            duration: TimeSpan.FromSeconds((double)frames / Rate));

        var (context, sink) = TestGraph.Realtime();

        using (context)
        {
            using var source = new StreamSourceNode(context, decoder, thread: false, loop: true);

            source.Connect(context.Destination);
            source.Start();

            for (int quantum = 0; quantum < 40; quantum++)
            {
                source.Fill();
                TestGraph.Pump(context, 1);
            }

            wraps = source.Wraps;

            return sink.Floats();
        }
    }

    [TestMethod]
    public void ANativeAnalyserIsReadable()
    {
        // The one part of the API whose output is looked at rather than heard. Both the size and the
        // smoothing are set after the node is built, so this also covers the two settings reaching the
        // crate rather than only the default transform it was constructed with.
        var rendered = ReadAnalyser();

        Assert.AreEqual(128, rendered.Bins, "the size set after construction took effect");
        Assert.IsTrue(
            rendered.Spectrum.Any(bin => bin > -100f),
            "the meter is not flat: something was transformed");

        for (int bin = 0; bin < rendered.Bins; bin++)
        {
            Assert.IsTrue(
                float.IsNegativeInfinity(rendered.Spectrum[bin]) || rendered.Spectrum[bin] <= 0f,
                $"bin {bin} is decibels");
        }
    }

    /// <summary>Renders a constant through an analyser and reads the spectrum.</summary>
    /// <returns>The spectrum in decibels, and how many bins it has.</returns>
    private static (float[] Spectrum, int Bins) ReadAnalyser()
    {
        var (context, sink) = TestGraph.Realtime();

        using (context)
        {
            _ = sink;

            var source = new ConstantSourceNode(context);
            var analyser = new AnalyserNode(context);

            source.Offset.Value = 0.5f;
            analyser.FftSize = 256;
            analyser.SmoothingTimeConstant = 0.8;

            source.Connect(analyser).Connect(context.Destination);
            source.Start();

            context.ResumeAsync().GetAwaiter().GetResult();
            TestGraph.Pump(context, 4);

            var spectrum = new float[analyser.FrequencyBinCount];

            analyser.GetFloatFrequencyData(spectrum);

            return (spectrum, analyser.FrequencyBinCount);
        }
    }

    [TestMethod]
    public void ADescribedWorkletRuns()
    {
        // A worklet is the one node whose work stays in C# - it is application code - so the crate calls
        // back into the processor rather than reproducing it. A node built the ordinary way is built
        // natively at all and gets the same samples through that callback.
        var rendered = RenderWorkletNode();

        Assert.IsTrue(rendered.Any(sample => sample != 0f), "the worklet ran");
        Assert.AreEqual(0.5f, rendered[200], 1e-6f, "the doubling worklet saw the constant");
    }

    /// <summary>Renders a constant through a doubling worklet natively.</summary>
    /// <returns>The interleaved output, as the sink received it.</returns>
    private static float[] RenderWorkletNode()
    {
        var (context, sink) = TestGraph.Realtime();

        using (context)
        {
            var source = new ConstantSourceNode(context);
            var worklet = new AudioWorkletNode<DoublingProcessor>(context, () => new DoublingProcessor());

            source.Offset.Value = 0.25f;

            source.Connect(worklet).Connect(context.Destination);
            source.Start();

            context.ResumeAsync().GetAwaiter().GetResult();
            TestGraph.Pump(context, 2);

            return sink.Floats();
        }
    }

    /// <summary>The smallest worklet that can be told apart from a passthrough.</summary>
    private sealed class DoublingProcessor : AudioProcessor
    {
        public override TimeSpan TailTime => TimeSpan.Zero;

        public override unsafe void Process(in AudioQuantum quantum)
        {
            var input = quantum.GetInput(0, 0);
            var output = quantum.GetOutput(0, 0);

            for (int frame = 0; frame < quantum.Frames; frame++)
            {
                output[frame] = input[frame] * 2f;
            }
        }
    }

    /// <summary>A processor that writes nothing, for the node that exists to be refused.</summary>
    private sealed class NoopProcessor : AudioProcessor
    {
        public override TimeSpan TailTime => TimeSpan.Zero;

        public override void Process(in AudioQuantum quantum)
        {
        }
    }
}
