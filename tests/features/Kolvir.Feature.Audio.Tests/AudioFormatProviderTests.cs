using System.Buffers.Binary;
using System.Reflection;

namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The claim itself: what each provider recognises, what it accepts as a declaration, and the base
/// class that keeps a provider from getting the composition wrong.
/// </summary>
[TestClass]
public sealed class AudioFormatProviderTests
{
    private AudioEngine _engine = null!;

    [TestInitialize]
    public void Setup() => _engine = new AudioEngine(platform: null);

    [TestCleanup]
    public void Cleanup() => _engine.Dispose();

    [TestMethod]
    public void TheBaseClassComposesTheClaimAndCannotBeOverridden()
    {
        // With options the declaration decides and the header is not consulted; without them it is the
        // other way round. The composed member cannot be overridden - an implicit interface
        // implementation is emitted as virtual <i>and final</i>, which is the IL spelling of "sealed" -
        // and the option test is abstract, so a provider must say what it accepts.
        var canDecode = typeof(AudioFormatProvider).GetMethod(nameof(IAudioFormatProvider.CanDecode))!;

        Assert.IsTrue(canDecode.IsFinal, "a provider must not be able to reach around the composition");
        Assert.IsFalse(canDecode.IsAbstract);

        var acceptsOptions = typeof(AudioFormatProvider).GetMethod(
            "AcceptsOptions",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        Assert.IsTrue(acceptsOptions.IsAbstract, "every provider must state what it accepts");
    }

    [TestMethod]
    public void WavClaimsItsHeaderAndOnlyItsOwnOptions()
    {
        var wav = WavAudioFormatProvider.Shared;
        var header = Wav.Pcm([1, 2, 3]).AsSpan();

        Assert.IsTrue(wav.CanDecode(header, null));
        Assert.IsTrue(wav.CanDecode(Wav.NotRiff(), new WavOptions()));
        Assert.IsTrue(wav.CanDecode([], new WavOptions()), "a declaration does not need a header");
        Assert.IsFalse(wav.CanDecode(header, RawMono()));
        Assert.IsFalse(wav.CanDecode(Wav.NotRiff(), null));
        Assert.IsFalse(wav.CanDecode(Wav.Pcm([1, 2, 3]).AsSpan(0, 11), null), "11 bytes cannot be a WAV");
    }

    [TestMethod]
    public void RawPcmIsDecidedByTheDeclarationAndByNothingElse()
    {
        // The raw PCM fixture, which is the format that proves the composition: the byte test can
        // never select it, because claiming every file nothing else recognised would decode an
        // unregistered format as noise instead of reporting that nobody recognised the bytes.
        var pcm = RawPcmFormatProvider.Shared;
        var bytes = Mono(100, -100);

        Assert.IsTrue(pcm.CanDecode(bytes, RawMono()), "the declaration is the whole test");
        Assert.IsFalse(pcm.CanDecode(bytes, new WavOptions()), "another provider's options are not a declaration of this");
        Assert.IsFalse(pcm.CanDecode(bytes, null), "there is nothing in the bytes to recognise");
    }

    [TestMethod]
    public async Task AWavDeclaredAsRawPcmReachesNobodyWhenNothingElseIsRegistered()
    {
        // The caller said "raw PCM" and the only provider registered reads WAV, so the failure has to
        // be about the declaration rather than about unrecognised bytes: the caller has just said what
        // the bytes were, and "nobody recognised them" would be the wrong diagnosis.
        var wavOnly = new AudioClipFactory(_engine, [WavAudioFormatProvider.Shared]);

        var error = await Assert.ThrowsExactlyAsync<AudioFormatException>(
            () => wavOnly.OpenAsync(new MemoryStream(Wav.Pcm([1, 2])), RawMono()).AsTask());

        Assert.AreEqual(typeof(RawPcmOptions), error.DeclaredOptions);
        StringAssert.Contains(error.Message, nameof(RawPcmOptions));
    }

    [TestMethod]
    public async Task ADeclaredFormatClaimsEvenWhenTheBytesSaySomethingElse()
    {
        // The other half of the same rule: with the raw PCM provider registered, a WAV handed raw PCM
        // options is claimed by raw PCM and read as numbers. That is coherent - a declaration means
        // "the caller has already told me what this is" - and ignoring the declaration instead would be
        // an ignored setting nobody could tell from a broken one.
        var file = Wav.Pcm([100, -100]);

        using var clip = await _engine.OpenAsync(new MemoryStream(file), RawMono());

        Assert.AreEqual(
            file.Length / 2,
            (int)Math.Round(clip.Duration!.Value.TotalSeconds * 8000),
            "the whole file, header and all, is read as 16-bit samples");
    }

    [TestMethod]
    public void TheFactoryAsksProvidersInPriorityOrderAndTheLaterRegistrationWinsATie()
    {
        // Higher priority is asked first; at equal priority the provider later in the list wins a
        // tie, so an application replaces a provider by registering another at the same priority.
        var first = new ScriptedFormatProvider("First", claims: true, priority: 0);
        var second = new ScriptedFormatProvider("Second", claims: true, priority: 0);
        var lower = new ScriptedFormatProvider("Lower", claims: true, priority: -1);
        var factory = new AudioClipFactory(_engine, [first, lower, second]);

        Assert.AreEqual("Second", factory.Providers[0].Name);
        Assert.AreEqual("First", factory.Providers[1].Name);
        Assert.AreEqual("Lower", factory.Providers[2].Name);
    }

    private static RawPcmOptions RawMono() => new()
    {
        SampleRate = 8000,
        Channels = 1,
        Encoding = RawPcmEncoding.Int16,
    };

    private static byte[] Mono(params short[] samples)
    {
        var bytes = new byte[samples.Length * 2];

        for (int i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2, 2), samples[i]);
        }

        return bytes;
    }
}
