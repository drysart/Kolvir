namespace Kolvir.Feature.Audio.Tests.Windows;

/// <summary>
/// The XAudio2 sink's teardown, which is where the app used to throw while closing.
/// </summary>
/// <remarks>
/// <para>
/// <b>What the shutdown crash was.</b> Vortice's source-voice <c>DisposeCore</c> disposes its SharpGen
/// callback shadow and only then releases the native voice - the order is in the wrapper's IL, and
/// neither <c>CreateSourceVoice</c> overload accepts a caller-supplied callback, so a caller cannot
/// own that object. XAudio2 reports every buffer it takes back to the callback, so releasing anything
/// that still holds a submitted buffer called a vtable SharpGen had already struck off, and
/// <c>ToCallback</c> threw <c>"Shadow ... is dead"</c> out of <c>IXAudio2.DisposeCore</c>.
/// </para>
/// <para>
/// <b>What is testable without a device.</b> The sink's teardown now stops the engine, stops and
/// flushes the voice, waits for the queue to empty, and only then releases anything - and every native
/// step is guarded so a device that has gone cannot throw out of a close. A sink that could not open
/// its device goes through exactly that release path with a real <c>IXAudio2</c> to release, which is
/// what these tests exercise: the engine release that used to throw, and the idempotence the driver
/// relies on.
/// </para>
/// <para>
/// <b>What is not testable here.</b> Whether a <em>live</em> device's callbacks stay quiet through that
/// sequence needs a live device and a sound card. This machine has neither, so the ordering claim is
/// argued from the wrapper's IL and from XAudio2's documented contract rather than measured. Saying so
/// is better than a test that passes because there was nothing to call.
/// </para>
/// </remarks>
[TestClass]
public sealed class XAudio2SinkTeardownTests
{
    /// <summary>A device id no MMDevice enumeration will produce.</summary>
    private static PlatformDevice Unopenable => new("kolvir-no-such-device", "no such device", IsDefault: false);

    /// <summary>An engine that never opened a device still has a native object to release.</summary>
    private static XAudio2Sink Unopened() => new(Unopenable, sampleRate: 48_000, channels: 2);

    [TestMethod]
    public void ASinkThatCouldNotOpenItsDeviceSaysSoAndDisposesCleanly()
    {
        // The engine is created and the mastering voice is not, so this is the release path with a real
        // IXAudio2 in it: the one the user's stack trace came out of.
        var sink = Unopened();

        try
        {
            Assert.IsNotNull(sink.Failure, "a device that does not exist is a failure, not a silent sink");
            Assert.IsTrue(
                sink.Failure.Contains("XAudio2", StringComparison.Ordinal),
                $"the failure names the engine that produced it, not just the message: {sink.Failure}");
        }
        finally
        {
            sink.Dispose();
        }
    }

    [TestMethod]
    public void DisposingAFailedSinkTwiceIsSafe()
    {
        // The driver disposes the sink from a pool thread after a join, and the page's close path can
        // reach the same sink again; a second dispose has to be a no-op rather than a second release.
        var sink = Unopened();

        sink.Dispose();
        sink.Dispose();
        sink.Dispose();
    }

    [TestMethod]
    public void AClosedSinkRefusesWritesAndStopAndReportsNoNewFailure()
    {
        var sink = Unopened();
        var failure = sink.Failure;

        sink.Dispose();

        Assert.IsFalse(sink.TryWrite(new byte[1_024]), "a closed sink accepts nothing");
        sink.Stop();
        Assert.AreEqual(failure, sink.Failure, "closing does not rewrite what went wrong");
    }
}
