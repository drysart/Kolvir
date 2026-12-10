using System.Runtime.InteropServices;

namespace Kolvir.Feature.Audio;

/// <summary>One edge leaving a node, as the UI thread knows it.</summary>
internal readonly struct OutgoingEdge(AudioNodeCore destination, int output, int input)
{
    public AudioNodeCore Destination { get; } = destination;

    public int Output { get; } = output;

    public int Input { get; } = input;
}

/// <summary>
/// A processor whose node supplies the latency that makes a cycle renderable.
/// </summary>
/// <remarks>
/// Implemented by <see cref="DelayNode"/>'s processor and nothing else. It is a marker rather than a
/// method because the connection check only has to know that the delay exists in the loop, not how
/// long it is: the render order guarantees one quantum whatever the node is set to.
/// </remarks>
internal interface ICycleBreaker
{
}

/// <summary>A node that is built on <see cref="AudioNodeCore"/>, which is every node in the feature.</summary>
internal interface IAudioNodeInternal
{
    /// <summary>The state the renderer walks and the edges the UI thread checks.</summary>
    AudioNodeCore Core { get; }
}

/// <summary>
/// What every node has in common: its ports, the planes it renders into, its parameters, and the
/// edges leaving it.
/// </summary>
/// <remarks>
/// <para>
/// The public nodes are sealed classes implementing <see cref="IAudioNode"/> and delegating here,
/// because a node that an application derives from could bypass the buffer discipline the whole
/// design rests on: everything a node reads must come from memory the graph owns, allocated once,
/// never on the render thread.
/// </para>
/// <para>
/// <b>The planes are native memory, one arena per node, allocated when the node is created.</b>
/// Every port reserves room for the widest channel count it may take, so a node whose input grows
/// from mono to stereo reuses memory rather than reallocating at a quantum boundary - and nothing
/// in the render path ever allocates.
/// </para>
/// </remarks>
internal sealed unsafe class AudioNodeCore : IDisposable
{
    private readonly List<OutgoingEdge> _outgoing = [];
    private readonly string _name;
    private float* _inputArena;
    private float* _outputArena;
    private float* _parameterArena;
    private float** _inputPlanes;
    private float** _outputPlanes;
    private int* _inputChannelCounts;
    private int* _outputChannelCounts;
    private int _channelCount;

    /// <summary>How the node decides its input width, which a renderer needs to be told.</summary>
    private ChannelCountMode _channelCountMode;

    /// <summary>Whether it mixes by the speaker table or discretely, which a renderer needs to be told.</summary>
    private ChannelInterpretation _channelInterpretation = ChannelInterpretation.Speakers;
    private bool _disposed;
    private bool _retired;

