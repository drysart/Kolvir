namespace Kolvir.Feature.Audio;

/// <summary>
/// A renderer that builds its nodes natively, synchronously, on the thread that constructs them.
/// </summary>
/// <remarks>
/// Separate from <see cref="IAudioGraphRenderer"/> because the two halves belong to different threads
/// and fail differently. This one is called by a node's constructor, on the application's thread,
/// which owns the native control half - so it may post commands and may throw at the caller.
/// Rendering is called by the render thread and has nobody to throw at.
/// </remarks>
internal interface INativeNodeBuilder
{
    /// <summary>Builds one node in the native graph and points its parameters at it.</summary>
    /// <param name="core">The node's core, which carries the description and the parameters.</param>
    /// <returns>The node's slot.</returns>
    /// <exception cref="NotSupportedException">The node has no native description yet.</exception>
    int Add(AudioNodeCore core);

    /// <summary>Starts a source that was built natively, at a time on the context's clock.</summary>
    /// <param name="core">The source's core.</param>
    /// <param name="when">When it starts, in context seconds.</param>
    /// <param name="offset">Where into what it plays it starts reading, in seconds.</param>
    /// <param name="duration">How long it plays, or zero for as long as it has.</param>
    void Start(AudioNodeCore core, double when, double offset, double duration);

    /// <summary>Stops a source that was built natively, without that being an end.</summary>
    /// <param name="core">The source's core.</param>
    /// <param name="when">When it stops, in context seconds.</param>
    void Stop(AudioNodeCore core, double when);
}

/// <summary>
/// The native renderer: one native graph per context, drained and rendered a quantum at a time.
/// </summary>
/// <remarks>
/// <para>
/// It is the same shape as <see cref="GraphRenderer"/> deliberately, because the drivers, the
/// destination and the block contract do not change: render a quantum into the block, hand the block
/// to a sink. What changes is that the arithmetic is the crate's. The command ring stays the managed
/// one - it is the queue the nodes already post into, and it is single-producer on the application's
/// thread - so this drains it at the boundary and mirrors what it finds onto the native graph.
/// </para>
/// <para>
/// <b>Nodes are not added here.</b> A node is built when it is constructed, by
/// <see cref="INativeNodeBuilder.Add"/>, because the native ring's producer is the application's
/// thread and a render thread that added nodes would be a second producer. This half only learns
/// which edges to make and which nodes to let go, and it learns it from the same commands the
/// managed walk reads.
/// </para>
/// <para>
/// Two things this cannot do yet, and both are gaps rather than decisions: a node is never freed
/// natively, because the crate has no retire, so its slot lives as long as the graph; and a source
/// reaching its end is counted by the crate but not attributed to a node, so the managed
/// <c>Ended</c> events cannot be raised from here until the crate can name the node that finished.
/// </para>
/// </remarks>
internal sealed unsafe class NativeGraphRenderer : IAudioGraphRenderer, INativeNodeBuilder, INativeStreamSink, INativeAnalyserSink, INativeMeterSink
{
    private readonly AudioContext _context;
    private readonly NativeAudioGraph _graph;
    private readonly CommandRing _commands = new();
    private readonly int _channels;
    private float* _block;
    private readonly NativeBlockMemoryManager _blockMemory;
    private readonly Dictionary<AudioNodeCore, int> _slots = [];

    /// <summary>The nodes whose arithmetic has failed, so a sticky note is reported once.</summary>
    private readonly HashSet<AudioNodeCore> _faulted = [];

    /// <summary>How many quanta a context renders before the debug guard starts measuring it.</summary>
    private const int GuardWarmupQuanta = 2;

    private readonly IEndedNotifier?[] _ended = new IEndedNotifier?[64];
    private long _framesRendered;
    private int _quantaRendered;
    private int _endedCount;
    private long _faultCount;
    private string? _lastFault;
    private bool _released;

