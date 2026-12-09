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
    internal int AddNode(uint kind)
    {
        var slot = KolvirAudioAbi.AddNode(_control, kind);

        return slot >= 0
            ? slot
            : throw new InvalidOperationException("the graph has no room for another node");
    }

    /// <summary>Connects one node's output to another's input.</summary>
    /// <returns>False when the queue was full, in which case the edge was dropped and counted.</returns>
    internal bool Connect(int source, int destination) =>
        Enqueue(KolvirAudioAbi.ConnectNodes(_control, source, destination), "connection");

    /// <summary>Removes one edge between two nodes.</summary>
    /// <returns>False when the queue was full.</returns>
    internal bool Disconnect(int source, int destination) =>
        Enqueue(KolvirAudioAbi.DisconnectNodes(_control, source, destination), "disconnection");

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
    }
}
