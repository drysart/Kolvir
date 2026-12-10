namespace Kolvir.Feature.Audio;

/// <summary>
/// The construction half of a native renderer: a native graph built out of node descriptions.
/// </summary>
/// <remarks>
/// <para>
/// This is the piece that turns "a node knows what it is" into "Rust has that node". It is separate
/// from a renderer on purpose, because the two halves happen on different threads and fail
/// differently: construction is called by whoever made the node, on the thread that owns the control
/// half, and a node it cannot build is a caller's mistake worth throwing at. Rendering is called by
/// the render thread, which has nobody to throw at.
/// </para>
/// <para>
/// <b>Parameters are attached here too.</b> A node's <see cref="AudioParam"/> gets a sink bound to the
/// native slot and the parameter's index, so every scheduling verb the application calls lands on the
/// render thread's timeline. The indices are the managed ones - the array order the node exposes - and
/// they match the crate's because a node's parameters are the same list on both sides: this is the
/// assumption a parity case has to hold me to, one node kind at a time.
/// </para>
/// <para>
/// A node with no description is refused rather than silently built as the wrong kind. That is the
/// same discipline as an unported verb: unsupported has to sound like unsupported.
/// </para>
/// </remarks>
internal sealed class NativeAudioGraph : IDisposable
{
    private readonly KolvirAudioGraph _graph;
    private long _framesRendered;

    private NativeAudioGraph(KolvirAudioGraph graph) => _graph = graph;

    /// <summary>Builds a native graph for a context's rate and channel count.</summary>
    /// <param name="sampleRate">The rate to render at, in Hz.</param>
    /// <param name="channels">How many channels the destination has.</param>
    /// <param name="nodeCapacity">How many nodes the graph may hold, or 0 for the crate's default.</param>
    public static NativeAudioGraph Create(int sampleRate, int channels, int nodeCapacity = 0)
    {
        KolvirAudioNative.EnsureLoaded();

        return KolvirAudioGraph.Create(sampleRate, channels, nodeCapacity) is { } graph
            ? new NativeAudioGraph(graph)
            : throw new InvalidOperationException("the crate refused the graph's options");
    }

    /// <summary>The crate's destination slot, which every graph has from construction.</summary>
    public const int Destination = KolvirAudioGraph.Destination;

    /// <summary>How many frames have been rendered, which is a context's clock.</summary>
    public long FramesRendered => _framesRendered;

    /// <summary>Adds one node from its description and points its parameters at the native graph.</summary>
    /// <param name="core">The node's core, which carries the description and the parameters.</param>
    /// <returns>The node's slot, which an edge and a command name it by.</returns>
    /// <exception cref="NotSupportedException">The node has no native description yet.</exception>
    public int Build(AudioNodeCore core)
    {
        ArgumentNullException.ThrowIfNull(core);

        var spec = core.Native ?? throw new NotSupportedException(
            $"A {core.Name} has no native description yet, so a native renderer cannot build it. " +
            "Every node in a context has to be described before that context can render natively.");

        int node = Add(spec);

        for (int i = 0; i < core.Parameters.Length; i++)
        {
            core.Parameters[i].AttachSink(new ParamSink(_graph, node, (uint)i));
        }

        return node;
    }

    /// <summary>Adds one described node.</summary>
    /// <param name="spec">What the node is.</param>
    /// <returns>Its slot.</returns>
    public int Add(NativeNodeSpec spec) => spec switch
    {
        DestinationNodeSpec => Destination,
        SimpleNodeSpec simple => _graph.AddNode(simple.Kind, simple.Width, simple.MaxDelay),
        IirNodeSpec iir => _graph.AddIir(iir.Feedforward, iir.Feedback),
        BufferNodeSpec buffer => AddBuffer(buffer),
        OscillatorNodeSpec oscillator => _graph.AddOscillator(oscillator.Waveform),
        ConvolverNodeSpec convolver => convolver.Samples == IntPtr.Zero
            ? _graph.AddNode(convolver.Kind)
            : AddConvolver(convolver),
        AnalyserNodeSpec analyser => _graph.AddAnalyser(analyser.Size),
        StreamNodeSpec stream => _graph.AddStreamSource(
            stream.Channels,
            stream.SourceRate,
            stream.LoopFrames,
            stream.Looping),
        _ => throw new NotSupportedException($"No native description for a {spec.GetType().Name}."),
    };

