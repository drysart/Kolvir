namespace Kolvir.Feature.Audio;

/// <summary>
/// One sound the application can play: its format, its duration, its tags, its decoder, and the
/// ability to be played.
/// </summary>
/// <remarks>
/// <para>
/// The audio counterpart of <see cref="ImageData"/>, and it keeps the same ownership rule. A clip
/// belongs to the application that opened it: the engine owns the voices, and the thing to be careful
/// with is the voice rather than the clip - disposing a <see cref="Voice"/> that is still playing is
/// what stops the sound.
/// </para>
/// <para>
/// <b>Every clip streams, and the clip owns its decoder.</b> Opening reads and validates a header and
/// keeps the decoder, which reads the rest of the stream as the sound plays. <see cref="Dispose"/>
/// releases the decoder and - unless the caller said otherwise - the stream, so disposing a clip while
/// a voice is playing it stops the sound and ends the read.
/// </para>
/// <para>
/// <b>It never holds the whole sound.</b> There is no decoded buffer and no size limit: a clip is a
/// decoder and a stream, which is why a track of any length can be played and why a non-seekable
/// source can be read exactly once.
/// </para>
/// <para>
/// <b><see cref="Duration"/> is nullable because not every source has a length</b>, and a number that
/// is wrong is worse than no number at all: a progress bar with no maximum is honest, and one with a
/// guessed maximum is not. A clip reports what its container declared, or null when it declared
/// nothing.
/// </para>
/// <para>
/// <b>A decoder has one position, so a clip plays on one voice at a time.</b> Starting a second voice
/// while one is live throws rather than interleaving two reads, and a stream that cannot seek is spent
/// after one pass. <see cref="CanSeek"/> is the fact a UI asks before it enables a scrubber.
/// </para>
/// <para>
/// Playing is fire and forget - <see cref="Play"/> keeps no handle - while <see cref="Start"/> returns
/// the <see cref="Voice"/> that keeps the position, the volume, the seek and the finish notification.
/// </para>
/// </remarks>
public sealed class AudioClip : IDisposable
{
    private readonly AudioEngine _engine;
    private readonly IAudioStreamDecoder _decoder;
    private readonly Stream _stream;
    private readonly bool _ownsStream;

    private StreamSourceNode? _activeStream;
    private bool _streamSpent;
    private bool _disposed;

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

    /// <summary>The sample rate the clip was opened at, in Hz.</summary>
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
    /// The container's declaration: exact when the header is honest and absent when there is no field
    /// for it. An uncompressed file's data-chunk size is its frame count, a seekable headerless
    /// capture's length is its frame count, and a live stream has no length at all. A caller that does
    /// not want to think about null writes <c>clip.Duration ?? TimeSpan.Zero</c>.
    /// </remarks>
    public TimeSpan? Duration => _decoder.Duration;

    /// <summary>
    /// Whether the clip can be seeked, which is a fact about its stream.
    /// </summary>
    /// <remarks>
    /// Not a UI affordance but a fact about the clip: seeking moves the decoder, which needs a stream
    /// that can be read from a position. A UI disables its scrubber before the user drags it, which is
    /// the only way the refusal is not a surprise.
    /// </remarks>
    public bool CanSeek => _decoder.CanSeek;

    /// <summary>
    /// The format's name, such as <c>WAV</c>, which is what tells one decoder's output from another's.
    /// </summary>
    public string Codec { get; }

    /// <summary>What the file said about itself, never null and possibly empty.</summary>
    public AudioTags Tags { get; }

    /// <summary>The decoder the clip plays through, which the clip owns.</summary>
    internal IAudioStreamDecoder Decoder => _decoder;

    /// <summary>The streamed voice playing this clip, or null when none is.</summary>
    /// <remarks>
    /// A decoder has one position, so a clip has one voice at a time. It is the clip that remembers
    /// which, because it is the clip that would be read twice.
    /// </remarks>
    internal StreamSourceNode? ActiveStream => _activeStream;

    /// <summary>
    /// Takes the clip for a streamed voice, or refuses because one is already playing it.
    /// </summary>
    /// <param name="node">The source the new voice will use.</param>
    /// <exception cref="InvalidOperationException">
    /// A voice is still live, or the stream is spent and cannot be rewound.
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
            _decoder.Seek(TimeSpan.Zero);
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
    /// Starts the clip and returns the voice playing it.
    /// </summary>
    /// <param name="device">The device to play on, or null for <see cref="IAudioEngine.DefaultDevice"/>.</param>
    /// <param name="loop">
    /// Whether to repeat the clip until the voice is stopped. A loop seeks back to the start, so it
    /// needs a clip whose stream can seek.
    /// </param>
    /// <param name="volume">The volume, between 0 and 1. Values outside that range are clamped.</param>
    /// <returns>
    /// The voice, which the caller disposes to release its nodes. Disposing a voice that is still
    /// playing stops it.
    /// </returns>
    /// <exception cref="ObjectDisposedException">The clip has been disposed.</exception>
    /// <exception cref="NotSupportedException">
    /// <paramref name="loop"/> is true and <see cref="CanSeek"/> is false.
    /// </exception>
    /// <exception cref="InvalidOperationException">A voice is already streaming this clip.</exception>
    /// <remarks>
    /// A clip of no length is a voice that finishes immediately rather than a free loop: a truncated
    /// or empty file is a mistake worth seeing in the timing.
    /// </remarks>
    public Voice Start(AudioDeviceInfo? device = null, bool loop = false, float volume = 1f)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        return _engine.Start(this, device, loop, volume);
    }

    /// <summary>Releases what the clip holds: its decoder and, unless <c>LeaveOpen</c>, its stream.</summary>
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
    /// Disposing twice is a no-op rather than a second free.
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

        _decoder.Dispose();

        if (_ownsStream)
        {
            _stream.Dispose();
        }
    }

    /// <inheritdoc/>
    public override string ToString() =>
        $"{Duration?.TotalSeconds:0.###}s, {Channels} channel{(Channels == 1 ? string.Empty : "s")}, "
        + $"{SampleRate} Hz, {Codec}";
}
