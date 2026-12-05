namespace Kolvir.Feature.Audio;

/// <summary>
/// How channels are up- and down-mixed when a connection's channel count differs from the count
/// the destination asked for.
/// </summary>
public enum ChannelInterpretation
{
    /// <summary>
    /// Mix by the specification's table for mono, stereo, quad and 5.1: a mono signal becomes every
    /// channel, a stereo signal folded to mono is the average, and a centre channel is attenuated
    /// by 3 dB as it is spread. This is what a graph of audio wants.
    /// </summary>
    Speakers,

    /// <summary>
    /// Fill the available channels in order and zero or drop the rest, with no scaling. This is
    /// what a splitter or a merger chain wants, where channel <c>n</c> means channel <c>n</c>.
    /// </summary>
    Discrete,
}