    /// <summary>Builds the native graph and the block its destination writes into.</summary>
    /// <param name="context">The context being rendered.</param>
    /// <param name="sampleRate">The rate to render at, in Hz.</param>
    /// <param name="channels">How many channels the destination has.</param>
    public NativeGraphRenderer(AudioContext context, int sampleRate, int channels)
    {
        _context = context;
        _channels = channels;
        _graph = NativeAudioGraph.Create(sampleRate, channels);

        int blockFloats = AudioGraphConstants.QuantaPerBlock * AudioGraphConstants.FramesPerQuantum * channels;

        _block = NativeAudioMemory.AllocateZeroed<float>(blockFloats);
        _blockMemory = new NativeBlockMemoryManager(_block, blockFloats * sizeof(float));
    }

    /// <summary>The queue the application's thread adds nodes, edges and work to.</summary>
    public CommandRing Commands => _commands;

    /// <summary>How many nodes the native graph holds, which is how a test sees a node arrive.</summary>
    public int NodeCount => _slots.Count;

    /// <summary>How many commands were dropped because the ring was full.</summary>
    public long DroppedCommands => _commands.DroppedCount;

    /// <summary>How many times a node failed while rendering.</summary>
    public long FaultCount => Interlocked.Read(ref _faultCount);

    /// <summary>The most recent fault, or null.</summary>
    public string? LastFault => Volatile.Read(ref _lastFault);

    /// <summary>How many frames have been rendered, which is the context's clock.</summary>
    public long FramesRendered => Interlocked.Read(ref _framesRendered);

    /// <summary>The block as bytes, which is what a driver hands a sink.</summary>
    public ReadOnlyMemory<byte> OutputBlock => _blockMemory.Memory;

    /// <summary>The block's first sample.</summary>
    public float* BlockStart => _block;

    /// <summary>Where in the block the quantum being rendered belongs.</summary>
    public int BlockOffsetFrames =>
        (_quantaRendered % AudioGraphConstants.QuantaPerBlock) * AudioGraphConstants.FramesPerQuantum;

    /// <summary>How many channels the block is interleaved by.</summary>
    public int Channels => _channels;

    /// <summary>Builds one node natively and remembers the slot it was given.</summary>
    /// <param name="core">The node's core, which carries the description and the parameters.</param>
    /// <returns>The node's slot.</returns>
    public int Add(AudioNodeCore core)
    {
        int slot = _graph.Build(core);

        _slots[core] = slot;

        return slot;
    }

    /// <summary>Starts a source natively, which an unstarted source does not do on its own.</summary>
    /// <param name="core">The source's core.</param>
    /// <param name="when">When it starts, in context seconds.</param>
    /// <param name="offset">Where into what it plays it starts reading, in seconds.</param>
    /// <param name="duration">How long it plays, or zero for as long as it has.</param>
    public void Start(AudioNodeCore core, double when, double offset = 0, double duration = 0)
    {
        if (!_slots.TryGetValue(core, out int slot))
        {
            return;
        }

        // A stream is started by its own call: it has a decoder behind it and a ring to refill, and the
        // buffer source's start knows nothing about either.
        if (core.Native?.Kind == KolvirAudioAbi.NodeStreamSource)
        {
            _graph.StartStream(slot, when);
            return;
        }

        _graph.StartSource(slot, when, offset, duration);
    }

    /// <summary>Stops a source natively, without that being an end.</summary>
    /// <param name="core">The source's core.</param>
    /// <param name="when">When it stops, in context seconds.</param>
    public void Stop(AudioNodeCore core, double when)
    {
        if (!_slots.TryGetValue(core, out int slot))
        {
            return;
        }

        if (core.Native?.Kind == KolvirAudioAbi.NodeStreamSource)
        {
            _graph.StopStream(slot, when);
            return;
        }

        _graph.StopSource(slot, when);
    }

