namespace Kolvir.Feature.Audio;

/// <summary>
/// The RIFF WAVE decoder, as a provider in the list rather than a special case in front of it: the
/// uncompressed format this package ships, written in managed code so a beep costs nothing native.
/// </summary>
/// <remarks>
/// <para>
/// <b>WAV is not a fallback.</b> It is registered by the same <c>AddAudio()</c> that registers
/// everything else and goes through the identical claim-and-open path, so a caller cannot tell a
/// WAV from a format that arrives later as a package except by <see cref="AudioClip.Codec"/>. A
/// factory built without this provider reads no WAV, which is the honest reading of "the list is what
/// this factory knows".
/// </para>
/// <para>
/// <b>Everything it accepts becomes interleaved float in [-1, 1].</b> 8-, 16-, 24- and 32-bit
/// integers are scaled and 32-bit floats pass through unclamped, which is the format the graph
/// renders and the sinks hand to a device. A file it cannot read throws rather than playing as
/// silence, which is the difference between a mistake an application can see and one it cannot.
/// </para>
/// <para>
/// <b>It streams like every other format.</b> The header is read and validated at the open; the
/// <c>data</c> chunk's size gives the duration, and the samples are converted as they are read.
/// </para>
/// </remarks>
public sealed class WavAudioFormatProvider : AudioFormatProvider
{
    /// <summary>The provider an application registers, and the one <c>AddAudio()</c> registers.</summary>
    public static WavAudioFormatProvider Shared { get; } = new();

    /// <inheritdoc />
    public override string Name => "WAV";

    /// <inheritdoc />
    /// <remarks>
    /// Twelve bytes: <c>RIFF</c>, four bytes of length this provider does not need, then <c>WAVE</c>.
    /// A shorter stream cannot be a WAV, so a short header answers false rather than throwing.
    /// </remarks>
    protected override bool CanDecodeHeader(ReadOnlySpan<byte> header) =>
        header.Length >= 12 && Tag(header, 0, "RIFF") && Tag(header, 8, "WAVE");

    /// <inheritdoc />
    /// <remarks>
    /// A caller can declare WAV, which is what a file with a damaged or unusual RIFF header needs; the
    /// declaration is then the whole test, and <see cref="OpenAsync"/> is what finds out whether the
    /// bytes agree.
    /// </remarks>
    protected override bool AcceptsOptions(IAudioFormatOptions options) => options is WavOptions;

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="options"/> declares a different format.</exception>
    /// <exception cref="InvalidDataException">The stream is not a WAVE file, or a required chunk is missing.</exception>
    /// <exception cref="NotSupportedException">The file holds a format this provider cannot decode.</exception>
    public override ValueTask<IAudioStreamDecoder> OpenAsync(
        Stream stream,
        string? extensionHint,
        IAudioFormatOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);

        // Options of exactly the load's own type are the load's knobs and have already let the byte
        // test decide; anything else that is not this provider's is another format's declaration,
        // which must fail rather than be ignored.
        if (options is not null && options is not WavOptions && options.GetType() != typeof(AudioLoadOptions))
        {
            throw new ArgumentException(
                $"{Name} cannot apply {options.GetType().Name}: those options declare a different format.",
                nameof(options));
        }

        cancellationToken.ThrowIfCancellationRequested();

        return WavStreamDecoder.OpenAsync(stream, cancellationToken);
    }

    private static bool Tag(ReadOnlySpan<byte> data, int offset, string tag) =>
        data.Slice(offset, 4).SequenceEqual(System.Text.Encoding.ASCII.GetBytes(tag));
}
