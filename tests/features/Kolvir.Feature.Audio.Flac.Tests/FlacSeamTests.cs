using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.Audio.Flac.Tests;

/// <summary>
/// The seam tests, run once more with a provider the seam was not written for: the container
/// registration, the engine's own <c>Load</c> and <c>OpenAsync</c>, and not one line of stage 0 to 3
/// changed to accommodate FLAC.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is stage 6's actual claim.</b> A third package is worth its weight only if adding it is a
/// registration and nothing else - so a service collection holding <c>AddAudio()</c> and
/// <c>AddFlacAudio()</c> must produce an engine whose <c>Load</c> reads a FLAC and whose
/// <c>OpenAsync</c> streams one, without a caller or an engine method knowing FLAC exists.
/// </para>
/// <para>
/// <b>Only the public surface is used.</b> The engine type and the clip's buffer are internal to the
/// feature, so this reaches them the way an application does: resolve <see cref="IAudioEngine"/> and
/// read <see cref="AudioClip"/>'s public properties. That is also why the sample-for-sample render
/// comparison between a streamed and a loaded clip lives in the feature's own suite and not here.
/// </para>
/// </remarks>
[TestClass]
public sealed class FlacSeamTests
{
    /// <summary>An engine composed from the audio feature and this format package, as an app builds one.</summary>
    private static ServiceProvider Engine()
    {
        var services = new ServiceCollection();
        services.AddAudio().AddFlacAudio();

        return services.BuildServiceProvider();
    }

    [TestMethod]
    public void TheRegistrationMakesFlacAFactoryTheEngineAlreadyHas()
    {
        using var provider = Engine();
        var formats = provider.GetServices<IAudioFormatProvider>().ToArray();

        CollectionAssert.AreEquivalent(
            new[] { "WAV", "Raw PCM", "FLAC" },
            formats.Select(format => format.Name).ToArray(),
            "the container holds all three, and the factory asks them in priority order");
    }

    [TestMethod]
    public void TheEnginesOwnLoadReadsAFlacAndNamesIt()
    {
        using var provider = Engine();
        var engine = provider.GetRequiredService<IAudioEngine>();

        var clip = engine.Load(new MemoryStream(Flac.Ramp(4)));

        Assert.AreEqual("FLAC", clip.Codec);
        Assert.AreEqual(Flac.SampleRate, clip.SampleRate);
        Assert.AreEqual(1, clip.Channels);
        Assert.IsFalse(clip.IsStreamed, "a load decodes whole");
        Assert.IsTrue(clip.CanSeek, "a decoded clip has a buffer, and a buffer is random access");
        Assert.AreEqual(TimeSpan.FromSeconds((double)(4 * Flac.BlockSize) / Flac.SampleRate), clip.Duration);
    }

    [TestMethod]
    public void ThePathOverloadsSupplyTheExtensionAndItIsOnlyAHint()
    {
        // The path overloads are where an extension hint comes from - the parameter that never
        // reaches a public signature. A FLAC claimed by its marker loads whatever the name says, so
        // the hint is proved to be a hint rather than a decision.
        string path = Path.Combine(Path.GetTempPath(), $"kolvir-flac-{Guid.NewGuid():N}.mp3");

        File.WriteAllBytes(path, Flac.Ramp(2));

        try
        {
            using var provider = Engine();
            var engine = provider.GetRequiredService<IAudioEngine>();

            var clip = engine.LoadFromPath(path);

            Assert.AreEqual("FLAC", clip.Codec, "the bytes decided, not the extension");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void TheEnginesOpenAsyncStreamsAFlacAndObeysTheStreamingRules()
    {
        using var provider = Engine();
        var engine = provider.GetRequiredService<IAudioEngine>();
        var stream = new TrackingStream(Flac.Ramp(4));

        var clip = engine.OpenAsync(stream).AsTask().GetAwaiter().GetResult();

        Assert.AreEqual("FLAC", clip.Codec);
        Assert.IsTrue(clip.IsStreamed, "the package opted into streaming, so the clip streams");
        Assert.IsTrue(clip.CanSeek, "the stream can be repositioned, and a FLAC is built to be seeked");
        Assert.AreEqual(new AudioFormat(Flac.SampleRate, 1), clip.Format);
        Assert.AreEqual(TimeSpan.FromSeconds((double)(4 * Flac.BlockSize) / Flac.SampleRate), clip.Duration);

        clip.Dispose();

        Assert.IsTrue(stream.Closed, "OpenAsync takes ownership, so the clip releases the stream");
    }

    [TestMethod]
    public void LeaveOpenKeepsTheCallersFlacStreamOpen()
    {
        using var provider = Engine();
        var engine = provider.GetRequiredService<IAudioEngine>();
        var stream = new TrackingStream(Flac.Ramp(2));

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