using System.Buffers.Binary;
using System.Text;

namespace Kolvir.Demo;

/// <summary>
/// The sounds the audio page plays: WAV files built in memory, and one committed MPEG file.
/// </summary>
/// <remarks>
/// <para>
/// The short sounds are generated: a tone, a sweep and a click are three lines of arithmetic, and a
/// generated sound also proves the WAV reader against a file whose every byte is known rather than
/// against whatever a sound editor wrote.
/// </para>
/// <para>
/// <b>They are all 44.1 kHz, stereo and 16-bit</b>, which is what an application shipping a real sound
/// effect would use and what the decoder normalises everything to - and that is exactly why the MP3
/// cannot be built here. A Layer III frame is a Huffman-coded granule rather than a waveform, so
/// generating one is writing an encoder; <see cref="Mp3"/> is a real file, committed as an asset and
/// read out of the assembly.
/// </para>
/// </remarks>
internal static class DemoAudio
{
    private const int Rate = 44100;
    private const int Channels = 2;

    /// <summary>A steady sine at <paramref name="frequency"/>, with a short fade at each end.</summary>
    /// <remarks>
    /// The fades matter: a sine that starts and stops at full amplitude clicks, and a click is the one
    /// thing that makes a "smooth" sound effect sound broken.
    /// </remarks>
    public static byte[] Tone(double frequency = 440, double seconds = 1.2, float amplitude = 0.25f)
    {
        int frames = (int)(Rate * seconds);
        var samples = new double[frames];

        for (int i = 0; i < frames; i++)
        {
            samples[i] = Math.Sin(2 * Math.PI * frequency * ((double)i / Rate)) * amplitude;
        }

        Fade(samples);
        return Encode(samples);
    }

    /// <summary>
    /// A glide from one frequency to another, which is what makes a latency problem audible: a steady
    /// tone sounds the same when a frame is dropped, while a sweep does not.
    /// </summary>
    public static byte[] Sweep(double from = 220, double to = 1760, double seconds = 1.5, float amplitude = 0.22f)
    {
        int frames = (int)(Rate * seconds);
        var samples = new double[frames];

        // Phase is accumulated rather than recomputed from the instantaneous frequency, because a
        // frequency that changes per sample would otherwise discontinuously reset the waveform.
        double phase = 0;

        for (int i = 0; i < frames; i++)
        {
            double t = (double)i / frames;
            double frequency = from * Math.Pow(to / from, t);

            phase += 2 * Math.PI * frequency / Rate;
            samples[i] = Math.Sin(phase) * amplitude * (1 - (t * 0.35));
        }

        Fade(samples);
        return Encode(samples);
    }

    /// <summary>
    /// A short percussive click: a burst of a high tone under a fast decay.
    /// </summary>
    /// <remarks>
    /// What an application actually plays most often is a click, and it is the sound most likely to
    /// expose a late start, because it is over before a slow path has finished opening a stream.
    /// </remarks>
    public static byte[] Click(double frequency = 1320, double seconds = 0.09, float amplitude = 0.3f)
    {
        int frames = (int)(Rate * seconds);
        var samples = new double[frames];

        for (int i = 0; i < frames; i++)
        {
            double t = (double)i / Rate;
            double decay = Math.Exp(-t * 55);

            samples[i] = Math.Sin(2 * Math.PI * frequency * t) * amplitude * decay;
        }

        Fade(samples, fadeSeconds: 0.004);
        return Encode(samples);
    }

    /// <summary>Silences the first and last few milliseconds, so nothing starts or stops mid-waveform.</summary>
    private static void Fade(double[] samples, double fadeSeconds = 0.012)
    {
        int fade = Math.Min(samples.Length / 2, (int)(Rate * fadeSeconds));

        for (int i = 0; i < fade; i++)
        {
            double gain = (double)i / fade;
            samples[i] *= gain;
            samples[samples.Length - 1 - i] *= gain;
        }
    }

    /// <summary>Wraps samples in a canonical 16-bit stereo WAV, which is what the decoder reads.</summary>
    private static byte[] Encode(double[] samples)
    {
        int dataBytes = samples.Length * Channels * 2;
        var wav = new byte[44 + dataBytes];

        void Tag(int offset, string text) => Encoding.ASCII.GetBytes(text).CopyTo(wav, offset);
        void Int32(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(offset), value);
        void Int16(int offset, short value) => BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(offset), value);

        Tag(0, "RIFF");
        Int32(4, wav.Length - 8);
        Tag(8, "WAVE");
        Tag(12, "fmt ");
        Int32(16, 16);
        Int16(20, 1);
        Int16(22, Channels);
        Int32(24, Rate);
        Int32(28, Rate * Channels * 2);
        Int16(32, Channels * 2);
        Int16(34, 16);
        Tag(36, "data");
        Int32(40, dataBytes);

