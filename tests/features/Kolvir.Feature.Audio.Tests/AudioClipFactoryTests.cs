using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The rules a load follows: the list is the only answer to "what can be read", a claim is a
/// commitment, an identification failure costs one provider rather than the load, and the decoded size
/// is what the limit measures.
/// </summary>
/// <remarks>
/// Every test here is about the seam rather than about a format: the fixtures are a WAV because one is
/// handy and a scripted provider because its answers are known, and none of them needs an audio
/// device.
/// </remarks>
[TestClass]
public sealed class AudioClipFactoryTests
{
    private static readonly RawPcmOptions RawMono = new()
    {
        SampleRate = 8000,
        Channels = 1,
        Encoding = RawPcmEncoding.Int16,
    };

    private AudioEngine _engine = null!;

    [TestInitialize]
    public void Setup() => _engine = new AudioEngine(platform: null);

    [TestCleanup]
    public void Cleanup() => _engine.Dispose();

    [TestMethod]
    public void AFactoryWithNoProvidersRefusesAWav()
    {
        // The test that proves WAV comes from the list rather than from a fallback in front of it: a
        // factory that knows nothing reads nothing, and says so.
        var factory = new AudioClipFactory(_engine, []);

        var error = Assert.ThrowsExactly<AudioFormatException>(
            () => factory.Load(new MemoryStream(Wav.Pcm([1, 2, 3]))));

        Assert.AreEqual(string.Empty, error.ProviderName);
        StringAssert.StartsWith(error.Message, "No audio format provider recognised");
    }

    [TestMethod]
    public void TwoFactoriesInOneProcessSeeDifferentProviders()
    {
        // The property the image feature has and this one must keep: a list belongs to the factory
        // that was built from it, so two tests - or an application and a test - cannot see each
        // other's formats.
        var wavOnly = new AudioClipFactory(_engine, [WavAudioFormatProvider.Shared]);
        var pcmOnly = new AudioClipFactory(_engine, [RawPcmFormatProvider.Shared]);

        var raw = new byte[] { 0x10, 0x00, 0xF0, 0xFF };

        Assert.AreEqual(2, wavOnly.Load(new MemoryStream(Wav.Pcm([1, 2]))).Frames);
        Assert.ThrowsExactly<AudioFormatException>(() => wavOnly.Load(new MemoryStream(raw)));

        Assert.AreEqual(2, pcmOnly.Load(new MemoryStream(raw), RawMono).Frames);
        Assert.ThrowsExactly<AudioFormatException>(() => pcmOnly.Load(new MemoryStream(Wav.Pcm([1, 2]))));
    }

    [TestMethod]
    public void AProviderThatThrowsWhileClaimingCostsOnlyItsOwnFormat()
    {
        // Identifying a stream must not be able to fail a load: the buggy provider has answered "not
        // mine", and the WAV behind it still decodes.
        var broken = new ScriptedFormatProvider("Broken", claims: true, priority: 10, throwsWhileClaiming: true);
        var factory = new AudioClipFactory(_engine, [broken, WavAudioFormatProvider.Shared]);

        var clip = factory.Load(new MemoryStream(Wav.Pcm([100, -100])));

        Assert.AreEqual(2, clip.Frames);
        Assert.AreEqual(100 / 32768f, Wav.SampleAt(clip, 0), 1e-7);
        Assert.AreEqual(1, broken.Claims, "the broken provider was asked, and its failure did not end the load");
    }

    [TestMethod]
    public void AClaimingProviderThatThrowsDoesNotFallThrough()
    {
        // Claiming is a commitment. The bytes were identified, so a decode failure ends the load: the
        // second provider is never consulted, which is what keeps a refused file from being read by
        // another parser.
        var claimer = new ScriptedFormatProvider("First", claims: true, priority: 10, throwsWhileDecoding: true);
        var behind = new ScriptedFormatProvider("Second", claims: true);
        var factory = new AudioClipFactory(_engine, [behind, claimer]);

        var error = Assert.ThrowsExactly<AudioFormatException>(
            () => factory.Load(new MemoryStream(Wav.Pcm([1]))));

        Assert.AreEqual("First", error.ProviderName);
        Assert.AreEqual(0, behind.Claims, "a provider behind a claim must not even be asked");
        Assert.AreEqual(0, behind.Decodes);
    }

    [TestMethod]
    public void ANonSeekableStreamDecodesLikeASeekableOne()
    {
        // A live source is never copied into a buffer: the bytes the claim read are replayed in front
        // of the rest, so the provider sees the whole stream and the source is read exactly once.
        short[] samples = [0, 1000, -1000, 32767, -32768, 5];
        var file = Wav.Pcm(samples, sampleRate: 8000, channels: 1);

        var seekable = _engine.Load(new MemoryStream(file));
        var forward = new ForwardOnlyStream(file);
        var streamed = _engine.Load(forward);

        Assert.AreEqual(seekable.Frames, streamed.Frames);
        Assert.AreEqual(seekable.SampleRate, streamed.SampleRate);
        Assert.AreEqual(seekable.Channels, streamed.Channels);

        for (int i = 0; i < samples.Length; i++)
        {
            Assert.AreEqual(
                Wav.SampleAt(seekable, i),
                Wav.SampleAt(streamed, i),
                0f,
                $"sample {i}");
        }

        Assert.AreEqual(file.Length, forward.BytesRead, "the source is read once, and only once");
    }