    /// <summary>Builds one node's render state and asks the renderer to take it.</summary>
    /// <param name="context">The context the node renders in.</param>
    /// <param name="name">The node's type name, for diagnostics.</param>
    /// <param name="inputCount">How many input ports it has.</param>
    /// <param name="outputCount">How many output ports it has.</param>
    /// <param name="processor">The work the node does.</param>
    /// <param name="parameters">The node's parameters, in the order it exposes them.</param>
    /// <param name="channelCountMode">How it decides its input channel count.</param>
    /// <param name="channelCount">The channel count it asks for, within the port cap.</param>
    /// <param name="fixedInputChannels">Per-port input counts the node insists on, or null.</param>
    /// <param name="fixedOutputChannels">Per-port output counts the node insists on, or null.</param>
    /// <param name="native">
    /// What this node is in the terms a native graph builds it with, or null for a node that cannot
    /// be built outside the managed walk yet. The walk never reads it; a native renderer reads
    /// nothing else.
    /// </param>
    public AudioNodeCore(
        AudioContext context,
        string name,
        int inputCount,
        int outputCount,
        AudioProcessor processor,
        AudioParam[] parameters,
        ChannelCountMode channelCountMode,
        int channelCount,
        int[]? fixedInputChannels = null,
        int[]? fixedOutputChannels = null,
        NativeNodeSpec? native = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(inputCount, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(outputCount, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(channelCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(channelCount, AudioGraphConstants.MaxChannelsPerPort);

        Context = context;
        _name = name;
        InputCount = inputCount;
        OutputCount = outputCount;
        Processor = processor;
        Parameters = parameters;
        // The backing fields, not the properties: the native node does not exist yet, so a forward here
        // would name the wrong slot - slot zero is the destination, which would be a channel-count
        // command for a node nobody asked about. The mode is forwarded once, below, when the slot is
        // known.
        _channelCountMode = channelCountMode;
        _channelCount = channelCount;        FixedInputChannels = fixedInputChannels;
        FixedOutputChannels = fixedOutputChannels;
        Native = native;

        const int Frames = AudioGraphConstants.FramesPerQuantum;
        const int Max = AudioGraphConstants.MaxChannelsPerPort;

        _inputArena = NativeAudioMemory.AllocateZeroed<float>(Math.Max(1, inputCount * Max) * Frames);
        _outputArena = NativeAudioMemory.AllocateZeroed<float>(Math.Max(1, outputCount * Max) * Frames);
        _inputPlanes = NativeAudioMemory.AllocatePointers(Math.Max(1, inputCount * Max));
        _outputPlanes = NativeAudioMemory.AllocatePointers(Math.Max(1, outputCount * Max));
        _inputChannelCounts = NativeAudioMemory.AllocateZeroed<int>(Math.Max(1, inputCount));
        _outputChannelCounts = NativeAudioMemory.AllocateZeroed<int>(Math.Max(1, outputCount));

        for (int port = 0; port < inputCount; port++)
        {
            for (int channel = 0; channel < Max; channel++)
            {
                _inputPlanes[(port * Max) + channel] = _inputArena + (((port * Max) + channel) * Frames);
            }
        }

        for (int port = 0; port < outputCount; port++)
        {
            for (int channel = 0; channel < Max; channel++)
            {
                _outputPlanes[(port * Max) + channel] = _outputArena + (((port * Max) + channel) * Frames);
            }
        }

        if (parameters.Length > 0)
        {
            _parameterArena = NativeAudioMemory.AllocateZeroed<float>(parameters.Length * Frames);

            for (int i = 0; i < parameters.Length; i++)
            {
                parameters[i].AttachValues(_parameterArena + (i * Frames));
            }
        }

        // A native renderer builds the node now, on this thread, from the description: the native
        // command ring is single-producer and belongs to this half, so a node is not something the
        // render thread can add. A node it cannot build throws here, at the call that made it, which
        // is the only place a caller can be told.
        _nativeIndex = context.Renderer is INativeNodeBuilder builder ? builder.Add(this) : NoNativeNode;
        StreamSink = context.Renderer as INativeStreamSink;
        AnalyserSink = context.Renderer as INativeAnalyserSink;
        MeterSink = context.Renderer as INativeMeterSink;

        // Now that the slot is known, the mode the node was built with reaches the crate: a native node
        // is materialized with the engine's defaults, and a splitter built `Explicit` would have mixed
        // its input by the wrong rule until somebody changed the property.
        context.Renderer.SetChannelCount(this, _channelCountMode, _channelCount);

        context.Track(this);
        context.Renderer.Commands.TryEnqueue(GraphCommand.Register(this));
    }

    /// <summary>The index of a node that has no slot in a native graph.</summary>
    internal const int NoNativeNode = -1;

    /// <summary>This node's slot in a native graph, or <see cref="NoNativeNode"/>.</summary>
    internal int NativeIndex => _nativeIndex;

    /// <summary>
    /// The slot, once a renderer has built the node. Starts at "no slot" rather than zero, because zero
    /// is the destination and a core that has not been built yet must not name it.
    /// </summary>
    private readonly int _nativeIndex = NoNativeNode;

    /// <summary>
    /// Who to tell when a native graph notices this node ended, or null for a node that cannot.
    /// </summary>
    /// <remarks>
    /// The managed walk raises the event from the processor, which has the node in hand. A native graph
    /// has only slots, so the note is left on the slot for the renderer to collect after the quantum -
    /// and this is what turns a slot back into the object an application is listening to. A source
    /// assigns it once, when it is built; nothing else has an end to report.
    /// </remarks>
    internal IEndedNotifier? EndedNotifier { get; set; }

    /// <summary>
    /// Who to tell that a native graph made room in this node's ring, or null for a node that has none.
    /// </summary>
    /// <remarks>
    /// The managed walk raises this from the processor, which runs on the render thread and can signal
    /// directly. A native graph renders a slot and nothing else, so the renderer signals after the
    /// quantum - and this is what turns a slot back into the feeder thread that is waiting for room.
    /// Without it a feeder that has filled its ring waits for a wake that never comes; without a wake the
    /// next refill is a stall in the sound rather than a decode behind it.
    /// </remarks>
    internal IStreamWaker? StreamWaker { get; set; }

    /// <summary>
    /// What a native graph offers a streamed source, or null under a renderer that walks the managed ones.
    /// </summary>
    /// <remarks>
    /// A stream is the only node whose state lives on both sides of the thread boundary, so it is the only
    /// node that needs more than a description: its feeder fills a ring the renderer owns, and this is the
    /// way to that ring. Every other node finds everything it needs in <see cref="Native"/> and its sink.
    /// </remarks>
    internal INativeStreamSink? StreamSink { get; }

    /// <summary>
    /// What a native graph offers an analyser, or null under a renderer that walks the managed ones.
    /// </summary>
    /// <remarks>
    /// An analyser's state is read by an application rather than heard, so it is the one node whose
    /// correctness a listener cannot check: a native graph that kept its own ring would leave every meter
    /// flat while the sound was perfect. This is the way to the ring the walk actually writes.
    /// </remarks>
    internal INativeAnalyserSink? AnalyserSink { get; }

    /// <summary>
    /// What a native graph offers a node that reports a reading, or null under a renderer that walks the
    /// managed ones.
    /// </summary>
    /// <remarks>
    /// A compressor's gain reduction is a number an application draws rather than hears, so it is the
    /// same kind of correctness an analyser's readings are: the native graph computes it, and this is
    /// the way to the number it computed.
    /// </remarks>
    internal INativeMeterSink? MeterSink { get; }

    /// <summary>
    /// Starts this source in a native graph as well, when it has one.
    /// </summary>
    /// <param name="when">When it starts, in context seconds.</param>
    /// <param name="offset">Where into what it plays it starts reading, in seconds.</param>
    /// <param name="duration">How long it plays, or zero for as long as it has.</param>
    /// <remarks>
    /// Both sides are told, like a parameter's automation: the managed processor keeps its own state so
    /// the walked side still starts, and the native source learns what a library source has to be told
    /// or it never plays at all. It disappears with the managed processors.
    /// </remarks>
    internal void StartNatively(double when, double offset = 0, double duration = 0)
    {
        if (Context.Renderer is INativeNodeBuilder builder)
        {
            builder.Start(this, when, offset, duration);
        }
    }

    /// <summary>Stops this source in a native graph as well, when it has one.</summary>
    /// <param name="when">When it stops, in context seconds.</param>
    internal void StopNatively(double when)
    {
        if (Context.Renderer is INativeNodeBuilder builder)
        {
            builder.Stop(this, when);
        }
    }

    /// <summary>The context the node renders in.</summary>
    public AudioContext Context { get; }

    /// <summary>How many inputs the node has.</summary>
    public int InputCount { get; }

    /// <summary>How many outputs the node has.</summary>
    public int OutputCount { get; }

    /// <summary>The work the node does.</summary>
    public AudioProcessor Processor { get; }

    /// <summary>The node's parameters, in the order it exposes them.</summary>
    public AudioParam[] Parameters { get; }

    /// <summary>
    /// Per-port channel counts the node insists on, whatever the mode says, or null for the usual rule.
    /// </summary>
    /// <remarks>
    /// A splitter's input is as wide as its output count and each of its outputs is mono; a merger
    /// takes mono inputs and produces one N-channel output; a stereo panner is stereo whatever arrives.
    /// The specification fixes all three by name, and honouring <see cref="ChannelCountMode"/> there
    /// would make the port count ambiguous rather than flexible.
    /// </remarks>
    public int[]? FixedInputChannels { get; }

    /// <summary>Per-port output channel counts the node insists on, or null for the usual rule.</summary>
    public int[]? FixedOutputChannels { get; }

    /// <summary>The edges this node is feeding, as the application's thread knows them.</summary>
    /// <remarks>
    /// A native renderer needs them for one thing the crate cannot do yet: retiring a node, which is
    /// only meaningful once the edges it fed are gone.
    /// </remarks>
    public IReadOnlyList<OutgoingEdge> Outgoing => _outgoing;

    /// <summary>
    /// What this node is in the terms a native graph builds it with, or null for a node that has not
    /// been described yet.
    /// </summary>
    /// <remarks>
    /// The managed walk ignores it: it was handed the processor that does the work, and a description
    /// would be a second opinion about a node the renderer already has. It exists for the other side
    /// of the seam, which has to construct the node from numbers and cannot be handed a processor.
    /// </remarks>
    public NativeNodeSpec? Native { get; }

    /// <summary>How the node decides how many channels its input has.</summary>
    public ChannelCountMode ChannelCountMode
    {
        get => _channelCountMode;
        set
        {
            _channelCountMode = value;
            Context.Renderer.SetChannelCount(this, _channelCountMode, _channelCount);
        }
    }

    /// <summary>How channels are mixed when a connection does not match the node's input count.</summary>
    public ChannelInterpretation ChannelInterpretation
    {
        get => _channelInterpretation;
        set
        {
            _channelInterpretation = value;
            Context.Renderer.SetInterpretation(this, _channelInterpretation);
        }
    }

    /// <summary>The channel count the node asks for.</summary>
    public int ChannelCount
    {
        get => _channelCount;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, AudioGraphConstants.MaxChannelsPerPort);

            _channelCount = value;
            Context.Renderer.SetChannelCount(this, _channelCountMode, _channelCount);
        }
    }

    /// <summary>The first plane of one input port, for the renderer's mixing.</summary>
    public float* InputPlaneBase(int port) => _inputArena + (port * AudioGraphConstants.MaxChannelsPerPort * AudioGraphConstants.FramesPerQuantum);

    /// <summary>The first plane of one output port, for a consumer's mixing.</summary>
    public float* OutputPlaneBase(int port) => _outputArena + (port * AudioGraphConstants.MaxChannelsPerPort * AudioGraphConstants.FramesPerQuantum);

    /// <summary>The plane pointers a quantum is built from, port-major and channel-minor.</summary>
    public float** InputPlanes => _inputPlanes;

    /// <summary>The plane pointers a quantum is built from, port-major and channel-minor.</summary>
    public float** OutputPlanes => _outputPlanes;

    /// <summary>The channel count of each input port, which the renderer decides.</summary>
    public int* InputChannelCounts => _inputChannelCounts;

    /// <summary>The channel count of each output port, which the renderer decides.</summary>
    public int* OutputChannelCounts => _outputChannelCounts;

    /// <summary>The node's type name, for a diagnostic that has to point at one node.</summary>
    public string Name => _name;

    /// <summary>True once the node has been disposed and may not be used again.</summary>
    public bool IsDisposed => _disposed;

    /// <summary>
    /// Connects one output to one input, refusing everything the call site can be told about.
    /// </summary>
    /// <param name="destination">The node to feed.</param>
    /// <param name="output">This node's output port.</param>
    /// <param name="input">The destination's input port.</param>
    /// <returns>The destination's core, so that the caller can return its node for chaining.</returns>
    public AudioNodeCore Connect(AudioNodeCore destination, int output, int input)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!ReferenceEquals(destination.Context, Context))
        {
            throw new ArgumentException(
                "A node belongs to one context, and this one belongs to another. " +
                "Two contexts have two clocks, so an edge between them has no time to render at.",
                nameof(destination));
        }