        for (int i = 0; i < samples.Length; i++)
        {
            short value = (short)Math.Clamp(samples[i] * short.MaxValue, short.MinValue, short.MaxValue);
            int offset = 44 + (i * 4);

            Int16(offset, value);
            Int16(offset + 2, value);
        }

        return wav;
    }
    /// <summary>
    /// The demonstration's MPEG file: the assembly's 440 Hz tone behind an <c>ID3v2.3</c> tag that names
    /// it and carries a cover.
    /// </summary>
    /// <returns>The bytes of the file.</returns>
    /// <remarks>
    /// <para>
    /// <b>This is real audio, and it was not always.</b> The file used to be forty hand-built frames of
    /// silence, which demonstrated the stream path and sounded like nothing - a button that proved
    /// silence streams. <c>Audio/tone440.mp3</c> is one second of a 440 Hz sine, encoded once by Media
    /// Foundation (the only encoder this repository can reach) and committed: 17,111 bytes, carrying
    /// enough of a signal that a decoder's Huffman, scalefactor and side-information work has to be
    /// right for it to come out as a tone. The tag in front is still built here, so the page's cover
    /// and its title come from a tag this code wrote.
    /// </para>
    /// <para>
    /// It travels as an embedded resource rather than a loose file for the same reason the demo's font
    /// does: a trimmed single-file publish can carry it. The MP3 package's own test project keeps a
    /// copy, because a sample must not depend on a test assembly and a test must not depend on a
    /// sample.
    /// </para>
    /// </remarks>
    public static byte[] Mp3() => WithTag(ToneMp3(), "A Four Forty Tone");

    /// <summary>The committed MPEG file, read out of this assembly.</summary>
    private static byte[] ToneMp3()
    {
        using var resource = typeof(DemoAudio).Assembly
            .GetManifestResourceStream("Kolvir.Demo.App.Audio.tone440.mp3")
            ?? throw new InvalidOperationException(
                "The demo's MPEG asset is missing from the assembly; the EmbeddedResource in the project file is what puts it there.");

        using var bytes = new MemoryStream();
        resource.CopyTo(bytes);

        return bytes.ToArray();
    }

    /// <summary>The audio behind an <c>ID3v2.3</c> tag that names it and carries a cover.</summary>
    private static byte[] WithTag(byte[] audio, string title)
    {
        var body = new List<byte>();

        body.AddRange(TextFrame("TIT2", title));
        body.AddRange(TextFrame("TPE1", "Kolvir"));
        body.AddRange(TextFrame("TALB", "Demonstrations"));
        body.AddRange(PictureFrame());

        var tag = new byte[10 + body.Count];

        tag[0] = (byte)'I';
        tag[1] = (byte)'D';
        tag[2] = (byte)'3';
        tag[3] = 3;
        tag[6] = (byte)((body.Count >> 21) & 0x7F);
        tag[7] = (byte)((body.Count >> 14) & 0x7F);
        tag[8] = (byte)((body.Count >> 7) & 0x7F);
        tag[9] = (byte)(body.Count & 0x7F);

        body.CopyTo(tag, 10);

        return [.. tag, .. audio];
    }

    /// <summary>One Latin-1 text frame, which is the simplest encoding a tag may declare.</summary>
    private static byte[] TextFrame(string id, string value)
    {
        var text = Encoding.Latin1.GetBytes(value);
        var frame = new byte[10 + 1 + text.Length];

        Encoding.ASCII.GetBytes(id).CopyTo(frame, 0);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4, 4), 1 + text.Length);
        frame[10] = 0;
        text.CopyTo(frame, 11);

        return frame;
    }

    /// <summary>One <c>APIC</c> frame holding a one-pixel GIF, which the image package can draw.</summary>
    private static byte[] PictureFrame()
    {
        // A real 1x1 transparent GIF: an image decoder accepts the artwork because it is artwork, not
        // because the audio package understands images.
        byte[] gif =
        [
            0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0x01, 0x00, 0x01, 0x00, 0x80, 0x00, 0x00,
            0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0x21, 0xF9, 0x04, 0x01, 0x00, 0x00, 0x00,
            0x00, 0x2C, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x02, 0x02,
            0x44, 0x01, 0x00, 0x3B,
        ];

        var mime = Encoding.ASCII.GetBytes("image/gif");
        var description = Encoding.Latin1.GetBytes("cover");
        int size = 1 + mime.Length + 1 + 1 + description.Length + 1 + gif.Length;
        var frame = new byte[10 + size];

        Encoding.ASCII.GetBytes("APIC").CopyTo(frame, 0);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4, 4), size);

        int at = 10;

        frame[at++] = 0;
        mime.CopyTo(frame, at);
        at += mime.Length;
        frame[at++] = 0;
        frame[at++] = 3;

        description.CopyTo(frame, at);
        at += description.Length;
        frame[at++] = 0;

        gif.CopyTo(frame, at);

        return frame;
    }
}