    /// <summary>
    /// Renders one quantum: applies what the application's thread asked for, then asks the crate for
    /// the frames.
    /// </summary>
    public void RenderQuantum()
    {
        ApplyCommands();

        int frames = AudioGraphConstants.FramesPerQuantum;
        int offset = BlockOffsetFrames * _channels;

#if DEBUG
        // The crate counts the allocations its own render thread makes; this counts the managed ones,
        // which is where an application's processor lives. Without it the guard would measure every
        // built-in node and none of the one kind of code that is most likely to allocate.
        //
        // The warm-up is the walk's, for the walk's reason: the first quanta of a context pay one-time
        // costs that are nobody's per-quantum allocation, and measuring them would make the guard fire
        // on every healthy graph.
        bool guarded = _quantaRendered >= GuardWarmupQuanta;

        if (guarded)
        {
            NativeWorklet.BeginQuantum();
        }

        long allocatedBefore = guarded ? GC.GetAllocatedBytesForCurrentThread() : 0;
#endif
        _graph.Render(new Span<float>(_block + offset, frames * _channels));
#if DEBUG
        if (guarded)
        {
            long allocatedAfter = GC.GetAllocatedBytesForCurrentThread();

            if (allocatedAfter != allocatedBefore)
            {
                // The name is what makes this actionable: it is the one node whose code is not ours.
                string where = NativeWorklet.Executing is { } processor
                    ? $"the application's {processor} processor"
                    : "a node";

                throw new InvalidOperationException(
                    $"The graph allocated {allocatedAfter - allocatedBefore} byte(s) while rendering a quantum, "
                    + $"in {where}. A node renders from memory the graph owns: an allocation here is a click on "
                    + "a loaded machine and an invisible one on a quiet one.");
            }
        }
#endif

        Interlocked.Exchange(ref _framesRendered, _framesRendered + frames);
        _quantaRendered++;

        CollectEnded();
        CollectFaults();
        WakeStreams();
        FlushEnded();
    }

    /// <summary>
    /// Tells every streamed source that the quantum made room in its ring.
    /// </summary>
    /// <remarks>
    /// The managed walk signals this from the stream's processor, which runs inside the node that owns the
    /// feeder. A native graph renders a slot, so the signal belongs here, after the quantum - without it a
    /// feeder fills its ring once and then waits for a wake that never comes.
    /// </remarks>
    private void WakeStreams()
    {
        foreach (var pair in _slots)
        {
            if (pair.Key.Native?.Kind == KolvirAudioAbi.NodeStreamSource)
            {
                pair.Key.StreamWaker?.WakeIfRoom();
            }
        }
    }

    /// <summary>
    /// Reports the nodes whose arithmetic failed, which the crate notes rather than throws.
    /// </summary>
    /// <remarks>
    /// Two kinds of failure reach this, and both are contained rather than thrown because the render
    /// thread has nobody to throw at. A runaway filter is stopped inside the crate: it clears its history,
    /// the rest of the block is silence, and the note it leaves is sticky. An application's processor is
    /// caught in the trampoline that calls it, which latches the exception and stops calling it - the
    /// node then writes nothing, which is silence. Either way this reports it once per node, which is
    /// what the walk produces for one throw.
    /// </remarks>
    private void CollectFaults()
    {
        foreach (var pair in _slots)
        {
            if (_faulted.Contains(pair.Key))
            {
                continue;
            }

            if (pair.Key.Native?.Kind == KolvirAudioAbi.NodeIir && _graph.IirFaulted(pair.Value))
            {
                _faulted.Add(pair.Key);
                ReportFault(
                    $"{pair.Key.Name} diverged while rendering and has been silenced, so nothing "
                    + "non-finite reaches the output.");
            }
            else if (pair.Key.Native?.Kind == KolvirAudioAbi.NodeWorklet
                && _graph.WorkletFault(pair.Value) is { } fault)
            {
                _faulted.Add(pair.Key);
                ReportFault(
                    $"{pair.Key.Name} threw while rendering and is no longer called: {fault.Message}");
            }
        }
    }