        ObjectDisposedException.ThrowIf(destination._disposed, destination);

        if ((uint)output >= (uint)OutputCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(output),
                output,
                $"A {_name} has {OutputCount} output(s).");
        }

        if ((uint)input >= (uint)destination.InputCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(input),
                input,
                $"A {destination._name} has {destination.InputCount} input(s).");
        }

        if (ReachesWithoutALatency(destination, this, breakerSeen: false, []))
        {
            throw new InvalidOperationException(
                $"Connecting a {_name} to a {destination._name} would make a cycle, and nothing in it " +
                "supplies the latency that would make a cycle renderable. A cycle is legal only " +
                "through a DelayNode, which reads what it wrote a quantum earlier.");
        }

        _outgoing.Add(new OutgoingEdge(destination, output, input));
        Context.Renderer.Commands.TryEnqueue(GraphCommand.Connect(this, destination, output, input));
        return destination;
    }

    /// <summary>Removes edges, by destination and port where one is given.</summary>
    /// <param name="destination">The node to stop feeding, or null for every edge.</param>
    /// <param name="output">This node's output port, or -1 for every output.</param>
    /// <param name="input">The destination's input port, or -1 for every input.</param>
    public void Disconnect(AudioNodeCore? destination, int output = -1, int input = -1)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        for (int i = _outgoing.Count - 1; i >= 0; i--)
        {
            var edge = _outgoing[i];

            if ((destination is not null && !ReferenceEquals(edge.Destination, destination)) ||
                (output >= 0 && edge.Output != output) ||
                (input >= 0 && edge.Input != input))
            {
                continue;
            }

            _outgoing.RemoveAt(i);
            Context.Renderer.Commands.TryEnqueue(
                GraphCommand.Disconnect(this, edge.Destination, edge.Output, edge.Input));
        }
    }

    /// <summary>Releases the node's planes and tells the renderer it is gone.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _outgoing.Clear();

        if (Context.State == AudioContextState.Closed)
        {
            Release();
            return;
        }

        Context.Renderer.Commands.TryEnqueue(GraphCommand.Retire(this));
    }

    /// <summary>Releases the planes, once the renderer is sure it will not read them again.</summary>
    public void Release()
    {
        if (_retired)
        {
            return;
        }

        _retired = true;
        _disposed = true;
        Processor.Dispose();

        NativeAudioMemory.Free(ref _inputArena);
        NativeAudioMemory.Free(ref _outputArena);
        NativeAudioMemory.Free(ref _parameterArena);
        NativeAudioMemory.FreePointers(ref _inputPlanes);
        NativeAudioMemory.FreePointers(ref _outputPlanes);
        NativeAudioMemory.Free(ref _inputChannelCounts);
        NativeAudioMemory.Free(ref _outputChannelCounts);
    }
    /// <summary>
    /// True when some path of edges leads from one node back to another <em>without</em> passing a
    /// node that supplies latency, which is what makes a cycle unrenderable.
    /// </summary>
    /// <param name="from">Where the walk starts.</param>
    /// <param name="target">What it is looking for.</param>
    /// <param name="breakerSeen">Whether the path walked so far has passed a delay.</param>
    /// <param name="visited">The nodes already walked, so that a cycle in the existing graph terminates.</param>
    private static bool ReachesWithoutALatency(
        AudioNodeCore from,
        AudioNodeCore target,
        bool breakerSeen,
        HashSet<AudioNodeCore> visited)
    {
        bool breaks = breakerSeen || from.Processor is ICycleBreaker;

        if (ReferenceEquals(from, target))
        {
            return !breaks;
        }

        if (!visited.Add(from))
        {
            return false;
        }

        foreach (var edge in from._outgoing)
        {
            if (ReachesWithoutALatency(edge.Destination, target, breaks, visited))
            {
                return true;
            }
        }

        return false;
    }
}