    [TestMethod]
    public void AnEndlessStreamFailsCleanlyRatherThanHanging()
    {
        // A live source that never ends must reach the decoded-size bound and report it. Asserting on
        // the ending rather than on a elapsed time is what makes this a test: a load that bounded
        // nothing would not return, so the failure is the test failing rather than the test waiting.
        var error = Assert.ThrowsExactly<AudioFormatException>(() => _engine.Load(new EndlessWavStream()));

        // The bound is the load's, not a provider's refusal, so there is no provider name to carry;
        // what matters is that the message says the limit and that the stream has to be finite.
        Assert.IsNull(error.DeclaredOptions);
        StringAssert.Contains(error.Message, AudioClipFactory.DefaultBufferLimit.ToString());
        StringAssert.Contains(error.Message, "finite");
    }

    [TestMethod]
    public void APlainLoadOptionsIsNotADeclaration()
    {
        // The one options object every caller reaches for first declares nothing, so the byte test
        // still runs and the options still reach the provider that claimed the bytes.
        var clip = _engine.Load(
            new MemoryStream(Wav.Pcm([1, 2, 3])),
            new AudioLoadOptions { ScanForDuration = false });

        Assert.AreEqual(3, clip.Frames);
    }

    [TestMethod]
    public void AClipLargerThanTheBufferLimitIsRefused()
    {
        // 4000 frames of mono float32 is 16 KB, which is over a kilobyte by enough to be unambiguous.
        var factory = new AudioClipFactory(_engine, AudioClipFactory.BuiltInProviders) { BufferLimit = 1024 };

        var error = Assert.ThrowsExactly<AudioFormatException>(
            () => factory.Load(new MemoryStream(Wav.Pcm(new short[4000]))));

        StringAssert.Contains(error.Message, "1024");
        StringAssert.Contains(error.Message, "finite");
    }

    [TestMethod]
    public void TheExtensionIsAHintAndDoesNotDecide()    {
        // A file named for a format it is not: the bytes decide, and the name is only ever a hint a
        // provider could read and must not need.
        var path = Path.Combine(Path.GetTempPath(), $"kolvir-{Guid.NewGuid():N}.mp3");

        try
        {
            File.WriteAllBytes(path, Wav.Pcm([100, -100], sampleRate: 8000, channels: 1));

            var clip = _engine.Factory.LoadFromPath(path);

            Assert.AreEqual(2, clip.Frames);
            Assert.AreEqual(100 / 32768f, Wav.SampleAt(clip, 0), 1e-7);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void AddAudioRegistersBothProviders()
    {
        // Two lines in one place, and this is the test that they are still there: a platform half
        // cannot be added or edited in a way that forgets them, because the registration is in the
        // shared AddAudioEngine() the halves call rather than in any of them.
        var services = new ServiceCollection();
        services.AddAudioEngine();

        using var provider = services.BuildServiceProvider();
        using var engine = (AudioEngine)provider.GetRequiredService<IAudioEngine>();

        CollectionAssert.AreEquivalent(
            new[] { "WAV", "Raw PCM" },
            engine.Factory.Providers.Select(format => format.Name).ToArray());

        Assert.AreEqual(2, engine.Load(new MemoryStream(Wav.Pcm([1, 2]))).Frames);

        var pcm = engine.Load(new MemoryStream(new byte[] { 0x10, 0x00, 0x20, 0x00 }), RawMono);

        Assert.AreEqual(2, pcm.Frames);
        Assert.AreEqual(0x10 / 32768f, pcm.Buffer!.GetChannelData(0)[0], 1e-7);
    }

    [TestMethod]
    public async Task OpeningMpegBytesWithNoMpegRegisteredThrowsRatherThanReturningNothing()
    {
        // The regression behind "the MP3 button played nothing". An engine composed from AddAudio()
        // alone knows WAV and raw PCM, so an MPEG file has no provider to claim it - and that has to
        // be an exception the caller sees. The demo called `_ = PlayMp3Async()` and had no handler on
        // the task, so this exact failure looked like a silent file rather than a missing package.
        var engine = new AudioEngine(platform: null, manual: true);

        try
        {
            var error = await Assert.ThrowsExactlyAsync<AudioFormatException>(
                () => engine.OpenAsync(new MemoryStream(Mpeg())).AsTask());

            Assert.AreEqual(string.Empty, error.ProviderName, "nobody claimed the bytes, so nobody is named");
            StringAssert.StartsWith(error.Message, "No audio format provider recognised");

            // The load path makes the same promise, because a button that loads rather than opens is
            // the same one-click-one-failure if it stays quiet.
            Assert.ThrowsExactly<AudioFormatException>(() => engine.Load(new MemoryStream(Mpeg())));
        }
        finally
        {
            engine.Dispose();
        }
    }

    /// <summary>
    /// The start of an MPEG file: a legal Layer III frame header and the padding behind it, which is
    /// enough for the claim search and not enough for anything else.
    /// </summary>
    private static byte[] Mpeg()
    {
        const int frameBytes = 417;
        var bytes = new byte[frameBytes * 4];

        for (int frame = 0; frame < 4; frame++)
        {
            int at = frame * frameBytes;

            bytes[at] = 0xFF;
            bytes[at + 1] = 0xFB;
            bytes[at + 2] = 0x90;
            bytes[at + 3] = 0xC4;
        }

        return bytes;
    }
}