    /// <summary>
    /// Asks the crate which of this graph's nodes ended during the quantum, and remembers each one.
    /// </summary>
    /// <remarks>
    /// The walk leaves the note on the slot rather than calling into application code, so this is the
    /// other half of that bargain: a bounded scan of the nodes this renderer built, at a point where the
    /// quantum is over and a handler is allowed. The note is taken, so a handler that frees a voice
    /// cannot be run twice for one end.
    /// </remarks>
    private void CollectEnded()
    {
        foreach (var pair in _slots)
        {
            if (pair.Key.EndedNotifier is { } notifier && _graph.TakeEnded(pair.Value))
            {
                MarkEnded(notifier);
            }
        }
    }

    /// <summary>Remembers a node that finished, to be told after the quantum.</summary>
    /// <param name="node">The node whose handler has to run.</param>
    public void MarkEnded(IEndedNotifier node)
    {
        if (_endedCount < _ended.Length)
        {
            _ended[_endedCount++] = node;
        }
    }

    /// <summary>Releases the native graph and the block, once nothing can render again.</summary>
    public void Release()
    {
        if (_released)
        {
            return;
        }

        _released = true;

        foreach (var node in _slots.Keys)
        {
            node.Release();
        }

        _slots.Clear();
        _graph.Dispose();
        NativeAudioMemory.Free(ref _block);
    }

    /// <summary>Records a node's failure, which is contained rather than thrown.</summary>
    /// <param name="message">What went wrong, for <see cref="LastFault"/>.</param>
    public void ReportFault(string message)
    {
        Interlocked.Increment(ref _faultCount);
        Volatile.Write(ref _lastFault, message);
    }

    /// <summary>Tells the crate an oscillator now plays a different standard waveform.</summary>
    public void SetOscillatorWaveform(AudioNodeCore node, uint waveform)
    {
        if (HasSlot(node) && !_graph.SetOscillatorWave(node.NativeIndex, waveform))
        {
            ReportFault("An oscillator's waveform could not be queued.");
        }
    }

    /// <summary>Tells the crate an oscillator now plays a waveform given as Fourier coefficients.</summary>
    public void SetPeriodicWave(AudioNodeCore node, ReadOnlySpan<float> real, ReadOnlySpan<float> imag, bool normalize)
    {
        if (HasSlot(node) && !_graph.SetPeriodicWave(node.NativeIndex, real.ToArray(), imag.ToArray(), normalize))
        {
            ReportFault("A periodic wave could not be queued.");
        }
    }

    /// <summary>Tells the crate a filter now computes a different response.</summary>
    public void SetFilterType(AudioNodeCore node, uint filterType)
    {
        if (HasSlot(node) && !_graph.SetFilterType(node.NativeIndex, filterType))
        {
            ReportFault("A filter's response could not be queued.");
        }
    }

    /// <summary>Tells the crate a wave shaper now maps its input through a different curve.</summary>
    public void SetCurve(AudioNodeCore node, ReadOnlySpan<float> curve)
    {
        if (HasSlot(node) && !_graph.SetCurve(node.NativeIndex, curve.ToArray()))
        {
            ReportFault("A wave shaper's curve could not be queued.");
        }
    }

    /// <summary>Tells the crate a convolver now convolves with a different response.</summary>
    public void SetImpulse(
        AudioNodeCore node,
        int channels,
        int frames,
        int sampleRate,
        IntPtr samples,
        bool normalize)
    {
        if (!HasSlot(node))
        {
            return;
        }

        if (!_graph.SetImpulse(node.NativeIndex, channels, frames, sampleRate, samples, normalize))
        {
            ReportFault("A convolver's response could not be queued.");
        }
    }

