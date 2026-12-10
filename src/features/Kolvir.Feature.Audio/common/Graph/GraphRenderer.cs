using System.Buffers;

namespace Kolvir.Feature.Audio;

/// <summary>One edge as the render thread knows it: which node feeds which port.</summary>
internal readonly struct RenderEdge(NodeEntry source, int output, int input)
{
    public NodeEntry Source { get; } = source;

    public int Output { get; } = output;

    public int Input { get; } = input;
}

/// <summary>One node as the render thread knows it: its planes and everything feeding it.</summary>
internal sealed class NodeEntry(AudioNodeCore node)
{
    /// <summary>The node's own state.</summary>
    public AudioNodeCore Node { get; } = node;

    /// <summary>Everything connected to it, with the port it arrives on.</summary>
    public List<RenderEdge> Inputs { get; } = [];

    /// <summary>How many quanta it has rendered, which is how a debug guard waits for its warm-up.</summary>
    public int RenderedQuanta { get; set; }

    /// <summary>True once a processor threw, which keeps it out of the following quanta.</summary>
    public bool Failed { get; set; }

#if DEBUG
    /// <summary>What the last guarded quantum allocated, which the next one is compared against.</summary>
    public long LastQuantumAllocatedBytes { get; set; }
#endif
}

/// <summary>A node whose processing can finish, and whose handler must run after the render walk.</summary>
/// <remarks>
/// The renderer raises these once the quantum has been walked, because a handler is application code
/// and the render region is the one place it must not run: the allocation guard measures that region,
/// and a handler that posted to the UI thread would fail it for a reason that is not a bug.
/// </remarks>
internal interface IEndedNotifier
{
    /// <summary>Delivers the end to whatever is listening, on the render thread but outside the walk.</summary>
    void RaiseEnded();
}

/// <summary>
/// The renderer: one quantum of one graph, with one order and one set of planes.
/// </summary>
/// <remarks>
/// <para>
/// The same object renders a device's output and an offline file, because a node that renders in
/// one and not the other would be two implementations of one node. What differs is the driver that
/// asks for quanta, not the walk that produces them.
/// </para>
/// <para>
/// <b>Everything allocates outside the walk.</b> Planes belong to the nodes, edges are rebuilt at
/// quantum boundaries, and the walk itself is loops over native memory - which is what makes the
/// debug allocation guard able to demand zero.
/// </para>
/// <para>
/// It is the managed implementation of <see cref="IAudioGraphRenderer"/>, which is the seam a native
/// one plugs into: the context holds one renderer for its life and every node reaches it through that
/// interface, so the day the walk moves to Rust is a day this class stops being constructed rather
/// than a day anything an application calls changes shape.
/// </para>
/// </remarks>
internal sealed unsafe class GraphRenderer : IAudioGraphRenderer
{
    /// <summary>How many quanta a node renders before the debug guard starts measuring it.</summary>
    private const int GuardWarmupQuanta = 2;

    private readonly AudioContext _context;
    private readonly CommandRing _commands = new();
    private readonly int _sampleRate;
    private readonly int _channels;
    private float* _block;
    private readonly NativeBlockMemoryManager _blockMemory;
    private NodeEntry[] _entries = new NodeEntry[8];
    private NodeEntry[] _order = new NodeEntry[8];
    private int _entryCount;
    private int _orderCount;
    private bool _orderDirty = true;
    private long _framesRendered;
    private int _quantaRendered;
    private long _faultCount;
    private string? _lastFault;
    private readonly IEndedNotifier?[] _ended = new IEndedNotifier?[64];
    private int _endedCount;

    /// <summary>Builds the renderer and the block its destination writes into.</summary>
    /// <param name="context">The context being rendered.</param>
    /// <param name="sampleRate">The rate to render at, in Hz.</param>
    /// <param name="channels">How many channels the destination has.</param>
    public GraphRenderer(AudioContext context, int sampleRate, int channels)
    {
        _context = context;
        _sampleRate = sampleRate;
        _channels = channels;

        int blockFloats = AudioGraphConstants.QuantaPerBlock * AudioGraphConstants.FramesPerQuantum * channels;
        _block = NativeAudioMemory.AllocateZeroed<float>(blockFloats);
        _blockMemory = new NativeBlockMemoryManager(_block, blockFloats * sizeof(float));
    }

