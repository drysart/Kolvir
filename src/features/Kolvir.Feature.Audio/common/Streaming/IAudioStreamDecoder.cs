namespace Kolvir.Feature.Audio;

/// <summary>
/// Decodes a stream on demand, one block at a time, so a clip can be played without being held.
/// </summary>
/// <remarks>
/// <para>
/// The contract a streaming source node drives, and the only thing it knows: a decoder has a format,
/// a position and a read that returns interleaved frames. Deinterleaving is the node's job, once per
/// quantum, which is the same division the sinks use.
/// </para>
/// <para>
/// <b>It has one position, and one thread.</b> A decoder is not re-entrant: the feeder is the only
/// thread that calls <see cref="Read"/> or <see cref="Seek"/>, and a clip therefore has one streamed
/// voice at a time. Two voices over one decoder would interleave two reads.
/// </para>
/// <para>
/// <b><see cref="Duration"/> is the header's claim, or null.</b> A stream whose length is not in its
/// header has no length until its last frame arrives, and a guessed number is worse than none: that
/// is the whole reason the property is nullable.
/// </para>
/// </remarks>
public interface IAudioStreamDecoder : IDisposable
{
    /// <summary>The rate the decoded samples are at, and how many channels they have.</summary>
    AudioFormat Format { get; }

    /// <summary>How long the stream claims to be, or null when it does not say.</summary>
    TimeSpan? Duration { get; }

    /// <summary>What the file said about itself, never null.</summary>
    AudioTags Tags { get; }

    /// <summary>The format's name, never null.</summary>
    string Codec { get; }

    /// <summary>Whether this decoder can go back to a position, which is a fact about its input.</summary>
    /// <remarks>
    /// A decoder reading a forward-only stream can only go forwards: it has one position and no way
    /// back. <see cref="Seek"/> on such a decoder throws rather than lying, and
    /// <see cref="AudioClip.CanSeek"/> is what a UI asks first.
    /// </remarks>
    bool CanSeek { get; }

    /// <summary>Reads the next frames, interleaved, into <paramref name="destination"/>.</summary>
    /// <param name="destination">
    /// The buffer to fill. It holds whole frames, so the number of frames read is
    /// <c>written / Format.Channels</c>.
    /// </param>
    /// <returns>
    /// How many floats were written, which is zero at the end of the input. A decoder may return
    /// fewer than the buffer holds.
    /// </returns>
    int Read(Span<float> destination);

    /// <summary>Moves the decoder's position, for a stream that can go back.</summary>
    /// <param name="position">Where to move to, clamped by the decoder to what its input allows.</param>
    /// <exception cref="NotSupportedException"><see cref="CanSeek"/> is false.</exception>
    void Seek(TimeSpan position);
}
