using Kolvir.Feature.Audio;
using Kolvir.Undo;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The devices an engine reports, what a voice does, and what reaches the sink the graph renders into.
/// </summary>
/// <remarks>
/// Every rendering assertion steps the graph by hand: the engine is built in manual mode, so a context
/// renders exactly when the test pumps it and no assertion depends on how fast the runner is. What a
/// voice promises about time - its position, a pause, a loop - is still the clock's, and the tests
/// drive that clock rather than waiting for it.
/// </remarks>
[TestClass]
public sealed class AudioEngineTests
{
    private TestApplicationBackend _backend = null!;
    private Application _application = null!;
    private TestClock _clock = null!;

    [TestInitialize]
    public void Setup()
    {
        _clock = new TestClock();
        UndoClock.Current = _clock;
        _backend = new TestApplicationBackend();
        _application = new Application(_backend);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _application.Dispose();
        UndoClock.Current = TimeProvider.System;
    }

    /// <summary>A 100 ms mono clip at 8 kHz, which is 800 frames.</summary>
    private static AudioClip Clip(AudioEngine engine) =>
        engine.Load(new MemoryStream(Wav.Pcm(new short[800], sampleRate: 8000)));

    [TestMethod]
    public void AnEngineWithNoPlatformStillHasADeviceAndADefault()
    {
        // The whole point of the null device: no call site needs to check for the absence of audio.
        using var engine = new AudioEngine(platform: null);

        Assert.AreEqual(1, engine.Devices.Count);
        Assert.IsTrue(engine.Devices[0].IsNull);
        Assert.IsTrue(engine.DefaultDevice.IsNull);
        Assert.AreEqual("audio (no platform)", engine.Path);
    }

    [TestMethod]
    public void RealDevicesComeFirstAndTheSilentOneIsLast()
    {
        var platform = new RecordingPlatform();
        platform.Devices.Add(new PlatformDevice("speakers", "Speakers", IsDefault: true));
        platform.Devices.Add(new PlatformDevice("headset", "Headset", IsDefault: false));

        using var engine = new AudioEngine(platform);

        Assert.AreEqual(3, engine.Devices.Count);
        Assert.AreEqual("Speakers", engine.Devices[0].Name);
        Assert.IsTrue(engine.Devices[0].IsDefault);
        Assert.AreEqual("Headset", engine.Devices[1].Name);
        Assert.IsTrue(engine.Devices[2].IsNull, "the silent device is last, so a picker reads real outputs first");
        Assert.AreEqual("Speakers", engine.DefaultDevice.Name, "with a real device there is no reason to be silent");
    }

    [TestMethod]
    public void TheReasonForSilenceReachesTheSilentDevice()
    {
        // A machine with no sound server is the common case on Linux, and a user who is told "no
        // output device" when the server is simply not running has been told the wrong thing.
        var platform = new RecordingPlatform { EmptyReason = "no sound server" };

        using var engine = new AudioEngine(platform);

        Assert.AreEqual("no sound server", engine.NullDevice.Reason);
    }

    [TestMethod]
    public void AContextIsCreatedOnFirstUseAndTheSameOneComesBack()
    {
        var platform = new RecordingPlatform();
        platform.Devices.Add(new PlatformDevice("speakers", "Speakers", IsDefault: true));

        using var engine = new AudioEngine(platform, manual: true);

        Assert.IsFalse(engine.HasContext(), "a context nothing has asked for has no thread and no stream");

        var first = engine.GetContext();
        var second = engine.GetContext();

        Assert.AreSame(first, second, "one context per device, because one device has one clock");
        Assert.IsTrue(engine.HasContext(), "so an application that would build its own knows it is a second stream");
        Assert.AreEqual(0, platform.Sinks.Count, "no stream is opened until something plays");
        Assert.AreEqual(AudioContextState.Suspended, first.State, "a context is cheap until a sound needs it");
    }

