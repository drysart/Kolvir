namespace Kolvir.Feature.Audio;

/// <summary>One edge leaving a node, as the UI thread knows it.</summary>
internal readonly struct OutgoingEdge(AudioNodeCore destination, int output, int input)
{
    public AudioNodeCore Destination { get; } = destination;

    public int Output { get; } = output;

    public int Input { get; } = input;
}

/// <summary>A node that is built on <see cref="AudioNodeCore"/>, which is every node in the feature.</summary>
internal interface IAudioNodeInternal
{
    /// <summary>The state the renderer walks and the edges the UI thread checks.</summary>
    AudioNodeCore Core { get; }
}

/// <summary>
/// What every node has in common: its ports, its parameters, and the edges leaving it.
/// </summary>
/// <remarks>
/// <para>
/// The public nodes are sealed classes implementing <see cref="IAudioNode"/> and delegating here,
/// because a node that an application derives from could bypass the discipline the whole design rests
/// on: a node is added to the render graph once, at construction, and its port counts and parameter
/// list never change afterwards.
/// </para>
/// <para>
/// <b>The arithmetic lives in the native graph.</b> A core is the identity a node keeps on the
/// application's thread: its ports, its parameters and its slot in the crate. Every mutation is
/// forwarded to the native renderer, which applies it at the next quantum boundary.
/// </para>
/// </remarks>
internal sealed class AudioNodeCore : IDisposable
{
    private readonly List<OutgoingEdge> _outgoing = [];
    private readonly string _name;
    private int _channelCount;

    /// <summary>How the node decides its input width, which the renderer needs to be told.</summary>
    private ChannelCountMode _channelCountMode;

    /// <summary>Whether it mixes by the speaker table or discretely, which the renderer needs to be told.</summary>
    private ChannelInterpretation _channelInterpretation = ChannelInterpretation.Speakers;
    private bool _disposed;
    private bool _retired;

    /// <summary>Builds one node's render state and asks the renderer to take it.</summary>
    /// <param name="context">The context the node renders in.</param>
    /// <param name="name">The node's type name, for diagnostics.</param>
    /// <param name="inputCount">How many input ports it has.</param>
    /// <param name="outputCount">How many output ports it has.</param>
    /// <param name="parameters">The node's parameters, in the order it exposes them.</param>
    /// <param name="channelCountMode">How it decides its input channel count.</param>
    /// <param name="channelCount">The channel count it asks for, within the port cap.</param>
    /// <param name="native">
    /// What this node is in the terms a native graph builds it with, or null for a node that a native
    /// graph will refuse.
    /// </param>
    /// <param name="processor">
    /// The application's own processing, for a worklet node, or null for every node whose arithmetic
    /// lives in the native graph.
    /// </param>
    public AudioNodeCore(
        AudioContext context,
        string name,
        int inputCount,
        int outputCount,
        AudioParam[] parameters,
        ChannelCountMode channelCountMode,
        int channelCount,
        NativeNodeSpec? native = null,
        AudioProcessor? processor = null)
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
        _channelCount = channelCount;
        Native = native;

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
    /// Who to tell when the native graph notices this node ended, or null for a node that has no end.
    /// </summary>
    /// <remarks>
    /// A native graph has only slots, so the note is left on the slot for the renderer to collect
    /// after the quantum - and this is what turns a slot back into the object an application is
    /// listening to. A source assigns it once, when it is built.
    /// </remarks>
    internal IEndedNotifier? EndedNotifier { get; set; }

    /// <summary>
    /// Who to tell that the native graph made room in this node's ring, or null for a node that has none.
    /// </summary>
    /// <remarks>
    /// The renderer signals this after the quantum - and this is what turns a slot back into the
    /// feeder thread that is waiting for room. Without it a feeder that has filled its ring waits for
    /// a wake that never comes; without a wake the next refill is a stall in the sound rather than a
    /// decode behind it.
    /// </remarks>
    internal IStreamWaker? StreamWaker { get; set; }

    /// <summary>What a native graph offers a streamed source, or null for a node that has none.</summary>
    /// <remarks>
    /// A stream is the only node whose state lives on both sides of the thread boundary, so it is the only
    /// node that needs more than a description: its feeder fills a ring the renderer owns, and this is the
    /// way to that ring.
    /// </remarks>
    internal INativeStreamSink? StreamSink { get; }

    /// <summary>What a native graph offers an analyser, or null for a node that has none.</summary>
    /// <remarks>
    /// An analyser's state is read by an application rather than heard, so it is the one node whose
    /// correctness a listener cannot check: this is the way to the ring the graph writes.
    /// </remarks>
    internal INativeAnalyserSink? AnalyserSink { get; }

    /// <summary>What a native graph offers a node that reports a reading, or null for a node that has none.</summary>
    /// <remarks>
    /// A compressor's gain reduction is a number an application draws rather than hears, so it is the
    /// same kind of correctness an analyser's readings are: this is the way to the number the graph
    /// computed.
    /// </remarks>
    internal INativeMeterSink? MeterSink { get; }

    /// <summary>Starts this source in the native graph.</summary>
    /// <param name="when">When it starts, in context seconds.</param>
    /// <param name="offset">Where into what it plays it starts reading, in seconds.</param>
    /// <param name="duration">How long it plays, or zero for as long as it has.</param>
    internal void StartNatively(double when, double offset = 0, double duration = 0)
    {
        if (Context.Renderer is INativeNodeBuilder builder)
        {
            builder.Start(this, when, offset, duration);
        }
    }

    /// <summary>Stops this source in the native graph.</summary>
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

    /// <summary>The application's processor, for a worklet node, or null for a built-in node.</summary>
    public AudioProcessor? Processor { get; }

    /// <summary>The node's parameters, in the order it exposes them.</summary>
    public AudioParam[] Parameters { get; }

    /// <summary>
    /// What this node is in the terms a native graph builds it with, or null for a node that has not
    /// been described.
    /// </summary>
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

    /// <summary>Tells the renderer this node is gone.</summary>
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

    /// <summary>Releases the node, once the renderer is sure it will not read it again.</summary>
    public void Release()
    {
        if (_retired)
        {
            return;
        }

        _retired = true;
        _disposed = true;
        Processor?.Dispose();
    }

    /// <summary>
    /// True when some path of edges leads from one node back to another <em>without</em> passing a
    /// node that supplies latency, which is what makes a cycle unrenderable.
    /// </summary>
    /// <param name="from">Where the search starts.</param>
    /// <param name="target">What it is looking for.</param>
    /// <param name="breakerSeen">Whether the path walked so far has passed a delay.</param>
    /// <param name="visited">The nodes already walked, so that a cycle in the existing graph terminates.</param>
    private static bool ReachesWithoutALatency(
        AudioNodeCore from,
        AudioNodeCore target,
        bool breakerSeen,
        HashSet<AudioNodeCore> visited)
    {
        bool breaks = breakerSeen || from.Native?.Kind == KolvirAudioAbi.NodeDelay;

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
