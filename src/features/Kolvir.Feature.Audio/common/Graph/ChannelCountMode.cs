namespace Kolvir.Feature.Audio;

/// <summary>
/// How a node decides how many channels its input has.
/// </summary>
public enum ChannelCountMode
{
    /// <summary>
    /// The maximum channel count over everything connected to the input, and one when nothing is.
    /// </summary>
    Max,

    /// <summary>
    /// That same maximum, but never more than <see cref="IAudioNode.ChannelCount"/>.
    /// </summary>
    ClampedMax,

    /// <summary>
    /// Exactly <see cref="IAudioNode.ChannelCount"/>, whatever is connected. Everything else is up-
    /// or down-mixed to it.
    /// </summary>
    Explicit,
}
