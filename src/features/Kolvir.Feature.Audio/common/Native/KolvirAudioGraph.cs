using System.Runtime.InteropServices;

namespace Kolvir.Feature.Audio;

/// <summary>
/// A native graph handle: add nodes, connect them, schedule their parameters, render into a span.
/// </summary>
/// <remarks>
/// <para>
/// This is the skeleton of the façade the port scope describes - the public API on this side, the walk
/// and the arithmetic on the native side - and it exists at this size so the parity tests can build the
/// same graph twice without writing a second set of P/Invokes. Nodes are named by the slot the graph
/// gave them, because that is what an edge is and what survives a growing node list.
/// </para>
/// <para>
/// Two handles, not one. Everything that changes the graph goes to the control side and everything that
/// renders goes to the graph, because the crate keeps those in separate allocations so that an
/// application thread can add a node while the render thread is inside a quantum. That is also why an
/// add becomes audible at the next quantum boundary rather than immediately: it is a command in a queue,
/// not a write.
/// </para>
/// <para>
/// Like <see cref="KolvirAudioEngine"/> it owns nothing but the handles: the graph's memory, its planes
/// and its walk all live in the crate, and disposing this disposes them.
/// </para>
/// </remarks>
internal sealed unsafe class KolvirAudioGraph : IDisposable
{
    private IntPtr _handle;
    private IntPtr _control;

    /// <summary>The worklets this graph hosts, in the order they were added.</summary>
    private readonly List<NativeWorklet> _worklets = [];

    /// <summary>The slot of each entry in <see cref="_worklets"/>, which are not consecutive.</summary>
    private readonly List<int> _workletSlots = [];

    private KolvirAudioGraph(IntPtr handle, IntPtr control, int channels)
    {
        _handle = handle;
        _control = control;
        Channels = channels;
    }

    /// <summary>How many channels the destination mixes.</summary>
    internal int Channels { get; }

    /// <summary>The destination's index, which every graph has.</summary>
    internal const int Destination = KolvirAudioAbi.GraphDestination;

    /// <summary>Creates a graph, or returns null when the crate refused the options.</summary>
    internal static KolvirAudioGraph? Create(int sampleRate, int channels, int nodeCapacity = 0)
    {
        var options = new KolvirAudioAbi.GraphOptions
        {
            Size = (uint)Marshal.SizeOf<KolvirAudioAbi.GraphOptions>(),
            SampleRate = (uint)sampleRate,
            Channels = (uint)channels,
            NodeCapacity = (uint)nodeCapacity,
        };

        var handle = KolvirAudioAbi.CreateGraph(ref options);

        if (handle == IntPtr.Zero)
        {
            return null;
        }

        var control = KolvirAudioAbi.GraphControl(handle);

        return control == IntPtr.Zero ? null : new KolvirAudioGraph(handle, control, channels);
    }

    /// <summary>
    /// Adds a node and returns its slot, which becomes usable at the next quantum boundary.
    /// </summary>
    /// <param name="kind">Which node, one of <c>KolvirAudioAbi.Node*</c>.</param>
    /// <param name="width">Ports for a splitter or a merger; ignored by every other node.</param>
    /// <param name="maxDelay">
    /// The line length for a delay, in seconds; ignored by every other node. Its memory is allocated
    /// on this thread, because the render thread may not allocate.
    /// </param>
    internal int AddNode(uint kind, int width = 1, float maxDelay = 0)
    {
        var slot = KolvirAudioAbi.AddNode(_control, kind, (uint)width, maxDelay);

        return slot >= 0
            ? slot
            : throw new InvalidOperationException("the graph has no room for another node");
    }

    /// <summary>Adds an IIR filter whose coefficients travel with it.</summary>
    /// <param name="feedforward">The numerator coefficients, from <c>b0</c>.</param>
    /// <param name="feedback">The denominator coefficients, from <c>a0</c>, which is never zero.</param>
    internal int AddIir(double[] feedforward, double[] feedback)
    {
        var slot = KolvirAudioAbi.AddIir(
            _control,
            feedforward,
            (uint)feedforward.Length,
            feedback,
            (uint)feedback.Length);

        return slot >= 0
            ? slot
            : throw new InvalidOperationException("the graph has no room for another node");
    }

