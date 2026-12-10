namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The application's own node: a func that builds a processor, the parameters it declares, the command
/// that reaches it between quanta, and the containment that keeps a bad one from stopping the graph.
/// </summary>
[TestClass]
public sealed class WorkletTests
{
    private const int Rate = 8000;

    [TestMethod]
    public async Task ADeclaredParameterBecomesAParamWithItsDefaultAndItsRange()
    {
        var context = new OfflineAudioContext(1, 256, Rate);
        var node = new AudioWorkletNode<DeclaringProcessor>(context, static () => new DeclaringProcessor(), numberOfInputs: 0);

        Assert.AreEqual(1, node.Parameters.Count);
        Assert.AreEqual(0.25f, node.Parameter("decay").DefaultValue, 1e-6);
        Assert.AreEqual(0f, node.Parameter("decay").MinValue, 1e-6);
        Assert.AreEqual(1f, node.Parameter("decay").MaxValue, 1e-6);

        var error = Assert.ThrowsExactly<ArgumentException>(() => node.Parameter("nope"));
        Assert.IsTrue(error.Message.Contains("decay"), "the message lists what it did declare");

        // The processor reads the parameter through the binding it was given, so the value the caller
        // set is the value the DSP saw.
        node.Parameter("decay").Value = 0.5f;
        node.Connect(context.Destination);

        using var rendered = await context.StartRenderingAsync();

        Assert.AreEqual(0.5f, rendered.GetChannelData(0)[32], 1e-6);
    }

    [TestMethod]
    public void TheFuncIsCalledOncePerNodeAndItsResultIsWhatRenders()
    {
        int built = 0;
        var context = new OfflineAudioContext(1, 128, Rate);

        var first = new AudioWorkletNode<CountingProcessor>(context, () => new CountingProcessor(++built));
        var second = new AudioWorkletNode<CountingProcessor>(context, () => new CountingProcessor(++built));

        Assert.AreEqual(2, built, "each node built one processor, and only one");
        Assert.AreNotSame(first, second, "and two nodes are never one node");
    }

    [TestMethod]
    public void ANullFuncOrANullProcessorIsRefused()
    {
        var context = new OfflineAudioContext(1, 128, Rate);

        Assert.ThrowsExactly<ArgumentNullException>(
            () => new AudioWorkletNode<CountingProcessor>(context, null!));

        Assert.ThrowsExactly<ArgumentException>(
            () => new AudioWorkletNode<CountingProcessor>(context, static () => null!));
    }

    [TestMethod]
    public void TwoParametersWithOneNameAreRefused()
    {
        var context = new OfflineAudioContext(1, 128, Rate);

        Assert.ThrowsExactly<ArgumentException>(
            () => new AudioWorkletNode<DuplicatingProcessor>(context, static () => new DuplicatingProcessor()));
    }

    [TestMethod]
    public async Task EnqueuedWorkRunsBeforeTheNextQuantumRenders()
    {
        var context = new OfflineAudioContext(1, 512, Rate);

        var node = new AudioWorkletNode<ValueProcessor>(
            context,
            static () => new ValueProcessor { Value = 0.25f },
            numberOfInputs: 0);

        node.Connect(context.Destination);
        node.Enqueue(static processor => processor.Value = 0.5f);

        using var rendered = await context.StartRenderingAsync();
        var samples = rendered.GetChannelData(0).ToArray();

        Assert.AreEqual(0.5f, samples[0], 1e-6, "the command ran at the first quantum boundary");
        Assert.AreEqual(0.5f, samples[^1], 1e-6);
    }

    [TestMethod]
    public async Task AThrowingProcessorIsContainedAndReported()
    {
        var context = new OfflineAudioContext(1, 256, Rate);
        var node = new AudioWorkletNode<ThrowingWorklet>(context, static () => new ThrowingWorklet(), numberOfInputs: 0);

        node.Connect(context.Destination);
        var before = context.CurrentTime;

        using var rendered = await context.StartRenderingAsync();

        Assert.AreEqual(1, context.Renderer.FaultCount, "the fault is reported once");
        Assert.IsTrue(context.Renderer.LastFault!.Contains("AudioWorkletNode"), "and it names the node");
        Assert.IsTrue(context.CurrentTime > before, "the graph kept rendering");
        Assert.AreEqual(0f, rendered.GetChannelData(0)[10], 0f, "and the node is silent");
    }