    /// <summary>The queue the UI thread adds edges and work to.</summary>
    public CommandRing Commands => _commands;

    /// <summary>How many nodes the renderer is currently walking, which is how a test sees a retirement land.</summary>
    public int NodeCount => _entryCount;

    /// <summary>How many commands the UI thread has had to drop, which is always zero in a healthy application.</summary>
    public long DroppedCommands => _commands.DroppedCount;

    /// <summary>How many nodes a processor's exception has taken out of the render.</summary>
    public long FaultCount => Interlocked.Read(ref _faultCount);

    /// <summary>The last fault reported, for a diagnostic and for a test.</summary>
    public string? LastFault => Volatile.Read(ref _lastFault);

    /// <summary>How many frames have been rendered, which is what <see cref="AudioContext.CurrentTime"/> counts.</summary>
    public long FramesRendered => Interlocked.Read(ref _framesRendered);

    /// <summary>The interleaved block the destination writes into, as the sink takes it.</summary>
    public ReadOnlyMemory<byte> OutputBlock => _blockMemory.Memory;

    /// <summary>The first frame of the current quantum within <see cref="OutputBlock"/>.</summary>
    public float* BlockStart => _block;

    /// <summary>Where in the block the quantum being rendered belongs.</summary>
    public int BlockOffsetFrames =>
        (_quantaRendered % AudioGraphConstants.QuantaPerBlock) * AudioGraphConstants.FramesPerQuantum;

    /// <summary>How many channels the block has.</summary>
    public int Channels => _channels;

    /// <summary>
    /// Renders one quantum: applies what the UI thread asked for, then walks the graph in order.
    /// </summary>
    public void RenderQuantum()
    {
        ApplyCommands();

        if (_orderDirty)
        {
            RebuildOrder();
        }

        double startTime = (double)_framesRendered / _sampleRate;

        for (int i = 0; i < _orderCount; i++)
        {
            RenderNode(_order[i], startTime);
        }

        Interlocked.Exchange(ref _framesRendered, _framesRendered + AudioGraphConstants.FramesPerQuantum);
        _quantaRendered++;

        FlushEnded();
    }

    /// <summary>Remembers a node that finished this quantum, to be told after the walk.</summary>
    /// <param name="node">The node whose handler has to run.</param>
    public void MarkEnded(IEndedNotifier node)
    {
        if (_endedCount < _ended.Length)
        {
            _ended[_endedCount++] = node;
        }
    }