    /// <summary>Gives a wave shaper a new curve, which takes effect at the next quantum boundary.</summary>
    /// <remarks>
    /// The curve's first entry is the value for an input of -1 and its last for +1, and the input is
    /// clamped into that range. The curve is copied, and the box it travels in is reused, so a curve
    /// that changes every quantum settles into allocating nothing.
    /// </remarks>
    internal bool SetCurve(int node, float[] curve) =>
        Enqueue(KolvirAudioAbi.SetCurve(_control, node, curve, (uint)curve.Length), "curve");

    /// <summary>Adds a buffer source playing planar samples, and returns its slot.</summary>
    /// <param name="channels">How many planes <paramref name="samples"/> holds.</param>
    /// <param name="frames">How many samples are in each plane.</param>
    /// <param name="sampleRate">The rate the samples were recorded at.</param>
    /// <param name="samples">Planar: one plane of <paramref name="frames"/> after another.</param>
    internal int AddBufferSource(int channels, int frames, int sampleRate, float[] samples)
    {
        var slot = KolvirAudioAbi.AddBufferSource(
            _control,
            (uint)channels,
            (uint)frames,
            (uint)sampleRate,
            samples);

        return slot >= 0
            ? slot
            : throw new InvalidOperationException("the graph has no room for another node");
    }

    /// <summary>Adds an oscillator playing one of the standard waveforms, and returns its slot.</summary>
    /// <param name="waveform">One of <c>KolvirAudioAbi.Wave*</c>.</param>
    /// <remarks>
    /// The tables are built on this thread and kept by the graph: a bank is ninety kilobytes of
    /// samples that the render thread reads and may not allocate, and the four standard waveforms are
    /// shared, so a second oscillator of one costs nothing.
    /// </remarks>
    internal int AddOscillator(uint waveform)
    {
        var slot = KolvirAudioAbi.AddOscillator(_control, waveform);

        return slot >= 0
            ? slot
            : throw new InvalidOperationException("the graph has no room for another node");
    }

    /// <summary>Asks an oscillator to play another waveform, keeping the phase it has reached.</summary>
    internal bool SetOscillatorWave(int node, uint waveform) =>
        Enqueue(KolvirAudioAbi.SetOscillatorWave(_control, node, waveform), "waveform");

    /// <summary>Adds a convolver whose impulse response travels with it, and returns its slot.</summary>
    /// <param name="channels">How many planes <paramref name="samples"/> holds; more than two are ignored.</param>
    /// <param name="frames">How many samples are in each plane.</param>
    /// <param name="sampleRate">The rate the response was recorded at, which bounds its length.</param>
    /// <param name="samples">Planar: one plane of <paramref name="frames"/> after another.</param>
    /// <param name="normalize">Whether to scale each channel to unit energy.</param>
    /// <remarks>
    /// The partitions are transformed on this thread, because a response is megabytes and the render
    /// thread may not allocate one. Replacing a response afterwards is
    /// <see cref="SetImpulse"/>, which travels the same way.
    /// </remarks>
    internal int AddConvolver(int channels, int frames, int sampleRate, float[] samples, bool normalize)
    {
        var slot = KolvirAudioAbi.AddConvolver(
            _control,
            (uint)channels,
            (uint)frames,
            (uint)sampleRate,
            samples,
            normalize ? 1u : 0u);

        return slot >= 0
            ? slot
            : throw new InvalidOperationException("the graph has no room for another node");
    }