    /// <summary>Makes one edge.</summary>
    /// <param name="source">The node it leaves.</param>
    /// <param name="sourcePort">Its output port.</param>
    /// <param name="destination">The node it arrives at.</param>
    /// <param name="destinationPort">That node's input port.</param>
    /// <returns>True when the edge was queued.</returns>
    public bool Connect(int source, int sourcePort, int destination, int destinationPort) =>
        _graph.Connect(source, sourcePort, destination, destinationPort);

    /// <summary>Removes one edge.</summary>
    /// <param name="source">The node it leaves.</param>
    /// <param name="sourcePort">Its output port.</param>
    /// <param name="destination">The node it arrives at.</param>
    /// <param name="destinationPort">That node's input port.</param>
    /// <returns>True when the removal was queued.</returns>
    public bool Disconnect(int source, int sourcePort, int destination, int destinationPort) =>
        _graph.Disconnect(source, sourcePort, destination, destinationPort);

    /// <summary>Renders frames into <paramref name="output"/>, interleaved, and advances the clock.</summary>
    /// <param name="output">A block of whole frames.</param>
    public void Render(Span<float> output)
    {
        _graph.Render(output);

        _framesRendered += output.Length / Math.Max(1, _graph.Channels);
    }

    /// <summary>Tells the crate an oscillator now plays a different standard waveform.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="waveform">Which waveform it plays.</param>
    /// <returns>True when the change was queued.</returns>
    public bool SetOscillatorWave(int node, uint waveform) => _graph.SetOscillatorWave(node, waveform);

    /// <summary>Tells the crate an oscillator now plays a waveform given as Fourier coefficients.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="real">The cosine coefficients.</param>
    /// <param name="imag">The sine coefficients.</param>
    /// <returns>True when the change was queued.</returns>
    public bool SetPeriodicWave(int node, float[] real, float[] imag) =>
        _graph.SetPeriodicWave(node, real, imag);

    /// <summary>Tells the crate a filter now computes a different response.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="filterType">Which response.</param>
    /// <returns>True when the change was queued.</returns>
    public bool SetFilterType(int node, uint filterType) => _graph.SetFilterType(node, filterType);

    /// <summary>Tells the crate a wave shaper now maps its input through a different curve.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="curve">The curve, from an input of -1 to an input of +1.</param>
    /// <returns>True when the change was queued.</returns>
    public bool SetCurve(int node, float[] curve) => _graph.SetCurve(node, curve);

    /// <summary>Tells the crate a convolver now convolves with a different response.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="channels">How many planes the response has.</param>
    /// <param name="frames">How many samples are in each plane.</param>
    /// <param name="sampleRate">The rate the response was recorded at.</param>
    /// <param name="samples">The first sample of the first plane, which is unmanaged memory.</param>
    /// <param name="normalize">Whether each channel is scaled to unit energy.</param>
    /// <returns>True when the change was queued.</returns>
    public unsafe bool SetImpulse(
        int node,
        int channels,
        int frames,
        int sampleRate,
        IntPtr samples,
        bool normalize) =>
        _graph.SetImpulse(
            node,
            channels,
            frames,
            sampleRate,
            new ReadOnlySpan<float>((void*)samples, channels * frames).ToArray(),
            normalize);

    /// <summary>Tells the crate a convolver gives up its response.</summary>
    /// <param name="node">Its slot.</param>
    /// <returns>True when the change was queued.</returns>
    public bool ClearImpulse(int node) => _graph.ClearImpulse(node);

    /// <summary>Gives a node up in the native graph, so its slot is the next one built.</summary>
    /// <param name="node">Its slot.</param>
    /// <returns>True when the retirement was queued.</returns>
    public bool RetireNode(int node) => _graph.RetireNode(node);

    /// <summary>Tells the crate a source repeats, or stops repeating.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="enabled">Whether it repeats.</param>
    /// <returns>True when the change was queued.</returns>
    public bool SetLoop(int node, bool enabled) => _graph.SetLoop(node, enabled);

