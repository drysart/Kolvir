using Kolvir.Feature.Audio;
using Kolvir.Undo;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The devices an engine reports, what a voice does, and what reaches the sink the graph renders into.
/// </summary>
/// <remarks>
/// Every rendering assertion steps the graph by hand: the engine is built in manual mode, so a context
/// renders exactly when the test pumps it and no assertion depends on how fast the runner is. A
/// streamed source is fed by hand too, once per block, so the feeder is the test's own loop rather
/// than a thread that could race it.
/// </remarks>
[TestClass]
public sealed class AudioEngineTests
{
    private const int FramesPerBlock = AudioGraphConstants.QuantaPerBlock * AudioGraphConstants.FramesPerQuantum;

    /// <summary>
    /// The fixture the live-loop tests play: one second at 8 kHz, which is 8 000 frames - longer than
    /// the ring, short enough to cross twice in a test.
    /// </summary>
    private const int RampFrames = 8000;
    private const int RampRate = 8000;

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
    private static Task<AudioClip> Clip(AudioEngine engine) =>
        engine.OpenAsync(new MemoryStream(Wav.Pcm(new short[800], sampleRate: 8000))).AsTask();

    /// <summary>A one-second clip of one constant value at the context's own rate.</summary>
    private static Task<AudioClip> Constant(AudioEngine engine, float value, int rate) =>
        engine.OpenAsync(
            new MemoryStream(Wav.Flats(Enumerable.Repeat(value, rate).ToArray(), sampleRate: rate))).AsTask();

    /// <summary>Feeds a streamed clip one block at a time while the graph renders the same span.</summary>
    private static void PumpStreamed(AudioClip clip, AudioContext context, TimeSpan duration)
    {
        int frames = (int)Math.Ceiling(duration.TotalSeconds * context.SampleRate);

        PumpBlocks(clip, context, (frames + FramesPerBlock - 1) / FramesPerBlock);
    }

    /// <summary>Feeds and renders a number of blocks, which is exactly that many graph frames.</summary>
    private static void PumpBlocks(AudioClip clip, AudioContext context, int blocks)
    {
        for (int block = 0; block < blocks; block++)
        {
            clip.ActiveStream?.Fill();
            TestGraph.Pump(context, 1);
        }
    }

    /// <summary>
    /// A clip whose every frame carries a value of its own, so a frame that went missing or was
    /// played twice is a different number rather than a plausible one.
    /// </summary>
    private static Task<AudioClip> Ramp(AudioEngine engine)
    {
        var samples = new float[RampFrames];

        for (int frame = 0; frame < RampFrames; frame++)
        {
            samples[frame] = frame / (float)RampFrames;
        }

        return engine.OpenAsync(new MemoryStream(Wav.Flats(samples, sampleRate: RampRate))).AsTask();
    }

    /// <summary>
    /// Every frame the sink played is the ramp frame it should be, which is the whole claim of a
    /// gapless wrap: nothing missing and nothing duplicated at the junction.
    /// </summary>
    private static void AssertRamp(RecordingPlatform platform, int frames)
    {
        var played = platform.Sinks[0].Channel(0);

        for (int frame = 0; frame < frames; frame++)
        {
            int passFrame = frame % RampFrames;

            Assert.AreEqual(
                passFrame / (float)RampFrames,
                played[frame],
                1e-6f,
                $"frame {frame} is pass frame {passFrame}");
        }
    }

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
    public async Task AContextHandsThePlatformsDeviceLayoutToItsSink()
    {
        // The seam's whole point: the layout is asked where the device was enumerated - the caller's
        // thread - and travels down to the sink, which opens on the render thread where the question
        // cannot be asked again.
        var platform = new RecordingPlatform();
        platform.Devices.Add(new PlatformDevice("speakers", "Speakers", IsDefault: true));
        platform.Layout = new ChannelLayout(Channels: 6, Mask: 0x3F);

        using var engine = new AudioEngine(platform, manual: true);
        using var clip = await Clip(engine);
        using var voice = clip.Start();

        TestGraph.Pump(engine.GetContext(), 1);

        Assert.AreEqual(1, platform.Sinks.Count, "playing opened the sink");
        Assert.AreEqual(new ChannelLayout(6, 0x3F), platform.Sinks[0].Layout, "with what the device said");
        Assert.AreEqual(2, platform.Sinks[0].Channels, "and the graph's own two channels, unchanged");
    }

