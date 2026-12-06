using System.Buffers.Binary;

namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The declared format end to end: bytes with no header, a caller that says what they are, and the
/// same clip a WAV of those samples would have produced.
/// </summary>
/// <remarks>
/// Neither test opens a device: a decode is validation, and what a clip sounds like is the demo
/// application's question rather than the suite's.
/// </remarks>
[TestClass]
public sealed class RawPcmFormatProviderTests
{
    private AudioEngine _engine = null!;

    [TestInitialize]
    public void Setup() => _engine = new AudioEngine(platform: null);

    [TestCleanup]
    public void Cleanup() => _engine.Dispose();

    [TestMethod]
    public void RawPcmDecodesWhatTheOptionsDeclare()
    {
        // Four bytes of the capture's own header, then two interleaved stereo frames. Both the skip
        // and the interleave are the caller's declaration, and both have to be honoured exactly.
        short[] samples = [0, 1000, -1000, 32767];
        var bytes = new byte[4 + (samples.Length * 2)];
        bytes[0] = 0xAA;
        bytes[1] = 0xBB;
        bytes[2] = 0xCC;
        bytes[3] = 0xDD;

        for (int i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(4 + (i * 2), 2), samples[i]);
        }

        var clip = _engine.Load(new MemoryStream(bytes), new RawPcmOptions
        {
            SampleRate = 22_050,
            Channels = 2,
            Encoding = RawPcmEncoding.Int16,
            SkipBytes = 4,
        });

        Assert.AreEqual(22_050, clip.SampleRate);
        Assert.AreEqual(2, clip.Channels);
        Assert.AreEqual(2, clip.Frames);

        Assert.AreEqual(samples[0] / 32768f, Wav.SampleAt(clip, 0, channel: 0), 1e-7);
        Assert.AreEqual(samples[1] / 32768f, Wav.SampleAt(clip, 0, channel: 1), 1e-7);
        Assert.AreEqual(samples[2] / 32768f, Wav.SampleAt(clip, 1, channel: 0), 1e-7);
        Assert.AreEqual(samples[3] / 32768f, Wav.SampleAt(clip, 1, channel: 1), 1e-7);
    }

    [TestMethod]
    public void RawPcmOverAStreamThatCannotSeekDecodesIdentically()
    {
        // The declaration path and the accumulate path together: with no length to read, the frames
        // are accumulated and copied once into the buffer that is finally allocated.
        short[] samples = [1, -1, 2, -2, 3, -3, 4, -4];
        var bytes = new byte[samples.Length * 2];

        for (int i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2, 2), samples[i]);
        }

        var options = new RawPcmOptions
        {
            SampleRate = 8000,
            Channels = 1,
            Encoding = RawPcmEncoding.Int16,
        };

        var seekable = _engine.Load(new MemoryStream(bytes), options);
        var forward = new ForwardOnlyStream(bytes);
        var streamed = _engine.Load(forward, options);

        Assert.AreEqual(seekable.Frames, streamed.Frames);

        for (int i = 0; i < samples.Length; i++)
        {
            Assert.AreEqual(SampleAt(seekable, i), SampleAt(streamed, i), 0f, $"sample {i}");
        }

        Assert.AreEqual(bytes.Length, forward.BytesRead, "the source is read once, and only once");
    }

    private static float SampleAt(AudioClip clip, int index) => clip.Buffer!.GetChannelData(0)[index];
}
