namespace Kolvir.Feature.Audio;

/// <summary>
/// The raw PCM decoder: samples with no container at all, playable only because the caller said what
/// they are.
/// </summary>
/// <remarks>
/// <para>
/// <b>The format that proves the composition.</b> It answers false to the byte test by necessity - a
/// bare capture is numbers in a stream, and claiming every file nothing else recognised would decode
/// an unregistered format as noise - and true to a declaration, which is the only thing that can
/// select it. It is the case options exist for, and having it in the list beside WAV is what makes the
/// seam's shape testable with two members rather than one.
/// </para>
/// <para>
/// It is also the format a voice memo, a game's sound bank or a telephony capture arrives as: no
/// header, a rate and a channel count the file does not state, and sometimes a few bytes of the
/// recording application's own header in front of the samples.
/// </para>
/// </remarks>
public sealed class RawPcmFormatProvider : AudioFormatProvider
{
    /// <summary>The provider an application registers, and the one <c>AddAudio()</c> registers.</summary>
    public static RawPcmFormatProvider Shared { get; } = new();

    /// <inheritdoc />
    public override string Name => "Raw PCM";

    /// <inheritdoc />
    /// <remarks>
    /// Always false, and that is the point: there is nothing in a raw capture that says what it is, so
    /// a caller who does not declare it must be told that nobody recognised the bytes rather than be
    /// handed noise.
    /// </remarks>
    protected override bool CanDecodeHeader(ReadOnlySpan<byte> header) => false;

    /// <inheritdoc />
    protected override bool AcceptsOptions(IAudioFormatOptions options) => options is RawPcmOptions;

    /// <inheritdoc />
    /// <exception cref="ArgumentException">
    /// The caller declared nothing, or declared a layout this format cannot be.
    /// </exception>
    /// <exception cref="InvalidDataException">The stream held no complete frame after the skipped bytes.</exception>
    public override ValueTask<IAudioStreamDecoder> OpenAsync(
        Stream stream,
        string? extensionHint,
        IAudioFormatOptions? options,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return RawPcmStreamDecoder.OpenAsync(stream, options, cancellationToken);
    }
}
