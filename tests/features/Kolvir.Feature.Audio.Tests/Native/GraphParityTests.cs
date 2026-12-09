namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The native graph against the managed one, sample for sample.
/// </summary>
/// <remarks>
/// <para>
/// This is the harness the port scope says has to exist before the first node is ported, and these are
/// its first cases: the same graph built twice - once on <see cref="OfflineAudioContext"/>, once on the
/// native walk - rendered and compared. It is the only way to know a ported node is the same node
/// rather than one that sounds right.
/// </para>
/// <para>
/// The numeric target is exact equality and the tests assert it. Nothing here should need a tolerance:
/// both sides do the same arithmetic in the same order on the same values, and the suite's own 1e-6
/// convention is for tests that reason about audio rather than about porting. If a platform ever
/// disagrees, that is the finding and not the noise.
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

        // Interleaved the way the native block is: this comparison is about the samples, so the layout
        // has to be the same one on both sides.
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

    /// <summary>Builds the same graph natively and renders the same number of frames.</summary>
    private static float[] RenderNative(
        int channels,
        int frames,
        Action<KolvirAudioGraph, int, int> configure)
    {
        KolvirAudioNative.EnsureLoaded();

        using var graph = KolvirAudioGraph.Create(SampleRate, channels);
        Assert.IsNotNull(graph, "the graph took its options");

        var source = graph.AddNode(KolvirAudioAbi.NodeConstant);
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
