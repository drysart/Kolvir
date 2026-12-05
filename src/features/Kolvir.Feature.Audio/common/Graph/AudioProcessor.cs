namespace Kolvir.Feature.Audio;

/// <summary>
/// The work a node does: one call per 128-frame quantum, on the render thread.
/// </summary>
/// <remarks>
/// <para>
/// This type is public because a graph has to be able to run an application's own processing - that
/// is what a processor of the application's own is - and it is the same type a built-in node
/// derives from, so a built-in node cannot have a laxer contract than one an application writes.
/// </para>
/// <para>
/// <b>The contract, once.</b> <see cref="Process"/> runs on the render thread and must not allocate,
/// take a lock, block, touch a control, or let an exception escape. Everything it needs is already
/// allocated: the planes it is handed come from memory owned by the graph, and the parameters it
/// reads were filled before it was called. A processor that allocates does not fail loudly on a
/// quiet machine - it fails on a busy one, as a click - which is why the graph checks for it in
/// debug builds around every node.
/// </para>
/// </remarks>
public abstract class AudioProcessor : IDisposable
{
    /// <summary>
    /// How long this node keeps producing sound after its input goes silent.
    /// </summary>
    /// <remarks>
    /// Zero for a gain, the decay for a filter, the length of the impulse for a convolver. It is
    /// what lets the graph retire a disconnected node only once its tail has finished, rather than
    /// cutting the sound off at the moment the edge was removed.
    /// </remarks>
    public abstract TimeSpan TailTime { get; }

    /// <summary>
    /// The parameters this processor declares, read once when its node is built, or empty for a
    /// processor with none.
    /// </summary>
    /// <remarks>
    /// An instance member rather than a static one, because nothing looks it up without an instance:
    /// a worklet node takes a func that builds the processor, calls it once, and reads this off the
    /// result. The set is frozen into <see cref="AudioParam"/>s at that moment and never consulted
    /// again.
    /// </remarks>
    public virtual ReadOnlySpan<AudioParamDescriptor> ParameterDescriptors => default;

    /// <summary>
    /// Gives the processor the parameters its node built from those descriptors, once, on the thread
    /// that built the node.
    /// </summary>
    /// <param name="parameters">The node's parameters, in the order the descriptors declared them.</param>
    /// <remarks>
    /// A processor that reads an automation curve keeps this list and reads
    /// <c>AudioParam.QuantumValues</c> from it inside <see cref="Process"/> - which is the
    /// a-rate, sample-accurate way to follow a parameter, and the reason it needs no message port.
    /// </remarks>
    public virtual void BindParameters(IReadOnlyList<AudioParam> parameters)
    {
    }

    /// <summary>
    /// Renders one quantum: read the inputs, write the outputs.
    /// </summary>
    /// <param name="quantum">The planes for this quantum, already summed and already zeroed.</param>
    public abstract void Process(in AudioQuantum quantum);

    /// <summary>Releases anything the processor allocated outside the graph's own memory.</summary>
    public virtual void Dispose()
    {
        GC.SuppressFinalize(this);
    }
}