    /// <summary>Tells the crate a source's loop region changed.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="start">Where the region begins, in seconds into the buffer.</param>
    /// <param name="end">Where it ends, in seconds; zero means the end of the buffer.</param>
    /// <returns>True when the change was queued.</returns>
    public bool SetLoopPoints(int node, double start, double end) =>
        _graph.SetLoopPoints(node, start, end);

    /// <summary>Takes the note that one node ended, if it left one.</summary>
    /// <param name="node">Its slot.</param>
    /// <returns>True when a note was waiting.</returns>
    public bool TakeEnded(int node) => _graph.TakeEnded(node);

    /// <summary>Starts a source in the native graph, which an unstarted source otherwise never does.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="when">When it starts, in context seconds.</param>
    /// <param name="offset">Where into what it plays it starts reading, in seconds.</param>
    /// <param name="duration">How long it plays, or zero for as long as it has.</param>
    /// <returns>True when the start was queued.</returns>
    public bool StartSource(int node, double when, double offset, double duration) =>
        _graph.StartSource(node, when, offset, duration);

    /// <summary>Stops a source in the native graph, without that being an end.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="when">When it stops, in context seconds.</param>
    /// <returns>True when the stop was queued.</returns>
    public bool StopSource(int node, double when) => _graph.StopSource(node, when);

    /// <summary>Releases the native graph, which is every node, plane and ring in it.</summary>
    public void Dispose() => _graph.Dispose();

    private int AddBuffer(BufferNodeSpec buffer) =>
        buffer.Samples == IntPtr.Zero
            ? _graph.AddBufferSource(buffer.Channels, buffer.Frames, buffer.SampleRate, [])
            : AddBufferFrom(buffer.Channels, buffer.Frames, buffer.SampleRate, buffer.Samples);

    private unsafe int AddBufferFrom(int channels, int frames, int sampleRate, IntPtr samples) =>
        _graph.AddBufferSource(
            channels,
            frames,
            sampleRate,
            new ReadOnlySpan<float>((void*)samples, channels * frames).ToArray());

    private unsafe int AddConvolver(ConvolverNodeSpec convolver) =>
        _graph.AddConvolver(
            convolver.Channels,
            convolver.Frames,
            convolver.SampleRate,
            new ReadOnlySpan<float>((void*)convolver.Samples, convolver.Channels * convolver.Frames)
                .ToArray(),
            convolver.Normalize);

    /// <summary>Posts a parameter's automation to the native graph, by slot and index.</summary>
    private sealed class ParamSink(KolvirAudioGraph graph, int node, uint param) : IAudioParamSink
    {
        /// <inheritdoc/>
        public void Assign(float value) => graph.SetValue(node, param, value);

        /// <inheritdoc/>
        public void SetValueAtTime(float value, double when) =>
            graph.SetValueAtTime(node, param, value, when);

        /// <inheritdoc/>
        public void LinearRampToValueAtTime(float value, double when) =>
            graph.LinearRampToValueAtTime(node, param, value, when);

        /// <inheritdoc/>
        public void ExponentialRampToValueAtTime(float value, double when) =>
            graph.ExponentialRampToValueAtTime(node, param, value, when);

        /// <inheritdoc/>
        public void SetTargetAtTime(float target, double startTime, double timeConstant) =>
            graph.SetTargetAtTime(node, param, target, startTime, timeConstant);

        /// <inheritdoc/>
        public void SetValueCurveAtTime(ReadOnlySpan<float> values, double startTime, double duration) =>
            throw new NotSupportedException(
                "A value curve is not implemented on the native graph yet: an event there is a fixed " +
                "record and a curve is not. Use scheduled steps or a ramp until it is.");

        /// <inheritdoc/>
        public void CancelScheduledValues(double cancelTime) =>
            graph.CancelScheduledValues(node, param, cancelTime);

        /// <inheritdoc/>
        public void CancelAndHoldAtTime(double cancelTime) =>
            graph.CancelAndHoldAtTime(node, param, cancelTime);
    }
}
