using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.Audio.Ogg.Tests;

/// <summary>
/// The seam tests, run once more with a provider the seam was not written for: the container
/// registration, the engine's own <c>Load</c> and <c>OpenAsync</c>, and not one line of stage 0 to 3
/// changed to accommodate Vorbis.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is stage 6's actual claim.</b> A format package is worth its weight only if adding it is a
/// registration and nothing else - so a service collection holding <c>AddAudio()</c> and
/// <c>AddOggAudio()</c> must produce an engine whose <c>Load</c> reads an Ogg file and whose
/// <c>OpenAsync</c> streams one, without a caller or an engine method knowing Vorbis exists.
/// </para>
/// <para>
/// <b>Where this differs from the FLAC package's copy of these tests is the formats', not the
/// seam's.</b> A streamed Ogg reports <see cref="AudioClip.CanSeek"/> true because a Vorbis page
/// carries its own position; a streamed FLAC reports false because its decoder cannot go back.
/// </para>
/// </remarks>
[TestClass]
public sealed class OggSeamTests
{
    /// <summary>An engine composed from the audio feature and this format package, as an app builds one.</summary>
    private static ServiceProvider Engine()
    {
        var services = new ServiceCollection();
        services.AddAudio().AddOggAudio();

        return services.BuildServiceProvider();
    }

    [TestMethod]
    public void TheRegistrationMakesOggAFactoryTheEngineAlreadyHas()
    {
        using var provider = Engine();
        var formats = provider.GetServices<IAudioFormatProvider>().ToArray();

        CollectionAssert.AreEquivalent(
            new[] { "WAV", "Raw PCM", "Ogg Vorbis" },
            formats.Select(format => format.Name).ToArray(),
            "the container holds all three, and the factory asks them in priority order");
    }

    [TestMethod]
    public void TheEnginesOwnLoadReadsAnOggAndNamesIt()
    {
        using var provider = Engine();
        var engine = provider.GetRequiredService<IAudioEngine>();

        var clip = engine.Load(new MemoryStream(Ogg.Tone(0.3)));

        Assert.AreEqual("Ogg Vorbis", clip.Codec);
        Assert.AreEqual(Ogg.SampleRate, clip.SampleRate);
        Assert.AreEqual(1, clip.Channels);
        Assert.IsFalse(clip.IsStreamed, "a load decodes whole");
        Assert.IsTrue(clip.CanSeek, "a decoded clip has a buffer, and a buffer is random access");
        Assert.IsTrue(clip.Duration > TimeSpan.FromMilliseconds(200), "about a third of a second decoded");
    }

    [TestMethod]
    public void ThePathOverloadsSupplyTheExtensionAndItIsOnlyAHint()
    {
        // A file claimed by its capture pattern loads whatever the name says, so the hint is proved to
        // be a hint rather than a decision.
        string path = Path.Combine(Path.GetTempPath(), $"kolvir-ogg-{Guid.NewGuid():N}.wav");

        File.WriteAllBytes(path, Ogg.Tone(0.2));

        try
        {
            using var provider = Engine();
            var engine = provider.GetRequiredService<IAudioEngine>();

            var clip = engine.LoadFromPath(path);

            Assert.AreEqual("Ogg Vorbis", clip.Codec, "the bytes decided, not the extension");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void TheEnginesOpenAsyncStreamsAnOggAndObeysTheStreamingRules()
    {
        using var provider = Engine();
        var engine = provider.GetRequiredService<IAudioEngine>();
        var stream = new TrackingStream(Ogg.Tone(0.3));

        var clip = engine.OpenAsync(stream).AsTask().GetAwaiter().GetResult();

        Assert.AreEqual("Ogg Vorbis", clip.Codec);
        Assert.IsTrue(clip.IsStreamed, "the package opted into streaming, so the clip streams");
        Assert.IsTrue(clip.CanSeek, "a Vorbis stream can be jumped in, and the source can seek");
        Assert.AreEqual(new AudioFormat(Ogg.SampleRate, 1), clip.Format);
        Assert.IsTrue(clip.Duration > TimeSpan.FromMilliseconds(200));

        clip.Dispose();

        Assert.IsTrue(stream.Closed, "OpenAsync takes ownership, so the clip releases the stream");
    }

    [TestMethod]
    public void LeaveOpenKeepsTheCallersOggStreamOpen()
    {
        using var provider = Engine();
        var engine = provider.GetRequiredService<IAudioEngine>();
        var stream = new TrackingStream(Ogg.Tone(0.2));

        var clip = engine.OpenAsync(stream, new AudioLoadOptions { LeaveOpen = true })
            .AsTask()
            .GetAwaiter()
            .GetResult();

        clip.Dispose();

        Assert.IsFalse(stream.Closed, "the caller said it would close its own stream");
    }

    /// <summary>A stream that reports whether it was closed, so ownership can be asserted.</summary>
    private sealed class TrackingStream(byte[] data) : MemoryStream(data, writable: false)
    {
        /// <summary>Whether the stream was disposed.</summary>
        public bool Closed { get; private set; }

        /// <inheritdoc />
        protected override void Dispose(bool disposing)
        {
            Closed = true;
            base.Dispose(disposing);
        }
    }
}