    /// <summary>Tells the crate a convolver gives up its response.</summary>
    public void ClearImpulse(AudioNodeCore node)
    {
        if (HasSlot(node) && !_graph.ClearImpulse(node.NativeIndex))
        {
            ReportFault("A convolver's response could not be cleared.");
        }
    }

    /// <summary>Tells the crate a source now repeats, or no longer does.</summary>
    public void SetLoop(AudioNodeCore node, bool enabled)
    {
        if (!HasSlot(node))
        {
            return;
        }

        // A stream's loop is the walk's own decision - it wraps ahead of the tail it has already fed -
        // so it is set on the stream rather than on the source's transport.
        bool queued = node.Native?.Kind == KolvirAudioAbi.NodeStreamSource
            ? _graph.SetStreamLoop(node.NativeIndex, enabled)
            : _graph.SetLoop(node.NativeIndex, enabled);

        if (!queued)
        {
            ReportFault("A source's loop could not be queued.");
        }
    }

    /// <summary>Tells the crate a source's loop region changed.</summary>
    public void SetLoopPoints(AudioNodeCore node, double start, double end)
    {
        if (HasSlot(node) && !_graph.SetLoopPoints(node.NativeIndex, start, end))
        {
            ReportFault("A source's loop points could not be queued.");
        }
    }

    /// <summary>Tells the crate how a node decides its width.</summary>
    public void SetChannelCount(AudioNodeCore node, ChannelCountMode mode, int count)
    {
        if (HasSlot(node) && !_graph.SetChannelCount(node.NativeIndex, (uint)mode, count))
        {
            ReportFault("A node's channel count could not be queued.");
        }
    }

    /// <summary>Tells the crate how a node mixes what arrives when the widths differ.</summary>
    public void SetInterpretation(AudioNodeCore node, ChannelInterpretation interpretation)
    {
        if (HasSlot(node) && !_graph.SetInterpretation(node.NativeIndex, (uint)interpretation))
        {
            ReportFault("A node's channel interpretation could not be queued.");
        }
    }

    /// <summary>Whether the native graph has a slot for a node, which a setting needs to have one to reach.</summary>
    /// <remarks>
    /// A node with no slot was never built natively, and there is nothing to send a setting to. That is
    /// not a fault: the node's own processor still holds the change, so a graph the other renderer walks
    /// is unaffected either way.
    /// </remarks>
    private static bool HasSlot(AudioNodeCore node) => node.NativeIndex >= 0;

    /// <summary>How many frames a stream's ring would take right now.</summary>
    public long FreeFrames(AudioNodeCore node) => _graph.StreamFreeFrames(node.NativeIndex);
    /// <summary>How many frames a stream's ring holds in all.</summary>
    public long CapacityFrames(AudioNodeCore node) => _graph.StreamCapacityFrames(node.NativeIndex);

    /// <summary>Appends interleaved frames to a stream's ring, as many as fit.</summary>
    public int Write(AudioNodeCore node, float[] samples, int frames) =>
        (int)_graph.WriteStream(node.NativeIndex, samples, frames);

    /// <summary>Pauses a stream, or resumes one that is paused.</summary>
    public bool SetPaused(AudioNodeCore node, bool paused) =>
        HasSlot(node) && _graph.SetStreamPaused(node.NativeIndex, paused);

    /// <summary>Asks a stream to move to a frame of its own timeline.</summary>
    public bool Seek(AudioNodeCore node, long frame) =>
        HasSlot(node) && _graph.SeekStream(node.NativeIndex, frame);

    /// <summary>Reports that a seek's target has been refilled.</summary>
    public bool FinishSeek(AudioNodeCore node, long frame) =>
        HasSlot(node) && _graph.FinishStreamSeek(node.NativeIndex, frame);

    /// <summary>Whether a looping stream's whole pass has been fed.</summary>
    public bool WantsWrap(AudioNodeCore node) => HasSlot(node) && _graph.WantsStreamWrap(node.NativeIndex);