    /// <summary>Asks an oscillator to play a waveform given as Fourier coefficients.</summary>
    /// <param name="node">The oscillator's slot.</param>
    /// <param name="real">The cosine coefficients; index 0 is the ignored DC term.</param>
    /// <param name="imag">The sine coefficients, the same length.</param>
    /// <param name="normalize">Whether to scale the harmonics so the wave peaks at full scale.</param>
    internal bool SetPeriodicWave(int node, float[] real, float[] imag, bool normalize = true) =>
        Enqueue(
            KolvirAudioAbi.SetPeriodicWave(_control, node, real, imag, (uint)real.Length, normalize ? 1u : 0u),
            "wave");

    /// <summary>Gives a convolver a new impulse response, or takes its old one away.</summary>
    /// <param name="node">The convolver's slot.</param>
    /// <param name="response">The planar response, or null to pass the input through again.</param>
    /// <param name="channels">How many planes <paramref name="response"/> holds.</param>
    /// <param name="frames">How many samples are in each plane.</param>
    /// <param name="sampleRate">The rate the response was recorded at, which bounds its length.</param>
    /// <param name="normalize">Whether to scale each channel to unit energy.</param>
    /// <remarks>
    /// This is the mailbox path: the response is transformed on this thread, travels in a box, and the
    /// one the node was using comes back for this thread to free. It takes effect at the next quantum
    /// boundary, and the node's tail line starts empty - a new response is a new convolution and not a
    /// continuation of the old one.
    /// </remarks>
    internal bool SetImpulse(
        int node,
        int channels,
        int frames,
        int sampleRate,
        float[]? response,
        bool normalize)
    {
        if (response is null)
        {
            return ClearImpulse(node);
        }

        return Enqueue(
            KolvirAudioAbi.SetImpulse(
                _control,
                node,
                (uint)channels,
                (uint)frames,
                (uint)sampleRate,
                response,
                normalize ? 1u : 0u),
            "impulse");
    }

    /// <summary>Gives a convolver up its impulse response, so it passes its input through again.</summary>
    /// <param name="node">The convolver's slot.</param>
    internal bool ClearImpulse(int node) =>
        Enqueue(KolvirAudioAbi.ClearImpulse(_control, node), "impulse");