    [TestMethod]
    public void AContextHandsThePlatformsDeviceLayoutToItsSink()
    {
        // The seam's whole point: the layout is asked where the device was enumerated - the caller's
        // thread - and travels down to the sink, which opens on the render thread where the question
        // cannot be asked again.
        var platform = new RecordingPlatform();
        platform.Devices.Add(new PlatformDevice("speakers", "Speakers", IsDefault: true));
        platform.Layout = new ChannelLayout(Channels: 6, Mask: 0x3F);

        using var engine = new AudioEngine(platform, manual: true);
        var clip = Clip(engine);
        using var voice = clip.Start();

        TestGraph.Pump(engine.GetContext(), 1);

        Assert.AreEqual(1, platform.Sinks.Count, "playing opened the sink");
        Assert.AreEqual(new ChannelLayout(6, 0x3F), platform.Sinks[0].Layout, "with what the device said");
        Assert.AreEqual(2, platform.Sinks[0].Channels, "and the graph's own two channels, unchanged");
    }

    [TestMethod]
    public void AVoiceOnTheSilentDeviceFinishesWhenItWouldHaveSounded()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var clip = Clip(engine);

        var voice = clip.Start();
        var finished = 0;
        voice.AddFinishedHandler(_ => finished++);

        var context = engine.GetContext();

        using var error = _application.AddUnhandledExceptionHandler(
            (_, args) => Assert.Fail($"a queued action threw: {args.Exception}"));

        // 99 ms of audio is one block short of the clip's end.
        TestGraph.PumpFor(context, TimeSpan.FromMilliseconds(90));
        _backend.Drain();
        Assert.IsFalse(voice.IsFinished, "a 100 ms clip is not over at 90 ms");

        TestGraph.PumpFor(context, TimeSpan.FromMilliseconds(20));
        _backend.Drain();

