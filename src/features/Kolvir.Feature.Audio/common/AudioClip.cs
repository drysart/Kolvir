namespace Kolvir.Feature.Audio;

/// <summary>
/// One decoded sound: a duration, a channel count and a sample rate, and the ability to be played.
/// </summary>
/// <remarks>
/// <para>
/// The audio counterpart of <see cref="ImageData"/>, and it keeps the same two rules. A clip is
/// immutable once it is loaded, so one clip can play on several voices at once without copying or
/// locking. And a clip belongs to the application that loaded it: nobody else releases it, and the
/// thing to be careful with is the voice rather than the clip - disposing a <see cref="Voice"/> that
/// is still playing is what stops the sound, and the clip it was playing outlives it.
/// </para>
/// <para>
/// <b>A clip owns nothing, which is the one way it differs from <see cref="ImageData"/>: it is not
/// disposable.</b> The native memory is the <see cref="AudioBuffer"/>'s, which the decoder allocates
/// and fills; a clip neither allocates it nor releases it, and the clip
/// <see cref="IAudioEngine.Load"/> returns is the only handle on its buffer, so that memory lives as
/// long as the process does - the right lifetime for a click or a jingle, and the reason there is no
/// call to make here and none to forget. A later version makes a clip disposable, for the streaming
/// case where it reads a stream rather than a buffer, because a stream is a resource the clip would
/// own. This type is not that one yet.
/// </para>
/// <para>
/// <b>Everything is float32, non-interleaved planes.</b> The WAV reader converts 8-, 16-, 24- and
/// 32-bit integer samples and 32-bit float samples to that one format as it loads, so nothing between
/// the file and the mixer quantises - a 24-bit or float WAV keeps its resolution all the way into the
/// graph, and the platform halves receive float because the graph produces float.
/// </para>
/// <para>
/// Playing is fire and forget - <see cref="Play"/> keeps no handle - while <see cref="Start"/>
/// returns the <see cref="Voice"/> that keeps the position, the volume and the finish notification.
/// </para>
/// </remarks>
public sealed class AudioClip
{
    private readonly AudioEngine _engine;

    internal AudioClip(AudioEngine engine, AudioBuffer buffer, int sampleRate, int channels)
    {
        _engine = engine;
        Buffer = buffer;
        SampleRate = sampleRate;
        Channels = channels;
    }

    /// <summary>How long the clip lasts when played once.</summary>
    public TimeSpan Duration =>
        SampleRate <= 0
            ? TimeSpan.Zero
            : TimeSpan.FromSeconds((double)Frames / SampleRate);

    /// <summary>The sample rate the clip was loaded at, in Hz.</summary>
    public int SampleRate { get; }

    /// <summary>How many channels the clip has: 1 for mono, 2 for stereo, more for a surround file.</summary>
    public int Channels { get; }

    /// <summary>The decoded audio: one float plane per channel, in native memory.</summary>
    internal AudioBuffer Buffer { get; }

    /// <summary>How many sample frames the clip holds, which is one sample per channel.</summary>
    internal int Frames => Buffer.Length;

    /// <summary>
    /// Plays the clip once and keeps no handle on it, which is what a UI sound usually wants.
    /// </summary>
    /// <param name="device">The device to play on, or null for <see cref="IAudioEngine.DefaultDevice"/>.</param>
    /// <param name="volume">The volume, between 0 and 1. Values outside that range are clamped.</param>
    /// <remarks>
    /// The voice the engine creates is not referenced again, so the clip plays to its end and is
    /// cleaned up. An application that wants to stop it, read its position or hear when it finished
    /// uses <see cref="Start"/>.
    /// </remarks>
    public void Play(AudioDeviceInfo? device = null, float volume = 1f) =>
        Start(device, loop: false, volume).Detach();

    /// <summary>
    /// Starts the clip and returns the voice playing it, which is also the first sound of that clip
    /// on that device - a clip may be started on several voices at once.
    /// </summary>
    /// <param name="device">The device to play on, or null for <see cref="IAudioEngine.DefaultDevice"/>.</param>
    /// <param name="loop">Whether to repeat the clip until the voice is stopped.</param>
    /// <param name="volume">The volume, between 0 and 1. Values outside that range are clamped.</param>
    /// <returns>
    /// The voice, which the caller disposes to release its nodes. Disposing a voice that is still
    /// playing stops it.
    /// </returns>
    /// <remarks>
    /// A clip of no length is a voice that finishes immediately rather than a free loop: a truncated
    /// or empty file is a mistake worth seeing in the timing.
    /// </remarks>
    public Voice Start(AudioDeviceInfo? device = null, bool loop = false, float volume = 1f) =>
        _engine.Start(this, device, loop, volume);

    /// <inheritdoc/>
    public override string ToString() =>
        $"{Duration.TotalSeconds:0.###}s, {Channels} channel{(Channels == 1 ? string.Empty : "s")}, {SampleRate} Hz";
}