    /// <summary>Runs the handlers of everything that finished, outside the allocation guard.</summary>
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
            catch (Exception exception)
            {
                ReportFault($"A handler for a finished source threw: {exception.Message}");
            }
        }
    }

    /// <summary>Releases the block and every node's planes, once nothing will read them again.</summary>
    public void Release()
    {
        for (int i = 0; i < _entryCount; i++)
        {
            _entries[i].Node.Release();
        }

        _entryCount = 0;
        _orderCount = 0;

        NativeAudioMemory.Free(ref _block);
        ((IDisposable)_blockMemory).Dispose();
    }

    /// <summary>Renders one node: sums its inputs, fills its parameters, and calls it.</summary>
    private void RenderNode(NodeEntry entry, double startTime)
    {
        var node = entry.Node;

        for (int port = 0; port < node.InputCount; port++)
        {
            int channels = InputChannels(entry, port);
            node.InputChannelCounts[port] = channels;

            float* destination = node.InputPlaneBase(port);
            ChannelMixer.Clear(destination, channels, AudioGraphConstants.FramesPerQuantum);

            for (int i = 0; i < entry.Inputs.Count; i++)
            {
                var edge = entry.Inputs[i];

                if (edge.Input != port)
                {
                    continue;
                }

                int sourceChannels = edge.Source.Node.OutputChannelCounts[edge.Output];

                ChannelMixer.Add(
                    edge.Source.Node.OutputPlaneBase(edge.Output),
                    sourceChannels,
                    destination,
                    channels,
                    AudioGraphConstants.FramesPerQuantum,
                    node.ChannelInterpretation);
            }
        }

        for (int port = 0; port < node.OutputCount; port++)
        {
            int channels = OutputChannels(entry, port);
            node.OutputChannelCounts[port] = channels;
            ChannelMixer.Clear(node.OutputPlaneBase(port), channels, AudioGraphConstants.FramesPerQuantum);
        }

        for (int i = 0; i < node.Parameters.Length; i++)
        {
            node.Parameters[i].FillQuantum(startTime, AudioGraphConstants.FramesPerQuantum, _sampleRate);
        }

        var quantum = new AudioQuantum(
            AudioGraphConstants.FramesPerQuantum,
            node.InputCount,
            node.OutputCount,
            node.InputPlanes,
            node.OutputPlanes,
            node.InputChannelCounts,
            node.OutputChannelCounts);

#if DEBUG
        bool guarded = entry.RenderedQuanta >= GuardWarmupQuanta;
        long allocatedBefore = guarded ? GC.GetAllocatedBytesForCurrentThread() : 0;
#endif
        try
        {
            node.Processor.Process(in quantum);
        }
        catch (Exception exception)
        {
            Silence(entry);
            ReportFault($"{node.Name} threw while rendering and has been taken out of the graph: {exception.Message}");

            // The order has to be rebuilt without the node, which is what "removed from the
            // following quanta" means.
            _orderDirty = true;
        }

        entry.RenderedQuanta++;

#if DEBUG
        // Silence sets Failed, so this is exactly did not throw.
        if (guarded && !entry.Failed)
        {
            long allocatedAfter = GC.GetAllocatedBytesForCurrentThread();
            long allocated = allocatedAfter - allocatedBefore;

            // Two quanta running, not one. A node that allocates while rendering does it every
            // quantum, so the second one is still the first opportunity to notice a regression -
            // but a single quantum can allocate for the runtime's own reasons, and has: the first
            // quanta of a graph were measured at 368 bytes for binary-type resolution before the
            // warm-up was introduced, and CI has since produced a 1224-byte one on a stream
            // source that renders from a ring and calls nothing that allocates. Holding one
            // quantum costs a quantum of latency and turns a debug guard that fails a build once
            // in a while into one that names the node and the amounts.
            if (allocated != 0 && entry.LastQuantumAllocatedBytes != 0)
            {
                throw new InvalidOperationException(
                    $"The {node.Name} allocated {allocated} byte(s) while rendering a quantum, after " +
                    $"{entry.LastQuantumAllocatedBytes} in the one before it. A node renders from memory " +
                    "the graph owns: an allocation here is a click on a loaded machine and an invisible " +
                    "one on a quiet one.");
            }

            entry.LastQuantumAllocatedBytes = allocated;
        }
#endif
    }

    /// <summary>How many channels one input port has, per the node's mode and what is connected.</summary>
    private static int InputChannels(NodeEntry entry, int port)
    {
        var node = entry.Node;

        if (node.FixedInputChannels is { } fixedInputs && port < fixedInputs.Length)
        {
            return Math.Clamp(fixedInputs[port], 1, AudioGraphConstants.MaxChannelsPerPort);
        }

        if (node.ChannelCountMode == ChannelCountMode.Explicit)
        {
            return node.ChannelCount;
        }

        int channels = 0;

        for (int i = 0; i < entry.Inputs.Count; i++)
        {
            var edge = entry.Inputs[i];

            if (edge.Input == port)
            {
                int sourceChannels = edge.Source.Node.OutputChannelCounts[edge.Output];

                if (sourceChannels > channels)
                {
                    channels = sourceChannels;
                }
            }
        }

        if (channels == 0)
        {
            // Nothing connected is one channel of silence, not zero: a node never branches on
            // "there is no input".
            return 1;
        }

        return node.ChannelCountMode == ChannelCountMode.ClampedMax
            ? Math.Min(channels, node.ChannelCount)
            : channels;
    }

    /// <summary>How many channels a node's outputs have.</summary>
    private static int OutputChannels(NodeEntry entry, int port)
    {
        var node = entry.Node;

        if (node.OutputCount == 0)
        {
            return 0;
        }

        if (node.FixedOutputChannels is { } fixedOutputs && port < fixedOutputs.Length)
        {
            return Math.Clamp(fixedOutputs[port], 1, AudioGraphConstants.MaxChannelsPerPort);
        }

        // A source node produces mono until something else is asked for, and everything else takes
        // its input's channel count: a gain is as wide as what arrives at it. A node whose content
        // decides its width - a buffer, a stream - says so with FixedOutputChannels instead.
        return node.InputCount == 0 ? 1 : node.InputChannelCounts[0];
    }

    /// <summary>Zeroes a node's outputs when its processor threw, so the graph hears silence and not the last quantum.</summary>
    private static void Silence(NodeEntry entry)
    {
        var node = entry.Node;

        for (int port = 0; port < node.OutputCount; port++)
        {
            ChannelMixer.Clear(
                node.OutputPlaneBase(port),
                node.OutputChannelCounts[port],
                AudioGraphConstants.FramesPerQuantum);
        }

        entry.Failed = true;
    }

    /// <summary>Records a fault without letting anything escape the render thread.</summary>
    public void ReportFault(string message)
    {
        try
        {
            Interlocked.Increment(ref _faultCount);
            Volatile.Write(ref _lastFault, message);
        }
        catch
        {
            // The notification path is the last thing between a bad node and a stopped render.
        }
    }

    /// <summary>A setting a node changed after it was built, which the managed walk already obeys.</summary>
    /// <remarks>
    /// Four no-ops, and they are the point rather than an omission: the node handed its own processor
    /// the new waveform, response or curve, and this walk reads the processor. The call exists so that
    /// a renderer which does <em>not</em> read the processor has something to do with it - see
    /// <see cref="NativeGraphRenderer"/>, where each of these becomes a command.
    /// </remarks>
    public void SetOscillatorWaveform(AudioNodeCore node, uint waveform)
    {
    }

    /// <inheritdoc/>
    public void SetPeriodicWave(AudioNodeCore node, ReadOnlySpan<float> real, ReadOnlySpan<float> imag, bool normalize)
    {
    }

    /// <inheritdoc/>
    public void SetFilterType(AudioNodeCore node, uint filterType)
    {
    }

    /// <inheritdoc/>
    public void SetCurve(AudioNodeCore node, ReadOnlySpan<float> curve)
    {
    }

    /// <inheritdoc/>
    public void SetImpulse(
        AudioNodeCore node,
        int channels,
        int frames,
        int sampleRate,
        IntPtr samples,
        bool normalize)
    {
    }

    /// <inheritdoc/>
    public void ClearImpulse(AudioNodeCore node)
    {
    }

    /// <inheritdoc/>
    public void SetLoop(AudioNodeCore node, bool enabled)
    {
    }

    /// <inheritdoc/>
    public void SetLoopPoints(AudioNodeCore node, double start, double end)
    {
    }

    /// <inheritdoc/>
    public void SetChannelCount(AudioNodeCore node, ChannelCountMode mode, int count)
    {
    }

    /// <inheritdoc/>
    public void SetInterpretation(AudioNodeCore node, ChannelInterpretation interpretation)
    {
    }

    /// <summary>Applies what the UI thread asked for, before the quantum renders.</summary>
    private void ApplyCommands()
    {
        for (int applied = 0; applied < CommandRing.DrainLimit && _commands.TryDequeue(out var command); applied++)
        {
            switch (command.Kind)
            {
                case GraphCommandKind.Register:
                    Add(command.Node!);
                    break;

                case GraphCommandKind.Connect:
                    Connect(command.Node!, command.Other!, command.Output, command.Input);
                    break;

                case GraphCommandKind.Disconnect:
                    Disconnect(command.Node!, command.Other!, command.Output, command.Input);
                    break;

                case GraphCommandKind.Retire:
                    Retire(command.Node!);
                    break;

                case GraphCommandKind.Work:
                    RunWork(command.Work!, command.Target!);
                    break;
            }
        }
    }

    private void Add(AudioNodeCore node)
    {
        if (_entryCount == _entries.Length)
        {
            Array.Resize(ref _entries, _entries.Length * 2);
        }

        _entries[_entryCount++] = new NodeEntry(node);
        _orderDirty = true;
    }

    private void Connect(AudioNodeCore source, AudioNodeCore destination, int output, int input)
    {
        var from = Find(source);
        var to = Find(destination);

        if (from is null || to is null)
        {
            // One end was retired before the edge arrived, which is a teardown that raced itself
            // rather than an error worth stopping the render for.
            return;
        }

        to.Inputs.Add(new RenderEdge(from, output, input));
        _orderDirty = true;
    }

    private void Disconnect(AudioNodeCore source, AudioNodeCore destination, int output, int input)
    {
        var to = Find(destination);

        if (to is null)
        {
            return;
        }

        for (int i = to.Inputs.Count - 1; i >= 0; i--)
        {
            var edge = to.Inputs[i];

            if (ReferenceEquals(edge.Source.Node, source) && edge.Output == output && edge.Input == input)
            {
                to.Inputs.RemoveAt(i);
            }
        }

        _orderDirty = true;
    }

    private void Retire(AudioNodeCore node)
    {
        var entry = Find(node);

        if (entry is null)
        {
            return;
        }

        entry.Node.Release();

        int index = Array.IndexOf(_entries, entry, 0, _entryCount);

        if (index >= 0)
        {
            Array.Copy(_entries, index + 1, _entries, index, _entryCount - index - 1);
            _entries[--_entryCount] = null!;
        }

        for (int i = 0; i < _entryCount; i++)
        {
            var inputs = _entries[i].Inputs;

            for (int j = inputs.Count - 1; j >= 0; j--)
            {
                if (ReferenceEquals(inputs[j].Source, entry))
                {
                    inputs.RemoveAt(j);
                }
            }
        }

        _orderDirty = true;
    }

    private void RunWork(Action<object> work, object target)
    {
        try
        {
            work(target);
        }
        catch (Exception exception)
        {
            ReportFault($"Work queued for the render thread threw: {exception.Message}");
        }
    }

    private NodeEntry? Find(AudioNodeCore node)
    {
        for (int i = 0; i < _entryCount; i++)
        {
            if (ReferenceEquals(_entries[i].Node, node))
            {
                return _entries[i];
            }
        }

        return null;
    }

    /// <summary>Builds the render order: sources before everything they feed.</summary>
    private void RebuildOrder()
    {
        if (_order.Length < _entryCount)
        {
            _order = new NodeEntry[Math.Max(_entries.Length, 8)];
        }

        _orderCount = 0;

        if (_visitedEntries.Length < _entries.Length)
        {
            _visitedEntries = new bool[_entries.Length];
        }
        else
        {
            Array.Clear(_visitedEntries, 0, _visitedEntries.Length);
        }

        for (int i = 0; i < _entryCount; i++)
        {
            Visit(_entries[i]);
        }

        _orderDirty = false;
    }

    private bool[] _visitedEntries = new bool[8];

    private void Visit(NodeEntry entry)
    {
        int index = Array.IndexOf(_entries, entry, 0, _entryCount);

        if (index < 0 || _visitedEntries[index])
        {
            return;
        }

        _visitedEntries[index] = true;

        if (!entry.Failed)
        {
            var inputs = entry.Inputs;

            for (int i = 0; i < inputs.Count; i++)
            {
                Visit(inputs[i].Source);
            }

            _order[_orderCount++] = entry;
        }
    }
}

