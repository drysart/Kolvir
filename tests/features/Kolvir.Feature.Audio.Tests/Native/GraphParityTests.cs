namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The production offline renderer against the raw native graph, sample for sample.
/// </summary>
/// <remarks>
/// <para>
/// This is the harness the port scope says has to exist: the same graph built twice - once through
/// <see cref="OfflineAudioContext"/>'s native renderer, once through the raw ABI graph - rendered and
/// compared. It is the only way to know a node's production path is the same arithmetic as the crate's
/// rather than merely something that sounds right.
/// </para>
/// <para>
/// The numeric target is exact equality and the tests assert it. Nothing here should need a tolerance:
/// both sides do the same arithmetic in the same order on the same values, and the suite's own 1e-6
/// convention is for tests that reason about audio rather than about porting. If a platform ever
/// disagrees, that is the finding and not the noise.
/// </para>
/// <para>
/// One thing the destination does: <c>AudioDestinationNode</c> clamps to full scale as it writes the
/// block, so a case that runs hot compares two different things - which is how the first shelf case
/// here looked like the filter was being bypassed when it was being limited. The native destination
/// limits the same way, and a case may deliberately clip to pin that down.
/// </para>
/// </remarks>
[TestClass]
public sealed class GraphParityTests
{
    private const int SampleRate = 48_000;
    private const int Frames = 512;

    [TestMethod]
    public void AConstantThroughAGainRendersTheSameOnBothSides()
    {
        var managed = RenderManaged(1, Frames, (context, source, gain) =>
        {
            source.Offset.Value = 1.0f;
            gain.Gain.Value = 0.25f;
            source.Start();
        });

        var native = RenderNative(1, Frames, (graph, source, gain) =>
        {
            graph.SetValue(source, KolvirAudioAbi.NodeParam, 1.0f);
            graph.SetValue(gain, KolvirAudioAbi.NodeParam, 0.25f);
        });

        CollectionAssert.AreEqual(managed, native, "a constant through a gain");
    }

    [TestMethod]
    public void ATargetApproachIsTheSameOnBothSides()
    {
        // SetTargetAtTime is the one automation verb the ABI did not carry: the crate had the timeline
        // case for it - it was ported with the rest - but nothing could reach it, so nothing proved it.
        // An approach from one to a quarter over eight frames' worth of time constant moves inside the
        // render and is still curved, which is the shape a step cannot imitate.
        var timeConstant = 8.0 / SampleRate;

        var managed = RenderManaged(1, Frames, (context, source, gain) =>
        {
            source.Offset.Value = 1.0f;
            gain.Gain.SetValueAtTime(1.0f, 0.0);
            gain.Gain.SetTargetAtTime(0.25f, 0.0, timeConstant);
            source.Start();
        });

        var native = RenderNative(1, Frames, (graph, source, gain) =>
        {
            graph.SetValue(source, KolvirAudioAbi.NodeParam, 1.0f);
            graph.SetValueAtTime(gain, KolvirAudioAbi.NodeParam, 1.0f, 0.0);
            graph.SetTargetAtTime(gain, KolvirAudioAbi.NodeParam, 0.25f, 0.0, timeConstant);
        });

        CollectionAssert.AreEqual(managed, native, "a target approach");
    }

    [TestMethod]
    public void AnExponentialRampIsTheSameOnBothSides()
    {
        // A constant ratio rather than a constant difference: one to a quarter, which halves every
        // thirty-two frames. A linear ramp with the same ends differs on every frame but the first
        // and the last, so this is a case about the ramp and not about its ends.
        var rampEnd = 128.0 / SampleRate;

        var managed = RenderManaged(1, Frames, (context, source, gain) =>
        {
            source.Offset.Value = 1.0f;
            gain.Gain.SetValueAtTime(1.0f, 0.0);
            gain.Gain.ExponentialRampToValueAtTime(0.25f, rampEnd);
            source.Start();
        });

        var native = RenderNative(1, Frames, (graph, source, gain) =>
        {
            graph.SetValue(source, KolvirAudioAbi.NodeParam, 1.0f);
            graph.SetValueAtTime(gain, KolvirAudioAbi.NodeParam, 1.0f, 0.0);
            Assert.IsTrue(
                graph.ExponentialRampToValueAtTime(gain, KolvirAudioAbi.NodeParam, 0.25f, rampEnd),
                "the ramp was queued");
        });

        CollectionAssert.AreEqual(managed, native, "an exponential ramp");
    }

    [TestMethod]
    public void CancellingARampIsTheSameOnBothSides()
    {
        // A cancelled ramp does not stay where it was: with the ramp event gone the value falls back
        // to where the ramp started. Half way through a ramp from a half to one, that is the
        // difference between hearing 0.75 and hearing 0.5, which is why the case asserts the whole
        // render rather than the cancel time.
        var rampEnd = 128.0 / SampleRate;

        var managed = RenderManaged(1, Frames, (context, source, gain) =>
        {
            source.Offset.Value = 1.0f;
            gain.Gain.SetValueAtTime(0.5f, 0.0);
            gain.Gain.LinearRampToValueAtTime(1.0f, rampEnd);
            gain.Gain.CancelScheduledValues(rampEnd / 2);
            source.Start();
        });

        var native = RenderNative(1, Frames, (graph, source, gain) =>
        {
            graph.SetValue(source, KolvirAudioAbi.NodeParam, 1.0f);
            graph.SetValueAtTime(gain, KolvirAudioAbi.NodeParam, 0.5f, 0.0);
            graph.LinearRampToValueAtTime(gain, KolvirAudioAbi.NodeParam, 1.0f, rampEnd);
            Assert.IsTrue(
                graph.CancelScheduledValues(gain, KolvirAudioAbi.NodeParam, rampEnd / 2),
                "the cancellation was queued");
        });

        CollectionAssert.AreEqual(managed, native, "a cancelled ramp");
    }

    [TestMethod]
    public void CancellingAndHoldingIsTheSameOnBothSides()
    {
        // The other half of the same command: a hold freezes the value the ramp had reached, which is
        // 0.75 here, so the two cancellations produce different audio from identical scheduling.
        var rampEnd = 128.0 / SampleRate;

        var managed = RenderManaged(1, Frames, (context, source, gain) =>
        {
            source.Offset.Value = 1.0f;
            gain.Gain.SetValueAtTime(0.5f, 0.0);
            gain.Gain.LinearRampToValueAtTime(1.0f, rampEnd);
            gain.Gain.CancelAndHoldAtTime(rampEnd / 2);
            source.Start();
        });

        var native = RenderNative(1, Frames, (graph, source, gain) =>
        {
            graph.SetValue(source, KolvirAudioAbi.NodeParam, 1.0f);
            graph.SetValueAtTime(gain, KolvirAudioAbi.NodeParam, 0.5f, 0.0);
            graph.LinearRampToValueAtTime(gain, KolvirAudioAbi.NodeParam, 1.0f, rampEnd);
            Assert.IsTrue(
                graph.CancelAndHoldAtTime(gain, KolvirAudioAbi.NodeParam, rampEnd / 2),
                "the hold was queued");
        });

        CollectionAssert.AreEqual(managed, native, "a held cancellation");
    }

    [TestMethod]
    public void ARampIsResolvedPerFrameTheSameWayOnBothSides()
    {
        var rampEnd = 128.0 / SampleRate;

        var managed = RenderManaged(1, Frames, (context, source, gain) =>
        {
            source.Offset.Value = 1.0f;
            gain.Gain.SetValueAtTime(0.0f, 0.0);
            gain.Gain.LinearRampToValueAtTime(1.0f, rampEnd);
            source.Start();
        });

        var native = RenderNative(1, Frames, (graph, source, gain) =>
        {
            graph.SetValue(source, KolvirAudioAbi.NodeParam, 1.0f);
            graph.SetValueAtTime(gain, KolvirAudioAbi.NodeParam, 0.0f, 0.0);
            graph.LinearRampToValueAtTime(gain, KolvirAudioAbi.NodeParam, 1.0f, rampEnd);
        });

        CollectionAssert.AreEqual(managed, native, "a 128-frame ramp");

        // The ramp has to be meaningful or the comparison is vacuous: it starts at the value the
        // previous event left, and it is over by frame 128 - which is what "per frame" means and what
        // a per-block implementation would miss.
        Assert.AreEqual(0.0f, native[0], 0f, "the ramp starts where the step left the value");
        Assert.AreEqual(127.0f / 128.0f, native[127], 1e-7f, "the last frame of the ramp");
        Assert.AreEqual(1.0f, native[128], 0f, "and it has arrived");
    }

    [TestMethod]
    public void AMonoSourceReachesBothChannelsTheSameWayOnBothSides()
    {
        var managed = RenderManaged(2, Frames, (context, source, gain) =>
        {
            source.Offset.Value = 0.75f;
            gain.Gain.Value = 0.5f;
            source.Start();
        });

        var native = RenderNative(2, Frames, (graph, source, gain) =>
        {
            graph.SetValue(source, KolvirAudioAbi.NodeParam, 0.75f);
            graph.SetValue(gain, KolvirAudioAbi.NodeParam, 0.5f);
        });

        CollectionAssert.AreEqual(managed, native, "a mono source in a stereo context");
        Assert.AreEqual(0.375f, native[0], 0f, "both channels carry the up-mixed value");
        Assert.AreEqual(0.375f, native[1], 0f);
    }

    [TestMethod]
    public void EveryBiquadResponseRendersTheSameOnBothSides()
    {
        foreach (var type in Enum.GetValues<BiquadFilterType>())
        {
            var managed = RenderManagedBiquad(type, filter => filter.Frequency.Value = 1200f);

            var native = RenderNativeBiquad(type, (graph, filter) =>
                graph.SetValue(filter, KolvirAudioAbi.FilterFrequency, 1200f));

            CollectionAssert.AreEqual(managed, native, $"a constant through a {type}");

            // A filter that is silent on both sides would agree vacuously. Every response's b0 is
            // non-zero, so the first frame of a step is not.
            Assert.AreNotEqual(0.0f, managed[0], $"{type} passed the first frame of a step unchanged");
        }
    }

    [TestMethod]
    public void ABiquadResolvesItsFrequencyOncePerQuantumTheSameWayOnBothSides()
    {
        // The managed node recomputes coefficients once per quantum from the parameters' values at the
        // quantum's start rather than per frame. A ramp is how that shows: four quanta, four different
        // coefficient sets, and one that a per-frame implementation would not produce.
        var managed = RenderManagedBiquad(
            BiquadFilterType.Lowpass,
            filter =>
            {
                filter.Frequency.SetValueAtTime(200f, 0.0);
                filter.Frequency.LinearRampToValueAtTime(4000f, Frames / (double)SampleRate);
            });

        var native = RenderNativeBiquad(
            BiquadFilterType.Lowpass,
            (graph, filter) =>
            {
                graph.SetValueAtTime(filter, KolvirAudioAbi.FilterFrequency, 200f, 0.0);
                graph.LinearRampToValueAtTime(filter, KolvirAudioAbi.FilterFrequency, 4000f, Frames / (double)SampleRate);
            });

        CollectionAssert.AreEqual(managed, native, "a low-pass with a ramping cutoff");

        // Four different coefficient sets means the output is not the same quantum four times over.
        Assert.AreNotEqual(managed[0], managed[Frames - 1], "the cutoff moved, so the response did");
    }

    [TestMethod]
    public void ABiquadsShelfGainAndQReachTheSameCoefficientsOnBothSides()
    {
        // The shelves and the peaking response are the only ones that read both gain and Q, and they
        // are where `alpha`, `a` and the root terms are combined differently from the others.
        foreach (var type in new[] { BiquadFilterType.Lowshelf, BiquadFilterType.Highshelf, BiquadFilterType.Peaking })
        {
            var managed = RenderManagedBiquad(type, filter =>
            {
                filter.Frequency.Value = 800f;
                filter.Q.Value = 2.5f;
                filter.Gain.Value = 9f;
            });

            var native = RenderNativeBiquad(type, (graph, filter) =>
            {
                graph.SetValue(filter, KolvirAudioAbi.FilterFrequency, 800f);
                graph.SetValue(filter, KolvirAudioAbi.FilterQ, 2.5f);
                graph.SetValue(filter, KolvirAudioAbi.FilterGain, 9f);
            });

            CollectionAssert.AreEqual(managed, native, $"{type} at 800 Hz, Q 2.5, 9 dB");
        }
    }

    /// <summary>Builds a constant into a biquad into the destination, and renders it.</summary>
    private static float[] RenderManagedBiquad(BiquadFilterType type, Action<BiquadFilterNode> configure)
    {
        using var context = new OfflineAudioContext(1, Frames, SampleRate);

        var source = new ConstantSourceNode(context);
        var filter = new BiquadFilterNode(context);

        source.Offset.Value = 1.0f;
        filter.Type = type;

        source.Connect(filter).Connect(context.Destination);
        source.Start();
        configure(filter);

        using var rendered = context.RenderToBuffer();

        return Interleave(rendered, 1, Frames);
    }

