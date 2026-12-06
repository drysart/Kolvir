using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The rules an open follows: the list is the only answer to "what can be read", a claim is a
/// commitment, an identification failure costs one provider rather than the open, and every clip
/// streams.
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
    public async Task AFactoryWithNoProvidersRefusesAWav()
    {
        // The test that proves WAV comes from the list rather than from a fallback in front of it: a
        // factory that knows nothing reads nothing, and says so.
        var factory = new AudioClipFactory(_engine, []);

        var error = await Assert.ThrowsExactlyAsync<AudioFormatException>(
            () => factory.OpenAsync(new MemoryStream(Wav.Pcm([1, 2, 3]))).AsTask());

        Assert.AreEqual(string.Empty, error.ProviderName);
        StringAssert.StartsWith(error.Message, "No audio format provider recognised");
    }

    [TestMethod]
    public async Task TwoFactoriesInOneProcessSeeDifferentProviders()
    {
        // The property the image feature has and this one must keep: a list belongs to the factory
        // that was built from it, so two tests - or an application and a test - cannot see each
        // other's formats.
        var wavOnly = new AudioClipFactory(_engine, [WavAudioFormatProvider.Shared]);
        var pcmOnly = new AudioClipFactory(_engine, [RawPcmFormatProvider.Shared]);

        var raw = new byte[] { 0x10, 0x00, 0xF0, 0xFF };

        using var wav = await wavOnly.OpenAsync(new MemoryStream(Wav.Pcm([1, 2])));

        Assert.AreEqual(TimeSpan.FromSeconds(2d / 8000), wav.Duration);

        await Assert.ThrowsExactlyAsync<AudioFormatException>(
            () => wavOnly.OpenAsync(new MemoryStream(raw)).AsTask());

        using var pcm = await pcmOnly.OpenAsync(new MemoryStream(raw), RawMono);

        Assert.AreEqual(TimeSpan.FromSeconds(2d / 8000), pcm.Duration);

        await Assert.ThrowsExactlyAsync<AudioFormatException>(
            () => pcmOnly.OpenAsync(new MemoryStream(Wav.Pcm([1, 2]))).AsTask());
    }

    [TestMethod]
    public async Task AProviderThatThrowsWhileClaimingCostsOnlyItsOwnFormat()
    {
        // Identifying a stream must not be able to fail an open: the buggy provider has answered "not
        // mine", and the WAV behind it still opens.
        var broken = new ScriptedFormatProvider("Broken", claims: true, priority: 10, throwsWhileClaiming: true);
        var factory = new AudioClipFactory(_engine, [broken, WavAudioFormatProvider.Shared]);

        using var clip = await factory.OpenAsync(new MemoryStream(Wav.Pcm([100, -100])));

        Assert.AreEqual("WAV", clip.Codec);
        Assert.AreEqual(TimeSpan.FromSeconds(2d / 8000), clip.Duration);
        Assert.AreEqual(1, broken.Claims, "the broken provider was asked, and its failure did not end the open");
    }

    [TestMethod]
    public async Task AClaimingProviderThatThrowsDoesNotFallThrough()
    {
        // Claiming is a commitment. The bytes were identified, so a failure to open ends the call: the
        // second provider is never consulted, which is what keeps a refused file from being read by
        // another parser.
        var claimer = new ScriptedFormatProvider("First", claims: true, priority: 10, throwsWhileDecoding: true);
        var behind = new ScriptedFormatProvider("Second", claims: true);
        var factory = new AudioClipFactory(_engine, [behind, claimer]);

        var error = await Assert.ThrowsExactlyAsync<AudioFormatException>(
            () => factory.OpenAsync(new MemoryStream(Wav.Pcm([1]))).AsTask());

        Assert.AreEqual("First", error.ProviderName);
        Assert.AreEqual(0, behind.Claims, "a provider behind a claim must not even be asked");
        Assert.AreEqual(0, behind.Decodes);
    }

    [TestMethod]
    public async Task ANonSeekableStreamStreamsWithoutBeingReadToTheEnd()
    {
        // A live source is never copied into a buffer: the bytes the claim read are replayed in front
        // of the rest, so the provider sees the whole stream and the source is read exactly as far as
        // the header needs - not to its end.
        var samples = new short[8000];
        var file = Wav.Pcm(samples);

        var forward = new ForwardOnlyStream(file);
        using var clip = await _engine.OpenAsync(forward);

        Assert.AreEqual("WAV", clip.Codec);
        Assert.IsFalse(clip.CanSeek, "the source cannot seek, so neither can the clip");
        Assert.AreEqual(samples.Length, (int)Math.Round(clip.Duration!.Value.TotalSeconds * 8000));

        Assert.IsLessThan(
            file.Length,
            forward.BytesRead,
            "only the header was read, which is what a streamed open promises");
    }

    [TestMethod]
    public async Task APlainLoadOptionsIsNotADeclaration()
    {
        // The one options object every caller reaches for first declares nothing, so the byte test
        // still runs and the options still reach the provider that claimed the bytes.
        using var clip = await _engine.OpenAsync(
            new MemoryStream(Wav.Pcm([1, 2, 3])),
            new AudioLoadOptions { LeaveOpen = false });

        Assert.AreEqual(TimeSpan.FromSeconds(3d / 8000), clip.Duration);
    }

    [TestMethod]
    public async Task TheExtensionIsAHintAndDoesNotDecide()
    {
        // A file named for a format it is not: the bytes decide, and the name is only ever a hint a
        // provider could read and must not need.
        var path = Path.Combine(Path.GetTempPath(), $"kolvir-{Guid.NewGuid():N}.mp3");

        try
        {
            File.WriteAllBytes(path, Wav.Pcm([100, -100]));

            using var clip = await _engine.Factory.OpenFromPathAsync(path);

            Assert.AreEqual("WAV", clip.Codec);
            Assert.AreEqual(TimeSpan.FromSeconds(2d / 8000), clip.Duration);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task AddAudioRegistersBothProviders()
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

        using var wav = await engine.OpenAsync(new MemoryStream(Wav.Pcm([1, 2])));

        Assert.AreEqual("WAV", wav.Codec);

        using var pcm = await engine.OpenAsync(new MemoryStream(new byte[] { 0x10, 0x00, 0x20, 0x00 }), RawMono);

        Assert.AreEqual("Raw PCM", pcm.Codec);
        Assert.AreEqual(TimeSpan.FromSeconds(2d / 8000), pcm.Duration);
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