    [TestMethod]
    public async Task AVoiceOnTheSilentDeviceFinishesWhenItWouldHaveSounded()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        using var clip = await Clip(engine);

        var voice = clip.Start();
        var finished = 0;
        voice.AddFinishedHandler(_ => finished++);

        var context = engine.GetContext();

        using var error = _application.AddUnhandledExceptionHandler(
            (_, args) => Assert.Fail($"a queued action threw: {args.Exception}"));

        PumpStreamed(clip, context, TimeSpan.FromMilliseconds(90));
        _backend.Drain();

        Assert.IsFalse(voice.IsFinished, "a 100 ms clip is not over at 90 ms");

        PumpStreamed(clip, context, TimeSpan.FromMilliseconds(20));
        _backend.Drain();

        Assert.IsTrue(voice.IsFinished, "the stream runs out");
        Assert.AreEqual(1, finished, "the handler runs once");
        Assert.AreEqual(clip.Duration, voice.Position, "a finished voice stops at the end of the clip");
    }

    [TestMethod]
    public async Task ALoopingVoiceWrapsInsteadOfFinishing()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        using var clip = await Clip(engine);

        var voice = clip.Start(loop: true);
        var context = engine.GetContext();

        PumpStreamed(clip, context, TimeSpan.FromMilliseconds(150));

        Assert.IsFalse(voice.IsFinished, "a looping voice has no end to reach");
        Assert.IsTrue(voice.Position < clip.Duration!.Value, "the position wraps at the end of the clip");
    }

    [TestMethod]
    public async Task TurningTheLoopOnMidPassWrapsThePassThatIsPlaying()
    {
        var platform = new RecordingPlatform();
        platform.Devices.Add(new PlatformDevice("speakers", "Speakers", IsDefault: true));
        platform.PreferredRate = RampRate;

        using var engine = new AudioEngine(platform, manual: true);
        using var clip = await Ramp(engine);
        var context = engine.GetContext();

        using var voice = clip.Start(loop: false);
        var node = clip.ActiveStream!;

        Assert.IsFalse(voice.Loops);

        // A quarter of the way into the first pass, with the feeder still reading ahead of it.
        PumpBlocks(clip, context, 8);

        voice.Loops = true;

        Assert.IsTrue(voice.Loops, "the flag reaches the voice that was already playing");

        // Past the end of that pass and well into the second.
        PumpBlocks(clip, context, 32);

        Assert.IsTrue(node.Wraps >= 1, $"the pass wrapped once it ran out (wrapped {node.Wraps})");
        Assert.IsFalse(voice.IsFinished, "a looping voice has no end to reach");
        Assert.AreEqual(0L, node.Underruns, "switching it on early enough left the wrap ahead of the end");

        AssertRamp(platform, 40 * FramesPerBlock);
    }

    [TestMethod]
    public async Task TurningTheLoopOffMidPassEndsAtTheEndOfTheStream()
    {
        var platform = new RecordingPlatform();
        platform.Devices.Add(new PlatformDevice("speakers", "Speakers", IsDefault: true));
        platform.PreferredRate = RampRate;

        using var engine = new AudioEngine(platform, manual: true);
        using var clip = await Ramp(engine);
        var context = engine.GetContext();

        using var voice = clip.Start(loop: true);
        var node = clip.ActiveStream!;

        PumpBlocks(clip, context, 8);
        Assert.AreEqual(0L, node.Wraps, "the first pass is still playing");

        voice.Loops = false;
        Assert.IsFalse(voice.Loops);

        PumpBlocks(clip, context, 32);

        Assert.IsTrue(voice.IsFinished, "the pass ended where the stream does");
        Assert.AreEqual(0L, node.Wraps, "and it did not wrap on the way out");
        Assert.AreEqual(PlaybackEndReason.StreamEnded, voice.EndReason, "a finish, not a failure");
        Assert.AreEqual(clip.Duration, voice.Position, "a voice that played once stops at its end");
    }

    [TestMethod]
    public async Task TurningTheLoopOnInsideTheLastReserveStillWrapsWithoutAGap()
    {
        var platform = new RecordingPlatform();
        platform.Devices.Add(new PlatformDevice("speakers", "Speakers", IsDefault: true));
        platform.PreferredRate = RampRate;

        using var engine = new AudioEngine(platform, manual: true);
        using var clip = await Ramp(engine);
        var context = engine.GetContext();

        using var voice = clip.Start(loop: false);
        var node = clip.ActiveStream!;

        // Thirty blocks in, the feeder has read the whole pass and stopped at the end of the stream:
        // what is left to play is the reserve still sitting in the ring.
        PumpBlocks(clip, context, 30);

        long runway = RampFrames - node.FramesPlayed;

        Assert.AreEqual(0L, node.Wraps);
        Assert.IsTrue(runway > 0, "the pass is not over yet");
        Assert.IsTrue(
            runway < node.LoopReserveFrames,
            $"the loop is switched on with {runway} frames left, inside the {node.LoopReserveFrames}-frame reserve");

        voice.Loops = true;

        PumpBlocks(clip, context, 30);

        Assert.IsTrue(node.Wraps >= 1, $"the wrap happened out of the tail alone (wrapped {node.Wraps})");
        Assert.AreEqual(
            0L,
            node.Underruns,
            $"the {runway} frames of runway covered the seek and the refill, so nothing was played as silence");
        Assert.IsFalse(voice.IsFinished, "and the voice carried on into the next pass");

        AssertRamp(platform, 60 * FramesPerBlock);
    }

    [TestMethod]
    public async Task LoopingAVoiceWhoseStreamCannotSeekIsRefusedRatherThanIgnored()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        using var clip = await engine.OpenAsync(
            new ForwardOnlyStream(Wav.Pcm(new short[800], sampleRate: 8000)));

        using var voice = clip.Start(loop: false);

        Assert.IsFalse(voice.CanSeek, "a forward-only stream cannot go back");

        Assert.ThrowsExactly<NotSupportedException>(() => voice.Loops = true);
        Assert.IsFalse(voice.Loops, "a refused change leaves the flag where it was");

        // The same refusal the start route makes, so the two ways to ask for a loop agree.
        Assert.ThrowsExactly<NotSupportedException>(() => clip.Start(loop: true));
    }

    [TestMethod]
    public async Task TheReportedPositionFollowsTheLiveLoopFlag()
    {
        var platform = new RecordingPlatform();
        platform.Devices.Add(new PlatformDevice("speakers", "Speakers", IsDefault: true));
        platform.PreferredRate = RampRate;

        using var engine = new AudioEngine(platform, manual: true);
        using var clip = await Ramp(engine);
        var context = engine.GetContext();

        using var voice = clip.Start(loop: true);
        var node = clip.ActiveStream!;

        // A pass and a quarter in, so the position has wrapped once.
        PumpBlocks(clip, context, 40);

        Assert.IsTrue(node.Wraps >= 1);
        Assert.IsTrue(
            voice.Position < clip.Duration!.Value / 2,
            $"a looping position is inside the pass rather than past it: {voice.Position}");

        voice.Loops = false;

        Assert.AreEqual(
            clip.Duration,
            voice.Position,
            "with the loop off the position is the one-pass rule again: clamped to the end, not modulo");
    }

    [TestMethod]
    public async Task PausingFreezesThePositionAndResumingContinuesIt()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        using var clip = await Clip(engine);

        var voice = clip.Start();
        var context = engine.GetContext();

        PumpStreamed(clip, context, TimeSpan.FromMilliseconds(40));
        var atPause = voice.Position;

        voice.Pause();
        TestGraph.PumpFor(context, TimeSpan.FromMilliseconds(200));

        Assert.IsTrue(voice.IsPaused);
        Assert.AreEqual(atPause, voice.Position, "a paused voice does not consume, so it does not move");

        voice.Resume();
        PumpStreamed(clip, context, TimeSpan.FromMilliseconds(20));

        Assert.IsTrue(voice.Position > atPause, "the sound carried on from the park");
    }

    [TestMethod]
    public async Task AVoiceTheApplicationStoppedDoesNotReportThatItFinished()
    {
        // "Finished" means the clip played out, which is what a chained sequence reacts to. A voice
        // the application stopped is not something it needs to be told about.
        using var engine = new AudioEngine(platform: null, manual: true);
        using var clip = await Clip(engine);

        var voice = clip.Start();
        var finished = 0;
        voice.AddFinishedHandler(_ => finished++);

        voice.Stop();
        TestGraph.PumpFor(engine.GetContext(), TimeSpan.FromMilliseconds(200));
        _backend.Drain();

        Assert.AreEqual(0, finished);
        Assert.IsFalse(voice.IsFinished);
    }

    [TestMethod]
    public async Task VolumeIsClampedRatherThanTrusted()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        using var clip = await engine.OpenAsync(new MemoryStream(Wav.Pcm(new short[8], sampleRate: 8000)));

        var voice = clip.Start(volume: 4f);
        Assert.AreEqual(1f, voice.Volume);

        voice.Volume = -2f;
        Assert.AreEqual(0f, voice.Volume);

        voice.Volume = float.NaN;
        Assert.AreEqual(0f, voice.Volume, "a NaN volume would silence the whole mix, so it is not passed on");
    }

    [TestMethod]
    public async Task AVoiceOnARealDeviceRendersThroughItsSinksStream()
    {
        var platform = new RecordingPlatform();
        platform.Devices.Add(new PlatformDevice("speakers", "Speakers", IsDefault: true));
        platform.Devices.Add(new PlatformDevice("headset", "Headset", IsDefault: false));
        platform.PreferredRate = 48_000;

        using var engine = new AudioEngine(platform, manual: true);
        var headset = engine.Devices.First(device => device.Id == "headset");
        using var clip = await Constant(engine, 0.5f, 48_000);

        var voice = clip.Start(headset, loop: false, volume: 0.5f);
        var context = engine.GetContext(headset);

        Assert.AreEqual(1, platform.Sinks.Count, "one stream per context, not per voice");
        Assert.AreEqual(48_000, platform.Sinks[0].Rate, "the context was built at the rate the device prefers");

        PumpStreamed(clip, context, TimeSpan.FromMilliseconds(20));

        var samples = platform.Sinks[0].Channel(0);

        Assert.IsTrue(platform.Sinks[0].Started, "the stream was started");
        Assert.AreEqual(0.25f, samples[^1], 1e-6f, "the clip is half amplitude and the voice volume halves it again");
        Assert.AreEqual("headset", voice.Device.Id);
    }

    [TestMethod]
    public async Task AVolumeChangeIsHeardInTheNextBlock()
    {
        var platform = new RecordingPlatform();
        platform.Devices.Add(new PlatformDevice("speakers", "Speakers", IsDefault: true));
        platform.PreferredRate = 44_100;

        using var engine = new AudioEngine(platform, manual: true);
        using var clip = await Constant(engine, 1f, 44_100);
        var voice = clip.Start(loop: false, volume: 1f);
        var context = engine.GetContext();

        PumpStreamed(clip, context, TimeSpan.FromMilliseconds(20));
        voice.Volume = 0.25f;
        PumpStreamed(clip, context, TimeSpan.FromMilliseconds(20));

        var samples = platform.Sinks[0].Channel(0);

        Assert.AreEqual(1f, samples[0], 1e-6f);
        Assert.AreEqual(0.25f, samples[^1], 1e-6f, "a volume change is a step, heard at the next quantum");
    }

    [TestMethod]
    public async Task TheSourcesEndReachesTheApplicationThroughTheUiThread()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        using var clip = await Clip(engine);
        var context = engine.GetContext();

        var voice = clip.Start();
        var finished = 0;
        voice.AddFinishedHandler(_ => finished++);

        PumpStreamed(clip, context, TimeSpan.FromMilliseconds(200));

        Assert.IsTrue(voice.IsFinished, "the state is set where the source reported it");
        Assert.AreEqual(0, finished, "but the handler waits for the UI thread");

        _backend.Drain();
        Assert.AreEqual(1, finished);
    }

    [TestMethod]
    public async Task AStreamThatFailsIsReportedAsALostVoiceAndTheClockKeepsRunning()
    {
        var platform = new RecordingPlatform();
        platform.Devices.Add(new PlatformDevice("speakers", "Speakers", IsDefault: true));
        platform.PreferredRate = 44_100;

        using var engine = new AudioEngine(platform, manual: true);
        using var clip = await Constant(engine, 1f, 44_100);
        var voice = clip.Start(loop: false);
        var context = engine.GetContext();

        PumpStreamed(clip, context, TimeSpan.FromMilliseconds(20));

        platform.Sinks[0].FailAfter(0);
        double before = context.CurrentTime;

        TestGraph.PumpFor(context, TimeSpan.FromMilliseconds(40));

        Assert.IsTrue(voice.IsLost, "a stream that went away is a voice that was interrupted");
        Assert.IsFalse(voice.IsFinished, "a lost voice did not play out");
        Assert.IsTrue(context.CurrentTime > before, "the clock keeps running, so sequencing off it cannot hang");
        Assert.AreEqual(AudioContextState.Running, context.State, "the context renders into silence rather than stopping");
    }

    [TestMethod]
    public async Task ADeviceFromAnEarlierRefreshFallsBackToTheDefault()
    {
        var platform = new RecordingPlatform();
        platform.Devices.Add(new PlatformDevice("speakers", "Speakers", IsDefault: true));

        using var engine = new AudioEngine(platform, manual: true);
        var stale = engine.Devices[0];
        using var clip = await Clip(engine);

        platform.Devices.Clear();
        platform.Devices.Add(new PlatformDevice("headset", "Headset", IsDefault: true));
        engine.Refresh();

        var voice = clip.Start(stale);

        Assert.AreEqual("headset", voice.Device.Id, "a device that is no longer listed is not played on");
    }

    [TestMethod]
    public async Task PlayingWithoutKeepingTheVoiceStillReleasesIt()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        using var clip = await Clip(engine);
        var context = engine.GetContext();

        clip.Play();

        // Registration is a command the render thread applies, so nothing is in the graph until a
        // block has been rendered - which is also the first block the sound is heard in.
        TestGraph.Pump(context, 1);

        int withVoice = context.ActiveNodes;
        Assert.IsTrue(withVoice > 0, "the sound is a source and a gain, and they are in the graph");

        PumpStreamed(clip, context, TimeSpan.FromMilliseconds(200));
        _backend.Drain();

        // The nodes are retired at the next quantum boundary, so the graph is empty one block later.
        TestGraph.Pump(context, 1);

        Assert.AreEqual(
            withVoice - 2,
            context.ActiveNodes,
            "a voice nobody kept releases its own nodes when its clip ends");
    }
}