    /// <summary>Records that the caller wrapped a stream back to its start.</summary>
    public void Wrapped(AudioNodeCore node)
    {
        if (HasSlot(node) && !_graph.WrappedStream(node.NativeIndex))
        {
            ReportFault("A stream's wrap could not be queued.");
        }
    }

    /// <summary>Marks a stream's input as spent.</summary>
    public void MarkInputEnded(AudioNodeCore node)
    {
        if (HasSlot(node) && !_graph.MarkStreamInputEnded(node.NativeIndex))
        {
            ReportFault("A stream's end could not be recorded.");
        }
    }

    /// <summary>Records that a stream's decoder failed.</summary>
    public void Fault(AudioNodeCore node)
    {
        if (HasSlot(node) && !_graph.FaultStream(node.NativeIndex))
        {
            ReportFault("A stream's fault could not be recorded.");
        }
    }

    /// <summary>How many frames a stream has played.</summary>
    public long FramesPlayed(AudioNodeCore node) =>
        HasSlot(node) ? _graph.StreamFramesPlayed(node.NativeIndex) : 0;

    /// <summary>How many quanta a stream played silence for want of frames.</summary>
    public long Underruns(AudioNodeCore node) =>
        HasSlot(node) ? _graph.StreamUnderruns(node.NativeIndex) : 0;

    /// <summary>How many times a stream has been wrapped by its caller.</summary>
    public long Wraps(AudioNodeCore node) => HasSlot(node) ? _graph.StreamWraps(node.NativeIndex) : 0;

    /// <summary>Whether the last quantum a stream rendered played silence.</summary>
    public bool Buffering(AudioNodeCore node) => HasSlot(node) && _graph.StreamBuffering(node.NativeIndex);

    /// <summary>Changes how many samples an analyser's transform looks at.</summary>
    public void SetSize(AudioNodeCore node, int size)
    {
        if (HasSlot(node) && !_graph.SetAnalyserSize(node.NativeIndex, size))
        {
            ReportFault("An analyser's transform size could not be queued.");
        }
    }

    /// <summary>Changes how much of an analyser's previous spectrum carries into the next read.</summary>
    public void SetSmoothing(AudioNodeCore node, double smoothing)
    {
        if (HasSlot(node) && !_graph.SetAnalyserSmoothing(node.NativeIndex, smoothing))
        {
            ReportFault("An analyser's smoothing could not be queued.");
        }
    }

    /// <summary>Changes the levels an analyser's byte read maps to zero and to 255.</summary>
    public void SetDecibels(AudioNodeCore node, double min, double max)
    {
        if (HasSlot(node) && !_graph.SetAnalyserDecibels(node.NativeIndex, min, max))
        {
            ReportFault("An analyser's levels could not be queued.");
        }
    }

    /// <summary>Copies an analyser's most recent frames, unscaled.</summary>
    public void ReadTimeDomain(AudioNodeCore node, Span<float> destination)
    {
        if (!HasSlot(node))
        {
            return;
        }

        float[] buffer = destination.ToArray();

        _graph.ReadAnalyserTimeDomain(node.NativeIndex, buffer);
        buffer.CopyTo(destination);
    }

    /// <summary>Copies an analyser's most recent frames as bytes, centred on 128.</summary>
    public void ReadByteTimeDomain(AudioNodeCore node, Span<byte> destination)
    {
        if (!HasSlot(node))
        {
            return;
        }

        byte[] buffer = destination.ToArray();

        _graph.ReadAnalyserByteTimeDomain(node.NativeIndex, buffer);
        buffer.CopyTo(destination);
    }

    /// <summary>Computes an analyser's spectrum and copies it in decibels.</summary>
    public void ReadFrequencyData(AudioNodeCore node, Span<float> destination)
    {
        if (!HasSlot(node))
        {
            return;
        }

        float[] buffer = destination.ToArray();

        _graph.ReadAnalyserFrequencyData(node.NativeIndex, buffer);
        buffer.CopyTo(destination);
    }

