namespace Kolvir.Feature.Audio;

using System.Diagnostics.CodeAnalysis;

/// <summary>
/// What a node is, in the terms a native graph builds one with.
/// </summary>
/// <remarks>
/// <para>
/// The one thing <see cref="AudioNodeCore"/> could not say about itself. It knows its width, its
/// ports, its parameters and its name - enough for the managed walk, which was handed the processor
/// that does the work - but not <em>which kind of node it is</em> or <em>what it was built with</em>,
/// and those are exactly what a native graph needs to construct one.
/// </para>
/// <para>
/// A description is carried by the node and read by whoever builds; it is not a registration. The
/// managed walk never looks at it, and a context with no native renderer has one per node that
/// nothing reads, which is cheap and keeps the node classes from knowing which renderer they are in.
/// </para>
/// <para>
/// The variants follow the ABI's own add calls rather than inventing a tidier shape: the simple
/// nodes take a kind, a width and a delay-line length, and each of the others takes the payload it
/// was constructed with. Where a payload is a block of samples it is a pointer into memory the node
/// already owns, because a description that copied a buffer would be a copy nobody asked for.
/// </para>
/// </remarks>
internal abstract record NativeNodeSpec
{
    /// <summary>
    /// The ABI's node kind, matching a <see cref="KolvirAudioAbi"/> constant.
    /// </summary>
    /// <remarks>
    /// Required rather than defaulted on purpose: the first kind the ABI names is a gain, so a
    /// description that forgot its kind would be a gain by accident, and a node that renders the
    /// wrong arithmetic is the one failure this port cannot allow.
    /// </remarks>
    public required uint Kind { get; init; }
}

/// <summary>A node whose construction is a kind, a width and a delay-line length.</summary>
/// <param name="Width">
/// The width the graph should fix, which is the port count for a splitter or a merger and one for
/// everything that takes its width from its input.
/// </param>
/// <param name="MaxDelay">How long a delay line is, in seconds; zero for a node with none.</param>
internal sealed record SimpleNodeSpec(int Width = 1, float MaxDelay = 0) : NativeNodeSpec;

/// <summary>A filter whose coefficients are fixed at construction.</summary>
/// <param name="Feedforward">The numerator taps.</param>
/// <param name="Feedback">The denominator taps, which start with the one that is always one.</param>
internal sealed record IirNodeSpec(double[] Feedforward, double[] Feedback) : NativeNodeSpec;

/// <summary>A source playing a buffer that the node was handed at construction.</summary>
/// <param name="Channels">How many channels the buffer has.</param>
/// <param name="Frames">How many frames it has.</param>
/// <param name="SampleRate">The rate its samples are at.</param>
/// <param name="Samples">Its interleaved samples, in memory the buffer owns.</param>
internal sealed record BufferNodeSpec(int Channels, int Frames, int SampleRate, IntPtr Samples)
    : NativeNodeSpec;

/// <summary>An oscillator, whose tables are chosen by waveform and replaceable afterwards.</summary>
/// <param name="Waveform">Which of the four standard waveforms it starts on.</param>
internal sealed record OscillatorNodeSpec(uint Waveform) : NativeNodeSpec;

/// <summary>A convolver and the impulse response it was built with.</summary>
/// <param name="Channels">How many channels the response has.</param>
/// <param name="Frames">How many frames it has.</param>
/// <param name="SampleRate">The rate its samples are at.</param>
/// <param name="Samples">Its samples, in memory the buffer owns.</param>
/// <param name="Normalize">
/// Whether the response is scaled to a unit sum of squares, which is what makes a response swapped
/// at run time sound as loud as the one it replaced.
/// </param>
internal sealed record ConvolverNodeSpec(
    int Channels,
    int Frames,
    int SampleRate,
    IntPtr Samples,
    bool Normalize) : NativeNodeSpec;

/// <summary>An analyser, whose transform is allocated at construction.</summary>
/// <param name="Size">How many points the transform takes: a power of two from 32 to 32768.</param>
internal sealed record AnalyserNodeSpec(int Size) : NativeNodeSpec;

/// <summary>A stream source, whose ring is allocated at construction.</summary>
/// <param name="Channels">How many channels the caller will write, interleaved.</param>
/// <param name="SourceRate">The rate those frames are at.</param>
/// <param name="LoopFrames">How long one pass of the input is; zero when it does not loop.</param>
/// <param name="Looping">Whether the caller wraps the ring instead of ending the sound.</param>
internal sealed record StreamNodeSpec(int Channels, int SourceRate, long LoopFrames, bool Looping)
    : NativeNodeSpec;

/// <summary>A worklet: application code the graph calls, with the ports it was built with.</summary>
/// <param name="Inputs">How many input ports it reads.</param>
/// <param name="Outputs">How many output ports it writes.</param>
/// <remarks>
/// The one description that carries no payload, because what a worklet does arrives with the node: its
/// processor is the callback, and the parameters are the descriptors it declared.
/// </remarks>
internal sealed record WorkletNodeSpec(int Inputs, int Outputs) : NativeNodeSpec;

/// <summary>
/// A context's output, which every graph has from construction and no caller builds.
/// </summary>
/// <remarks>
/// It carries no meaningful kind because a native graph does not build one: the destination is the
/// slot every graph starts with, so describing it is a way to say "this node is already there" rather
/// than a way to add something. Without it a context could not be built natively at all, because
/// building the destination is the first thing its constructor does.
/// </remarks>
internal sealed record DestinationNodeSpec : NativeNodeSpec
{
    /// <summary>Describes the slot the graph already has, and adds nothing.</summary>
    [SetsRequiredMembers]
    public DestinationNodeSpec() => Kind = 0;
}