    /// <summary>Builds the same biquad natively and renders the same number of frames.</summary>
    private static float[] RenderNativeBiquad(BiquadFilterType type, Action<KolvirAudioGraph, int> configure)
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = KolvirAudioGraph.Create(SampleRate, 1);
        Assert.IsNotNull(graph, "the graph took its options");

        var source = AddStartedConstant(graph);
        var filter = graph.AddNode(KolvirAudioAbi.NodeBiquad);

        graph.Connect(source, filter);
        graph.Connect(filter, KolvirAudioGraph.Destination);
        graph.SetValue(source, KolvirAudioAbi.NodeParam, 1.0f);

        // The response goes through the same numbers the managed enum declares; a mismatch there is
        // what KolvirAudioAbiTests.TheNativeFilterTypeNumbersAreTheManagedEnumsValues pins down.
        graph.SetFilterType(filter, (uint)type);

        configure(graph, filter);

        var output = new float[Frames];
        graph.Render(output);

        return output;
    }

    [TestMethod]
    public void ASplitterAndAMergerRouteTheSameChannelsOnBothSides()
    {
        // The routing pair, and the port model's real test: a stereo source split, one half scaled,
        // both halves merged back. A splitter whose ports were swapped, or a merger that skipped an
        // input nobody connected, changes one of these samples.
        var managed = RenderManagedRouting();
        var native = RenderNativeRouting();

        CollectionAssert.AreEqual(managed, native, "a splitter and a merger");

        Assert.AreEqual(0.4f, native[0], 1e-7f, "the scaled left half");
        Assert.AreEqual(-0.3f, native[1], 1e-7f, "the untouched right half");
    }

    /// <summary>Constant 0.8 and -0.3 into a merger, split, one half halved, merged back.</summary>
    private static float[] RenderManagedRouting()
    {
        using var context = new OfflineAudioContext(2, Frames, SampleRate);

        var left = new ConstantSourceNode(context);
        var right = new ConstantSourceNode(context);
        var source = new ChannelMergerNode(context, numberOfInputs: 2);
        var splitter = new ChannelSplitterNode(context, numberOfOutputs: 2);
        var gain = new GainNode(context);
        var output = new ChannelMergerNode(context, numberOfInputs: 2);

        left.Offset.Value = 0.8f;
        right.Offset.Value = -0.3f;
        gain.Gain.Value = 0.5f;

        left.Connect(source, output: 0, input: 0);
        right.Connect(source, output: 0, input: 1);
        source.Connect(splitter);
        splitter.Connect(gain, output: 0, input: 0);
        gain.Connect(output, output: 0, input: 0);
        splitter.Connect(output, output: 1, input: 1);
        output.Connect(context.Destination);

        left.Start();
        right.Start();

        using var rendered = context.RenderToBuffer();

        return Interleave(rendered, 2, Frames);
    }

    private static float[] RenderNativeRouting()
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = KolvirAudioGraph.Create(SampleRate, 2);
        Assert.IsNotNull(graph, "the graph took its options");

        var left = AddStartedConstant(graph);
        var right = AddStartedConstant(graph);
        var source = graph.AddNode(KolvirAudioAbi.NodeMerger, width: 2);
        var splitter = graph.AddNode(KolvirAudioAbi.NodeSplitter, width: 2);
        var gain = graph.AddNode(KolvirAudioAbi.NodeGain);
        var output = graph.AddNode(KolvirAudioAbi.NodeMerger, width: 2);

        graph.SetValue(left, KolvirAudioAbi.NodeParam, 0.8f);
        graph.SetValue(right, KolvirAudioAbi.NodeParam, -0.3f);
        graph.SetValue(gain, KolvirAudioAbi.NodeParam, 0.5f);

        Assert.IsTrue(graph.Connect(left, 0, source, 0));
        Assert.IsTrue(graph.Connect(right, 0, source, 1));
        Assert.IsTrue(graph.Connect(source, splitter));
        Assert.IsTrue(graph.Connect(splitter, 0, gain, 0));
        Assert.IsTrue(graph.Connect(gain, 0, output, 0));
        Assert.IsTrue(graph.Connect(splitter, 1, output, 1));
        Assert.IsTrue(graph.Connect(output, KolvirAudioGraph.Destination));

        var result = new float[Frames * 2];
        graph.Render(result);

        return result;
    }

    [TestMethod]
    public void APanCollapsesTheTwoLawsTheSameWayOnBothSides()
    {
        // Both pan laws, and both ends of each: a mono input splits by cos and sin, a stereo input
        // folds one channel into the other. A panner that used the mono law for a stereo input is
        // inaudible in the middle and wrong at every edge, which is exactly what -1 and +1 show.
        foreach (var (pan, mono) in new[] { (-1f, true), (0f, true), (1f, true), (-1f, false), (-0.5f, false), (0f, false), (0.37f, false), (1f, false) })
        {
            var managed = RenderManagedPan(pan, mono);
            var native = RenderNativePan(pan, mono);

            CollectionAssert.AreEqual(managed, native, $"pan {pan} with {(mono ? "a mono" : "a stereo")} input");
        }
    }

    [TestMethod]
    public void APanBeyondHardRightIsClampedTheSameWayOnBothSides()
    {
        // The managed AudioParam clamps, so a slider dragged past the end stops at the end. Without the
        // same clamp the panner would swing behind the listener on one side only.
        var managed = RenderManagedPan(4f, mono: true);
        var native = RenderNativePan(4f, mono: true);

        CollectionAssert.AreEqual(managed, native, "a pan of 4");
        Assert.AreEqual(0.6f, native[1], 1e-6f, "the whole signal, hard right");
        Assert.AreEqual(0.0f, native[0], 1e-6f, "and nothing on the left");
    }

    /// <summary>0.8 and -0.4 merged into a stereo source, or 0.6 mono, into a panner at <paramref name="pan"/>.</summary>
    private static float[] RenderManagedPan(float pan, bool mono)
    {
        using var context = new OfflineAudioContext(2, Frames, SampleRate);

        var panner = new StereoPannerNode(context);
        panner.Pan.Value = pan;
        panner.Connect(context.Destination);

        if (mono)
        {
            var source = new ConstantSourceNode(context);
            source.Offset.Value = 0.6f;
            source.Connect(panner);
            source.Start();
        }
        else
        {
            var left = new ConstantSourceNode(context);
            var right = new ConstantSourceNode(context);
            var source = new ChannelMergerNode(context, numberOfInputs: 2);

            left.Offset.Value = 0.8f;
            right.Offset.Value = -0.4f;
            left.Connect(source, output: 0, input: 0);
            right.Connect(source, output: 0, input: 1);
            source.Connect(panner);
            left.Start();
            right.Start();
        }

        using var rendered = context.RenderToBuffer();

        return Interleave(rendered, 2, Frames);
    }

    private static float[] RenderNativePan(float pan, bool mono)
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = KolvirAudioGraph.Create(SampleRate, 2);
        Assert.IsNotNull(graph, "the graph took its options");

        var panner = graph.AddNode(KolvirAudioAbi.NodePanner);
        Assert.IsTrue(graph.SetValue(panner, KolvirAudioAbi.NodeParam, pan));
        Assert.IsTrue(graph.Connect(panner, KolvirAudioGraph.Destination));

        if (mono)
        {
            var source = AddStartedConstant(graph);
            Assert.IsTrue(graph.SetValue(source, KolvirAudioAbi.NodeParam, 0.6f));
            Assert.IsTrue(graph.Connect(source, panner));
        }
        else
        {
            var left = AddStartedConstant(graph);
            var right = AddStartedConstant(graph);
            var source = graph.AddNode(KolvirAudioAbi.NodeMerger, width: 2);

            Assert.IsTrue(graph.SetValue(left, KolvirAudioAbi.NodeParam, 0.8f));
            Assert.IsTrue(graph.SetValue(right, KolvirAudioAbi.NodeParam, -0.4f));
            Assert.IsTrue(graph.Connect(left, 0, source, 0));
            Assert.IsTrue(graph.Connect(right, 0, source, 1));
            Assert.IsTrue(graph.Connect(source, panner));
        }

        var result = new float[Frames * 2];
        graph.Render(result);

        return result;
    }

    [TestMethod]
    public void ADelayShiftsItsInputTheSameWayOnBothSides()
    {
        // A ramp rather than a constant, because a constant through a delay of any length is the same
        // constant: only something that changes can tell one read position from another. The delays
        // are a quantum, more than a quantum, halfway between two samples, and exactly the line's
        // maximum.
        foreach (var delayFrames in new[] { 0.0, 1.0, 200.0, 200.5, 480.0 })
        {
            var managed = RenderManagedDelay(0.01f, delayFrames);
            var native = RenderNativeDelay(0.01f, delayFrames);

            CollectionAssert.AreEqual(managed, native, $"a delay of {delayFrames} frames");
        }
    }

    [TestMethod]
    public void ADelayTimeThatRampsBendsTheLineTheSameWayOnBothSides()
    {
        var managed = RenderManagedDelay(0.01f, 100.0, rampDelayTime: true);
        var native = RenderNativeDelay(0.01f, 100.0, rampDelayTime: true);

        CollectionAssert.AreEqual(managed, native, "a delay time ramping from 100 to 300 frames");

        // A delay that stepped rather than interpolating would line up only where the ramp is a whole
        // number of frames, so the comparison has to be about a signal that actually moved.
        Assert.AreNotEqual(native[0], native[Frames - 1], "the render is not a constant");
    }

    [TestMethod]
    public void ADelayBeyondItsLineIsClampedTheSameWayOnBothSides()
    {
        // The line is 96 frames long and the caller asks for half a second. The managed parameter
        // clamps to the line; without the same ceiling the native line would read 0.5 seconds of
        // nothing and the two would diverge in silence rather than in sound.
        var managed = RenderManagedDelay(0.002f, SampleRate * 0.5);
        var native = RenderNativeDelay(0.002f, SampleRate * 0.5);

        CollectionAssert.AreEqual(managed, native, "a delay longer than its line");
        Assert.AreNotEqual(0.0f, native[300], "the signal arrives, 96 frames late");
    }

    [TestMethod]
    public void AStereoDelayKeepsItsChannelsApartTheSameWayOnBothSides()
    {
        var managed = RenderManagedStereoDelay();
        var native = RenderNativeStereoDelay();

        CollectionAssert.AreEqual(managed, native, "a stereo delay");
        Assert.AreNotEqual(native[400], native[401], "the two channels carry different signals");
    }

    /// <summary>A ramping source into a delay of <paramref name="delayFrames"/> frames, and the render.</summary>
    private static float[] RenderManagedDelay(float maxDelayTime, double delayFrames, bool rampDelayTime = false)
    {
        using var context = new OfflineAudioContext(1, Frames, SampleRate);

        var source = new ConstantSourceNode(context);
        var delay = new DelayNode(context, maxDelayTime);

        source.Connect(delay).Connect(context.Destination);
        RampTheSource(source, delay, delayFrames, rampDelayTime);

        source.Start();

        using var rendered = context.RenderToBuffer();

        return Interleave(rendered, 1, Frames);
    }

    private static float[] RenderNativeDelay(float maxDelayTime, double delayFrames, bool rampDelayTime = false)
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = KolvirAudioGraph.Create(SampleRate, 1);
        Assert.IsNotNull(graph, "the graph took its options");

        var source = AddStartedConstant(graph);
        var delay = graph.AddNode(KolvirAudioAbi.NodeDelay, maxDelay: maxDelayTime);

        Assert.IsTrue(graph.Connect(source, delay));
        Assert.IsTrue(graph.Connect(delay, KolvirAudioGraph.Destination));

        RampTheSource(graph, source, delay, delayFrames, rampDelayTime);

        var result = new float[Frames];
        graph.Render(result);

        return result;
    }

    /// <summary>The same events on both sides, so the comparison is about the delay and not the ramp.</summary>
    private static void RampTheSource(
        ConstantSourceNode source,
        DelayNode delay,
        double delayFrames,
        bool rampDelayTime)
    {
        var end = Frames / (double)SampleRate;

        source.Offset.SetValueAtTime(0f, 0.0);
        source.Offset.LinearRampToValueAtTime(1f, end);

        if (rampDelayTime)
        {
            delay.DelayTime.SetValueAtTime((float)(delayFrames / SampleRate), 0.0);
            delay.DelayTime.LinearRampToValueAtTime((float)(3 * delayFrames / SampleRate), end);
        }
        else
        {
            delay.DelayTime.Value = (float)(delayFrames / SampleRate);
        }
    }

    private static void RampTheSource(
        KolvirAudioGraph graph,
        int source,
        int delay,
        double delayFrames,
        bool rampDelayTime)
    {
        var end = Frames / (double)SampleRate;

        Assert.IsTrue(graph.SetValueAtTime(source, KolvirAudioAbi.NodeParam, 0f, 0.0));
        Assert.IsTrue(graph.LinearRampToValueAtTime(source, KolvirAudioAbi.NodeParam, 1f, end));

        if (rampDelayTime)
        {
            Assert.IsTrue(graph.SetValueAtTime(delay, KolvirAudioAbi.NodeParam, (float)(delayFrames / SampleRate), 0.0));
            Assert.IsTrue(graph.LinearRampToValueAtTime(delay, KolvirAudioAbi.NodeParam, (float)(3 * delayFrames / SampleRate), end));
        }
        else
        {
            Assert.IsTrue(graph.SetValue(delay, KolvirAudioAbi.NodeParam, (float)(delayFrames / SampleRate)));
        }
    }

    private static float[] RenderManagedStereoDelay()
    {
        using var context = new OfflineAudioContext(2, Frames, SampleRate);

        var left = new ConstantSourceNode(context);
        var right = new ConstantSourceNode(context);
        var source = new ChannelMergerNode(context, numberOfInputs: 2);
        var delay = new DelayNode(context, 0.01);

        left.Offset.SetValueAtTime(0f, 0.0);
        left.Offset.LinearRampToValueAtTime(1f, Frames / (double)SampleRate);
        right.Offset.Value = -0.4f;
        delay.DelayTime.Value = 128f / SampleRate;

        left.Connect(source, output: 0, input: 0);
        right.Connect(source, output: 0, input: 1);
        source.Connect(delay).Connect(context.Destination);
        left.Start();
        right.Start();

        using var rendered = context.RenderToBuffer();

        return Interleave(rendered, 2, Frames);
    }

    private static float[] RenderNativeStereoDelay()
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = KolvirAudioGraph.Create(SampleRate, 2);
        Assert.IsNotNull(graph, "the graph took its options");

        var left = AddStartedConstant(graph);
        var right = AddStartedConstant(graph);
        var source = graph.AddNode(KolvirAudioAbi.NodeMerger, width: 2);
        var delay = graph.AddNode(KolvirAudioAbi.NodeDelay, maxDelay: 0.01f);

        Assert.IsTrue(graph.SetValueAtTime(left, KolvirAudioAbi.NodeParam, 0f, 0.0));
        Assert.IsTrue(graph.LinearRampToValueAtTime(left, KolvirAudioAbi.NodeParam, 1f, Frames / (double)SampleRate));
        Assert.IsTrue(graph.SetValue(right, KolvirAudioAbi.NodeParam, -0.4f));
        Assert.IsTrue(graph.SetValue(delay, KolvirAudioAbi.NodeParam, 128f / SampleRate));

        Assert.IsTrue(graph.Connect(left, 0, source, 0));
        Assert.IsTrue(graph.Connect(right, 0, source, 1));
        Assert.IsTrue(graph.Connect(source, delay));
        Assert.IsTrue(graph.Connect(delay, KolvirAudioGraph.Destination));

        var result = new float[Frames * 2];
        graph.Render(result);

        return result;
    }

    [TestMethod]
    public void AnIirFilterRendersTheSameOnBothSides()
    {
        // A filter a biquad cannot express: five taps each way with no cookbook response behind them,
        // reading both the input's history and its own output's.
        var feedforward = new[] { 0.2, 0.5, 0.3, -0.1, 0.05 };
        var feedback = new[] { 1.0, -0.4, 0.2, -0.1, 0.05 };

        var managed = RenderManagedIir(feedforward, feedback);
        var native = RenderNativeIir(feedforward, feedback);

        CollectionAssert.AreEqual(managed, native, "a five-tap filter");
    }

    [TestMethod]
    public void AnIirFiltersCoefficientsAreDividedByA0TheSameWayOnBothSides()
    {
        // Every coefficient is divided by the first feedback one, so a filter whose a0 is two is half
        // as loud as the same filter whose a0 is one. A port that divided only the numerator would be
        // twice as loud, which is the kind of difference that looks like a mixing problem later.
        var feedforward = new[] { 1.0 };

        var managed = RenderManagedIir(feedforward, new[] { 2.0 });
        var divided = RenderNativeIir(feedforward, new[] { 2.0 });
        var plain = RenderNativeIir(feedforward, new[] { 1.0 });

        CollectionAssert.AreEqual(managed, divided, "a filter with an a0 of two");

        Assert.AreNotEqual(0.0f, plain[400], "the render is not silent");
        Assert.AreEqual(plain[400] / 2.0f, divided[400], 1e-6f, "an a0 of two is exactly half");
    }

    [TestMethod]
    public void AnIirFiltersTrivialCaseRendersTheSameOnBothSides()
    {
        var managed = RenderManagedIir(new[] { 1.0 }, new[] { 1.0 });
        var native = RenderNativeIir(new[] { 1.0 }, new[] { 1.0 });

        CollectionAssert.AreEqual(managed, native, "one tap each way");
    }

    /// <summary>A ramping source into a filter, and the render.</summary>
    private static float[] RenderManagedIir(double[] feedforward, double[] feedback)
    {
        using var context = new OfflineAudioContext(1, Frames, SampleRate);

        var source = new ConstantSourceNode(context);
        var filter = new IIRFilterNode(context, feedforward, feedback);

        source.Connect(filter).Connect(context.Destination);

        // A ramp again: a constant through any filter settles to a constant, which compares equal for
        // every wrong coefficient set once the transient is over.
        source.Offset.SetValueAtTime(0f, 0.0);
        source.Offset.LinearRampToValueAtTime(0.5f, Frames / (double)SampleRate);
        source.Start();

        using var rendered = context.RenderToBuffer();

        return Interleave(rendered, 1, Frames);
    }

    private static float[] RenderNativeIir(double[] feedforward, double[] feedback)
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = KolvirAudioGraph.Create(SampleRate, 1);
        Assert.IsNotNull(graph, "the graph took its options");

        var source = AddStartedConstant(graph);
        var filter = graph.AddIir(feedforward, feedback);

        Assert.IsTrue(graph.Connect(source, filter));
        Assert.IsTrue(graph.Connect(filter, KolvirAudioGraph.Destination));

        Assert.IsTrue(graph.SetValueAtTime(source, KolvirAudioAbi.NodeParam, 0f, 0.0));
        Assert.IsTrue(graph.LinearRampToValueAtTime(source, KolvirAudioAbi.NodeParam, 0.5f, Frames / (double)SampleRate));

        var result = new float[Frames];
        graph.Render(result);

        return result;
    }

    [TestMethod]
    public void AWaveShapersCurveRendersTheSameOnBothSides()
    {
        // Curves that between them exercise the ends, the interpolation and the clamp: a straight line,
        // an inversion, a hard clip, a curve with an odd middle entry, and one whose entries are not
        // evenly spaced in the output.
        var curves = new[]
        {
            new[] { -1f, 1f },
            new[] { 1f, -1f },
            new[] { -1f, -1f, 1f, 1f },
            new[] { -1f, -0.25f, 0.5f, 1f },
            new[] { -0.8f, 0.1f, 0.9f },
        };

        foreach (var curve in curves)
        {
            var managed = RenderManagedCurve(curve);
            var native = RenderNativeCurve(curve);

            CollectionAssert.AreEqual(managed, native, $"a curve of {curve.Length} entries");
        }
    }

    [TestMethod]
    public void AWaveShaperWithoutACurveRendersTheSameOnBothSides()
    {
        var managed = RenderManagedCurve(null);
        var native = RenderNativeCurve(null);

        CollectionAssert.AreEqual(managed, native, "no curve");
    }

    [TestMethod]
    public void ACurveSetTwiceBeforeRenderingIsTheSecondOneOnBothSides()
    {
        // Two sets before a boundary collapse to the last, because the curve is state rather than a
        // scheduled event: the managed setter replaces the array and the native one replaces the box.
        var managed = RenderManagedLastCurve();
        var native = RenderNativeLastCurve();

        CollectionAssert.AreEqual(managed, native, "two curves, one boundary");
        Assert.AreEqual(-0.5f, native[0], 1e-6f, "the second curve, not the first");
    }

    /// <summary>A ramp through a shaper with <paramref name="curve"/>, widened past full scale.</summary>
    private static float[] RenderManagedCurve(float[]? curve)
    {
        using var context = new OfflineAudioContext(1, Frames, SampleRate);

        var source = new ConstantSourceNode(context);
        var shaper = new WaveShaperNode(context);

        if (curve is not null)
        {
            shaper.Curve = curve;
        }

        source.Connect(shaper).Connect(context.Destination);

        // Beyond full scale either way, so the clamp at the ends of the curve is part of the comparison.
        source.Offset.SetValueAtTime(-2f, 0.0);
        source.Offset.LinearRampToValueAtTime(2f, Frames / (double)SampleRate);
        source.Start();

        using var rendered = context.RenderToBuffer();

        return Interleave(rendered, 1, Frames);
    }

    private static float[] RenderNativeCurve(float[]? curve)
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = KolvirAudioGraph.Create(SampleRate, 1);
        Assert.IsNotNull(graph, "the graph took its options");

        var source = AddStartedConstant(graph);
        var shaper = graph.AddNode(KolvirAudioAbi.NodeWaveShaper);

        if (curve is not null)
        {
            Assert.IsTrue(graph.SetCurve(shaper, curve));
        }

        Assert.IsTrue(graph.Connect(source, shaper));
        Assert.IsTrue(graph.Connect(shaper, KolvirAudioGraph.Destination));

        Assert.IsTrue(graph.SetValueAtTime(source, KolvirAudioAbi.NodeParam, -2f, 0.0));
        Assert.IsTrue(graph.LinearRampToValueAtTime(source, KolvirAudioAbi.NodeParam, 2f, Frames / (double)SampleRate));

        var result = new float[Frames];
        graph.Render(result);

        return result;
    }

    private static float[] RenderManagedLastCurve()
    {
        using var context = new OfflineAudioContext(1, Frames, SampleRate);

        var source = new ConstantSourceNode(context);
        var shaper = new WaveShaperNode(context);

        shaper.Curve = new[] { -1f, 1f };
        shaper.Curve = new[] { 1f, -1f };

        source.Connect(shaper).Connect(context.Destination);
        source.Offset.Value = 0.5f;
        source.Start();

        using var rendered = context.RenderToBuffer();

        return Interleave(rendered, 1, Frames);
    }

    private static float[] RenderNativeLastCurve()
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = KolvirAudioGraph.Create(SampleRate, 1);
        Assert.IsNotNull(graph, "the graph took its options");

        var source = AddStartedConstant(graph);
        var shaper = graph.AddNode(KolvirAudioAbi.NodeWaveShaper);

        Assert.IsTrue(graph.SetValue(source, KolvirAudioAbi.NodeParam, 0.5f));
        Assert.IsTrue(graph.SetCurve(shaper, new[] { -1f, 1f }));
        Assert.IsTrue(graph.SetCurve(shaper, new[] { 1f, -1f }));
        Assert.IsTrue(graph.Connect(source, shaper));
        Assert.IsTrue(graph.Connect(shaper, KolvirAudioGraph.Destination));

        var result = new float[Frames];
        graph.Render(result);

        return result;
    }

    [TestMethod]
    public void ACompressorRendersTheSameOnBothSides()
    {
        // The one node whose arithmetic is ours rather than the specification's, which makes it the one
        // where the port has to reproduce *our* algorithm and not merely a reasonable compressor. The
        // cases walk a signal through both sides of the threshold, across the knee, and into release.
        foreach (var (amplitude, knee, description) in new[]
        {
            (1.0f, 30f, "full scale across the knee"),
            (0.5f, 30f, "above the threshold"),
            (0.01f, 30f, "below the threshold"),
            (0.5f, 0f, "a hard knee"),
        })
        {
            var managed = RenderManagedCompressor(amplitude, knee);
            var native = RenderNativeCompressor(amplitude, knee);

            CollectionAssert.AreEqual(managed, native, description);
        }
    }

    [TestMethod]
    public void ACompressorWithInstantTimeConstantsRendersTheSameOnBothSides()
    {
        // Zero seconds is a coefficient of one rather than a division by zero, and one second is the
        // slowest either constant goes: the two ends of both ranges.
        foreach (var (attack, release) in new[] { (0.0f, 0.0f), (1.0f, 1.0f), (0.0f, 1.0f), (0.003f, 0.25f) })
        {
            var managed = RenderManagedCompressor(1.0f, attack: attack, release: release);
            var native = RenderNativeCompressor(1.0f, attack: attack, release: release);

            CollectionAssert.AreEqual(managed, native, $"{attack} attack and {release} release");
        }
    }

    [TestMethod]
    public void ACompressorFollowsASignalThatFallsBackBelowTheThresholdOnBothSides()
    {
        // The release is the half of the algorithm that a single-quantum test never reaches: the signal
        // has to be loud enough to squash the gain and then quiet enough to let it go, while the state
        // carries from one quantum to the next.
        var managed = RenderManagedCompressor(1.0f, frames: 4096, quietFrom: 2048);
        var native = RenderNativeCompressor(1.0f, frames: 4096, quietFrom: 2048);

        CollectionAssert.AreEqual(managed, native, "a signal that arrives and leaves");

        // The two halves have to differ or the comparison is of two constants.
        Assert.AreNotEqual(native[100], native[4000], "the render moved");
    }

    private static float[] RenderManagedCompressor(
        float amplitude,
        float knee = 30f,
        float attack = 0.003f,
        float release = 0.25f,
        int frames = Frames,
        int? quietFrom = null)
    {
        using var context = new OfflineAudioContext(1, frames, SampleRate);

        var source = new ConstantSourceNode(context);
        var compressor = new DynamicsCompressorNode(context);

        compressor.Knee.Value = knee;
        compressor.Attack.Value = attack;
        compressor.Release.Value = release;

        source.Connect(compressor).Connect(context.Destination);

        // Loud, and then quiet from `quietFrom`, which is what makes release reachable: a constant
        // would settle and never move again.
        source.Offset.SetValueAtTime(amplitude, 0.0);

        if (quietFrom is int at)
        {
            source.Offset.SetValueAtTime(0.001f, at / (double)SampleRate);
        }

        source.Start();

        using var rendered = context.RenderToBuffer();

        return Interleave(rendered, 1, frames);
    }

    private static float[] RenderNativeCompressor(
        float amplitude,
        float knee = 30f,
        float attack = 0.003f,
        float release = 0.25f,
        int frames = Frames,
        int? quietFrom = null)
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = KolvirAudioGraph.Create(SampleRate, 1);
        Assert.IsNotNull(graph, "the graph took its options");

        var source = AddStartedConstant(graph);
        var compressor = graph.AddNode(KolvirAudioAbi.NodeCompressor);

        Assert.IsTrue(graph.SetValue(compressor, 1, knee));
        Assert.IsTrue(graph.SetValue(compressor, 3, attack));
        Assert.IsTrue(graph.SetValue(compressor, 4, release));

        Assert.IsTrue(graph.Connect(source, compressor));
        Assert.IsTrue(graph.Connect(compressor, KolvirAudioGraph.Destination));

        Assert.IsTrue(graph.SetValueAtTime(source, KolvirAudioAbi.NodeParam, amplitude, 0.0));

        if (quietFrom is int at)
        {
            Assert.IsTrue(graph.SetValueAtTime(source, KolvirAudioAbi.NodeParam, 0.001f, at / (double)SampleRate));
        }

        var result = new float[frames];
        graph.Render(result);

        return result;
    }

    [TestMethod]
    public void ABufferSourcePlaysItsBufferTheSameWayOnBothSides()
    {
        // A ramp-shaped buffer rather than a constant, so a read at the wrong position is a wrong
        // sample rather than the same one: the counts below are the buffer's own sample values.
        foreach (var (channels, rate, description) in new[]
        {
            (1, SampleRate, "mono at the context rate"),
            (2, SampleRate, "stereo at the context rate"),
            (1, SampleRate / 2, "mono at half the context rate"),
            (1, SampleRate * 2, "mono at twice the context rate"),
        })
        {
            var managed = RenderManagedSource(channels, rate);
            var native = RenderNativeSource(channels, rate);

            CollectionAssert.AreEqual(managed, native, description);
        }
    }

    [TestMethod]
    public void ABufferSourceAndItsOffsetAreTheSameOnBothSides()
    {
        foreach (var (delay, offset) in new[] { (0.0, 0.0), (64.0 / SampleRate, 0.0), (0.0, 64.0 / SampleRate), (33.0 / SampleRate, 17.0 / SampleRate) })
        {
            var managed = RenderManagedSource(1, SampleRate, when: delay, offset: offset);
            var native = RenderNativeSource(1, SampleRate, when: delay, offset: offset);

            CollectionAssert.AreEqual(managed, native, $"started at {delay} from {offset}");
        }
    }

    [TestMethod]
    public void ALoopingBufferSourceAndItsRegionAreTheSameOnBothSides()
    {
        foreach (var (start, end) in new[] { (0.0, 0.0), (0.0, 96.0 / SampleRate), (40.0 / SampleRate, 96.0 / SampleRate) })
        {
            var managed = RenderManagedSource(1, SampleRate, loop: true, loopStart: start, loopEnd: end);
            var native = RenderNativeSource(1, SampleRate, loop: true, loopStart: start, loopEnd: end);

            CollectionAssert.AreEqual(managed, native, $"looping {start} to {end}");
        }
    }

    [TestMethod]
    public void ABufferSourceAtADifferentRateIsTheSameOnBothSides()
    {
        // The rate is applied by the node, not by the buffer or the device: a half-speed read has to
        // interpolate between the buffer's own samples.
        var managed = RenderManagedSource(1, SampleRate, playbackRate: 0.5f);
        var native = RenderNativeSource(1, SampleRate, playbackRate: 0.5f);

        CollectionAssert.AreEqual(managed, native, "half speed");

        var detunedManaged = RenderManagedSource(1, SampleRate, detune: 1200f);
        var detunedNative = RenderNativeSource(1, SampleRate, detune: 1200f);

        CollectionAssert.AreEqual(detunedManaged, detunedNative, "an octave up in cents");
    }

    /// <summary>128 frames of a ramp, at <paramref name="rate"/>, planar over <paramref name="channels"/>.</summary>
    private static float[] SourceSamples(int channels, out int frames)
    {
        frames = 128;

        var samples = new float[channels * frames];

        for (var channel = 0; channel < channels; channel++)
        {
            for (var frame = 0; frame < frames; frame++)
            {
                // The second channel counts down, so a source that read one plane for both is visible.
                var sign = channel % 2 == 0 ? 1f : -1f;

                samples[(channel * frames) + frame] = sign * (frame / (float)frames);
            }
        }

        return samples;
    }

    private static float[] RenderManagedSource(
        int channels,
        int rate,
        double when = 0.0,
        double offset = 0.0,
        bool loop = false,
        double loopStart = 0.0,
        double loopEnd = 0.0,
        float playbackRate = 1f,
        float detune = 0f)
    {
        using var context = new OfflineAudioContext(channels, Frames, SampleRate);

        var samples = SourceSamples(channels, out var frames);
        using var buffer = new AudioBuffer(channels, frames, rate);

        for (var channel = 0; channel < channels; channel++)
        {
            var plane = buffer.GetChannelData(channel);

            for (var frame = 0; frame < frames; frame++)
            {
                plane[frame] = samples[(channel * frames) + frame];
            }
        }

        var source = new AudioBufferSourceNode(context, buffer)
        {
            Loop = loop,
        };

        if (loop)
        {
            source.LoopStart = loopStart;
            source.LoopEnd = loopEnd;
        }

        source.PlaybackRate.Value = playbackRate;
        source.Detune.Value = detune;
        source.Connect(context.Destination);
        source.Start(when, offset);

        using var rendered = context.RenderToBuffer();

        return Interleave(rendered, channels, Frames);
    }

    private static float[] RenderNativeSource(
        int channels,
        int rate,
        double when = 0.0,
        double offset = 0.0,
        bool loop = false,
        double loopStart = 0.0,
        double loopEnd = 0.0,
        float playbackRate = 1f,
        float detune = 0f)
    {
        KolvirAudioNative.EnsureLoaded();

        var samples = SourceSamples(channels, out var frames);

        using var graph = KolvirAudioGraph.Create(SampleRate, channels);
        Assert.IsNotNull(graph, "the graph took its options");

        var source = graph.AddBufferSource(channels, frames, rate, samples);

        if (loop)
        {
            Assert.IsTrue(graph.SetLoop(source));
            Assert.IsTrue(graph.SetLoopPoints(source, loopStart, loopEnd));
        }

        Assert.IsTrue(graph.SetValue(source, 0, playbackRate));
        Assert.IsTrue(graph.SetValue(source, 1, detune));
        Assert.IsTrue(graph.Connect(source, KolvirAudioGraph.Destination));
        Assert.IsTrue(graph.StartSource(source, when, offset));

        var result = new float[Frames * channels];
        graph.Render(result);

        return result;
    }

    [TestMethod]
    public void AnOscillatorOfEveryWaveformIsTheSameOnBothSides()
    {
        // Every table a bank holds, read the way the node reads it: a wrong band, a wrong phase step or
        // a wrong sign shows up as a different sample rather than as a different tone.
        foreach (var (type, native) in new[]
        {
            (OscillatorType.Sine, KolvirAudioAbi.WaveSine),
            (OscillatorType.Square, KolvirAudioAbi.WaveSquare),
            (OscillatorType.Sawtooth, KolvirAudioAbi.WaveSawtooth),
            (OscillatorType.Triangle, KolvirAudioAbi.WaveTriangle),
        })
        {
            var managed = RenderManagedOscillator(type);
            var nativeRendered = RenderNativeOscillator(native);

            AssertSameSamples(managed, nativeRendered, $"{type} at 440 Hz");
        }
    }

    [TestMethod]
    public void AnOscillatorAndItsClockAreTheSameOnBothSides()
    {
        foreach (var (when, stop) in new[]
        {
            (0.0, 0.0),
            (64.0 / SampleRate, 0.0),
            (0.0, 96.0 / SampleRate),
            (33.0 / SampleRate, 97.0 / SampleRate),
            (0.0, 33.0 / SampleRate),
            (5000.0 / SampleRate, 0.0),
        })
        {
            var managed = RenderManagedOscillator(OscillatorType.Sawtooth, when: when, stop: stop);
            var nativeRendered = RenderNativeOscillator(
                KolvirAudioAbi.WaveSawtooth,
                when: when,
                stop: stop);

            AssertSameSamples(managed, nativeRendered, $"started at {when}, stopped at {stop}");
        }
    }

    [TestMethod]
    public void AnOscillatorFollowsARampedFrequencyTheSameOnBothSides()
    {
        // The frequency is a-rate, so a ramp on it is a glissando resolved per frame rather than a
        // series of steps - which is the difference between an oscillator and a tone generator.
        var managed = RenderManagedOscillator(OscillatorType.Sine, ramp: 880f);
        var nativeRendered = RenderNativeOscillator(KolvirAudioAbi.WaveSine, ramp: 880f);

        AssertSameSamples(managed, nativeRendered, "a ramp from 440 to 880");
    }

    [TestMethod]
    public void AnOscillatorAndItsDetuneAreTheSameOnBothSides()
    {
        foreach (var cents in new[] { 700f, -1200f, 0f })
        {
            var managed = RenderManagedOscillator(OscillatorType.Triangle, detune: cents);
            var nativeRendered = RenderNativeOscillator(KolvirAudioAbi.WaveTriangle, detune: cents);

            AssertSameSamples(managed, nativeRendered, $"{cents} cents");
        }
    }

    [TestMethod]
    public void AnOscillatorWithNoTableToReadIsSilentOnBothSides()
    {
        // Nyquist has no band, and a negative frequency has no direction: both read as silence, and both
        // must stay silent rather than reading the nearest table.
        foreach (var frequency in new[] { SampleRate / 2f, -440f, 0f })
        {
            var managed = RenderManagedOscillator(OscillatorType.Sine, frequency: frequency);
            var nativeRendered = RenderNativeOscillator(KolvirAudioAbi.WaveSine, frequency: frequency);

            CollectionAssert.AreEqual(managed, nativeRendered, $"{frequency} Hz");
        }
    }

    [TestMethod]
    public void APeriodicWaveIsTheSameOnBothSides()
    {
        // Not a standard waveform: a cosine-only wave with three harmonics, which is what an application
        // builds when it wants a shape the four types do not have.
        var real = new[] { 0f, 0.5f, 0f, 0.25f };
        var imag = new[] { 0f, 0f, 0.3f, 0f };

        var managed = RenderManagedPeriodic(real, imag);
        var nativeRendered = RenderNativePeriodic(real, imag);

        AssertSameSamples(managed, nativeRendered, "a custom wave");
    }

    /// <summary>One oscillator, rendered by the managed side.</summary>
    private static float[] RenderManagedOscillator(
        OscillatorType type,
        float frequency = 440f,
        float detune = 0f,
        double when = 0.0,
        double stop = 0.0,
        float ramp = 0f)
    {
        using var context = new OfflineAudioContext(1, Frames, SampleRate);

        var oscillator = new OscillatorNode(context)
        {
            Type = type,
        };

        oscillator.Frequency.Value = frequency;
        oscillator.Detune.Value = detune;

        if (ramp != 0f)
        {
            oscillator.Frequency.LinearRampToValueAtTime(ramp, Frames / (double)SampleRate);
        }

        oscillator.Connect(context.Destination);
        oscillator.Start(when);

        if (stop != 0.0)
        {
            oscillator.Stop(stop);
        }

        using var rendered = context.RenderToBuffer();

        return Interleave(rendered, 1, Frames);
    }

    /// <summary>One oscillator of a custom wave, rendered by the managed side.</summary>
    private static float[] RenderManagedPeriodic(float[] real, float[] imag)
    {
        using var context = new OfflineAudioContext(1, Frames, SampleRate);

        var wave = new PeriodicWave(context, real, imag);
        var oscillator = new OscillatorNode(context);

        oscillator.SetPeriodicWave(wave);
        oscillator.Connect(context.Destination);
        oscillator.Start();

        using var rendered = context.RenderToBuffer();

        return Interleave(rendered, 1, Frames);
    }

    /// <summary>The same oscillator, built natively.</summary>
    private static float[] RenderNativeOscillator(
        uint waveform,
        float frequency = 440f,
        float detune = 0f,
        double when = 0.0,
        double stop = 0.0,
        float ramp = 0f)
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = KolvirAudioGraph.Create(SampleRate, 1);
        Assert.IsNotNull(graph, "the graph took its options");

        var oscillator = graph.AddOscillator(waveform);

        Assert.IsTrue(graph.SetValue(oscillator, 0, frequency));
        Assert.IsTrue(graph.SetValue(oscillator, 1, detune));

        if (ramp != 0f)
        {
            Assert.IsTrue(graph.LinearRampToValueAtTime(oscillator, 0, ramp, Frames / (double)SampleRate));
        }

        Assert.IsTrue(graph.Connect(oscillator, KolvirAudioGraph.Destination));
        Assert.IsTrue(graph.StartSource(oscillator, when));

        if (stop != 0.0)
        {
            Assert.IsTrue(graph.StopSource(oscillator, stop));
        }

        var result = new float[Frames];
        graph.Render(result);

        return result;
    }

    /// <summary>The same custom waveform, built natively.</summary>
    private static float[] RenderNativePeriodic(float[] real, float[] imag)
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = KolvirAudioGraph.Create(SampleRate, 1);
        Assert.IsNotNull(graph, "the graph took its options");

        var oscillator = graph.AddOscillator(KolvirAudioAbi.WaveSine);

        Assert.IsTrue(graph.SetPeriodicWave(oscillator, real, imag));
        Assert.IsTrue(graph.Connect(oscillator, KolvirAudioGraph.Destination));
        Assert.IsTrue(graph.StartSource(oscillator, 0.0));

        var result = new float[Frames];
        graph.Render(result);

        return result;
    }

    /// <summary>Compares two renders sample by sample, allowing the one tolerance a table needs.</summary>
    private static void AssertSameSamples(float[] expected, float[] actual, string message)
    {
        Assert.AreEqual(expected.Length, actual.Length, $"{message}: the same number of samples");

        for (var index = 0; index < expected.Length; index++)
        {
            SampleParity.AssertSameSample(expected[index], actual[index], $"{message}, sample {index}");
        }
    }

    [TestMethod]
    public void AConvolverRendersTheSameOnBothSides()
    {
        // One partition, one tap: the whole partitioned machinery reduced to a delay, which is the case
        // where a wrong tail offset or a misplaced shift is a wrong sample rather than a wrong sound.
        var input = ConvolverInput(1, Frames);
        var response = new[] { 1f, 0.5f, 0.25f, 0.125f };

        var managed = RenderManagedConvolver(1, input, 1, response, normalize: false);
        var nativeRendered = RenderNativeConvolver(1, input, 1, response, normalize: false);

        CollectionAssert.AreEqual(managed, nativeRendered, "a four-tap response");
    }

    [TestMethod]
    public void AConvolverWithNoResponseIsTheSameOnBothSides()
    {
        // A convolver without an impulse is dry rather than silent, which is what the managed node does
        // before its `Buffer` is given.
        var input = ConvolverInput(1, Frames);

        var managed = RenderManagedConvolver(1, input, 0, [], normalize: true);
        var nativeRendered = RenderNativeConvolver(1, input, 0, [], normalize: true);

        CollectionAssert.AreEqual(managed, nativeRendered, "no impulse response");
    }

    [TestMethod]
    public void AConvolverWithMoreThanOnePartitionIsTheSameOnBothSides()
    {
        // Three hundred frames is three partitions, so a tap in the second and third of them tests the
        // arithmetic that makes partitioning at the quantum exact: a partition contributes at
        // `partition * 128` and not at a transform boundary.
        var input = ConvolverInput(1, Frames * 2);
        var response = new float[300];

        response[0] = 0.5f;
        response[137] = 0.3f;
        response[256] = 0.2f;

        var managed = RenderManagedConvolver(1, input, 1, response, normalize: false);
        var nativeRendered = RenderNativeConvolver(1, input, 1, response, normalize: false);

        CollectionAssert.AreEqual(managed, nativeRendered, "a response of three partitions");
    }

    [TestMethod]
    public void AConvolverNormalizesItsResponseTheSameOnBothSides()
    {
        // Unit energy per channel, which is the managed node's own rule rather than the specification's
        // calibration constant - so the two sides have to agree about a gain that is neither one nor a
        // rounded-off decibel.
        var input = ConvolverInput(2, Frames);
        var response = ConvolverResponse(2, 512);

        var managed = RenderManagedConvolver(2, input, 2, response, normalize: true);
        var nativeRendered = RenderNativeConvolver(2, input, 2, response, normalize: true);

        CollectionAssert.AreEqual(managed, nativeRendered, "a stereo response at unit energy");
    }

    [TestMethod]
    public void AConvolverWithAStereoResponseIsTheSameOnBothSides()
    {
        // Two planes that are not each other's mirror: each input channel is convolved with its own.
        var input = ConvolverInput(2, Frames);
        var response = new float[128 * 2];

        response[0] = 0.8f;
        response[3] = 0.4f;
        response[128 + 1] = 0.6f;

        var managed = RenderManagedConvolver(2, input, 2, response, normalize: false);
        var nativeRendered = RenderNativeConvolver(2, input, 2, response, normalize: false);

        CollectionAssert.AreEqual(managed, nativeRendered, "left and right responses that differ");
    }

    [TestMethod]
    public void AConvolverWithAMonoResponseAndAStereoInputIsTheSameOnBothSides()
    {
        // A one-channel response against both channels: the managed node's reading of a mono impulse,
        // which is not the specification's four-way matrixing.
        var input = ConvolverInput(2, Frames);
        var response = new float[] { 0.5f, 0f, 0.5f, 0f, 0.25f };

        var managed = RenderManagedConvolver(2, input, 1, response, normalize: false);
        var nativeRendered = RenderNativeConvolver(2, input, 1, response, normalize: false);

        CollectionAssert.AreEqual(managed, nativeRendered, "one response, two channels");
    }

    [TestMethod]
    public void AConvolverWithALongResponseIsTheSameOnBothSides()
    {
        // Sixteen partitions, which is where the cost is and where a tail line of the wrong length would
        // show up first: the line has to be able to hold the last partition's second half before the
        // shift discards it.
        var input = ConvolverInput(1, Frames);
        var response = ConvolverResponse(1, 2048);

        var managed = RenderManagedConvolver(1, input, 1, response, normalize: true);
        var nativeRendered = RenderNativeConvolver(1, input, 1, response, normalize: true);

        CollectionAssert.AreEqual(managed, nativeRendered, "a response of sixteen partitions");
    }

    [TestMethod]
    public void AReplacedConvolverResponseIsTheSameOnBothSides()
    {
        // The response a convolver is constructed with is not the one it renders with: both sides get a
        // first response and then a second before anything renders, and the second is what must come
        // out. It is the runtime path with the timing taken out - an offline context cannot swap a
        // buffer mid-render, so "before the first quantum" is the furthest this comparison reaches.
        var input = ConvolverInput(1, Frames);
        var first = new float[128];
        var second = new float[300];

        first[0] = 1f;
        second[7] = 0.5f;
        second[200] = 0.25f;

        var managed = RenderManagedConvolver(1, input, 1, second, normalize: false, before: first);
        var native = RenderNativeConvolver(1, input, 1, second, normalize: false, before: first);

        CollectionAssert.AreEqual(managed, native, "the second response");
    }

    [TestMethod]
    public void AConvolverThatGivesUpItsResponseIsTheSameOnBothSides()
    {
        // Setting the managed node's `Buffer` to null makes it dry again, and the native node's
        // `ClearImpulse` is the same thing. Both are given a response first, so this is the removal
        // path rather than a node that never had one.
        var input = ConvolverInput(1, Frames);
        var response = new float[128];

        response[5] = 1f;

        var managed = RenderManagedConvolver(1, input, 0, [], normalize: true, before: response);
        var native = RenderNativeConvolver(1, input, 0, [], normalize: true, before: response);

        CollectionAssert.AreEqual(managed, native, "a response given up before the render");
    }

    /// <summary>A deterministic input, planar over <paramref name="channels"/>.</summary>
    private static float[] ConvolverInput(int channels, int frames)
    {
        var samples = new float[frames * channels];

        for (var channel = 0; channel < channels; channel++)
        {
            for (var frame = 0; frame < frames; frame++)
            {
                var sign = (frame / 5 % 2 == 0 ? 1 : -1) * (channel == 0 ? 1 : -1);

                samples[(channel * frames) + frame] = sign * 0.25f * (((frame % 97) / 97f) - 0.5f);
            }
        }

        return samples;
    }

    /// <summary>A decaying response with a few taps and no period a partition could match by accident.</summary>
    private static float[] ConvolverResponse(int channels, int frames)
    {
        var samples = new float[frames * channels];

        for (var channel = 0; channel < channels; channel++)
        {
            for (var frame = 0; frame < frames; frame++)
            {
                if (frame % 37 == 0)
                {
                    samples[(channel * frames) + frame] = 0.4f * (1f + channel) / (1 + (frame / 37));
                }
            }
        }

        return samples;
    }

    /// <summary>Renders an input through a managed convolver.</summary>
    /// <param name="channels">The input's width.</param>
    /// <param name="input">The planar input.</param>
    /// <param name="responseChannels">The response's width, or zero for a node with no response.</param>
    /// <param name="response">The planar response.</param>
    /// <param name="normalize">Whether the node scales its response to unit energy.</param>
    /// <param name="before">A response given first and then replaced or removed, or null for none.</param>
    private static float[] RenderManagedConvolver(
        int channels,
        float[] input,
        int responseChannels,
        float[] response,
        bool normalize,
        float[]? before = null)
    {
        using var context = new OfflineAudioContext(channels, Frames, SampleRate);

        var frames = input.Length / channels;
        using var buffer = new AudioBuffer(channels, frames, SampleRate);

        for (var channel = 0; channel < channels; channel++)
        {
            var plane = buffer.GetChannelData(channel);

            for (var frame = 0; frame < frames; frame++)
            {
                plane[frame] = input[(channel * frames) + frame];
            }
        }

        var source = new AudioBufferSourceNode(context, buffer);
        var convolver = new ConvolverNode(context)
        {
            // The order matters and it is the API's rather than this test's: the setter normalizes with
            // whatever `Normalize` says at that moment, so setting it afterwards has no effect until the
            // buffer is given again.
            Normalize = normalize,
        };

        if (before is not null)
        {
            using var first = Impulse(context, 1, before);

            convolver.Buffer = first;
        }

        if (responseChannels > 0)
        {
            using var impulse = Impulse(context, responseChannels, response);

            convolver.Buffer = impulse;
        }
        else if (before is not null)
        {
            convolver.Buffer = null;
        }

        source.Connect(convolver);
        convolver.Connect(context.Destination);
        source.Start();

        using var rendered = context.RenderToBuffer();

        return Interleave(rendered, channels, Frames);
    }

    /// <summary>One response as a managed buffer, which the setter copies out of immediately.</summary>
    private static AudioBuffer Impulse(AudioContext context, int channels, float[] samples)
    {
        var frames = samples.Length / channels;
        var buffer = new AudioBuffer(channels, frames, SampleRate);

        for (var channel = 0; channel < channels; channel++)
        {
            var plane = buffer.GetChannelData(channel);

            for (var frame = 0; frame < frames; frame++)
            {
                plane[frame] = samples[(channel * frames) + frame];
            }
        }

        return buffer;
    }

    /// <summary>Renders the same input through the same convolver, natively.</summary>
    private static float[] RenderNativeConvolver(
        int channels,
        float[] input,
        int responseChannels,
        float[] response,
        bool normalize,
        float[]? before = null)
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = KolvirAudioGraph.Create(SampleRate, channels);
        Assert.IsNotNull(graph, "the graph took its options");

        var frames = input.Length / channels;
        var source = graph.AddBufferSource(channels, frames, SampleRate, input);

        // The construction path when there is one response and it is the first, and the mailbox path
        // when the node's response is going to change - which keeps both covered.
        int convolver;

        if (before is null && responseChannels > 0)
        {
            var responseFrames = response.Length / responseChannels;

            convolver = graph.AddConvolver(
                responseChannels,
                responseFrames,
                SampleRate,
                response,
                normalize);
        }
        else
        {
            convolver = graph.AddNode(KolvirAudioAbi.NodeConvolver);
        }

        if (before is not null)
        {
            Assert.IsTrue(
                graph.SetImpulse(convolver, 1, before.Length, SampleRate, before, normalize),
                "the first response");
        }

        if (before is not null && responseChannels == 0)
        {
            Assert.IsTrue(graph.ClearImpulse(convolver), "and then no response");
        }
        else if (before is not null)
        {
            var responseFrames = response.Length / responseChannels;

            Assert.IsTrue(
                graph.SetImpulse(convolver, responseChannels, responseFrames, SampleRate, response, normalize),
                "the second response");
        }

        Assert.IsTrue(graph.Connect(source, convolver), "the input reaches the convolver");
        Assert.IsTrue(graph.Connect(convolver, KolvirAudioGraph.Destination), "and the convolver the mix");
        Assert.IsTrue(graph.StartSource(source, 0.0), "the source starts");

        var result = new float[Frames * channels];
        graph.Render(result);

        return result;
    }

    [TestMethod]
    public void AnAnalyserTimeDomainReadIsTheSameOnBothSides()
    {
        // The ring is the input copied, so the comparison is about the window it keeps and the order
        // it hands the frames back in - oldest first, as the specification's read fills its array.
        foreach (var size in new[] { 64, 256, 1024 })
        {
            var managed = ReadManagedAnalyser(
                1,
                size,
                null,
                analyser =>
                {
                    var destination = new float[size];

                    analyser.GetFloatTimeDomainData(destination);

                    return destination;
                });

            var native = ReadNativeAnalyser(
                1,
                size,
                null,
                (graph, node) =>
                {
                    var destination = new float[size];

                    Assert.AreEqual(size, graph.ReadAnalyserTimeDomain(node, destination));

                    return destination;
                });

            CollectionAssert.AreEqual(managed, native, $"a window of {size} frames");

            Assert.IsTrue(
                managed.Any(sample => sample != 0f),
                "and the window is not all silence");
        }
    }

    [TestMethod]
    public void AnAnalyserByteTimeDomainReadIsTheSameOnBothSides()
    {
        const int size = 128;

        var managed = ReadManagedAnalyser(
            1,
            size,
            null,
            analyser =>
            {
                var destination = new byte[size];

                analyser.GetByteTimeDomainData(destination);

                return destination;
            });

        var native = ReadNativeAnalyser(
            1,
            size,
            null,
            (graph, node) =>
            {
                var destination = new byte[size];

                Assert.AreEqual(size, graph.ReadAnalyserByteTimeDomain(node, destination));

                return destination;
            });

        CollectionAssert.AreEqual(managed, native, "centred on 128");
    }

    [TestMethod]
    public void AnAnalyserSpectrumIsTheSameOnBothSides()
    {
        // The transform is the one the "every size" cases already pin down, so the interesting part is
        // what surrounds it: the Blackman window, the power, the decibels, and the smoothing the first
        // reading leans on. The comparison gets the harness's one tolerance because a logarithm's last
        // place is the libm's rather than the node's.
        foreach (var size in new[] { 64, 1024, 8192 })
        {
            var managed = ReadManagedAnalyser(
                1,
                size,
                null,
                analyser =>
                {
                    var destination = new float[analyser.FrequencyBinCount];

                    analyser.GetFloatFrequencyData(destination);

                    return destination;
                });

            var native = ReadNativeAnalyser(
                1,
                size,
                null,
                (graph, node) =>
                {
                    var destination = new float[size / 2];

                    Assert.AreEqual(size / 2, graph.ReadAnalyserFrequencyData(node, destination));

                    return destination;
                });

            Assert.AreEqual(managed.Length, native.Length, $"a transform of {size} points");

            for (var bin = 0; bin < managed.Length; bin++)
            {
                SampleParity.AssertSameDecibels(managed[bin], native[bin], $"size {size}, bin {bin}");
            }
        }
    }

    [TestMethod]
    public void AnAnalyserSpectrumSmoothsAgainstItsPreviousReadOnBothSides()
    {
        // Reading twice without rendering in between computes the same spectrum twice, so the second
        // reading is the smoothing alone - which is the place a different reading of the interpolation
        // would show without any audio to hide behind.
        const int size = 256;
        const double smoothing = 0.25;

        var managed = ReadManagedAnalyser(
            1,
            size,
            analyser => analyser.SmoothingTimeConstant = smoothing,
            analyser =>
            {
                var first = new float[analyser.FrequencyBinCount];
                var second = new float[analyser.FrequencyBinCount];

                analyser.GetFloatFrequencyData(first);
                analyser.GetFloatFrequencyData(second);

                Assert.AreNotEqual(first[1], second[1], "and the second reading moved");

                return first.Concat(second).ToArray();
            });

        var native = ReadNativeAnalyser(
            1,
            size,
            (graph, node) => Assert.IsTrue(graph.SetAnalyserSmoothing(node, smoothing)),
            (graph, node) =>
            {
                var first = new float[size / 2];
                var second = new float[size / 2];

                graph.ReadAnalyserFrequencyData(node, first);
                graph.ReadAnalyserFrequencyData(node, second);

                return first.Concat(second).ToArray();
            });

        for (var index = 0; index < managed.Length; index++)
        {
            SampleParity.AssertSameDecibels(managed[index], native[index], $"element {index}");
        }
    }

    [TestMethod]
    public void AnAnalyserByteSpectrumIsTheSameOnBothSides()
    {
        // A byte read is the decibels mapped between the two bounds and clamped, so a bin is allowed to
        // differ by a byte where a float near a boundary rounds to either side of it.
        const int size = 256;

        var managed = ReadManagedAnalyser(
            1,
            size,
            analyser =>
            {
                analyser.SmoothingTimeConstant = 0.0;
                analyser.MinDecibels = -80.0;
                analyser.MaxDecibels = -20.0;
            },
            analyser =>
            {
                var destination = new byte[analyser.FrequencyBinCount];

                analyser.GetByteFrequencyData(destination);

                return destination;
            });

        var native = ReadNativeAnalyser(
            1,
            size,
            (graph, node) =>
            {
                Assert.IsTrue(graph.SetAnalyserSmoothing(node, 0.0));
                Assert.IsTrue(graph.SetAnalyserDecibels(node, -80.0, -20.0));
            },
            (graph, node) =>
            {
                var destination = new byte[size / 2];

                Assert.AreEqual(size / 2, graph.ReadAnalyserByteFrequencyData(node, destination));

                return destination;
            });

        for (var bin = 0; bin < managed.Length; bin++)
        {
            Assert.AreEqual(managed[bin], native[bin], 1, $"bin {bin}");
        }

        Assert.IsTrue(native.Any(value => value == 255), "and something reached the top of the range");
    }

    /// <summary>
    /// Renders a sine through an analyser into the destination on the managed side, and answers with
    /// whatever a read of the meter gives back.
    /// </summary>
    /// <param name="channels">How many channels the context mixes.</param>
    /// <param name="size">The transform size, which is also the length of a time-domain read.</param>
    /// <param name="configure">Anything to set on the node before it renders.</param>
    /// <param name="read">The read itself, taken after the render.</param>
    private static T ReadManagedAnalyser<T>(
        int channels,
        int size,
        Action<AnalyserNode>? configure,
        Func<AnalyserNode, T> read)
    {
        using var context = new OfflineAudioContext(channels, Frames, SampleRate);

        var oscillator = new OscillatorNode(context)
        {
            Type = OscillatorType.Sine,
        };

        var analyser = new AnalyserNode(context)
        {
            FftSize = size,
        };

        oscillator.Frequency.Value = 440f;
        configure?.Invoke(analyser);

        oscillator.Connect(analyser).Connect(context.Destination);
        oscillator.Start();

        context.RenderToBuffer().Dispose();

        return read(analyser);
    }

    /// <summary>The same graph natively, and the same read.</summary>
    private static T ReadNativeAnalyser<T>(
        int channels,
        int size,
        Action<KolvirAudioGraph, int>? configure,
        Func<KolvirAudioGraph, int, T> read)
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = KolvirAudioGraph.Create(SampleRate, channels);

        Assert.IsNotNull(graph, "the graph took its options");

        var oscillator = graph.AddOscillator(KolvirAudioAbi.WaveSine);
        var analyser = graph.AddAnalyser(size);

        Assert.IsTrue(graph.SetValue(oscillator, 0, 440f));
        configure?.Invoke(graph, analyser);

        Assert.IsTrue(graph.Connect(oscillator, analyser));
        Assert.IsTrue(graph.Connect(analyser, KolvirAudioGraph.Destination));
        Assert.IsTrue(graph.StartSource(oscillator, 0.0));

        var rendered = new float[Frames * channels];

        graph.Render(rendered);
        Assert.AreEqual(0u, graph.RefusedCommands, "a legal graph is not refused");

        return read(graph, analyser);
    }

    [TestMethod]
    public void AWorkletIsCalledWithTheSameQuantumOnBothSides()
    {
        // The one place the graph calls code that is not its own. The processor copies its input to its
        // output, so any difference in the planes - a wrong port, a wrong channel count, a wrong
        // stride - is a wrong sample rather than a sound that happens to be right.
        var managed = RenderManagedWorklet(2, static () => new CopyProcessor(), 1, 1);
        var native = RenderNativeWorklet(2, static () => new CopyProcessor(), 1, 1);

        CollectionAssert.AreEqual(managed, native, "a sine through a worklet that copies it");
        Assert.IsTrue(managed.Any(sample => sample != 0f), "and the worklet saw a signal");
    }

    [TestMethod]
    public void AWorkletWithTwoInputsMixesThemTheSameWayOnBothSides()
    {
        // Two input ports, each as wide as what arrives at it, summed by the processor. A node whose
        // second port shared the first's planes would double one tone and lose the other.
        var managed = RenderManagedWorklet(1, static () => new SumProcessor(), 2, 1);
        var native = RenderNativeWorklet(1, static () => new SumProcessor(), 2, 1);

        CollectionAssert.AreEqual(managed, native, "two tones summed by the worklet");
    }

    [TestMethod]
    public void AWorkletsParameterReachesItPerFrameTheSameWayOnBothSides()
    {
        // The parameter is the a-rate path: the processor writes its whole QuantumValues plane out, so
        // the ramp is compared frame by frame rather than once per quantum. It ramps across the whole
        // render rather than across one quantum, because a quantum whose parameter does not move is a
        // quantum the managed node fills only the first value of - a quirk of that side rather than
        // anything a processor should be able to see.
        var managed = RenderManagedWorklet(
            1,
            static () => new PerFrameParameterProcessor(),
            0,
            1,
            worklet =>
            {
                var level = worklet.Parameter("level");

                level.Value = 0.25f;
                level.LinearRampToValueAtTime(0.75f, Frames / (double)SampleRate);
            });

        var native = RenderNativeWorklet(
            1,
            static () => new PerFrameParameterProcessor(),
            0,
            1,
            (graph, node) =>
            {
                Assert.IsTrue(graph.SetValue(node, 0, 0.25f));
                Assert.IsTrue(graph.LinearRampToValueAtTime(node, 0, 0.75f, Frames / (double)SampleRate));
            });

        CollectionAssert.AreEqual(managed, native, "a ramped parameter, frame by frame");

        Assert.AreEqual(0.25f, managed[0], 1e-6f, "and the ramp starts where it was set");
        Assert.AreEqual(
            0.25f + (0.5f * (Frames - 1) / Frames),
            managed[^1],
            1e-6f,
            "and is one frame short of its arrival, which is the frame after the last one");
    }

    [TestMethod]
    public void AWorkletsDeclaredRangeClampsItsParameterOnBothSides()
    {
        // A descriptor's bounds are the managed AudioParam's own clamp, so a value asked for outside them
        // is the bound rather than the value - and both sides must agree on which.
        var managed = RenderManagedWorklet(
            1,
            static () => new ConstantParameterProcessor(),
            0,
            1,
            worklet => worklet.Parameter("level").Value = 5f);

        var native = RenderNativeWorklet(
            1,
            static () => new ConstantParameterProcessor(),
            0,
            1,
            (graph, node) => Assert.IsTrue(graph.SetValue(node, 0, 5f)));

        CollectionAssert.AreEqual(managed, native, "a value past the top of its range");
        Assert.AreEqual(1f, managed[0], 1e-6f, "which is the top of the range");
    }

    [TestMethod]
    public void AWorkletThatThrowsIsSilentOnBothSides()
    {
        // The containment is the C# half's, and it has to be: an exception crossing an
        // [UnmanagedCallersOnly] frame tears the process down. Both sides catch, stop calling, and render
        // the silence the node wrote nothing into - and both report the exception rather than swallowing it.
        var managed = RenderManagedWorkletAndFault(1, static () => new ThrowingWorkletProcessor(), out var managedFault);
        var native = RenderNativeWorkletAndFault(1, static () => new ThrowingWorkletProcessor(), out var nativeFault);

        CollectionAssert.AreEqual(managed, native, "a processor that threw");
        Assert.IsTrue(managed.All(sample => sample == 0f), "the node is silent");
        Assert.IsNotNull(managedFault, "the managed node reports it");
        Assert.IsNotNull(nativeFault, "and so does the native one");
        Assert.IsTrue(managedFault!.Message.Contains("deliberate"), "with the processor's own message");
        Assert.AreEqual("deliberate", nativeFault!.Message, "which is the exception itself, not a copy of it");
    }

    /// <summary>
    /// Renders a sine through a worklet on the managed side, and answers with the interleaved result.
    /// </summary>
    private static float[] RenderManagedWorklet<TProcessor>(
        int channels,
        Func<TProcessor> create,
        int inputs,
        int outputs,
        Action<AudioWorkletNode<TProcessor>>? configure = null)
        where TProcessor : AudioProcessor
    {
        using var context = new OfflineAudioContext(channels, Frames, SampleRate);
        var worklet = new AudioWorkletNode<TProcessor>(context, create, inputs, outputs);

        configure?.Invoke(worklet);

        // One oscillator per input port, at different frequencies, so a port that read the wrong source
        // is visible rather than merely quiet.
        for (int port = 0; port < inputs; port++)
        {
            var oscillator = new OscillatorNode(context) { Type = OscillatorType.Sine };

            oscillator.Frequency.Value = 440f + (port * 100f);
            oscillator.Connect(worklet, 0, port);
            oscillator.Start();
        }

        worklet.Connect(context.Destination);

        using var rendered = context.RenderToBuffer();

        return Interleave(rendered, channels, Frames);
    }

    /// <summary>The same graph natively, and the same result.</summary>
    private static float[] RenderNativeWorklet<TProcessor>(
        int channels,
        Func<TProcessor> create,
        int inputs,
        int outputs,
        Action<KolvirAudioGraph, int>? configure = null)
        where TProcessor : AudioProcessor
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = KolvirAudioGraph.Create(SampleRate, channels);

        Assert.IsNotNull(graph, "the graph took its options");

        var worklet = graph.AddWorklet(create(), inputs, outputs);

        configure?.Invoke(graph, worklet);

        for (int port = 0; port < inputs; port++)
        {
            var oscillator = graph.AddOscillator(KolvirAudioAbi.WaveSine);

            Assert.IsTrue(graph.SetValue(oscillator, 0, 440f + (port * 100f)));
            Assert.IsTrue(graph.Connect(oscillator, 0, worklet, port));
            Assert.IsTrue(graph.StartSource(oscillator, 0.0));
        }

        Assert.IsTrue(graph.Connect(worklet, KolvirAudioGraph.Destination));

        var result = new float[Frames * channels];

        graph.Render(result);
        Assert.AreEqual(0u, graph.RefusedCommands, "a legal graph is not refused");

        return result;
    }

    /// <summary>The managed worklet that throws, and the exception it kept.</summary>
    private static float[] RenderManagedWorkletAndFault<TProcessor>(
        int channels,
        Func<TProcessor> create,
        out Exception? fault)
        where TProcessor : AudioProcessor
    {
        using var context = new OfflineAudioContext(channels, Frames, SampleRate);
        var worklet = new AudioWorkletNode<TProcessor>(context, create, 0, 1);

        worklet.Connect(context.Destination);

        using var rendered = context.RenderToBuffer();

        fault = context.Renderer.LastFault is { } text ? new Exception(text) : null;

        return Interleave(rendered, channels, Frames);
    }

    /// <summary>The same natively, with the exception the processor threw.</summary>
    private static float[] RenderNativeWorkletAndFault<TProcessor>(
        int channels,
        Func<TProcessor> create,
        out Exception? fault)
        where TProcessor : AudioProcessor
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = KolvirAudioGraph.Create(SampleRate, channels);

        Assert.IsNotNull(graph, "the graph took its options");

        var worklet = graph.AddWorklet(create(), 0, 1);

        Assert.IsTrue(graph.Connect(worklet, KolvirAudioGraph.Destination));

        var result = new float[Frames * channels];

        graph.Render(result);

        fault = graph.WorkletFault(worklet);

        return result;
    }

    /// <summary>A worklet that copies every input plane to the matching output plane.</summary>
    private sealed class CopyProcessor : AudioProcessor
    {
        public override TimeSpan TailTime => TimeSpan.Zero;

        public override void Process(in AudioQuantum quantum)
        {
            for (int port = 0; port < quantum.OutputCount; port++)
            {
                for (int channel = 0; channel < quantum.GetOutputChannelCount(port); channel++)
                {
                    quantum.GetInput(port, channel).CopyTo(quantum.GetOutput(port, channel));
                }
            }
        }
    }

    /// <summary>A worklet with two inputs that writes their sum to its one output.</summary>
    private sealed class SumProcessor : AudioProcessor
    {
        public override TimeSpan TailTime => TimeSpan.Zero;

        public override void Process(in AudioQuantum quantum)
        {
            var output = quantum.GetOutput(0, 0);
            var second = quantum.GetInput(1, 0);

            quantum.GetInput(0, 0).CopyTo(output);

            for (int frame = 0; frame < output.Length; frame++)
            {
                output[frame] += second[frame];
            }
        }
    }

    /// <summary>A worklet that declares one parameter called "level", since two tests need one.</summary>
    private abstract class ParameterWorklet : AudioProcessor
    {
        private static readonly AudioParamDescriptor[] Descriptors = [new("level", 0.25f, 0f, 1f)];

        private protected IReadOnlyList<AudioParam> BoundParameters = [];

        public override ReadOnlySpan<AudioParamDescriptor> ParameterDescriptors => Descriptors;

        public override TimeSpan TailTime => TimeSpan.Zero;

        public override void BindParameters(IReadOnlyList<AudioParam> parameters) => BoundParameters = parameters;
    }

    /// <summary>A worklet that writes its parameter's values frame by frame.</summary>
    private sealed class PerFrameParameterProcessor : ParameterWorklet
    {
        public override void Process(in AudioQuantum quantum) =>
            BoundParameters[0].QuantumValues.CopyTo(quantum.GetOutput(0, 0));
    }

    /// <summary>A worklet that writes the value its parameter held at the quantum's first frame.</summary>
    private sealed class ConstantParameterProcessor : ParameterWorklet
    {
        public override void Process(in AudioQuantum quantum) =>
            quantum.GetOutput(0, 0).Fill(BoundParameters[0].QuantumValues[0]);
    }

    /// <summary>A worklet that throws, which the trampoline has to contain.</summary>
    private sealed class ThrowingWorkletProcessor : AudioProcessor
    {
        public override TimeSpan TailTime => TimeSpan.Zero;

        public override void Process(in AudioQuantum quantum) =>
            throw new InvalidOperationException("deliberate");
    }

    /// <summary>One side of a stream comparison: what it played, and what it counted while playing.</summary>
    private readonly record struct StreamRun(float[] Rendered, long Played, long Underruns, bool Buffering);

    /// <summary>
    /// How many frames one pumped block renders, which is two quanta - the unit the realtime driver
    /// renders in, and so the unit a stream has to be fed in.
    /// </summary>
    private const int BlockFrames = AudioGraphConstants.FramesPerQuantum * AudioGraphConstants.QuantaPerBlock;

    /// <summary>A ramp that stays exactly representable in float, so a resampled stream is exact.</summary>
    private static float[] Ramp(int frames)
    {
        var samples = new float[frames];

        for (int frame = 0; frame < frames; frame++)
        {
            samples[frame] = frame / 16384f;
        }

        return samples;
    }

    /// <summary>The same ramp against its own reversal, interleaved, so a swapped channel cannot pass.</summary>
    private static float[] StereoRamp(int frames)
    {
        var samples = new float[frames * 2];

        for (int frame = 0; frame < frames; frame++)
        {
            samples[frame * 2] = frame / 16384f;
            samples[(frame * 2) + 1] = (frames - 1 - frame) / 16384f;
        }

        return samples;
    }

    [TestMethod]
    public void AStreamPlaysItsFramesTheSameOnBothSides()
    {
        // A stream's frames come from the caller rather than from a buffer, so this is the case that says
        // the ring, the read and the interpolation are the same shape as a buffer source's. The caller
        // writes one block per rendered one, which is what a feeder does, so the second block is played
        // from frames written after the first was - the handshake the node exists for.
        var samples = Ramp(8_192);

        var managed = RunManagedStream(samples, 1, SampleRate, blocks: 4);
        var native = RunNativeStream(samples, 1, SampleRate, blocks: 4);

        CollectionAssert.AreEqual(managed.Rendered, native.Rendered, "a mono stream at the context's rate");
        Assert.AreEqual(managed.Played, native.Played, "both name the same position");
        Assert.AreEqual(0, native.Underruns, "a stream that keeps up never runs dry");
    }

    [TestMethod]
    public void AStreamAtAnotherRateIsTheSameOnBothSides()
    {
        // The plan's rule for a stream is the rule for a buffer: where its samples come from differs, what
        // it does with them does not. A 44.1 kHz stream in a 48 kHz context has to land on the samples a
        // 44.1 kHz buffer does, and the managed node's own test compares it to one; this compares the two
        // walks, which is the only comparison the port can fail.
        var samples = Ramp(8_192);

        var managed = RunManagedStream(samples, 1, 44_100, blocks: 4);
        var native = RunNativeStream(samples, 1, 44_100, blocks: 4);

        CollectionAssert.AreEqual(managed.Rendered, native.Rendered, "a 44.1 kHz stream in a 48 kHz context");
        Assert.AreEqual(managed.Played, native.Played, "the source rate changes where the position is, not how fast");
    }

    [TestMethod]
    public void AStereoStreamKeepsItsChannelsApartTheSameOnBothSides()
    {
        // Two channels at one rate, with the right channel the left's reversal: a walk that mixed the
        // planes, or read the ring's interleaving as if it were planar, cannot pass this.
        var samples = StereoRamp(4_096);

        var managed = RunManagedStream(samples, 2, SampleRate, blocks: 4);
        var native = RunNativeStream(samples, 2, SampleRate, blocks: 4);

        CollectionAssert.AreEqual(managed.Rendered, native.Rendered, "a stereo stream");
        Assert.AreNotEqual(
            native.Rendered[2],
            native.Rendered[3],
            "the two channels are different signals, so a swap cannot pass");
    }

    [TestMethod]
    public void AStreamThatRunsDryIsTheSameOnBothSides()
    {
        // The stated trade, and the one a port can get wrong without a sample differing: when the decoder
        // is behind, the walk plays what it has, leaves the rest of the quantum silent, and counts it -
        // and it does not wait, which is the whole reason the ring exists. A stream with less input than
        // the render is the cheapest way to be behind.
        var samples = Ramp(200);

        var managed = RunManagedStream(samples, 1, SampleRate, blocks: 4);
        var native = RunNativeStream(samples, 1, SampleRate, blocks: 4);

        CollectionAssert.AreEqual(managed.Rendered, native.Rendered, "what it had, then silence");
        Assert.AreEqual(managed.Underruns, native.Underruns, "both count the same dry quanta");
        Assert.IsTrue(native.Underruns > 0, "and there were some");
        Assert.AreEqual(managed.Buffering, native.Buffering, "and both agree the last block ran dry");
    }

    [TestMethod]
    public void ASeekPlaysSilenceThenTheFrameItAskedForTheSameOnBothSides()
    {
        // The command the plan describes, run through the ABI: the walk plays silence while the caller
        // seeks and refills, and the frame after the gap is the one the seek asked for. The native side
        // has to be told twice - the request, and then that the caller performed it - because the walk
        // cannot make a decoder move; getting the order of those two wrong renumbers the ring behind the
        // frames that are already in it.
        const int target = 1_000;

        var samples = Ramp(8_192);
        var firstBlock = new float[BlockFrames];
        var fromTarget = new float[BlockFrames];

        Array.Copy(samples, firstBlock, BlockFrames);
        Array.Copy(samples, target, fromTarget, 0, BlockFrames);

        var (context, sink) = TestGraph.Realtime(SampleRate);

        float[] managedPlayed;

        using (context)
        {
            var decoder = new SyntheticDecoder(samples, rate: SampleRate);
            var node = new StreamSourceNode(context, decoder, thread: false);

            node.Connect(context.Destination);
            node.Start();
            node.Fill();
            context.ResumeAsync().GetAwaiter().GetResult();

            TestGraph.Pump(context, 1);

            node.Seek(TimeSpan.FromSeconds((double)target / SampleRate));

            // The feeder's half of the seek, then a block that has nothing to play.
            node.Fill();
            TestGraph.Pump(context, 1);

            // And the refill.
            node.Fill();
            TestGraph.Pump(context, 1);

            managedPlayed = sink.Floats();
            node.Dispose();
        }

        KolvirAudioNative.EnsureLoaded();

        using var graph = KolvirAudioGraph.Create(SampleRate, 1);

        Assert.IsNotNull(graph, "the graph took its options");

        var stream = graph.AddStreamSource(1, SampleRate);

        Assert.IsTrue(graph.Connect(stream, KolvirAudioGraph.Destination), "the stream reaches the destination");
        Assert.IsTrue(graph.StartStream(stream), "the stream started");
        Assert.AreEqual(BlockFrames, graph.WriteStream(stream, firstBlock, BlockFrames), "the first block was taken");

        var nativePlayed = new float[BlockFrames * 3];

        graph.Render(nativePlayed.AsSpan(0, BlockFrames));

        Assert.IsTrue(graph.SeekStream(stream, target), "the seek was asked for");
        Assert.IsTrue(graph.FinishStreamSeek(stream, target), "and reported performed");

        graph.Render(nativePlayed.AsSpan(BlockFrames, BlockFrames));

        Assert.AreEqual(
            BlockFrames,
            graph.WriteStream(stream, fromTarget, BlockFrames),
            "the refill was taken");

        graph.Render(nativePlayed.AsSpan(BlockFrames * 2, BlockFrames));

        CollectionAssert.AreEqual(managedPlayed, nativePlayed, "the block, the gap, and the frame after it");

        Assert.AreEqual(3 * BlockFrames, nativePlayed.Length, "all three blocks were rendered");

        for (int frame = BlockFrames; frame < BlockFrames * 2; frame++)
        {
            Assert.AreEqual(0f, nativePlayed[frame], "the gap is silence");
        }

        Assert.AreEqual(
            (long)target + BlockFrames,
            graph.StreamFramesPlayed(stream),
            "the position is the frame the seek asked for, plus the block that followed it");
    }

    /// <summary>Renders a stream through the managed node, one block per fill, as a feeder would.</summary>
    private static StreamRun RunManagedStream(float[] samples, int channels, int sourceRate, int blocks)
    {
        var (context, sink) = TestGraph.Realtime(SampleRate, channels);

        using (context)
        {
            var decoder = new SyntheticDecoder(samples, channels: channels, rate: sourceRate);
            var node = new StreamSourceNode(context, decoder, thread: false);

            node.Connect(context.Destination);
            node.Start();
            node.Fill();
            context.ResumeAsync().GetAwaiter().GetResult();

            for (int block = 0; block < blocks; block++)
            {
                TestGraph.Pump(context, 1);
                node.Fill();
            }

            var run = new StreamRun(sink.Floats(), node.FramesPlayed, node.Underruns, node.IsBuffering);

            node.Dispose();

            return run;
        }
    }

    /// <summary>Renders the same stream natively, feeding it the same one block per rendered one.</summary>
    private static StreamRun RunNativeStream(float[] samples, int channels, int sourceRate, int blocks)
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = KolvirAudioGraph.Create(SampleRate, channels);

        Assert.IsNotNull(graph, "the graph took its options");

        var stream = graph.AddStreamSource(channels, sourceRate);

        Assert.IsTrue(graph.Connect(stream, KolvirAudioGraph.Destination), "the stream reaches the destination");
        Assert.IsTrue(graph.StartStream(stream), "the stream started");

        int written = 0;
        var rendered = new float[BlockFrames * channels * blocks];

        for (int block = 0; block <= blocks; block++)
        {
            written = FeedStream(graph, stream, samples, channels, written);

            if (block < blocks)
            {
                graph.Render(rendered.AsSpan(block * BlockFrames * channels, BlockFrames * channels));
            }
        }

        return new StreamRun(
            rendered,
            graph.StreamFramesPlayed(stream),
            graph.StreamUnderruns(stream),
            graph.StreamBuffering(stream));
    }

    /// <summary>
    /// Writes the next block of <paramref name="samples"/> if the whole of it fits, which is the rule the
    /// managed feeder follows: a partial block waits rather than splitting one.
    /// </summary>
    /// <remarks>
    /// It also declares the end of the input once there is nothing left to offer, which is what the managed
    /// feeder does when a read comes back empty. That declaration is not a detail: without it the silence
    /// after the tail is starving - one underrun a quantum - and with it the pass has simply finished, which
    /// is the distinction the node's counters exist to draw.
    /// </remarks>
    /// <returns>The frame the next block starts at.</returns>
    private static int FeedStream(
        KolvirAudioGraph graph,
        int stream,
        float[] samples,
        int channels,
        int written)
    {
        int frames = (samples.Length / channels) - written;

        if (frames <= 0)
        {
            Assert.IsTrue(graph.MarkStreamInputEnded(stream), "the end of the input was declared");

            return written;
        }

        if (graph.StreamFreeFrames(stream) < StreamBlockFrames)
        {
            return written;
        }

        int take = Math.Min(frames, StreamBlockFrames);
        var block = new float[take * channels];

        Array.Copy(samples, written * channels, block, 0, take * channels);

        Assert.AreEqual(take, graph.WriteStream(stream, block, take), "a whole block fits, so it was taken");

        return written + take;
    }

    /// <summary>The block a feeder reads at a time, which is the managed node's own constant.</summary>
    private const int StreamBlockFrames = 1_024;

    [TestMethod]
    public void ACycleThroughADelayRendersTheSameOnBothSides()
    {
        // The one thing a topological sort cannot do, and the reason a delay exists: the loop is legal
        // because the delay supplies a quantum of latency, and the walk emits whichever node it reaches
        // first - so that node reads the other's output from the quantum before. Every sample of the
        // transient is compared, which is where a different reading of "a quantum late" would show.
        foreach (var (delayFrames, extraGain, description) in new[]
        {
            (128.0, false, "one quantum of delay"),
            (37.0, false, "a fractional quantum"),
            (300.0, false, "more than a quantum"),
            (128.0, true, "a longer loop"),
        })
        {
            var managed = RenderManagedCycle(delayFrames, extraGain);
            var native = RenderNativeCycle(delayFrames, extraGain);

            CollectionAssert.AreEqual(managed, native, description);
        }
    }

    [TestMethod]
    public void ACycleThatNothingCanBreakIsRefusedOnBothSides()
    {
        // Nothing supplies latency, so there is nowhere for the loop to read from. The managed side
        // throws at the call; the native side counts the refusal at the boundary, because the topology
        // is the render half's - a difference a caller sees, and one worth pinning.
        using var context = new OfflineAudioContext(1, Frames, SampleRate);

        var first = new GainNode(context);
        var second = new GainNode(context);

        first.Connect(second);

        Assert.ThrowsExactly<InvalidOperationException>(() => second.Connect(first));

        KolvirAudioNative.EnsureLoaded();

        using var graph = KolvirAudioGraph.Create(SampleRate, 1)!;
        var nativeFirst = graph.AddNode(KolvirAudioAbi.NodeGain);
        var nativeSecond = graph.AddNode(KolvirAudioAbi.NodeGain);

        Assert.IsTrue(graph.Connect(nativeFirst, nativeSecond), "the edge that is fine");
        Assert.IsTrue(graph.Connect(nativeSecond, nativeFirst), "and the one that is not");

        var result = new float[Frames];
        graph.Render(result);

        Assert.AreEqual(1u, graph.RefusedCommands, "refused at the boundary rather than at the call");
    }

    /// <summary>A constant through a gain, a delay, and back into the gain.</summary>
    private static float[] RenderManagedCycle(double delayFrames, bool extraGain)
    {
        using var context = new OfflineAudioContext(1, Frames, SampleRate);

        var source = new ConstantSourceNode(context);
        var gain = new GainNode(context);
        var delay = new DelayNode(context, 0.01);

        gain.Gain.Value = 0.5f;
        delay.DelayTime.Value = (float)(delayFrames / SampleRate);

        source.Connect(gain);

        if (extraGain)
        {
            // The loop goes through a second gain as well, so it is longer than the delay alone and
            // the walk has more than one way to order it.
            var second = new GainNode(context);

            second.Gain.Value = 0.75f;
            gain.Connect(second).Connect(delay);
            delay.Connect(gain);
            delay.Connect(context.Destination);
        }
        else
        {
            gain.Connect(delay);
            delay.Connect(gain);
            delay.Connect(context.Destination);
        }

        source.Start();

        using var rendered = context.RenderToBuffer();

        return Interleave(rendered, 1, Frames);
    }

    private static float[] RenderNativeCycle(double delayFrames, bool extraGain)
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = KolvirAudioGraph.Create(SampleRate, 1);
        Assert.IsNotNull(graph, "the graph took its options");

        var source = AddStartedConstant(graph);
        var gain = graph.AddNode(KolvirAudioAbi.NodeGain);
        var delay = graph.AddNode(KolvirAudioAbi.NodeDelay, maxDelay: 0.01f);

        Assert.IsTrue(graph.SetValue(gain, KolvirAudioAbi.NodeParam, 0.5f));
        Assert.IsTrue(graph.SetValue(delay, KolvirAudioAbi.NodeParam, (float)(delayFrames / SampleRate)));

        Assert.IsTrue(graph.Connect(source, gain));

        if (extraGain)
        {
            var second = graph.AddNode(KolvirAudioAbi.NodeGain);

            Assert.IsTrue(graph.SetValue(second, KolvirAudioAbi.NodeParam, 0.75f));
            Assert.IsTrue(graph.Connect(gain, second));
            Assert.IsTrue(graph.Connect(second, delay));
            Assert.IsTrue(graph.Connect(delay, gain));
            Assert.IsTrue(graph.Connect(delay, KolvirAudioGraph.Destination));
        }
        else
        {
            Assert.IsTrue(graph.Connect(gain, delay));
            Assert.IsTrue(graph.Connect(delay, gain));
            Assert.IsTrue(graph.Connect(delay, KolvirAudioGraph.Destination));
        }

        var result = new float[Frames];
        graph.Render(result);

        Assert.AreEqual(0u, graph.RefusedCommands, "a legal loop is not refused");

        return result;
    }

    /// <summary>Builds a constant into a gain into the destination, and renders it.</summary>
    private static float[] RenderManaged(
        int channels,
        int frames,
        Action<AudioContext, ConstantSourceNode, GainNode> configure)
    {
        using var context = new OfflineAudioContext(channels, frames, SampleRate);

        var source = new ConstantSourceNode(context);
        var gain = new GainNode(context);

        source.Connect(gain).Connect(context.Destination);
        configure(context, source, gain);

        using var rendered = context.RenderToBuffer();

        return Interleave(rendered, channels, frames);
    }

    /// <summary>The rendered buffer as the native block's layout: interleaved by frame.</summary>
    private static float[] Interleave(AudioBuffer rendered, int channels, int frames)
    {
        // This comparison is about the samples, so the layout has to be the same one on both sides.
        var interleaved = new float[frames * channels];

        for (var channel = 0; channel < channels; channel++)
        {
            var samples = rendered.GetChannelData(channel);

            for (var frame = 0; frame < frames; frame++)
            {
                interleaved[(frame * channels) + channel] = samples[frame];
            }
        }

        return interleaved;
    }

    /// <summary>Adds a constant source and starts it, which is what the context's <c>Start()</c> does.</summary>
    /// <remarks>
    /// A constant that was never started emits silence on both sides: the context's source returns
    /// before it writes, and the crate's constant arm is gated on the same flag. Every parity case with
    /// a constant therefore starts one, and the case that proves the gating is
    /// <c>NativeAudioGraphTests.ANativeSourceHasToBeToldToStart</c>.
    /// </remarks>
    private static int AddStartedConstant(KolvirAudioGraph graph)
    {
        int source = graph.AddNode(KolvirAudioAbi.NodeConstant);

        Assert.IsTrue(graph.StartSource(source, 0.0), "the constant starts");

        return source;
    }

    /// <summary>Builds the same graph natively and renders the same number of frames.</summary>
    private static float[] RenderNative(
        int channels,
        int frames,
        Action<KolvirAudioGraph, int, int> configure)
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = KolvirAudioGraph.Create(SampleRate, channels);
        Assert.IsNotNull(graph, "the graph took its options");

        var source = AddStartedConstant(graph);
        var gain = graph.AddNode(KolvirAudioAbi.NodeGain);

        Assert.IsTrue(source > 0, $"a constant node was added, got {source}");
        Assert.IsTrue(gain > source, $"a gain node was added after it, got {gain}");

        graph.Connect(source, gain);
        graph.Connect(gain, KolvirAudioGraph.Destination);

        configure(graph, source, gain);

        var output = new float[frames * channels];
        graph.Render(output);

        return output;
    }
}
