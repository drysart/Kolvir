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

        // A worklet is the one description whose payload arrives with the node rather than in the
        // description: its processor is the callback the crate calls, and its parameters are the
        // descriptors that processor declared.
        int node = spec is WorkletNodeSpec worklet
            ? _graph.AddWorklet(
                core.Processor ?? throw new NotSupportedException(
                    $"A {core.Name} is described as a worklet but has no processor to call."),
                worklet.Inputs,
                worklet.Outputs)
            : Add(spec);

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
    /// <param name="normalize">Whether the table is scaled to unit energy.</param>
    /// <returns>True when the change was queued.</returns>
    public bool SetPeriodicWave(int node, float[] real, float[] imag, bool normalize = true) =>
        _graph.SetPeriodicWave(node, real, imag, normalize);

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

    /// <summary>How many frames a stream's ring would take right now.</summary>
    /// <param name="node">Its slot.</param>
    public long StreamFreeFrames(int node) => _graph.StreamFreeFrames(node);

    /// <summary>How many frames a stream's ring holds in all.</summary>
    /// <param name="node">Its slot.</param>
    public long StreamCapacityFrames(int node) => _graph.StreamCapacityFrames(node);

    /// <summary>Appends interleaved frames to a stream's ring, as many as fit.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="samples">Interleaved frames.</param>
    /// <param name="frames">How many frames there are.</param>
    /// <returns>How many were taken.</returns>
    public long WriteStream(int node, float[] samples, int frames) => _graph.WriteStream(node, samples, frames);

    /// <summary>Starts a stream at a time.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="when">When, in context seconds.</param>
    public bool StartStream(int node, double when) => _graph.StartStream(node, when);

    /// <summary>Stops a stream at a time, which is not an end.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="when">When, in context seconds.</param>
    public bool StopStream(int node, double when) => _graph.StopStream(node, when);

    /// <summary>Pauses a stream, or resumes one that is paused.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="paused">Whether to pause.</param>
    public bool SetStreamPaused(int node, bool paused) => _graph.SetStreamPaused(node, paused);

    /// <summary>Chooses whether a stream wraps at the end of its input.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="looping">Whether it wraps.</param>
    public bool SetStreamLoop(int node, bool looping) => _graph.SetStreamLoop(node, looping);

    /// <summary>Asks a stream to move to a frame of its own timeline.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="frame">The target frame.</param>
    public bool SeekStream(int node, long frame) => _graph.SeekStream(node, frame);

    /// <summary>Reports that a seek's target has been refilled.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="frame">The target the seek named.</param>
    public bool FinishStreamSeek(int node, long frame) => _graph.FinishStreamSeek(node, frame);

    /// <summary>Whether a looping stream's whole pass has been fed.</summary>
    /// <param name="node">Its slot.</param>
    public bool WantsStreamWrap(int node) => _graph.WantsStreamWrap(node);

    /// <summary>Records that the caller wrapped a stream back to its start.</summary>
    /// <param name="node">Its slot.</param>
    public bool WrappedStream(int node) => _graph.WrappedStream(node);

    /// <summary>Marks a stream's input as spent.</summary>
    /// <param name="node">Its slot.</param>
    public bool MarkStreamInputEnded(int node) => _graph.MarkStreamInputEnded(node);

    /// <summary>Records that a stream's decoder failed.</summary>
    /// <param name="node">Its slot.</param>
    public bool FaultStream(int node) => _graph.FaultStream(node);

    /// <summary>How many frames a stream has played.</summary>
    /// <param name="node">Its slot.</param>
    public long StreamFramesPlayed(int node) => _graph.StreamFramesPlayed(node);

    /// <summary>How many quanta a stream played silence for want of frames.</summary>
    /// <param name="node">Its slot.</param>
    public long StreamUnderruns(int node) => _graph.StreamUnderruns(node);

    /// <summary>How many times a stream has been wrapped by its caller.</summary>
    /// <param name="node">Its slot.</param>
    public long StreamWraps(int node) => _graph.StreamWraps(node);

    /// <summary>Whether the last quantum a stream rendered played silence.</summary>
    /// <param name="node">Its slot.</param>
    public bool StreamBuffering(int node) => _graph.StreamBuffering(node);

    /// <summary>Changes how many samples an analyser's transform looks at.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="size">A power of two from 32 to 32768.</param>
    public bool SetAnalyserSize(int node, int size) => _graph.SetAnalyserSize(node, size);

    /// <summary>Changes how much of an analyser's previous spectrum carries into the next read.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="smoothing">From 0 to 1.</param>
    public bool SetAnalyserSmoothing(int node, double smoothing) =>
        _graph.SetAnalyserSmoothing(node, smoothing);

    /// <summary>Changes the levels an analyser's byte read maps to zero and to 255.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="min">The level that maps to zero.</param>
    /// <param name="max">The level that maps to 255.</param>
    public bool SetAnalyserDecibels(int node, double min, double max) =>
        _graph.SetAnalyserDecibels(node, min, max);

    /// <summary>Copies an analyser's most recent frames, unscaled.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="destination">The buffer to fill.</param>
    public void ReadAnalyserTimeDomain(int node, float[] destination) =>
        _graph.ReadAnalyserTimeDomain(node, destination);

    /// <summary>Copies an analyser's most recent frames as bytes, centred on 128.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="destination">The buffer to fill.</param>
    public void ReadAnalyserByteTimeDomain(int node, byte[] destination) =>
        _graph.ReadAnalyserByteTimeDomain(node, destination);

    /// <summary>Computes an analyser's spectrum and copies it in decibels.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="destination">The buffer to fill.</param>
    public void ReadAnalyserFrequencyData(int node, float[] destination) =>
        _graph.ReadAnalyserFrequencyData(node, destination);

    /// <summary>Computes an analyser's spectrum and copies it scaled between its two levels.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="destination">The buffer to fill.</param>
    public void ReadAnalyserByteFrequencyData(int node, byte[] destination) =>
        _graph.ReadAnalyserByteFrequencyData(node, destination);

    /// <summary>Tells the crate how a node decides its width.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="mode">How it decides.</param>
    /// <param name="count">The count it names, for the modes that use one.</param>
    /// <returns>True when the change was queued.</returns>
    public bool SetChannelCount(int node, uint mode, int count) => _graph.SetChannelCount(node, mode, count);

    /// <summary>Tells the crate how a node mixes what arrives when the widths differ.</summary>
    /// <param name="node">Its slot.</param>
    /// <param name="interpretation">Speakers or discrete.</param>
    /// <returns>True when the change was queued.</returns>
    public bool SetInterpretation(int node, uint interpretation) => _graph.SetInterpretation(node, interpretation);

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

    /// <summary>The gain reduction one node's compressor is applying, in decibels.</summary>
    /// <param name="node">Its slot.</param>
    /// <returns>Zero or negative; zero for a node that does not compress, or is not reducing.</returns>
    public float Reduction(int node) => _graph.Reduction(node);

    /// <summary>Whether one node's recursive filter has diverged and been silenced.</summary>
    /// <param name="node">Its slot.</param>
    /// <returns>True once the filter has produced a non-finite sample, and from then on.</returns>
    public bool IirFaulted(int node) => _graph.IirFaulted(node);

    /// <summary>The exception a worklet's processor threw, or null when it has not thrown one.</summary>
    /// <param name="node">Its slot.</param>
    /// <returns>The exception, which stops the processor being called again.</returns>
    public Exception? WorkletFault(int node) => _graph.WorkletFault(node);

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
        public void SetValueCurveAtTime(ReadOnlySpan<float> values, double startTime, double duration)
        {
            if (!graph.SetValueCurveAtTime(node, param, values, startTime, duration))
            {
                // The crate refuses an unusable curve or a queue with no room. The managed timeline has
                // already rejected the first case at the call, so this is the queue - and a curve that
                // does not reach the render thread would be automation that silently never happened.
                throw new InvalidOperationException(
                    "The value curve could not be queued: the graph's command ring has no room for it.");
            }
        }

        /// <inheritdoc/>
        public void CancelScheduledValues(double cancelTime) =>
            graph.CancelScheduledValues(node, param, cancelTime);

        /// <inheritdoc/>
        public void CancelAndHoldAtTime(double cancelTime) =>
            graph.CancelAndHoldAtTime(node, param, cancelTime);
    }
}