        Assert.IsTrue(voice.IsFinished, "the source reaches the end of the buffer");
        Assert.AreEqual(1, finished, "the handler runs once");
        Assert.AreEqual(clip.Duration, voice.Position, "a finished voice stops at the end of the clip");
    }

    [TestMethod]
    public void ALoopingVoiceWrapsInsideTheClipInsteadOfFinishing()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var clip = Clip(engine);

        var voice = clip.Start(loop: true);

        _clock.Advance(150);

        Assert.IsFalse(voice.IsFinished, "a looping voice has no end to reach");
        Assert.AreEqual(TimeSpan.FromMilliseconds(50), voice.Position, "the position wraps at the end of the clip");
    }

    [TestMethod]
    public void PausingFreezesThePositionAndResumingContinuesIt()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var clip = Clip(engine);

        var voice = clip.Start();

        _clock.Advance(40);
        voice.Pause();
        _clock.Advance(1000);

        Assert.IsTrue(voice.IsPaused);
        Assert.AreEqual(TimeSpan.FromMilliseconds(40), voice.Position, "the clock ran but the voice did not");

        voice.Resume();
        _clock.Advance(10);

        Assert.AreEqual(TimeSpan.FromMilliseconds(50), voice.Position);
    }

    [TestMethod]
    public void PausesFadeIsMeasuredToReachZeroBeforeTheSourceStops()
    {
        // The promise the port made: a pause is a five-millisecond ramp and a stop scheduled at the
        // instant the ramp arrives. Rendering it is the only way to see that the ramp is not
        // truncated - which is what an immediate stop did, and what made the click.
        var platform = new RecordingPlatform();
        platform.Devices.Add(new PlatformDevice("speakers", "Speakers", IsDefault: true));
        platform.PreferredRate = 44_100;

        using var engine = new AudioEngine(platform, manual: true);
        var clip = engine.Load(new MemoryStream(Wav.Flats([1f, 1f, 1f, 1f], sampleRate: 44_100)));
        var voice = clip.Start(loop: true, volume: 1f);

        var context = engine.GetContext();
        TestGraph.PumpFor(context, TimeSpan.FromMilliseconds(20));

        voice.Pause();

        var sink = platform.Sinks[0];
        int framesPerBlock = AudioGraphConstants.QuantaPerBlock * AudioGraphConstants.FramesPerQuantum;
        var before = sink.BlockCount;
        TestGraph.PumpFor(context, TimeSpan.FromMilliseconds(20));

        var samples = sink.Channel(0).AsSpan(before * framesPerBlock);
        int firstZero = samples.IndexOf(0f);

        Assert.IsTrue(firstZero > 0, "the gain takes more than one frame to reach zero, so it is a ramp and not a step");

        for (int frame = 0; frame < firstZero; frame++)
        {
            Assert.IsTrue(samples[frame] > 0f, "the ramp runs monotonically down to silence");
        }

        for (int frame = firstZero; frame < samples.Length; frame++)
        {
            Assert.AreEqual(0f, samples[frame], 0f, "after the fade nothing is left of the voice");
        }
    }

    [TestMethod]
    public void AVoiceTheApplicationStoppedDoesNotReportThatItFinished()
    {
        // "Finished" means the clip played out, which is what a chained sequence reacts to. A voice
        // the application stopped is not something it needs to be told about.
        using var engine = new AudioEngine(platform: null, manual: true);
        var clip = Clip(engine);

        var voice = clip.Start();
        var finished = 0;
        voice.AddFinishedHandler(_ => finished++);

        voice.Stop();
        _clock.Advance(1000);
        TestGraph.PumpFor(engine.GetContext(), TimeSpan.FromMilliseconds(200));
        _backend.Drain();

        Assert.AreEqual(0, finished);
        Assert.IsFalse(voice.IsFinished);
    }

    [TestMethod]
    public void VolumeIsClampedRatherThanTrusted()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var clip = engine.Load(new MemoryStream(Wav.Pcm(new short[8], sampleRate: 8000)));

        var voice = clip.Start(volume: 4f);
        Assert.AreEqual(1f, voice.Volume);

        voice.Volume = -2f;
        Assert.AreEqual(0f, voice.Volume);

        voice.Volume = float.NaN;
        Assert.AreEqual(0f, voice.Volume, "a NaN volume would silence the whole mix, so it is not passed on");
    }

    [TestMethod]
    public void AVoiceOnARealDeviceRendersThroughItsSinksStream()
    {
        var platform = new RecordingPlatform();
        platform.Devices.Add(new PlatformDevice("speakers", "Speakers", IsDefault: true));
        platform.Devices.Add(new PlatformDevice("headset", "Headset", IsDefault: false));
        platform.PreferredRate = 48_000;

        using var engine = new AudioEngine(platform, manual: true);
        var headset = engine.Devices.First(device => device.Id == "headset");
        var clip = engine.Load(new MemoryStream(Wav.Flats([0.5f, 0.5f, 0.5f, 0.5f], sampleRate: 48_000)));

        var voice = clip.Start(headset, loop: true, volume: 0.5f);
        var context = engine.GetContext(headset);

        Assert.AreEqual(1, platform.Sinks.Count, "one stream per context, not per voice");
        Assert.AreEqual(48_000, platform.Sinks[0].Rate, "the context was built at the rate the device prefers");

        TestGraph.PumpFor(context, TimeSpan.FromMilliseconds(20));

        var samples = platform.Sinks[0].Channel(0);

        Assert.IsTrue(platform.Sinks[0].Started, "the stream was started");
        Assert.AreEqual(0.25f, samples[^1], 1e-6f, "the clip is half amplitude and the voice volume halves it again");
        Assert.AreEqual("headset", voice.Device.Id);
    }

    [TestMethod]
    public void AVolumeChangeIsHeardInTheNextBlock()
    {
        var platform = new RecordingPlatform();
        platform.Devices.Add(new PlatformDevice("speakers", "Speakers", IsDefault: true));
        platform.PreferredRate = 44_100;

        using var engine = new AudioEngine(platform, manual: true);
        var clip = engine.Load(new MemoryStream(Wav.Flats([1f, 1f, 1f, 1f], sampleRate: 44_100)));
        var voice = clip.Start(loop: true, volume: 1f);
        var context = engine.GetContext();

        TestGraph.PumpFor(context, TimeSpan.FromMilliseconds(20));
        voice.Volume = 0.25f;
        TestGraph.PumpFor(context, TimeSpan.FromMilliseconds(20));

        var samples = platform.Sinks[0].Channel(0);

        Assert.AreEqual(1f, samples[0], 1e-6f);
        Assert.AreEqual(0.25f, samples[^1], 1e-6f, "a volume change is a step, heard at the next quantum");
    }

    [TestMethod]
    public void TheSourcesEndReachesTheApplicationThroughTheUiThread()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var clip = Clip(engine);
        var context = engine.GetContext();

        var voice = clip.Start();
        var finished = 0;
        voice.AddFinishedHandler(_ => finished++);

        TestGraph.PumpFor(context, TimeSpan.FromMilliseconds(200));

        Assert.IsTrue(voice.IsFinished, "the state is set where the source reported it");
        Assert.AreEqual(0, finished, "but the handler waits for the UI thread");

        _backend.Drain();
        Assert.AreEqual(1, finished);
    }

    [TestMethod]
    public void AStreamThatFailsIsReportedAsALostVoiceAndTheClockKeepsRunning()
    {
        var platform = new RecordingPlatform();
        platform.Devices.Add(new PlatformDevice("speakers", "Speakers", IsDefault: true));
        platform.PreferredRate = 44_100;

        using var engine = new AudioEngine(platform, manual: true);
        var clip = engine.Load(new MemoryStream(Wav.Flats([1f, 1f, 1f, 1f], sampleRate: 44_100)));
        var voice = clip.Start(loop: true);
        var context = engine.GetContext();

        TestGraph.PumpFor(context, TimeSpan.FromMilliseconds(20));

        platform.Sinks[0].FailAfter(0);
        double before = context.CurrentTime;

        TestGraph.PumpFor(context, TimeSpan.FromMilliseconds(40));

        Assert.IsTrue(voice.IsLost, "a stream that went away is a voice that was interrupted");
        Assert.IsFalse(voice.IsFinished, "a lost voice did not play out");
        Assert.IsTrue(context.CurrentTime > before, "the clock keeps running, so sequencing off it cannot hang");
        Assert.AreEqual(AudioContextState.Running, context.State, "the context renders into silence rather than stopping");
    }

    [TestMethod]
    public void ADeviceFromAnEarlierRefreshFallsBackToTheDefault()
    {
        var platform = new RecordingPlatform();
        platform.Devices.Add(new PlatformDevice("speakers", "Speakers", IsDefault: true));

        using var engine = new AudioEngine(platform, manual: true);
        var stale = engine.Devices[0];
        var clip = Clip(engine);

        platform.Devices.Clear();
        platform.Devices.Add(new PlatformDevice("headset", "Headset", IsDefault: true));
        engine.Refresh();

        var voice = clip.Start(stale);

        Assert.AreEqual("headset", voice.Device.Id, "a device that is no longer listed is not played on");
    }

    [TestMethod]
    public void PlayingWithoutKeepingTheVoiceStillReleasesIt()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var clip = Clip(engine);
        var context = engine.GetContext();

        clip.Play();

        // Registration is a command the render thread applies, so nothing is in the graph until a
        // block has been rendered - which is also the first block the sound is heard in.
        TestGraph.Pump(context, 1);

        int withVoice = context.ActiveNodes;
        Assert.IsTrue(withVoice > 0, "the sound is a source and a gain, and they are in the graph");

        TestGraph.PumpFor(context, TimeSpan.FromMilliseconds(200));
        _backend.Drain();

        // The nodes are retired at the next quantum boundary, so the graph is empty one block later.
        TestGraph.Pump(context, 1);

        Assert.AreEqual(
            withVoice - 2,
            context.ActiveNodes,
            "a voice nobody kept releases its own nodes when its clip ends");
    }
}