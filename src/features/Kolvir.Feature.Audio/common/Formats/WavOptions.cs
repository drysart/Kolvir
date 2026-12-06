namespace Kolvir.Feature.Audio;

/// <summary>
/// Declares that the stream is a RIFF WAVE file.
/// </summary>
/// <remarks>
/// <para>
/// It carries no settings today, and it exists for one reason: a caller can <b>declare</b> WAV, which
/// is what a file with a damaged or unusual RIFF header needs. Supplying these options claims the
/// bytes for <see cref="WavAudioFormatProvider"/> without asking the header, exactly as
/// <see cref="RawPcmOptions"/> claims a capture that has none.
/// </para>
/// <para>
/// It is also where a WAV setting arrives when one does, rather than a constructor change later.
/// </para>
/// </remarks>
public sealed class WavOptions : AudioLoadOptions
{
}
