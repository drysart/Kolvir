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

        // The context walks its own graph here rather than using whatever the default names: the
        // comparison is between a native graph built by hand and the walk, so the context must not
        // build the nodes natively as well - two native graphs would answer for one node's parameters
        // and the native side of this would be reading automation that went somewhere else.
        using var context = new AudioContext(
            new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 },
            created => new RealtimeDriver(created, manual: true, () => sink),
            created => new GraphRenderer(created, created.SampleRate, created.ChannelCount));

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
        Assert.IsTrue(
            native.StartSource(nativeSource, 0.0, 0.0, 0.0),
            "the native constant is started at the same point, or it renders the silence a source is before its start");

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
        // Every node an application can build has a description now, so the refusal is pinned the only way
        // left: a core built without one, under a native renderer. It has to fail at construction - a
        // renderer that guessed would render the wrong node, which is the bug this port exists to make
        // impossible, and a node that rendered as silence would be the same bug without a symptom.
        var sink = new RecordingSink { Rate = Rate, Channels = 1 };

        using var native = new AudioContext(
            new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 },
            created => new RealtimeDriver(created, manual: true, () => sink),
            created => new NativeGraphRenderer(created, created.SampleRate, created.ChannelCount));

        var refusal = Assert.ThrowsExactly<NotSupportedException>(() => new AudioNodeCore(
            native,
            "UndescribedNode",
            inputCount: 1,
            outputCount: 1,
            new NoopProcessor(),
            [],
            ChannelCountMode.Max,
            channelCount: 2));

        StringAssert.Contains(refusal.Message, "no native description", "and it says why");

        // And the composition check that made this test worth having: nothing an application builds is
        // left undescribed, the worklet included - it is described by its port counts.
        using var context = new AudioContext(new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 });
        var worklet = new AudioWorkletNode<NoopProcessor>(context, static () => new NoopProcessor());

        Assert.IsNotNull(Core(worklet).Native, "a worklet is described too");
    }

    private static AudioNodeCore Core(IAudioNode node) => ((IAudioNodeInternal)node).Core;

    [TestMethod]
    public void AContextReportsTheRendererItIsActuallyUsing()
    {
        // The caption on the demo's Audio page reads this, so it has to answer for the renderer the
        // context got rather than for what was asked for. A context handed the walk must not claim
        // the native one even when the switch is on, which is the case the environment runs in.
        var sink = new RecordingSink { Rate = Rate, Channels = 1 };

        using var walked = new AudioContext(
            new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 },
            created => new RealtimeDriver(created, manual: true, () => sink),
            created => new GraphRenderer(created, created.SampleRate, created.ChannelCount));

        using var rendered = new AudioContext(
            new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 },
            created => new RealtimeDriver(created, manual: true, () => sink),
            created => new NativeGraphRenderer(created, created.SampleRate, created.ChannelCount));

        Assert.AreEqual(AudioRendererKind.Managed, walked.RendererKind, "the walked context");
        Assert.AreEqual(AudioRendererKind.Native, rendered.RendererKind, "the native context");

        // And a context that chose for itself agrees with the answer the page shows before one exists,
        // which is what keeps the caption from changing the moment the first voice opens a context.
        using var chosen = new AudioContext(new AudioContextOptions { SampleRate = Rate, ChannelCount = 2 });

        Assert.AreEqual(AudioContext.CurrentRendererKind, chosen.RendererKind, "the choice a context makes");
    }

    [TestMethod]
    public void AContextWithANativeRendererPlaysTheSameSound()
    {
        // The whole seam, end to end: the same public API, the same scheduling calls, one context
        // walking the graph in managed code and one asking the crate for every quantum.
        var walked = RenderConstantIntoGain(native: false);
        var rendered = RenderConstantIntoGain(native: true);

        CollectionAssert.AreEqual(walked, rendered, "a native context against a walked one");

        Assert.AreEqual(0.5f, rendered[200], 0f, "and the native side is not silent");

        Assert.IsTrue(rendered.Length > 0, "two blocks were rendered");
    }

    [TestMethod]
    public void ANativeSourceHasToBeToldToStart()
    {
        // A library source is unstarted until it is told, so a node that starts only its managed
        // processor would be silent under a native renderer - the failure this seam exists to make
        // impossible rather than to discover by ear.
        var started = RenderConstantIntoGain(native: true);
        var notStarted = RenderConstantIntoGain(native: true, start: false);

        Assert.IsTrue(started[200] > 0f, "started, the constant is heard");

        for (int frame = 0; frame < notStarted.Length; frame++)
        {
            Assert.AreEqual(0f, notStarted[frame], 0f, $"frame {frame} of an unstarted source is silence");
        }
    }

    /// <summary>Renders a constant through an automating gain, natively or through the walk.</summary>
    private static float[] RenderConstantIntoGain(bool native, bool start = true)
    {
        var sink = new RecordingSink { Rate = Rate, Channels = 1 };

        using var context = new AudioContext(
            new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 },
            created => new RealtimeDriver(created, manual: true, () => sink),
            native
                ? created => new NativeGraphRenderer(created, created.SampleRate, created.ChannelCount)
                : null);

        if (native)
        {
            Assert.IsInstanceOfType<NativeGraphRenderer>(context.Renderer, "the native renderer was taken");
        }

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

    /// <summary>Renders a constant through a gain following a value curve, on either side.</summary>
    private static float[] RenderThroughAValueCurve(bool native)
    {
        var sink = new RecordingSink { Rate = Rate, Channels = 1 };

        using var context = new AudioContext(
            new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 },
            created => new RealtimeDriver(created, manual: true, () => sink),
            native
                ? created => new NativeGraphRenderer(created, created.SampleRate, created.ChannelCount)
                : null);

        var source = new ConstantSourceNode(context);
        var gain = new GainNode(context);

        source.Offset.Value = 0.5f;

        // A curve with a segment either side of its middle, so a port that interpolated the whole window
        // as one straight line would disagree in the second half rather than only at the ends.
        gain.Gain.SetValueCurveAtTime([0f, 1f, 0.25f], 0.0, 128.0 / Rate);

        source.Connect(gain).Connect(context.Destination);
        source.Start();

        context.ResumeAsync().GetAwaiter().GetResult();
        TestGraph.Pump(context, 2);

        return sink.Floats();
    }

    [TestMethod]
    public void AValueCurveRendersTheSameOnBothSides()
    {
        // A curve is the one automation event whose payload is a variable-length array, so it travels
        // differently from every other one: by address, into memory the control half keeps. That is
        // exactly the kind of difference a sample-exact comparison has to hold.
        var walked = RenderThroughAValueCurve(native: false);
        var rendered = RenderThroughAValueCurve(native: true);

        CollectionAssert.AreEqual(walked, rendered, "a value curve applied natively and by the walk");

        Assert.AreEqual(0f, rendered[0], 0f, "and it is not two silences agreeing");
        Assert.IsTrue(rendered[64] > rendered[0], "the curve rises");
        Assert.IsTrue(rendered[^1] < rendered[100], "and comes back down");
    }

    [TestMethod]
    public void AnAnalyserCanBeReadBeforeTheGraphHasRendered()
    {
        // The demo's Graph page builds its nodes and reads the meter in the same click, before the
        // render thread has had a quantum to apply the registration - and the managed analyser answers,
        // because its ring is the processor's and exists from construction. A native one that refused
        // until the first boundary crashed the page on the first Sawtooth.
        var sink = new RecordingSink { Rate = Rate, Channels = 1 };

        using var context = new AudioContext(
            new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 },
            created => new RealtimeDriver(created, manual: true, () => sink),
            created => new NativeGraphRenderer(created, created.SampleRate, created.ChannelCount));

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

    [TestMethod]
    public void AnAnalyserReadsTheSameDecibelsOnBothSides()
    {
        // The meter's own arithmetic: a Blackman window, a transform, and the smoothing constant leaning
        // on the previous read. Silence is the case that exposes it, because every bin lands on the
        // floor and then walks towards it one smoothing step at a time - so a wrong constant or a wrong
        // floor shows up in the second read rather than only in the first.
        static float[][] ReadTwice(bool native)
        {
            var sink = new RecordingSink { Rate = Rate, Channels = 1 };

            using var context = new AudioContext(
                new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 },
                created => new RealtimeDriver(created, manual: true, () => sink),
                native
                    ? created => new NativeGraphRenderer(created, created.SampleRate, created.ChannelCount)
                    : null);

            var analyser = new AnalyserNode(context);
            var first = new float[analyser.FrequencyBinCount];

            analyser.GetFloatFrequencyData(first);
            TestGraph.Pump(context, blocks: 1);

            var second = new float[analyser.FrequencyBinCount];
            analyser.GetFloatFrequencyData(second);

            return [first, second];
        }

        var walked = ReadTwice(native: false);
        var rendered = ReadTwice(native: true);

        CollectionAssert.AreEqual(walked[0], rendered[0], "the first read of silence");
        CollectionAssert.AreEqual(
            walked[1],
            rendered[1],
            "and the second, which is where the smoothing constant shows");
    }

    [TestMethod]
    public void AThreadedFeederWaitsWhenItsRingIsFull()
    {
        // The bug this exists for: the loop that decides whether to wait asked the *managed* ring, which
        // a native graph never writes to, so it always answered "room" and the feeder thread spun for the
        // life of the sound - a whole core, on a stream that sounded perfect. The ring it asks about has
        // to be the one it fills, and this is the shape of that: fill the ring, stop consuming, and the
        // thread must be parked rather than looking for work.
        var sink = new RecordingSink { Rate = Rate, Channels = 1 };

        using var context = new AudioContext(
            new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 },
            created => new RealtimeDriver(created, manual: true, () => sink),
            created => new NativeGraphRenderer(created, created.SampleRate, created.ChannelCount));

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

    [TestMethod]
    public void TheDemosChainRendersTheSameThroughTheNativeRenderer()
    {
        // The graph the demo's page builds, with its delay switched on: a sawtooth through a lowpass and
        // a gain into an analyser and the output, and a feedback loop through a quarter-second delay.
        // Enough quanta to hear that loop come back - a delay that never returns agrees with itself.
        const int quanta = 96;

        var walked = RenderDemoChain(native: false, quanta);
        var rendered = RenderDemoChain(native: true, quanta);

        CollectionAssert.AreEqual(walked, rendered, "the demo's chain, walked and native");

        // And it is not two silences agreeing: the second pass through the delay is in this block.
        Assert.IsTrue(walked.Any(sample => sample != 0f), "the chain is audible");
    }

    /// <summary>Renders the demo's chain, through the walked renderer or the native one.</summary>
    /// <param name="native">Whether to build the nodes in the crate instead of walking them.</param>
    /// <param name="quanta">How many blocks of 128 frames to render.</param>
    /// <returns>The interleaved output, as the sink received it.</returns>
    private static float[] RenderDemoChain(bool native, int quanta)
    {
        var sink = new RecordingSink { Rate = Rate, Channels = 2 };

        using var context = new AudioContext(
            new AudioContextOptions { SampleRate = Rate, ChannelCount = 2 },
            created => new RealtimeDriver(created, manual: true, () => sink),
            native
                ? created => new NativeGraphRenderer(created, created.SampleRate, created.ChannelCount)
                : null);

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

        oscillator.Connect(filter).Connect(gain).Connect(analyser).Connect(context.Destination);        gain.Connect(delay);
        delay.Connect(feedback).Connect(delay);
        delay.Connect(analyser);

        oscillator.Start();

        context.ResumeAsync().GetAwaiter().GetResult();
        TestGraph.Pump(context, quanta);

        return sink.Floats();
    }

    [TestMethod]
    public void ASettingChangedAfterConstructionReachesTheCrate()
    {
        // A curve and a custom waveform are the two settings with no timeline at all, so neither can ride
        // the parameter sink: a native graph that missed one would play the previous shape, and nothing
        // but a comparison of the samples would notice.
        var walked = RenderShaperAndWave(native: false);
        var rendered = RenderShaperAndWave(native: true);

        CollectionAssert.AreEqual(walked, rendered, "a curve and a custom waveform, both ways");
        Assert.IsTrue(walked.Any(sample => sample != 0f), "the chain is audible");
    }

    /// <summary>Renders a custom waveform through a shaper whose curve was set after it was built.</summary>
    /// <param name="native">Whether to build the nodes in the crate instead of walking them.</param>
    /// <returns>The interleaved output, as the sink received it.</returns>
    private static float[] RenderShaperAndWave(bool native)
    {
        var sink = new RecordingSink { Rate = Rate, Channels = 1 };

        using var context = new AudioContext(
            new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 },
            created => new RealtimeDriver(created, manual: true, () => sink),
            native
                ? created => new NativeGraphRenderer(created, created.SampleRate, created.ChannelCount)
                : null);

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
        var sink = new RecordingSink { Rate = Rate, Channels = 1 };

        using var context = new AudioContext(
            new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 },
            created => new RealtimeDriver(created, manual: true, () => sink),
            created => new NativeGraphRenderer(created, created.SampleRate, created.ChannelCount));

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

    [TestMethod]
    public void ABufferSourceBuiltFromItsDescriptionRendersTheSame()
    {
        var walked = RenderBufferSource(native: false);
        var rendered = RenderBufferSource(native: true);

        CollectionAssert.AreEqual(walked, rendered, "a buffer source, walked and native");
        Assert.IsTrue(walked.Any(sample => sample != 0f), "the buffer's samples arrived");
    }

    [TestMethod]
    public void AConvolverGivenItsResponseAfterConstructionRendersTheSame()
    {
        var walked = RenderConvolver(native: false);
        var rendered = RenderConvolver(native: true);

        CollectionAssert.AreEqual(walked, rendered, "a convolver, walked and native");
        Assert.IsTrue(walked.Any(sample => sample != 0f), "the response arrived");
    }

    [TestMethod]
    public void ANativeSourceRaisesItsEndedEvent()
    {
        // The one seam member that needed something back from the crate: the walk leaves a note on the
        // slot instead of calling application code inside the render region, and the renderer collects it
        // after the quantum. A voice frees itself from that event, so raising it twice would free it twice.
        var sink = new RecordingSink { Rate = Rate, Channels = 1 };
        int ends = 0;

        using var context = new AudioContext(
            new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 },
            created => new RealtimeDriver(created, manual: true, () => sink),
            created => new NativeGraphRenderer(created, created.SampleRate, created.ChannelCount));

        using var samples = new AudioBuffer(1, 64, Rate);

        for (int i = 0; i < samples.Length; i++)
        {
            samples.GetChannelData(0)[i] = 0.25f;
        }

        var source = new AudioBufferSourceNode(context, samples);

        source.Ended += () => ends++;
        source.Connect(context.Destination);
        source.Start();

        context.ResumeAsync().GetAwaiter().GetResult();
        TestGraph.Pump(context, 2);

        Assert.AreEqual(1, ends, "the buffer ran out, and the note was raised once");
    }

    /// <summary>Renders one buffer source through either renderer.</summary>
    /// <param name="native">Whether to build it in the crate instead of walking it.</param>
    /// <returns>The interleaved output, as the sink received it.</returns>
    private static float[] RenderBufferSource(bool native)
    {
        var sink = new RecordingSink { Rate = Rate, Channels = 1 };

        using var context = new AudioContext(
            new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 },
            created => new RealtimeDriver(created, manual: true, () => sink),
            native
                ? created => new NativeGraphRenderer(created, created.SampleRate, created.ChannelCount)
                : null);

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

    /// <summary>Renders a constant through a convolver whose response arrives after it is built.</summary>
    /// <param name="native">Whether to build the nodes in the crate instead of walking them.</param>
    /// <returns>The interleaved output, as the sink received it.</returns>
    private static float[] RenderConvolver(bool native)
    {
        var sink = new RecordingSink { Rate = Rate, Channels = 1 };

        using var context = new AudioContext(
            new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 },
            created => new RealtimeDriver(created, manual: true, () => sink),
            native
                ? created => new NativeGraphRenderer(created, created.SampleRate, created.ChannelCount)
                : null);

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

    [TestMethod]
    public void AStreamedSourceRendersTheSameOnBothSides()
    {
        // The node every clip goes through, and the one whose state lives on both sides of a thread
        // boundary: the feeder here is driven by hand, which is the same code the feeder thread runs one
        // step at a time, so both renderers see identical feeding and the comparison is about the walk.
        var walked = RenderStream(native: false);
        var rendered = RenderStream(native: true);

        CollectionAssert.AreEqual(walked, rendered, "a streamed source, walked and native");
        Assert.IsTrue(walked.Any(sample => sample != 0f), "the decoder's samples arrived");
    }

    /// <summary>Renders a synthetic stream through either renderer, feeding it by hand.</summary>
    /// <param name="native">Whether to build the node in the crate instead of walking it.</param>
    /// <returns>The interleaved output, as the sink received it.</returns>
    private static float[] RenderStream(bool native)
    {
        const int frames = 4096;
        var samples = new float[frames];

        for (int i = 0; i < frames; i++)
        {
            samples[i] = (float)i / frames;
        }

        var decoder = new SyntheticDecoder(samples, channels: 1, rate: Rate);
        var sink = new RecordingSink { Rate = Rate, Channels = 1 };

        using var context = new AudioContext(
            new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 },
            created => new RealtimeDriver(created, manual: true, () => sink),
            native
                ? created => new NativeGraphRenderer(created, created.SampleRate, created.ChannelCount)
                : null);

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

    [TestMethod]
    public void ALoopingStreamWrapsTheSameOnBothSides()
    {
        // The wrap-ahead is the part with no obvious right answer: the feeder seeks back before the tail
        // has been consumed, so the junction is a continuous read rather than a gap. Both sides have to
        // make that decision at the same moment, which is why the count is checked as well as the sound.
        var walked = RenderLoopingStream(native: false, out long walkedWraps);
        var rendered = RenderLoopingStream(native: true, out long nativeWraps);

        CollectionAssert.AreEqual(walked, rendered, "a looping stream, walked and native");
        Assert.IsTrue(walkedWraps > 0, "the walked source wrapped");
        Assert.AreEqual(walkedWraps, nativeWraps, "and the native one wrapped as often");
    }

    /// <summary>Renders a looping synthetic stream through either renderer, feeding it by hand.</summary>
    /// <param name="native">Whether to build the node in the crate instead of walking it.</param>
    /// <param name="wraps">How many times the source wrapped.</param>
    /// <returns>The interleaved output, as the sink received it.</returns>
    private static float[] RenderLoopingStream(bool native, out long wraps)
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

        var sink = new RecordingSink { Rate = Rate, Channels = 1 };

        using var context = new AudioContext(
            new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 },
            created => new RealtimeDriver(created, manual: true, () => sink),
            native
                ? created => new NativeGraphRenderer(created, created.SampleRate, created.ChannelCount)
                : null);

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

    [TestMethod]
    public void ANativeAnalyserIsReadable()
    {
        // The one part of the API whose output is looked at rather than heard. Both the size and the
        // smoothing are set after the node is built, so this also covers the two settings reaching the
        // crate rather than only the default transform it was constructed with.
        var walked = ReadAnalyser(native: false);
        var rendered = ReadAnalyser(native: true);

        Assert.AreEqual(walked.Bins, rendered.Bins, "the same number of bins");

        // One ulp, which is what the parity suite sanctions for a decibel: `10 * log10` of the same
        // magnitude through two different `f32` expressions differs in the last place and nowhere else.
        for (int bin = 0; bin < walked.Bins; bin++)
        {
            SampleParity.AssertSameDecibels(walked.Spectrum[bin], rendered.Spectrum[bin], $"bin {bin}");
        }

        Assert.IsTrue(
            rendered.Spectrum.Any(bin => bin > -100f),
            "the native meter is not flat: something was transformed");

        Assert.IsTrue(
            rendered.Spectrum.Any(bin => bin > -100f),
            "the native meter is not flat: something was transformed");
    }

    /// <summary>Renders a constant through an analyser and reads the spectrum.</summary>
    /// <param name="native">Whether to build the nodes in the crate instead of walking them.</param>
    /// <returns>The spectrum in decibels, and how many bins it has.</returns>
    private static (float[] Spectrum, int Bins) ReadAnalyser(bool native)
    {
        var sink = new RecordingSink { Rate = Rate, Channels = 1 };

        using var context = new AudioContext(
            new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 },
            created => new RealtimeDriver(created, manual: true, () => sink),
            native
                ? created => new NativeGraphRenderer(created, created.SampleRate, created.ChannelCount)
                : null);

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

    [TestMethod]
    public void ADescribedWorkletRunsOnBothSides()
    {
        // A worklet is the one node whose work stays in C# - it is application code - so the crate calls
        // back into the processor rather than reproducing it. What is new here is that a node built the
        // ordinary way is built natively at all and gets the same samples through that callback.
        var walked = RenderWorkletNode(native: false);
        var rendered = RenderWorkletNode(native: true);

        CollectionAssert.AreEqual(walked, rendered, "a worklet, walked and native");
        Assert.IsTrue(walked.Any(sample => sample != 0f), "the worklet ran");
    }

    /// <summary>Renders a constant through a doubling worklet, both ways.</summary>
    /// <param name="native">Whether to build the nodes in the crate instead of walking them.</param>
    /// <returns>The interleaved output, as the sink received it.</returns>
    private static float[] RenderWorkletNode(bool native)
    {
        var sink = new RecordingSink { Rate = Rate, Channels = 1 };

        using var context = new AudioContext(
            new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 },
            created => new RealtimeDriver(created, manual: true, () => sink),
            native
                ? created => new NativeGraphRenderer(created, created.SampleRate, created.ChannelCount)
                : null);

        var source = new ConstantSourceNode(context);
        var worklet = new AudioWorkletNode<DoublingProcessor>(context, () => new DoublingProcessor());

        source.Offset.Value = 0.25f;

        source.Connect(worklet).Connect(context.Destination);
        source.Start();

        context.ResumeAsync().GetAwaiter().GetResult();
        TestGraph.Pump(context, 2);

        return sink.Floats();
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
