namespace Kolvir.Feature.Audio;

/// <summary>
/// One sound the application can play: its format, its duration, its tags, and the ability to be
/// played - and, from this version, the resource it is rather than a load that lives forever.
/// </summary>
/// <remarks>
/// <para>
/// The audio counterpart of <see cref="ImageData"/>, and it keeps the same two rules. A clip is
/// immutable once it is loaded, so one clip can play on several voices at once without copying or
/// locking. And a clip belongs to the application that loaded it: the engine owns the voices, and the
/// thing to be careful with is the voice rather than the clip - disposing a <see cref="Voice"/> that
/// is still playing is what stops the sound.
/// </para>
/// <para>
/// <b>A clip is disposable, and it owns its samples.</b> An earlier version said a clip owns nothing
/// because the native memory belonged to its <see cref="AudioBuffer"/> and the clip was the only
/// handle on it - so that memory lived as long as the process, which is the right lifetime for a click
/// and the wrong one for a player that loads a sound per level. This is the version its own remarks
/// promised: <see cref="Dispose"/> releases the buffer, and disposing a clip while a voice is playing
/// it is a use-after-free rather than a stale sound. What does not change is the ownership rule - the
/// application owns the clip, the engine owns the voices - and what also does not change is that a
/// clip never closes the stream it was loaded from: `Load` reads a stream and keeps nothing.
/// </para>
/// <para>
/// <b>Everything is float32, non-interleaved planes.</b> The providers convert 8-, 16-, 24- and 32-bit
/// integer samples and 32-bit float samples to that one format as they load, so nothing between the
/// file and the mixer quantises - a 24-bit or float file keeps its resolution all the way into the
/// graph, and the platform halves receive float because the graph produces float.
/// </para>
/// <para>
/// <b><see cref="Duration"/> is nullable because not every source has a length</b>, and a number that
/// is wrong is worse than no number at all: a progress bar with no maximum is honest, and one with a
/// guessed maximum is not. A decoded clip - the only kind this version makes - is always exact, so
/// nothing here is ever null yet; a streamed clip whose header declares no length will be.
/// </para>
/// <para>
/// Playing is fire and forget - <see cref="Play"/> keeps no handle - while <see cref="Start"/>
/// returns the <see cref="Voice"/> that keeps the position, the volume, the seek and the finish
/// notification.
/// </para>
/// </remarks>
public sealed class AudioClip : IDisposable
{
    private readonly AudioEngine _engine;
    private bool _disposed;

    internal AudioClip(AudioEngine engine, AudioClipData data)
    {
        ArgumentNullException.ThrowIfNull(data);

        _engine = engine;
        Buffer = data.Buffer;
        Format = data.Format;
        Codec = data.Codec;
        Tags = data.Tags;
    }

    /// <summary>The rate the samples are at, and how many channels they have.</summary>
    /// <remarks>
    /// Known before a sample is read, which is what lets an application size a ring or refuse a 7.1
    /// file without touching the payload.
    /// </remarks>
    public AudioFormat Format { get; }

    /// <summary>The sample rate the clip was loaded at, in Hz.</summary>
    /// <remarks>A forward to <see cref="Format"/>, kept because taking it away would break every caller.</remarks>
    public int SampleRate => Format.SampleRate;

    /// <summary>How many channels the clip has: 1 for mono, 2 for stereo, more for a surround file.</summary>
    /// <remarks>A forward to <see cref="Format"/>, for the same reason as <see cref="SampleRate"/>.</remarks>
    public int Channels => Format.Channels;

    /// <summary>
    /// How long the clip lasts when played once, or null when the source did not say and cannot be
    /// asked.
    /// </summary>
    /// <remarks>
    /// Exact for a decoded clip, because the buffer's frame count is the duration: no scanning, no
    /// estimate, nothing left to guess. A caller that does not want to think about null writes
    /// <c>clip.Duration ?? TimeSpan.Zero</c>.
    /// </remarks>
    public TimeSpan? Duration =>
        SampleRate <= 0 ? null : TimeSpan.FromSeconds((double)Frames / SampleRate);

    /// <summary>
    /// Whether the clip can be seeked, which a decoder gives and a spent stream does not.
    /// </summary>
    /// <remarks>
    /// Not a UI affordance but a fact about the clip: a decoded clip is a random-access array, so
    /// seeking it is a source started at an offset. A UI disables its scrubber before the user drags
    /// it, which is the only way the refusal is not a surprise.
    /// </remarks>
    public bool CanSeek => true;

    /// <summary>
    /// Whether the clip is decoded on demand rather than held in memory, which this version never is.
    /// </summary>
    /// <remarks>
    /// It is the truth about the clip rather than about the call that made it, and it is what decides
    /// which kind of source the facade builds. Nothing in this version streams, so it is always false.
    /// </remarks>
    public bool IsStreamed => false;

    /// <summary>
    /// The format's name, such as <c>WAV</c>, which is what tells one decoder's output from another's.
    /// </summary>
    public string Codec { get; }

    /// <summary>What the file said about itself, never null and possibly empty.</summary>
    public AudioTags Tags { get; }

    /// <summary>The decoded audio: one float plane per channel, in native memory.</summary>
    internal AudioBuffer Buffer { get; }

    /// <summary>How many sample frames the clip holds, which is one sample per channel.</summary>
    internal int Frames => Buffer.Length;

    /// <summary>
    /// Plays the clip once and keeps no handle on it, which is what a UI sound usually wants.
    /// </summary>
    /// <param name="device">The device to play on, or null for <see cref="IAudioEngine.DefaultDevice"/>.</param>
    /// <param name="volume">The volume, between 0 and 1. Values outside that range are clamped.</param>
    /// <exception cref="ObjectDisposedException">The clip has been disposed.</exception>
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
    /// <exception cref="ObjectDisposedException">The clip has been disposed.</exception>
    /// <remarks>
    /// A clip of no length is a voice that finishes immediately rather than a free loop: a truncated
    /// or empty file is a mistake worth seeing in the timing.
    /// </remarks>
    public Voice Start(AudioDeviceInfo? device = null, bool loop = false, float volume = 1f)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        return _engine.Start(this, device, loop, volume);
    }

    /// <summary>Releases the clip's samples.</summary>
    /// <remarks>
    /// <para>
    /// The buffer's native memory is released, and disposing twice is a no-op rather than a second
    /// free. A voice still playing this clip is reading memory that is now gone, which is the same
    /// mistake as disposing an image under a control that is drawing it.
    /// </para>
    /// <para>
    /// The stream a clip was loaded from is not touched: <c>Load</c> reads a stream and retains
    /// nothing, so it is never the call that decides whether a stream is closed.
    /// </para>
    /// </remarks>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Buffer.Dispose();
    }

    /// <inheritdoc/>
    public override string ToString() =>
        $"{Duration?.TotalSeconds:0.###}s, {Channels} channel{(Channels == 1 ? string.Empty : "s")}, "
        + $"{SampleRate} Hz, {Codec}";
}