    /// <summary>Adds an analyser whose transform takes <paramref name="size"/> points.</summary>
    /// <param name="size">A power of two from 32 to 32768, as the crate's own bounds.</param>
    /// <remarks>
    /// The ring and the transform are allocated here; the spectrum is computed on whichever thread reads
    /// the meter, which is what keeps a transform off the render thread and out of quanta nobody is
    /// looking at.
    /// </remarks>
    internal int AddAnalyser(int size)
    {
        if (size < KolvirAudioAbi.AnalyserMinFftSize || size > KolvirAudioAbi.AnalyserMaxFftSize ||
            (size & (size - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(size),
                size,
                "an analyser's transform is a power of two from 32 to 32768");
        }

        var slot = KolvirAudioAbi.AddAnalyser(_control, (uint)size);

        return slot >= 0
            ? slot
            : throw new InvalidOperationException("the graph has no room for another analyser");
    }

    /// <summary>Changes how many points an analyser's transform takes, keeping the frames it holds.</summary>
    internal bool SetAnalyserSize(int node, int size) =>
        Enqueue(KolvirAudioAbi.SetAnalyserSize(_control, node, (uint)size), "transform size");

    /// <summary>Sets how much of an analyser's previous reading carries into the next, zero to one.</summary>
    internal bool SetAnalyserSmoothing(int node, double smoothing) =>
        Enqueue(KolvirAudioAbi.SetAnalyserSmoothing(_control, node, smoothing), "smoothing");

    /// <summary>Sets the two decibels a byte frequency read maps onto zero and onto 255.</summary>
    internal bool SetAnalyserDecibels(int node, double min, double max) =>
        Enqueue(KolvirAudioAbi.SetAnalyserDecibels(_control, node, min, max), "decibels");

    /// <summary>
    /// Reads an analyser's most recent frames, oldest first, into <paramref name="destination"/>.
    /// </summary>
    /// <returns>How many frames were written, which is the analyser's transform size.</returns>
    /// <remarks>
    /// A read and not a command: it does not wait for a quantum boundary, so a meter shows the sound
    /// rather than the sound of a millisecond ago. It is also the one call in this wrapper a thread other
    /// than the owner of the control half may make while the graph renders - the ring is written frame by
    /// frame and the write index is published once per quantum, so a reader sees a whole quantum or none.
    /// </remarks>
    internal int ReadAnalyserTimeDomain(int node, float[] destination) =>
        CheckRead(KolvirAudioAbi.AnalyserTimeDomain(_handle, node, destination, (uint)destination.Length));

    /// <summary>Reads the same frames as bytes centred on 128.</summary>
    /// <returns>How many bytes were written.</returns>
    internal int ReadAnalyserByteTimeDomain(int node, byte[] destination) =>
        CheckRead(
            KolvirAudioAbi.AnalyserByteTimeDomain(_handle, node, destination, (uint)destination.Length));

    /// <summary>Reads an analyser's spectrum in decibels, computing it first.</summary>
    /// <returns>How many bins were written, which is half the transform size.</returns>
    internal int ReadAnalyserFrequencyData(int node, float[] destination) =>
        CheckRead(
            KolvirAudioAbi.AnalyserFrequencyData(_handle, node, destination, (uint)destination.Length));

    /// <summary>Reads the same spectrum as bytes between the analyser's decibel bounds.</summary>
    /// <returns>How many bins were written.</returns>
    internal int ReadAnalyserByteFrequencyData(int node, byte[] destination) =>
        CheckRead(
            KolvirAudioAbi.AnalyserByteFrequencyData(_handle, node, destination, (uint)destination.Length));

    /// <summary>Reads a return code the way a meter read writes it: a count, or a refusal.</summary>
    private static int CheckRead(int count) => count > 0
        ? count
        : throw new InvalidOperationException(
            "the analyser refused the read: no such node, or a destination smaller than its transform");

    /// <summary>Adds a stream source that plays whatever <see cref="WriteStream"/> puts in its ring.</summary>
    /// <param name="channels">How many channels the caller will write, interleaved.</param>
    /// <param name="sourceRate">The rate those frames are at, which the walk resamples if it differs.</param>
    /// <param name="loopFrames">How long one pass of the input is, for a looping stream.</param>
    /// <param name="looping">Whether the caller wraps the ring instead of ending the sound.</param>
    /// <remarks>
    /// The decoder is not here: it stays on the managed side and fills the ring, because decoding is not
    /// a render-thread job and this crate has no business knowing what a codec is. Everything the two
    /// threads share is in the ring - the walk reads what has been written and the caller writes into
    /// what is free, and neither waits for the other.
    /// </remarks>
    internal int AddStreamSource(int channels, int sourceRate, long loopFrames = 0, bool looping = false)
    {
        if (channels < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "a stream has at least one channel");
        }

        if (sourceRate < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceRate), sourceRate, "a stream has a rate");
        }

        var slot = KolvirAudioAbi.AddStreamSource(
            _control,
            (uint)channels,
            (uint)sourceRate,
            loopFrames,
            looping ? 1u : 0u);

        return slot >= 0
            ? slot
            : throw new InvalidOperationException("the graph has no room for another stream source");
    }

    /// <summary>Puts <paramref name="frames"/> frames of interleaved audio into a stream's ring.</summary>
    /// <returns>How many frames the ring took, which is short only when it is nearly full.</returns>
    internal long WriteStream(int node, float[] samples, int frames)
    {
        int taken = KolvirAudioAbi.StreamWrite(_handle, node, samples, (uint)frames);

        return taken >= 0
            ? taken
            : throw new InvalidOperationException("the graph refused the write: no such stream");
    }

    /// <summary>How many frames may be written before the ring is full.</summary>
    internal long StreamFreeFrames(int node) => KolvirAudioAbi.StreamFreeFrames(_handle, node);

    /// <summary>How many frames the walk has not read yet.</summary>
    internal long StreamAvailableFrames(int node) => KolvirAudioAbi.StreamAvailableFrames(_handle, node);

    /// <summary>How many frames the ring holds, which is what a caller sizes its blocks to.</summary>
    internal long StreamCapacityFrames(int node) => KolvirAudioAbi.StreamCapacityFrames(_handle, node);

    /// <summary>Starts a stream at <paramref name="when"/>, in context seconds.</summary>
    internal bool StartStream(int node, double when = 0) =>
        Apply(KolvirAudioAbi.StreamStart(_handle, node, when), "start");

    /// <summary>Stops a stream at <paramref name="when"/>, which is not an end and raises nothing.</summary>
    internal bool StopStream(int node, double when) =>
        Apply(KolvirAudioAbi.StreamStop(_handle, node, when), "stop");

    /// <summary>Continues a stopped stream from where it stopped.</summary>
    internal bool ResumeStream(int node) => Apply(KolvirAudioAbi.StreamResume(_handle, node), "resume");

    /// <summary>Pauses a stream without ending it, or resumes one that is paused.</summary>
    internal bool SetStreamPaused(int node, bool paused) =>
        Apply(KolvirAudioAbi.StreamSetPaused(_handle, node, paused ? 1u : 0u), "pause");

    /// <summary>Chooses whether a stream wraps at the end of its input instead of ending.</summary>
    internal bool SetStreamLoop(int node, bool looping) =>
        Apply(KolvirAudioAbi.StreamSetLoop(_handle, node, looping ? 1u : 0u), "loop");

    /// <summary>Asks a stream to move to <paramref name="frame"/> of its own timeline.</summary>
    /// <remarks>
    /// The request, not the move: the caller performs the seek on its decoder, writes the frames from the
    /// target, and reports it with <see cref="FinishStreamSeek"/>. Until it does, the walk plays silence.
    /// </remarks>
    internal bool SeekStream(int node, long frame) =>
        Apply(KolvirAudioAbi.StreamSeek(_handle, node, frame), "seek");

    /// <summary>Reports the seek the caller performed, renumbering the ring to the frame it asked for.</summary>
    internal bool FinishStreamSeek(int node, long frame) =>
        Apply(KolvirAudioAbi.StreamFinishSeek(_handle, node, frame), "seek");

    /// <summary>Marks a stream's input as spent, which is how a pass that ran dry ends.</summary>
    internal bool MarkStreamInputEnded(int node) =>
        Apply(KolvirAudioAbi.StreamMarkInputEnded(_handle, node), "end");

    /// <summary>Records that a stream's decoder failed, which ends the sound with a reason.</summary>
    internal bool FaultStream(int node) => Apply(KolvirAudioAbi.StreamFault(_handle, node), "fault");

    /// <summary>Records that the caller has wrapped a looping stream back to its start.</summary>
    internal bool WrappedStream(int node) => Apply(KolvirAudioAbi.StreamWrapped(_handle, node), "wrap");

    /// <summary>Whether a looping stream's whole pass has been fed, so the caller should wrap it.</summary>
    /// <remarks>
    /// The caller checks for room first: a wrap refilled behind the tail is a continuous junction, and one
    /// that ran out of room is the gap the wrap exists to remove.
    /// </remarks>
    internal bool WantsStreamWrap(int node) => KolvirAudioAbi.StreamWantsWrap(_handle, node) != 0;

    /// <summary>How many frames a stream has played, which is its position in its own timeline.</summary>
    internal long StreamFramesPlayed(int node) => KolvirAudioAbi.StreamFramesPlayed(_handle, node);

    /// <summary>How many quanta a stream played silence for want of frames.</summary>
    internal long StreamUnderruns(int node) => KolvirAudioAbi.StreamUnderruns(_handle, node);

    /// <summary>How many times a stream has been wrapped by its caller.</summary>
    internal long StreamWraps(int node) => KolvirAudioAbi.StreamWraps(_handle, node);

    /// <summary>Whether the last quantum a stream rendered played silence for want of frames.</summary>
    internal bool StreamBuffering(int node) => KolvirAudioAbi.StreamBuffering(_handle, node) != 0;

    /// <summary>
    /// Reads a transport return code, which differs from a queued one: these are applied at once, between
    /// quanta, because the caller and the walk are already taking turns.
    /// </summary>
    private static bool Apply(int code, string what) => code switch
    {
        0 => true,
        _ => throw new InvalidOperationException($"the graph refused the {what}: no such node, or not a stream"),
    };

    /// <summary>Gives a node up, with every edge to and from it, so its slot can be handed out again.</summary>
    internal bool RetireNode(int node) =>
        Enqueue(KolvirAudioAbi.RetireNode(_control, node), "retire");

    /// <summary>Starts a buffer source at <paramref name="when"/>, from an offset, for a duration.</summary>
    internal bool StartSource(int node, double when, double offset = 0, double duration = 0) =>
        Enqueue(KolvirAudioAbi.StartSource(_control, node, when, offset, duration), "start");

    /// <summary>Stops a buffer source at <paramref name="when"/>. A stop is not an end.</summary>
    internal bool StopSource(int node, double when) =>
        Enqueue(KolvirAudioAbi.StopSource(_control, node, when), "stop");

    /// <summary>Makes a buffer source repeat, or stop repeating.</summary>
    internal bool SetLoop(int node, bool enabled = true) =>
        Enqueue(KolvirAudioAbi.SetLoop(_control, node, enabled ? 1u : 0u), "loop");

    /// <summary>Sets a buffer source's loop region, both points in seconds.</summary>
    internal bool SetLoopPoints(int node, double start, double end) =>
        Enqueue(KolvirAudioAbi.SetLoopPoints(_control, node, start, end), "loop points");

    /// <summary>How many buffer sources have played to the end of their buffer by themselves.</summary>
    internal ulong Ended => KolvirAudioAbi.Ended(_handle);

    /// <summary>Takes the note that one node ended, if it left one.</summary>
    /// <param name="node">Its slot.</param>
    /// <returns>True when a note was waiting, which is what raises the node's own event.</returns>
    internal bool TakeEnded(int node) => KolvirAudioAbi.TakeEnded(_handle, node) != 0;

    /// <summary>The gain reduction one node's compressor is applying, in decibels.</summary>
    /// <param name="node">Its slot.</param>
    /// <returns>Zero or negative; zero for a node that does not compress, or is not reducing.</returns>
    internal float Reduction(int node) => KolvirAudioAbi.Reduction(_handle, node);

    /// <summary>Whether one node's recursive filter has diverged and been silenced.</summary>
    /// <param name="node">Its slot.</param>
    /// <returns>True once the filter has produced a non-finite sample, and from then on.</returns>
    internal bool IirFaulted(int node) => KolvirAudioAbi.IirFaulted(_handle, node) != 0;

    /// <summary>Adds a node that hosts the application's own processing, and returns its slot.</summary>
    /// <param name="processor">The processor, which the graph takes ownership of.</param>
    /// <param name="inputPorts">How many input ports it reads.</param>
    /// <param name="outputPorts">How many output ports it writes.</param>
    /// <remarks>
    /// This is the one callback the native graph makes, and the processor sees the same
    /// <see cref="AudioQuantum"/> a managed node would have given it - over the native graph's own
    /// planes, so nothing is copied. Its parameters are the graph's: <see cref="Parameters"/> returns
    /// views whose <c>QuantumValues</c> are the render thread's resolution, and they are scheduled by
    /// index through <see cref="SetValue"/> and its relatives.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The graph refused the node: it is full, or the shape is one its arena cannot hold - every port of a
    /// worklet is laid out as wide as a port can be, so two inputs and two outputs is all there is room
    /// for.
    /// </exception>
    internal int AddWorklet(AudioProcessor processor, int inputPorts = 1, int outputPorts = 1)
    {
        ArgumentNullException.ThrowIfNull(processor);

        var worklet = new NativeWorklet(processor);
        var descriptors = worklet.Descriptors();
        var slot = KolvirAudioAbi.AddWorklet(
            _control,
            NativeWorklet.EntryPoint,
            worklet.State,
            (uint)inputPorts,
            (uint)outputPorts,
            (uint)descriptors.Length,
            descriptors);

        if (slot < 0)
        {
            worklet.Dispose();

            throw new InvalidOperationException(
                "the graph refused the worklet: no room for another node, or a shape its arena cannot " +
                "hold - two inputs and two outputs is the most, each of them up to sixteen channels");
        }

        _worklets.Add(worklet);
        _workletSlots.Add(slot);

        return slot;
    }

    /// <summary>The parameters of a worklet node, in the order its processor declared them.</summary>
    /// <param name="node">The worklet's slot.</param>
    /// <returns>The views, or an empty list for a slot that is not a worklet.</returns>
    internal IReadOnlyList<AudioParam> Parameters(int node)
    {
        int index = _workletSlots.IndexOf(node);

        return index >= 0 ? _worklets[index].Parameters : [];
    }

    /// <summary>The exception a worklet's processor threw, or null if it has not thrown one.</summary>
    /// <param name="node">The worklet's slot.</param>
    internal Exception? WorkletFault(int node)
    {
        int index = _workletSlots.IndexOf(node);

        return index >= 0 ? _worklets[index].Fault : null;
    }

    /// <summary>Connects one node's output port to another's input port.</summary>
    internal bool Connect(int source, int sourcePort, int destination, int destinationPort) =>
        Enqueue(
            KolvirAudioAbi.ConnectNodes(_control, source, sourcePort, destination, destinationPort),
            "connection");

    /// <summary>Connects two nodes' first ports.</summary>
    internal bool Connect(int source, int destination) => Connect(source, 0, destination, 0);

    /// <summary>Removes one edge between two ports.</summary>
    internal bool Disconnect(int source, int sourcePort, int destination, int destinationPort) =>
        Enqueue(
            KolvirAudioAbi.DisconnectNodes(_control, source, sourcePort, destination, destinationPort),
            "disconnection");

    /// <summary>Removes one edge between two nodes' first ports.</summary>
    internal bool Disconnect(int source, int destination) => Disconnect(source, 0, destination, 0);

    /// <summary>Chooses how a node decides its own width.</summary>
    internal bool SetChannelCount(int node, uint mode, int count) =>
        Enqueue(KolvirAudioAbi.SetChannelCount(_control, node, mode, (uint)count), "channel count");

    /// <summary>Chooses how a node mixes widths that differ.</summary>
    internal bool SetInterpretation(int node, uint interpretation) =>
        Enqueue(
            KolvirAudioAbi.SetInterpretation(_control, node, interpretation),
            "interpretation");

    /// <summary>Sets a parameter's value as soon as the render thread sees it.</summary>
    /// <returns>False when the queue was full.</returns>
    internal bool SetValue(int node, uint param, float value) =>
        Enqueue(KolvirAudioAbi.SetParamValue(_control, node, param, value), "value");

    /// <summary>Steps a parameter to a value at a time.</summary>
    /// <returns>False when the queue was full.</returns>
    internal bool SetValueAtTime(int node, uint param, float value, double time) =>
        Enqueue(KolvirAudioAbi.SetParamValueAtTime(_control, node, param, value, time), "step");

    /// <summary>Ramps a parameter to a value at a time.</summary>
    /// <returns>False when the queue was full.</returns>
    internal bool LinearRampToValueAtTime(int node, uint param, float value, double time) =>
        Enqueue(KolvirAudioAbi.RampParamToValueAtTime(_control, node, param, value, time), "ramp");

    /// <summary>Approaches a parameter's value exponentially from where it would otherwise be.</summary>
    /// <returns>False when the queue was full.</returns>
    internal bool SetTargetAtTime(int node, uint param, float value, double time, double timeConstant) =>
        Enqueue(
            KolvirAudioAbi.ParamSetTargetAtTime(_control, node, param, value, time, timeConstant),
            "target");

    /// <summary>Follows a value curve over a window, then holds its last sample.</summary>
    /// <returns>False when the queue was full, or the curve or its window was refused.</returns>
    /// <remarks>
    /// The samples are copied once, here, into memory the crate keeps: a graph command carries an
    /// address rather than a length, which is what lets a curve be any length at all.
    /// </remarks>
    internal bool SetValueCurveAtTime(int node, uint param, ReadOnlySpan<float> samples, double time, double duration)
    {
        unsafe
        {
            fixed (float* values = samples)
            {
                return Enqueue(
                    KolvirAudioAbi.ParamSetValueCurve(
                        _control, node, param, values, (uint)samples.Length, time, duration),
                    "value curve");
            }
        }
    }

    /// <summary>Ramps a parameter geometrically, which is a constant number of decibels per second.</summary>
    /// <returns>False when the queue was full, or the change is undefined and was refused.</returns>
    internal bool ExponentialRampToValueAtTime(int node, uint param, float value, double time) =>
        Enqueue(
            KolvirAudioAbi.ExponentialRampParamToValueAtTime(_control, node, param, value, time),
            "exponential ramp");

    /// <summary>Forgets a parameter's events at or after a time.</summary>
    /// <returns>False when the queue was full.</returns>
    internal bool CancelScheduledValues(int node, uint param, double time) =>
        Enqueue(KolvirAudioAbi.CancelParamValues(_control, node, param, time), "cancel");

    /// <summary>Forgets a parameter's events at or after a time and freezes the value reached there.</summary>
    /// <returns>False when the queue was full.</returns>
    internal bool CancelAndHoldAtTime(int node, uint param, double time) =>
        Enqueue(KolvirAudioAbi.CancelParamAndHold(_control, node, param, time), "cancel and hold");

    /// <summary>Chooses a biquad's response.</summary>
    /// <returns>False when the queue was full.</returns>
    internal bool SetFilterType(int node, uint filterType) =>
        Enqueue(KolvirAudioAbi.SetFilterType(_control, node, filterType), "response");

    /// <summary>
    /// Reads a return code the way the crate writes them: zero is queued, and negative is either a bad
    /// argument or a full queue.
    /// </summary>
    /// <remarks>
    /// A full queue is not an error. The render thread has a deadline it may not miss, so the queue drops
    /// rather than blocking, and a caller that cares retries. A bad argument is a bug in the caller and
    /// is worth stopping for.
    /// </remarks>
    private static bool Enqueue(int code, string what) => code switch
    {
        0 => true,
        -1 => throw new InvalidOperationException($"the graph refused the {what}: no such node or parameter"),
        _ => false,
    };

    /// <summary>How many commands are waiting for the next quantum boundary.</summary>
    internal uint PendingCommands => KolvirAudioAbi.PendingCommands(_control);

    /// <summary>How many commands the queue refused because it was full.</summary>
    internal ulong DroppedCommands => KolvirAudioAbi.DroppedCommands(_control);

    /// <summary>How many commands the render thread could not apply.</summary>
    internal ulong RefusedCommands => KolvirAudioAbi.RefusedCommands(_handle);

    /// <summary>Renders frames into <paramref name="output"/>, interleaved.</summary>
    internal void Render(Span<float> output)
    {
        fixed (float* pointer = output)
        {
            if (KolvirAudioAbi.RenderGraph(_handle, pointer, (uint)(output.Length / Channels)) != 0)
            {
                throw new InvalidOperationException("the graph refused to render");
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_handle == IntPtr.Zero)
        {
            return;
        }

        KolvirAudioAbi.DestroyGraph(_handle);
        _handle = IntPtr.Zero;
        _control = IntPtr.Zero;

        // After the graph, so nothing can call a worklet once its state pointer is gone.
        foreach (var worklet in _worklets)
        {
            worklet.Dispose();
        }

        _worklets.Clear();
        _workletSlots.Clear();
    }
}
