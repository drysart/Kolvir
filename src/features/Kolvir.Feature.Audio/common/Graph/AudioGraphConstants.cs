namespace Kolvir.Feature.Audio;

/// <summary>
/// The fixed numbers the processing graph is built on.
/// </summary>
internal static class AudioGraphConstants
{
    /// <summary>
    /// Frames in one render quantum: the Web Audio specification's 128, and the same on every
    /// machine for ever.
    /// </summary>
    /// <remarks>
    /// The quantum is fixed rather than equal to the device's block because a node's behaviour must
    /// not depend on the device's buffer size: a filter's coefficient update, a delay line's
    /// feedback tap and a user processor's contract are all expressed in quanta.
    /// </remarks>
    public const int FramesPerQuantum = 128;

    /// <summary>
    /// Quanta in one sink block: the default block is two, which is 256 frames or 5.8 ms at 44.1
    /// kHz.
    /// </summary>
    public const int QuantaPerBlock = 2;

    /// <summary>
    /// The widest one port of one node can be.
    /// </summary>
    /// <remarks>
    /// A port's channel count is fixed at construction for the planes it owns, so it is capped
    /// rather than grown: a node that asks for more is refused at the property that asked. Sixteen
    /// is well past the six channels of a 5.1 file and past anything a desktop application's graph
    /// will ask for.
    /// </remarks>
    public const int MaxChannelsPerPort = 16;
}
