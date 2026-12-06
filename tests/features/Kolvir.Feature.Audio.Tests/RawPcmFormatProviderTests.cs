using System.Buffers.Binary;

namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The declared format end to end: bytes with no header, a caller that says what they are, and the
/// same samples a WAV of those samples would have produced.
/// </summary>
/// <remarks>
/// Neither test opens a device: the header is validated, and what a clip sounds like is the demo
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
    public async Task RawPcmDecodesWhatTheOptionsDeclare()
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

        using var clip = await _engine.OpenAsync(new MemoryStream(bytes), new RawPcmOptions
        {
            SampleRate = 22_050,
            Channels = 2,
            Encoding = RawPcmEncoding.Int16,
            SkipBytes = 4,
        });

        Assert.AreEqual(22_050, clip.SampleRate);
        Assert.AreEqual(2, clip.Channels);
        Assert.AreEqual(TimeSpan.FromSeconds(2d / 22_050), clip.Duration);

        var decoded = Wav.All(clip);

        Assert.AreEqual(4, decoded.Length);

        for (int i = 0; i < samples.Length; i++)
        {
            Assert.AreEqual(samples[i] / 32768f, decoded[i], 1e-7, $"sample {i}");
        }
    }

    [TestMethod]
    public async Task RawPcmOverAStreamThatCannotSeekDecodesIdentically()
    {
        // The declaration path over a live source: there is no length to read, so the duration is
        // null, but the samples are the same ones a file would produce.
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

        using var seekable = await _engine.OpenAsync(new MemoryStream(bytes), options);
        var forward = new ForwardOnlyStream(bytes);
        using var streamed = await _engine.OpenAsync(forward, options);

        Assert.IsTrue(seekable.CanSeek);
        Assert.IsFalse(streamed.CanSeek, "the declaration cannot make a live source seek");
        Assert.AreEqual(TimeSpan.FromSeconds(samples.Length / 8000d), seekable.Duration);
        Assert.IsNull(streamed.Duration, "a stream with no length reports none");

        var held = Wav.All(seekable);
        var live = Wav.All(streamed);

        Assert.AreEqual(held.Length, live.Length);

        for (int i = 0; i < samples.Length; i++)
        {
            Assert.AreEqual(held[i], live[i], 0f, $"sample {i}");
        }

        Assert.AreEqual(bytes.Length, forward.BytesRead, "the source is read once, and only once");
    }
}