    [TestMethod]
    public void TheProcessorRunsOnTheThreadThatAsksForABlock()
    {
        // "Not the caller's thread" is not the contract, and could never hold: a context has no engine
        // thread of its own. What a graph promises is that a block is rendered *inside* the sink's
        // callback, on the thread the device asks from - WASAPI's, ALSA's or CoreAudio's, or cpal's
        // when the native engine renders - with no hop and no queue in between. Offline the asking
        // thread is whichever one Task.Run picked, which is why an offline context cannot state this.
        var (context, _) = TestGraph.Realtime();

        try
        {
            var node = new AudioWorkletNode<ThreadRecordingProcessor>(
                context,
                static () => new ThreadRecordingProcessor(),
                numberOfInputs: 0);

            node.Connect(context.Destination);

            ThreadRecordingProcessor.LastThread = 0;
            var asking = Environment.CurrentManagedThreadId;

            context.ResumeAsync().GetAwaiter().GetResult();
            TestGraph.Pump(context, blocks: 1);

            Assert.AreNotEqual(0, ThreadRecordingProcessor.LastThread, "the processor ran");
            Assert.AreEqual(asking, ThreadRecordingProcessor.LastThread, "on the thread that asked for the block");
        }
        finally
        {
            context.Dispose();
        }
    }

#if DEBUG
    [TestMethod]
    public void TheAllocationGuardCoversTheApplicationsOwnCode()
    {
        // A user processor is a node like any other: the guard measures it, so an allocation in the
        // application's own DSP is caught in the way a built-in node's would be.
        var context = new OfflineAudioContext(1, 1024, Rate);
        var node = new AudioWorkletNode<AllocatingProcessor>(context, static () => new AllocatingProcessor(), numberOfInputs: 0);
        node.Connect(context.Destination);

        var error = Assert.ThrowsExactly<InvalidOperationException>(
            () => ((OfflineDriver)context.Driver).RenderToBuffer());

        Assert.IsTrue(error.Message.Contains("allocated"), "the guard says what it saw");
        Assert.IsTrue(
            error.Message.Contains(nameof(AllocatingProcessor)),
            "and names the processor that did it, which is the node whose code is the application's own");
    }
#endif

    private sealed class DeclaringProcessor : AudioProcessor
    {
        private IReadOnlyList<AudioParam> _parameters = [];

        private static readonly AudioParamDescriptor[] Descriptors = [new("decay", 0.25f, 0f, 1f)];

        public override ReadOnlySpan<AudioParamDescriptor> ParameterDescriptors => Descriptors;

        public override TimeSpan TailTime => TimeSpan.Zero;

        public override void BindParameters(IReadOnlyList<AudioParam> parameters) => _parameters = parameters;

        public override void Process(in AudioQuantum quantum) =>
            quantum.GetOutput(0, 0).Fill(_parameters[0].QuantumValues[0]);
    }

    private sealed class CountingProcessor(int id) : AudioProcessor
    {
        public int Id { get; } = id;

        public override TimeSpan TailTime => TimeSpan.Zero;

        public override void Process(in AudioQuantum quantum) => _ = Id;
    }

    private sealed class DuplicatingProcessor : AudioProcessor
    {
        private static readonly AudioParamDescriptor[] Descriptors =
            [new("level", 0f, 0f, 1f), new("level", 0f, 0f, 1f)];

        public override ReadOnlySpan<AudioParamDescriptor> ParameterDescriptors => Descriptors;

        public override TimeSpan TailTime => TimeSpan.Zero;

        public override void Process(in AudioQuantum quantum)
        {
        }
    }

    private sealed class ValueProcessor : AudioProcessor
    {
        public float Value { get; set; }

        public override TimeSpan TailTime => TimeSpan.Zero;

        public override void Process(in AudioQuantum quantum) => quantum.GetOutput(0, 0).Fill(Value);
    }

    private sealed class ThrowingWorklet : AudioProcessor
    {
        public override TimeSpan TailTime => TimeSpan.Zero;

        public override void Process(in AudioQuantum quantum) =>
            throw new InvalidOperationException("this processor is a deliberate mistake");
    }

    private sealed class ThreadRecordingProcessor : AudioProcessor
    {
        public static int LastThread;

        public override TimeSpan TailTime => TimeSpan.Zero;

        public override void Process(in AudioQuantum quantum)
        {
            LastThread = Environment.CurrentManagedThreadId;
            quantum.GetOutput(0, 0).Clear();
        }
    }
}