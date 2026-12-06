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
/// guessed maximum is not. A decoded clip is always exact, because its frame count is its length; a
/// streamed clip is exactly what its header claimed, or null when the header claimed nothing.
/// </para>
/// <para>
/// <b>A clip is either decoded or streamed, and the difference is a fact rather than a setting.</b>
/// <c>Load</c> decodes into memory and the clip owns an <see cref="AudioBuffer"/>; <c>OpenAsync</c>
/// keeps the decoder and lets a feeder thread decode as the sound plays.
/// <see cref="IsStreamed"/> says which happened, <see cref="CanSeek"/> says whether going back is
/// possible, and the ownership rule is the same either way: the clip owns what the load gave it,
/// which for a streamed clip is the decoder and - unless the caller said otherwise - the stream.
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
private readonly IAudioStreamDecoder? _decoder;
private readonly Stream? _stream;
private readonly bool _ownsStream;

private StreamSourceNode? _activeStream;
private bool _streamSpent;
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

internal AudioClip(AudioEngine engine, IAudioStreamDecoder decoder, Stream stream, bool ownsStream)
{
    ArgumentNullException.ThrowIfNull(decoder);
    ArgumentNullException.ThrowIfNull(stream);

    _engine = engine;
    _decoder = decoder;
    _stream = stream;
    _ownsStream = ownsStream;
    Format = decoder.Format;
    Codec = decoder.Codec;
    Tags = decoder.Tags;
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
    /// estimate, nothing left to guess. A streamed clip reports what its header declared, which is
    /// exact when the header is honest and absent when there is no header field for it - a live
    /// stream has no length at all. A caller that does not want to think about null writes
    /// <c>clip.Duration ?? TimeSpan.Zero</c>.
    /// </remarks>
    public TimeSpan? Duration =>
        _decoder is not null
            ? _decoder.Duration
            : SampleRate <= 0 ? null : TimeSpan.FromSeconds((double)Frames / SampleRate);

    /// <summary>
    /// Whether the clip can be seeked: always for a decoded one, and for a streamed one when its
    /// decoder can go back to a position.
    /// </summary>
    /// <remarks>
    /// Not a UI affordance but a fact about the clip: a decoded clip is a random-access array, so
    /// seeking it is a source started at an offset; a streamed clip can seek only if the stream
    /// underneath it can. A UI disables its scrubber before the user drags it, which is the only way
    /// the refusal is not a surprise.
    /// </remarks>
    public bool CanSeek => _decoder?.CanSeek ?? true;

    /// <summary>
    /// Whether the clip is decoded on demand rather than held in memory.
    /// </summary>
    /// <remarks>
    /// It is the truth about the clip rather than about the call that made it, and it is what decides
    /// which kind of source the facade builds. It is true only when <c>OpenAsync</c> found a provider
    /// that could stream: a format that cannot stream is decoded whole by the same call, and reports
    /// false.
    /// </remarks>
    public bool IsStreamed => _decoder is not null;

    /// <summary>
    /// The format's name, such as <c>WAV</c>, which is what tells one decoder's output from another's.
    /// </summary>
    public string Codec { get; }

    /// <summary>What the file said about itself, never null and possibly empty.</summary>
    public AudioTags Tags { get; }

    /// <summary>The decoded audio: one float plane per channel, in native memory, or null when streamed.</summary>
    internal AudioBuffer? Buffer { get; }

    /// <summary>How many sample frames the clip holds, which is one sample per channel.</summary>
    /// <remarks>Zero for a streamed clip, which holds none: its length is its decoder's.</remarks>
    internal int Frames => Buffer?.Length ?? 0;

    /// <summary>The decoder a streamed clip plays through, which the clip owns.</summary>
    internal IAudioStreamDecoder? Decoder => _decoder;

    /// <summary>The streamed voice playing this clip, or null when none is.</summary>
    /// <remarks>
    /// A decoder has one position, so a streamed clip has one voice at a time. It is the clip that
    /// remembers which, because it is the clip that would be read twice.
    /// </remarks>
    internal StreamSourceNode? ActiveStream => _activeStream;

    /// <summary>
    /// Takes the clip for a streamed voice, or refuses because one is already playing it.
    /// </summary>
    /// <param name="node">The source the new voice will use.</param>
    /// <exception cref="InvalidOperationException">
    /// A streamed voice is still live, or the stream is spent and cannot be rewound.
    /// </exception>
    internal void BeginStream(StreamSourceNode node)
    {
        if (_activeStream is not null)
        {
            throw new InvalidOperationException(
                "This clip is already streaming on a voice. A decoder has one position, so a streamed "
                + "clip plays on one voice at a time: stop the voice, or wait for it to finish.");
        }

        if (_streamSpent)
        {
            if (!CanSeek)
            {
                throw new InvalidOperationException(
                    "This stream is spent: it cannot seek, so it cannot start again. Open it again for "
                    + "another pass.");
            }

            // The decoder is the clip's and its feeder has ended, so rewinding it here is the one
            // place it is touched off the feeder's thread.
            _decoder!.Seek(TimeSpan.Zero);
            _streamSpent = false;
        }

        _activeStream = node;
    }

    /// <summary>Releases a streamed voice's hold on the clip, once its source has ended or stopped.</summary>
    /// <param name="node">The source that is no longer playing.</param>
    /// <remarks>
    /// The stream is spent afterwards either way: a finish reached the end of the input, and a stop
    /// left the decoder somewhere in the middle. A new voice is therefore allowed only if the decoder
    /// can be rewound, which <see cref="BeginStream"/> does before it refuses.
    /// </remarks>
    internal void EndStream(StreamSourceNode node)
    {
        if (ReferenceEquals(_activeStream, node))
        {
            _activeStream = null;
        }

        _streamSpent = true;
    }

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

    /// <summary>Releases what the clip holds: its samples, or its decoder and the stream it owns.</summary>
    /// <remarks>
    /// <para>
    /// <b>It does not block, and that is why it closes the stream.</b> A streamed clip's feeder waits
    /// inside a read; .NET cannot interrupt a synchronous read, so a dispose that waited for the
    /// feeder would wait for the network. It closes the source instead, which is the one operation
    /// that aborts a blocked read, and the feeder ends on the resulting exception. With
    /// <c>LeaveOpen</c> the caller holds the only lever, and closing its own stream is what aborts the
    /// read.
    /// </para>
    /// <para>
    /// The buffer's native memory is released, and disposing twice is a no-op rather than a second
    /// free. A voice still playing this clip is reading memory that is now gone, which is the same
    /// mistake as disposing an image under a control that is drawing it.
    /// </para>
    /// <para>
    /// The stream a decoded clip was loaded from is not touched: <c>Load</c> reads a stream and
    /// retains nothing, so it is never the call that decides whether a stream is closed. A streamed
    /// clip is the other way round, because it kept the stream.
    /// </para>
    /// </remarks>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // Stopping the feeder first, then the decoder, then the stream: the node's stop does not
        // join, so nothing here can wait for the read that closing the stream is about to break.
        _activeStream?.Dispose();
        _activeStream = null;

        Buffer?.Dispose();
        _decoder?.Dispose();

        if (_ownsStream)
        {
            _stream?.Dispose();
        }
    }

    /// <inheritdoc/>
    public override string ToString() =>
        $"{Duration?.TotalSeconds:0.###}s, {Channels} channel{(Channels == 1 ? string.Empty : "s")}, "
        + $"{SampleRate} Hz, {Codec}";
}