/// <summary>
/// A <see cref="MemoryManager{T}"/> over the interleaved block, so a sink's
/// <c>ReadOnlyMemory&lt;byte&gt;</c> points into native memory rather than at a managed array.
/// </summary>
/// <remarks>
/// The sink's signature takes memory rather than a span because a write may be awaited, and a span
/// cannot cross an await. Memory over storage the garbage collector does not move needs a memory
/// manager to produce it, and this is that adapter: it exists so that the decision to keep every
/// buffer in native memory does not have to be unmade at the sink.
/// </remarks>
internal sealed unsafe class NativeBlockMemoryManager : MemoryManager<byte>
{
    private float* _pointer;
    private int _length;

    /// <summary>Wraps one block of native memory.</summary>
    /// <param name="pointer">The first byte of the block.</param>
    /// <param name="length">How many bytes it holds.</param>
    public NativeBlockMemoryManager(float* pointer, int length)
    {
        _pointer = pointer;
        _length = length;
    }

    /// <inheritdoc/>
    public override Span<byte> GetSpan() =>
        _pointer is null ? default : new Span<byte>(_pointer, _length);

    /// <inheritdoc/>
    public override MemoryHandle Pin(int elementIndex = 0) =>
        new(_pointer + elementIndex);

    /// <inheritdoc/>
    public override void Unpin()
    {
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        _pointer = null;
        _length = 0;
    }
}
