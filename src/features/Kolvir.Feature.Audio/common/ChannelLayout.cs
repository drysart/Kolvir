namespace Kolvir.Feature.Audio;

/// <summary>
/// The channels an output device mixes to, and the mask that says what those channels are.
/// </summary>
/// <remarks>
/// <para>
/// <b>A channel count alone does not say where a sample goes.</b> Two interleaved samples are the
/// front-left and front-right pair on a stereo device and something else entirely on a 5.1 one, and a
/// sink that never states which is which leaves its platform's mixer to guess. This is the pair
/// Windows states for an endpoint in its mix format, in a shape a sink can use with no COM type in it -
/// so a device that mixes to six channels can open a six-channel mastering stream that matches itself.
/// </para>
/// <para>
/// <b>It describes the device, not the graph.</b> The graph is stereo end to end: a clip's two planes
/// are mixed and interleaved by the destination, and the platform turns those two interleaved samples
/// into the device's layout. <see cref="Mask"/> is therefore what the device's own channels are, and
/// <see cref="SourceMask"/> is what the graph's channels are - the two are deliberately not the same
/// number, and the second does not follow from the first.
/// </para>
/// </remarks>
/// <param name="Channels">How many channels the device mixes to, or zero when it would not say.</param>
/// <param name="Mask">The device's channel mask, or zero when it would not say.</param>
internal readonly record struct ChannelLayout(int Channels, uint Mask)
{
    /// <summary>The mask for a stream of one channel: <c>SPEAKER_FRONT_CENTER</c>.</summary>
    public const uint FrontCenter = 0x4;

    /// <summary><c>SPEAKER_FRONT_LEFT | SPEAKER_FRONT_RIGHT</c>, which is what a stereo pair is.</summary>
    public const uint FrontLeftRight = 0x3;

    /// <summary>
    /// Two channels, front left and front right: what a stereo device is, and what a device that said
    /// nothing is assumed to be.
    /// </summary>
    public static ChannelLayout Stereo => new(2, FrontLeftRight);

    /// <summary>Whether the platform said anything about this device's format.</summary>
    public bool IsDescribed => Channels > 0;

    /// <summary>
    /// How many channels the device's own stream should have: the device's count when it is known, and
    /// the graph's own width when it is not.
    /// </summary>
    /// <param name="fallback">The count to use when the device described nothing.</param>
    /// <remarks>
    /// A device can mix to more channels than the graph has, and that is the normal case here: the
    /// graph is stereo and a 5.1 endpoint mixes to six. Asking for the device's own count is what
    /// makes the mixer's mapping explicit rather than something it has to infer from two samples.
    /// </remarks>
    public int MasteringChannels(int fallback)
    {
        int channels = IsDescribed ? Channels : fallback;

        return Math.Max(1, channels);
    }

    /// <summary>
    /// The mask that says what a stream of <paramref name="channels"/> channels coming out of the graph
    /// means: one channel is the centre, and everything wider starts with the left and right pair.
    /// </summary>
    /// <param name="channels">How many interleaved channels the graph's block has.</param>
    public static uint SourceMask(int channels) => channels == 1 ? FrontCenter : FrontLeftRight;
}
