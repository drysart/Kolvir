namespace Kolvir.Feature.Audio;

/// <summary>
/// One decoded sound, as a format provider hands it to <see cref="AudioClipFactory"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>A provider returns the data, not the clip.</b> <see cref="AudioClip"/> needs an engine - its
/// <see cref="AudioClip.Play"/> resolves the default device through one - and a decoder in another
/// assembly has no business holding a device. So a provider produces the thing that does not know
/// about devices - the buffer, the format, the tags and the codec name - and the factory, in this
/// assembly, composes the clip and attaches the engine.
/// </para>
/// <para>
/// <b>The buffer belongs to whoever ends up with this.</b> The factory takes it over: it either builds
/// a clip around it or disposes it when the load fails, so a provider that returns data has given its
/// one buffer away and must not dispose it afterwards.
/// </para>
/// <para>
/// The duration is exact rather than estimated, because it is the buffer's frame count over its rate
/// - there is nothing left to guess once the samples are decoded.
/// </para>
/// </remarks>
public sealed class AudioClipData
{
    /// <summary>Wraps a decoded buffer as the data a clip is built from.</summary>
    /// <param name="buffer">The decoded samples, which this takes ownership of.</param>
    /// <param name="tags">What the file said about itself, or null for <see cref="AudioTags.Empty"/>.</param>
    /// <param name="codec">
    /// The format's name, which is what lets a caller tell a WAV from an MP3 without asking which
    /// provider ran. Null becomes <see cref="string.Empty"/> rather than failing a decode over a
    /// diagnostic.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="buffer"/> is null.</exception>
    public AudioClipData(AudioBuffer buffer, AudioTags? tags = null, string? codec = null)
    {
        ArgumentNullException.ThrowIfNull(buffer);

        Buffer = buffer;
        Format = new AudioFormat(buffer.SampleRate, buffer.NumberOfChannels);
        Tags = tags ?? AudioTags.Empty;
        Codec = codec ?? string.Empty;
    }

    /// <summary>The decoded audio: one float plane per channel, in native memory.</summary>
    public AudioBuffer Buffer { get; }

    /// <summary>The buffer's rate and channel count.</summary>
    public AudioFormat Format { get; }

    /// <summary>How long the sound lasts, exactly: its frame count over its rate.</summary>
    public TimeSpan Duration => Buffer.Duration;

    /// <summary>What the file said about itself, never null.</summary>
    public AudioTags Tags { get; }

    /// <summary>The format's name, never null.</summary>
    public string Codec { get; }
}
