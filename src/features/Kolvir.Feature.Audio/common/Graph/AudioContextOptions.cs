namespace Kolvir.Feature.Audio;

/// <summary>
/// What a context is created with: the rate it renders at and how many channels its output has.
/// </summary>
/// <remarks>
/// The defaults are the ones a desktop device almost always offers, so a context constructed with
/// no options is a working one. A context's rate is fixed for its lifetime, because it is the rate
/// every node in the graph computes at and the rate <see cref="AudioContext.CurrentTime"/> is
/// counted in.
/// </remarks>
public sealed class AudioContextOptions
{
    /// <summary>The rate to render at, in Hz.</summary>
    public int SampleRate { get; init; } = 44_100;

    /// <summary>How many channels the context's output has: 2 for stereo.</summary>
    public int ChannelCount { get; init; } = 2;
}
