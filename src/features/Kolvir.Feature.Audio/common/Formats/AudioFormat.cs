namespace Kolvir.Feature.Audio;

/// <summary>
/// A clip's sample layout: the rate its samples are at and how many channels it has.
/// </summary>
/// <remarks>
/// <para>
/// Known before a sample is read, which is what lets an application size a ring, pick a resampler or
/// refuse a 7.1 file without touching the payload. A WAV states it in its <c>fmt </c> chunk and a raw
/// capture is told it by the caller, so both providers can answer from the header alone.
/// </para>
/// <para>
/// It is a value rather than two properties on a clip for the reason the image side has one: a decoder
/// in a package of its own reports it, and a caller compares two of them.
/// </para>
/// </remarks>
/// <param name="SampleRate">The rate the samples are at, in Hz.</param>
/// <param name="Channels">How many channels the samples have: 1 for mono, 2 for stereo.</param>
public readonly record struct AudioFormat(int SampleRate, int Channels);
