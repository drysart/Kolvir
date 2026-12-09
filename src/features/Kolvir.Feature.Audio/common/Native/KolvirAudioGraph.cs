using System.Runtime.InteropServices;

namespace Kolvir.Feature.Audio;

/// <summary>
/// A native graph handle: add nodes, connect them, schedule their parameters, render into a span.
/// </summary>
/// <remarks>
/// <para>
/// This is the two-node skeleton of the façade the port scope describes - the public API on this side,
/// the walk and the arithmetic on the native side - and it exists at this size so the parity tests can
/// build the same graph twice without writing a second set of P/Invokes. Nodes are named by the index
/// the graph gave them, because that is what an edge is and what an index survives a growing node list.
/// </para>
/// <para>
/// Like <see cref="KolvirAudioEngine"/> it owns nothing but the handle: the graph's memory, its planes
/// and its walk all live in the crate, and disposing this disposes them.
/// </para>
/// </remarks>
internal sealed unsafe class KolvirAudioGraph : IDisposable
{
    private IntPtr _handle;

    private KolvirAudioGraph(IntPtr handle, int channels)
    {
        _handle = handle;
        Channels = channels;
    }

    /// <summary>How many channels the destination mixes.</summary>
    internal int Channels { get; }

    /// <summary>The destination's index, which every graph has.</summary>
    internal const int Destination = KolvirAudioAbi.GraphDestination;

    /// <summary>Creates a graph, or returns null when the crate refused the options.</summary>
    internal static KolvirAudioGraph? Create(int sampleRate, int channels)
    {
        var options = new KolvirAudioAbi.GraphOptions
        {
            Size = (uint)Marshal.SizeOf<KolvirAudioAbi.GraphOptions>(),
            SampleRate = (uint)sampleRate,
            Channels = (uint)channels,
        };

        var handle = KolvirAudioAbi.CreateGraph(ref options);

        return handle == IntPtr.Zero ? null : new KolvirAudioGraph(handle, channels);
    }

    /// <summary>Adds a node and returns its index.</summary>
    internal int AddNode(uint kind)
    {
        var index = KolvirAudioAbi.AddNode(_handle, kind);

        return index >= 0
            ? index
            : throw new InvalidOperationException("the graph refused the node");
    }

    /// <summary>Connects one node's output to another's input.</summary>
    internal void Connect(int source, int destination)
    {
        if (KolvirAudioAbi.ConnectNodes(_handle, source, destination) != 0)
        {
            throw new InvalidOperationException("the graph refused the connection");
        }
    }

    /// <summary>Sets a parameter's value in force before anything is scheduled on it.</summary>
    internal void SetValue(int node, uint param, float value)
    {
        if (KolvirAudioAbi.SetParamValue(_handle, node, param, value) != 0)
        {
            throw new InvalidOperationException("the graph refused the value");
        }
    }

    /// <summary>Steps a parameter to a value at a time.</summary>
    internal void SetValueAtTime(int node, uint param, float value, double time)
    {
        if (KolvirAudioAbi.SetParamValueAtTime(_handle, node, param, value, time) != 0)
        {
            throw new InvalidOperationException("the graph refused the step");
        }
    }

    /// <summary>Ramps a parameter to a value at a time.</summary>
    internal void LinearRampToValueAtTime(int node, uint param, float value, double time)
    {
        if (KolvirAudioAbi.RampParamToValueAtTime(_handle, node, param, value, time) != 0)
        {
            throw new InvalidOperationException("the graph refused the ramp");
        }
    }

    /// <summary>Chooses a biquad's response.</summary>
    internal void SetFilterType(int node, uint filterType)
    {
        if (KolvirAudioAbi.SetFilterType(_handle, node, filterType) != 0)
        {
            throw new InvalidOperationException("the graph refused the response");
        }
    }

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
    }
}
