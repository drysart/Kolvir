namespace Kolvir.Feature.Audio;

/// <summary>
/// One thing in a graph: a node, the ports it has, and the edges leaving it.
/// </summary>
/// <remarks>
/// <para>
/// A node is an edge in a graph before it is an object: what an application names when it wires two
/// things together. The work behind it is <see cref="AudioProcessor"/>, and a built-in node is a
/// sealed class that is the node and owns its processor.
/// </para>
/// <para>
/// <b>Connecting is queued, and connecting wrongly throws.</b> An edge takes effect at a quantum
/// boundary rather than inside a render, so a listener always hears a graph that existed in full.
/// But a port that does not exist, a node from another context, a disposed node and a cycle are all
/// mistakes the call site can be told about immediately, and a silently dropped edge is a bug
/// otherwise debugged by ear. Disconnecting something that is not connected is a no-op for the
/// opposite reason: cleanup that runs twice has the same correct outcome.
/// </para>
/// </remarks>
public interface IAudioNode : IDisposable
{
    /// <summary>The context this node renders in, which is the context its timing is measured in.</summary>
    AudioContext Context { get; }

    /// <summary>How many inputs the node has.</summary>
    int NumberOfInputs { get; }

    /// <summary>How many outputs the node has.</summary>
    int NumberOfOutputs { get; }

    /// <summary>How the node decides how many channels its input has.</summary>
    ChannelCountMode ChannelCountMode { get; set; }

    /// <summary>How channels are mixed when a connection does not match the node's input count.</summary>
    ChannelInterpretation ChannelInterpretation { get; set; }

    /// <summary>
    /// The channel count the node asks for: exactly this under
    /// <see cref="ChannelCountMode.Explicit"/>, and a ceiling under
    /// <see cref="ChannelCountMode.ClampedMax"/>.
    /// </summary>
    int ChannelCount { get; set; }

    /// <summary>
    /// Connects one of this node's outputs to one of another node's inputs.
    /// </summary>
    /// <param name="destination">The node to feed.</param>
    /// <param name="output">This node's output port, from 0.</param>
    /// <param name="input">The destination's input port, from 0.</param>
    /// <returns>The destination, so that connections can be chained.</returns>
    IAudioNode Connect(IAudioNode destination, int output = 0, int input = 0);

    /// <summary>Removes every edge leaving this node.</summary>
    void Disconnect();

    /// <summary>Removes every edge from this node to one destination.</summary>
    /// <param name="destination">The node to stop feeding.</param>
    void Disconnect(IAudioNode destination);

    /// <summary>Removes every edge from one output to one destination.</summary>
    /// <param name="destination">The node to stop feeding.</param>
    /// <param name="output">This node's output port, from 0.</param>
    void Disconnect(IAudioNode destination, int output);

    /// <summary>Removes one edge.</summary>
    /// <param name="destination">The node to stop feeding.</param>
    /// <param name="output">This node's output port, from 0.</param>
    /// <param name="input">The destination's input port, from 0.</param>
    void Disconnect(IAudioNode destination, int output, int input);
}
