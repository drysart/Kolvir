namespace Kolvir.Feature.Audio;

/// <summary>
/// Declares that the stream is raw PCM: samples with no header, in the layout named here.
/// </summary>
/// <remarks>
/// <para>
/// <b>The format that proves the seam.</b> A bare capture is just numbers in a stream - there is
/// nothing in the bytes to recognise - so it is loadable only when the caller says the rate, the
/// channel count and the sample encoding. That makes it the one case the options parameter exists
/// for, and the reason a provider's option test is asked instead of its byte test rather than as well
/// as it.
/// </para>
/// <para>
/// It is the format a voice memo, a game's sound bank or a telephony capture arrives as.
/// </para>
/// </remarks>
public sealed class RawPcmOptions : AudioLoadOptions
{
    /// <summary>The rate the samples are at, in Hz.</summary>
    public required int SampleRate { get; init; }

    /// <summary>How many channels the samples are interleaved across.</summary>
    public required int Channels { get; init; }

    /// <summary>How each sample is stored.</summary>
    public required RawPcmEncoding Encoding { get; init; }

    /// <summary>
    /// How many bytes to step over before the samples begin. Zero when the stream starts with audio.
    /// </summary>
    /// <remarks>
    /// A capture format with a header of its own - a recording application's own preamble, a
    /// telephony wrapper - puts bytes in front of the samples that this provider has no reason to
    /// understand and every reason to step over.
    /// </remarks>
    public long SkipBytes { get; init; }
}