    /// <summary>Computes an analyser's spectrum and copies it scaled between its two levels.</summary>
    public void ReadByteFrequencyData(AudioNodeCore node, Span<byte> destination)
    {
        if (!HasSlot(node))
        {
            return;
        }

        byte[] buffer = destination.ToArray();

        _graph.ReadAnalyserByteFrequencyData(node.NativeIndex, buffer);
        buffer.CopyTo(destination);
    }

    /// <summary>Reads the gain reduction one node's compressor is applying, in decibels.</summary>
    /// <param name="node">The compressor's core.</param>
    /// <returns>Zero when the node was never built, which is what a silent compressor reports.</returns>
    public float Reduction(AudioNodeCore node) =>
        HasSlot(node) ? _graph.Reduction(node.NativeIndex) : 0f;

    /// <summary>Applies what the ring carried in, up to the same bound the managed walk applies.</summary>
    private void ApplyCommands()
    {
        for (int applied = 0; applied < CommandRing.DrainLimit; applied++)
        {
            if (!_commands.TryDequeue(out var command))
            {
                return;
            }

            try
            {
                Apply(command);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ReportFault($"A {command.Kind} command could not be applied: {exception.Message}");
            }
        }
    }

    private void Apply(in GraphCommand command)
    {
        switch (command.Kind)
        {
            case GraphCommandKind.Register:
                // The node was added when it was constructed, on the thread that owns the control
                // half. There is nothing left to do with it here.
                break;

            case GraphCommandKind.Connect:
                if (Slots(command.Node, command.Other) is { } edge)
                {
                    _graph.Connect(edge.Source, command.Output, edge.Destination, command.Input);
                }

                break;

            case GraphCommandKind.Disconnect:
                if (Slots(command.Node, command.Other) is { } cut)
                {
                    _graph.Disconnect(cut.Source, command.Output, cut.Destination, command.Input);
                }

                break;

            case GraphCommandKind.Retire:
                if (command.Node is { } retired)
                {
                    Retire(retired);
                }

                break;

            case GraphCommandKind.Work:
                command.Work?.Invoke(command.Target!);
                break;
        }
    }

    /// <summary>
    /// Lets a node go: its edges go with it and its slot is the next one a native node is built in.
    /// </summary>
    /// <remarks>
    /// The crate removes the edges on both sides, because the ones that leave a node live on the nodes
    /// they arrive at - so the loop this used to run over the node's own edges is gone with the gap it
    /// was a workaround for. What the slot going back buys is the case this exists for: a voice makes one
    /// stream source per playback, and without reuse a graph would run out of slots after as many
    /// playbacks as it had.
    /// </remarks>
    private void Retire(AudioNodeCore core)
    {
        if (!_slots.Remove(core, out int slot))
        {
            return;
        }

        if (!_graph.RetireNode(slot))
        {
            ReportFault($"A {core.Name} could not be retired.");
        }
    }

    /// <summary>Both ends of a command's edge as slots, or null when either has none.</summary>
    private (int Source, int Destination)? Slots(AudioNodeCore? source, AudioNodeCore? destination) =>
        source is not null &&
        destination is not null &&
        _slots.TryGetValue(source, out int from) &&
        _slots.TryGetValue(destination, out int to)
            ? (from, to)
            : null;

    /// <summary>Runs the handlers of everything that finished, outside the render region.</summary>
    private void FlushEnded()
    {
        if (_endedCount == 0)
        {
            return;
        }

        int count = _endedCount;
        _endedCount = 0;

        for (int i = 0; i < count; i++)
        {
            var node = _ended[i];
            _ended[i] = null;

            try
            {
                node?.RaiseEnded();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ReportFault($"A handler for a finished source threw: {exception.Message}");
            }
        }
    }
}
