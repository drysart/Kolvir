namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The seam between a context and whatever renders its graph.
/// </summary>
/// <remarks>
/// A context renders through the renderer it was handed rather than one it made for itself, and a
/// context with no renderer of its own always gets the native one. Nothing here asserts anything
/// about sound - the suite's other cases do that - because the point of a seam is that nothing about
/// the sound changes when you move what is on the other side of it.
/// </remarks>
[TestClass]
public sealed class RendererSeamTests
{
    private const int Rate = 48_000;

    /// <summary>A renderer that forwards every member and counts the quanta asked of it.</summary>
    /// <remarks>
    /// Forwarding rather than faking is the point: a fake would prove only that the driver can call a
    /// method, and this proves that the graph the driver drives - the destination's block, the command
    /// ring, the ended notifications - is reached through the interface too.
    /// </remarks>
    private sealed unsafe class CountingRenderer(IAudioGraphRenderer inner) : IAudioGraphRenderer, INativeNodeBuilder
    {
        public IAudioGraphRenderer Inner { get; } = inner;

        private INativeNodeBuilder Builder => (INativeNodeBuilder)Inner;

        public int Quanta { get; private set; }

        public CommandRing Commands => Inner.Commands;

        public int NodeCount => Inner.NodeCount;

        public long DroppedCommands => Inner.DroppedCommands;

        public long FaultCount => Inner.FaultCount;

        public string? LastFault => Inner.LastFault;

        public long FramesRendered => Inner.FramesRendered;

        public ReadOnlyMemory<byte> OutputBlock => Inner.OutputBlock;

        public float* BlockStart => Inner.BlockStart;

        public int BlockOffsetFrames => Inner.BlockOffsetFrames;

        public int Channels => Inner.Channels;

        public void RenderQuantum()
        {
            Quanta++;
            Inner.RenderQuantum();
        }

        public void MarkEnded(IEndedNotifier node) => Inner.MarkEnded(node);

        public void Release() => Inner.Release();

        public void ReportFault(string message) => Inner.ReportFault(message);

        public void SetOscillatorWaveform(AudioNodeCore node, uint waveform) =>
            Inner.SetOscillatorWaveform(node, waveform);

        public void SetPeriodicWave(AudioNodeCore node, ReadOnlySpan<float> real, ReadOnlySpan<float> imag, bool normalize) =>
            Inner.SetPeriodicWave(node, real, imag, normalize);

        public void SetFilterType(AudioNodeCore node, uint filterType) => Inner.SetFilterType(node, filterType);

        public void SetCurve(AudioNodeCore node, ReadOnlySpan<float> curve) => Inner.SetCurve(node, curve);

        public void SetImpulse(
            AudioNodeCore node,
            int channels,
            int frames,
            int sampleRate,
            IntPtr samples,
            bool normalize) =>
            Inner.SetImpulse(node, channels, frames, sampleRate, samples, normalize);

        public void ClearImpulse(AudioNodeCore node) => Inner.ClearImpulse(node);

        public void SetLoop(AudioNodeCore node, bool enabled) => Inner.SetLoop(node, enabled);

        public void SetLoopPoints(AudioNodeCore node, double start, double end) =>
            Inner.SetLoopPoints(node, start, end);

        public void SetChannelCount(AudioNodeCore node, ChannelCountMode mode, int count) =>
            Inner.SetChannelCount(node, mode, count);

        public void SetInterpretation(AudioNodeCore node, ChannelInterpretation interpretation) =>
            Inner.SetInterpretation(node, interpretation);

        public int Add(AudioNodeCore core) => Builder.Add(core);

        public void Start(AudioNodeCore core, double when, double offset, double duration) =>
            Builder.Start(core, when, offset, duration);

        public void Stop(AudioNodeCore core, double when) => Builder.Stop(core, when);
    }

    [TestMethod]
    public void AContextRendersThroughTheRendererItIsHanded()
    {
        // The property a native renderer rests on: the driver asks the context's renderer for a
        // quantum, whatever that renderer is, and the graph a node built is the one that renders.
        var sink = new RecordingSink { Rate = Rate, Channels = 1 };
        CountingRenderer? handed = null;

        using var context = new AudioContext(
            new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 },
            created => new RealtimeDriver(created, manual: true, () => sink),
            created => handed = new CountingRenderer(
                new NativeGraphRenderer(created, created.SampleRate, created.ChannelCount)));

        Assert.IsNotNull(handed, "the factory ran");
        Assert.AreSame(handed, context.Renderer, "and the context kept the one it was handed");

        var source = new ConstantSourceNode(context);

        source.Offset.Value = 0.5f;
        source.Connect(context.Destination);
        source.Start();

        context.ResumeAsync().GetAwaiter().GetResult();
        TestGraph.Pump(context, 2);

        int quanta = AudioGraphConstants.QuantaPerBlock * 2;

        Assert.AreEqual(quanta, handed.Quanta, "every quantum was asked of it");
        Assert.AreEqual(
            quanta * AudioGraphConstants.FramesPerQuantum,
            handed.FramesRendered,
            "and the clock is the one it reports");

        var played = sink.Floats();

        Assert.AreEqual(quanta * AudioGraphConstants.FramesPerQuantum, played.Length, "two blocks were written");

        for (int frame = 0; frame < played.Length; frame++)
        {
            Assert.AreEqual(0.5f, played[frame], 0f, $"frame {frame} came through the seam");
        }
    }

    [TestMethod]
    public void AContextWithNoRendererOfItsOwnUsesTheNativeRenderer()
    {
        using var context = new AudioContext(new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 });

        Assert.IsInstanceOfType(context.Renderer, typeof(NativeGraphRenderer), "a context renders natively");

        Assert.AreEqual(Rate, context.SampleRate);

        // The block is what a sink is handed, so its length is the contract the drivers rest on: two
        // quanta, interleaved, one float a sample.
        int floats = AudioGraphConstants.QuantaPerBlock * AudioGraphConstants.FramesPerQuantum;

        Assert.AreEqual(
            floats * context.Renderer.Channels * sizeof(float),
            context.Renderer.OutputBlock.Length,
            "the block is two quanta of the context's channels");

        Assert.AreEqual(0L, context.Renderer.FramesRendered, "and nothing has rendered yet");
    }

    [TestMethod]
    public void TheLibraryIsSoughtUnderBothTheReportedRidAndThePortableOne()
    {
        // What this is for: on a distribution the runtime can report a RID that names the distro
        // (ubuntu.24.04-x64) while a package's folders are named with the portable one (linux-x64),
        // and the folder it looked in would never exist. Both names are tried, the exact one first
        // because a package that does carry a distro RID is the more specific answer.
        CollectionAssert.AreEqual(
            new[] { "ubuntu.24.04-x64", "linux-x64" },
            KolvirAudioNative.CandidateRids("ubuntu.24.04-x64", "linux-x64").ToArray(),
            "the reported RID is asked for first, and the portable one after it");

        CollectionAssert.AreEqual(
            new[] { "win-x64" },
            KolvirAudioNative.CandidateRids("win-x64", "win-x64").ToArray(),
            "a host whose reported RID is already the portable one is asked about once");
    }

    [TestMethod]
    public void TheLibraryIsThereWhereverThisSuiteRuns()
    {
        // Every case above and in the rest of this suite that reaches the native renderer depends on
        // this, and the build assets are what put the library beside the test host, so a broken
        // delivery fails here with the loader's own sentence rather than as a mystery about samples.
        string path = KolvirAudioNative.EnsureLoaded();

        Assert.IsTrue(File.Exists(path), $"{path} is the file that was loaded");
    }
}
