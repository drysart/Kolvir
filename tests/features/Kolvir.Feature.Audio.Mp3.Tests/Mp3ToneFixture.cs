using System.Buffers.Binary;

namespace Kolvir.Feature.Audio.Mp3.Tests;

/// <summary>
/// The one fixture in this repository that is a committed binary: a real 440 Hz tone, so the decoder's
/// entropy path is exercised by something a silent frame cannot reach.
/// </summary>
/// <remarks>
/// <para>
/// <b>How it was made.</b> Windows ships an MP3 encoder - Media Foundation's, reached through
/// <c>Windows.Media.Transcoding.MediaTranscoder</c> and <c>MediaEncodingProfile.CreateMp3</c>. A small
/// throwaway program in <c>%TEMP%</c> wrote a one-second 44.1 kHz mono 16-bit WAV holding
/// <c>0.366 * sin(2*pi*440*t)</c>, set the profile to 44.1 kHz mono 128 kbit/s, and transcoded it
/// once. The result is 17,111 bytes and is committed here, so no build ever runs an encoder and no
/// build machine needs one - which matters, because there is no <c>ffmpeg</c>, <c>lame</c> or
/// <c>sox</c> here and no accepted way to fetch one.
/// </para>
/// <para>
/// <b>Why a tone rather than silence.</b> Silence decodes correctly under almost any implementation: a
/// frame of zeros has nothing for a Huffman table, a scalefactor or the side information to get wrong.
/// A single spectral line has to be dequantised, un-Huffmaned and requantised correctly to come back
/// at the right frequency and amplitude, so this fixture is what makes the 440 Hz-bin test in
/// <see cref="Mp3ToneFixtureTests"/> mean something.
/// </para>
/// <para>
/// <b>What it still cannot say.</b> A pure tone at one level exercises one long block, one scalefactor
/// band shape and no stereo coupling at all. It is one real file, not a conformance suite, and the
/// report says so.
/// </para>
/// </remarks>
internal static class Mp3ToneFixture
{
    /// <summary>The file's name inside the test output directory.</summary>
    private const string FileName = "tone440.mp3";

    /// <summary>How many decoded samples the file holds, which is 1.045 s at 44.1 kHz.</summary>
    public const int Samples = 46_080;

    /// <summary>The tone's frequency.</summary>
    public const double ToneHz = 440;

    /// <summary>The difference between this and its neighbours is what shows the energy is at 440.</summary>
    public const double NeighbourHz = 500;

    /// <summary>
    /// Sixteen decoded samples from frame 8192, stored as the characterisation anchor: the decode is
    /// asserted against these rather than against silence, so a change in the decoder's arithmetic
    /// shows up as a number rather than as nothing.
    /// </summary>
    public static ReadOnlySpan<float> StoredSamples =>
    [
        -0.36542207f, -0.36448574f, -0.36211932f, -0.3583356f,
        -0.35313806f, -0.34654596f, -0.33860195f, -0.32934082f,
        -0.31878585f, -0.30696824f, -0.29395193f, -0.27979568f,
        -0.2645433f, -0.24823022f, -0.23095585f, -0.2128048f,
    ];

    /// <summary>Where the stored samples start.</summary>
    public const int StoredOffset = 8192;

    /// <summary>The fixture's bytes, read from the test output directory.</summary>
    public static byte[] Bytes() =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", FileName));

    /// <summary>
    /// The magnitude of one frequency in a signal, by a Goertzel-style correlation over a window.
    /// </summary>
    /// <param name="samples">The decoded samples.</param>
    /// <param name="channels">How they interleave.</param>
    /// <param name="rate">Their rate.</param>
    /// <param name="frames">How many frames to measure.</param>
    /// <param name="frequency">The frequency to measure.</param>
    public static double Magnitude(
        ReadOnlySpan<float> samples,
        int channels,
        int rate,
        int frames,
        double frequency)
    {
        double real = 0;
        double imaginary = 0;

        for (int at = 0; at < frames; at++)
        {
            double value = samples[at * channels];
            double angle = 2 * Math.PI * frequency * at / rate;

            real += value * Math.Cos(angle);
            imaginary -= value * Math.Sin(angle);
        }

        return Math.Sqrt(real * real + imaginary * imaginary) / frames;
    }
}
