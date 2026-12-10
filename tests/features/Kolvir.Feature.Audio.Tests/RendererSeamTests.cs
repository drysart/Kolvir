namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The seam between a context and whatever renders its graph, which is what the port turns on.
/// </summary>
/// <remarks>
/// These are the rows that have to pass before a native renderer can be given to a context at all:
/// that a context renders through the renderer it was handed rather than through one it made for
/// itself, and that the choice between native and the walk is the rule it claims to be - native where
/// the library loads, the walk where it does not, and whatever was asked for above both. Nothing here
/// asserts anything about sound - the suite's other cases do that - because the point of a seam is
/// that nothing about the sound changes when you move what is on the other side of it.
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
    private sealed unsafe class CountingRenderer(IAudioGraphRenderer inner) : IAudioGraphRenderer
    {
        public IAudioGraphRenderer Inner { get; } = inner;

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
                new GraphRenderer(created, created.SampleRate, created.ChannelCount)));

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
    public void TheDefaultRendererIsTheNativeOneWhereItCanLoad()
    {
        // The destination of the port, asserted where it can be: nobody asked for anything, and the
        // library this suite's own build put beside the test host loads.
        Assert.AreEqual(
            AudioRendererKind.Native,
            AudioContext.ChooseRenderer(requested: null, nativeLoads: true),
            "a context that asked for nothing renders natively when the library is there");
    }

    [TestMethod]
    public void TheDefaultRendererIsTheWalkWhereTheLibraryCannotLoad()
    {
        // The floor under it: a machine this package has no artifact for - a RID nobody built - still
        // plays, in managed code, rather than failing to start.
        Assert.AreEqual(
            AudioRendererKind.Managed,
            AudioContext.ChooseRenderer(requested: null, nativeLoads: false),
            "a context that asked for nothing walks the graph when there is no library to render with");
    }

    [TestMethod]
    public void AnApplicationThatAsksForOneRendererGetsIt()
    {
        // The two ways of saying so: the AppContext switch, and KOLVIR_AUDIO_NATIVE set to 0 or 1,
        // which is how the suite runs the same assertions through both renderers.
        Assert.AreEqual(
            AudioRendererKind.Native,
            AudioContext.ChooseRenderer(AudioRendererKind.Native, nativeLoads: false),
            "asking for the native renderer is not answered with a fallback");

        Assert.AreEqual(
            AudioRendererKind.Managed,
            AudioContext.ChooseRenderer(AudioRendererKind.Managed, nativeLoads: true),
            "and asking for the walk is not overridden by a library that happens to be there");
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
        Assert.IsTrue(
            KolvirAudioNative.TryLoad(out string? reason),
            $"the render thread's library loads beside the test host: {reason}");

        Assert.IsNull(reason, "and a library that loaded has nothing to say for itself");

        string path = KolvirAudioNative.EnsureLoaded();

        Assert.IsTrue(File.Exists(path), $"{path} is the file that was loaded");
    }

    [TestMethod]
    public void AContextWithNoRendererOfItsOwnTakesTheOneTheSwitchNames()
    {
        // The rule that survived the port: a context made the ordinary way gets the renderer the
        // switch names, and nothing inside the graph can tell which one it got. Asserting the walk
        // specifically would pin the default, which is the one thing here that is allowed to change.
        using var context = new AudioContext(new AudioContextOptions { SampleRate = Rate, ChannelCount = 1 });

        Assert.AreEqual(
            AudioContext.CurrentRendererKind,
            context.RendererKind,
            "a context with no renderer of its own agrees with the switch");

        Assert.AreEqual(Rate, context.SampleRate);

        // The block is what a sink is handed, so its length is the contract the drivers rest on: two
        // quanta, interleaved, one float a sample. Both renderers answer it the same way, which is why
        // the drivers never had to know which one they had.
        int floats = AudioGraphConstants.QuantaPerBlock * AudioGraphConstants.FramesPerQuantum;

        Assert.AreEqual(
            floats * context.Renderer.Channels * sizeof(float),
            context.Renderer.OutputBlock.Length,
            "the block is two quanta of the context's channels");

        Assert.AreEqual(0L, context.Renderer.FramesRendered, "and nothing has rendered yet");
    }
}
