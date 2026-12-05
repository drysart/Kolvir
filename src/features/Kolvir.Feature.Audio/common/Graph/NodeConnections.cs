namespace Kolvir.Feature.Audio;

/// <summary>
/// The four <c>Connect</c> and <c>Disconnect</c> shapes, written once so that every node's
/// forwarding is one line and no node can quietly disagree about what a null argument means.
/// </summary>
internal static class NodeConnections
{
    /// <summary>Connects one output to one input.</summary>
    /// <param name="source">The node the edge leaves.</param>
    /// <param name="destination">The node the edge arrives at.</param>
    /// <param name="output">The source's output port.</param>
    /// <param name="input">The destination's input port.</param>
    public static void Connect(AudioNodeCore source, IAudioNode destination, int output, int input)
    {
        ArgumentNullException.ThrowIfNull(destination);

        var core = (destination as IAudioNodeInternal)?.Core
            ?? throw new ArgumentException(
                "A node that is not part of this graph cannot receive a connection.",
                nameof(destination));

        source.Connect(core, output, input);
    }

    /// <summary>Removes edges, by port where one is given.</summary>
    /// <param name="source">The node the edges leave.</param>
    /// <param name="destination">The node they arrive at, or null for every destination.</param>
    /// <param name="output">The source's output port, or -1 for every output.</param>
    /// <param name="input">The destination's input port, or -1 for every input.</param>
    public static void Disconnect(AudioNodeCore source, IAudioNode? destination, int output, int input)
    {
        ArgumentNullException.ThrowIfNull(destination);
        source.Disconnect((destination as IAudioNodeInternal)?.Core ?? throw new ArgumentException(
            "A node that is not part of this graph cannot be disconnected from it.",
            nameof(destination)), output, input);
    }
}
