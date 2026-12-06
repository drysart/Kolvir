namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// Opening a stream rather than loading one: what <c>OpenAsync</c> owns, what a clip reports about
/// itself once it streams, and the rules a streamed voice follows.
/// </summary>
/// <remarks>
/// <para>
/// <b>No feeder thread exists in this file either.</b> A manual engine builds its streamed source with
/// the feeding mode off, and each test fills the ring by hand where it needs audio - so the rules
/// under test are the clip's, not a race's.
/// </para>
/// <para>
/// The two dispose tests hand the read that has to be aborted to a thread the test owns and joins,
/// which is the same read a feeder performs: what is being asserted is the ownership rule - closing
/// the stream is the abort - and that rule does not depend on who calls <c>Read</c>.
/// </para>
/// </remarks>
[TestClass]
public sealed class StreamingClipTests
{
    private const int Rate = 44_100;

    private static AudioClipFactory Openable(AudioEngine engine, Func<Stream, IAudioStreamDecoder> open, out ScriptedStreamProvider provider)
    {
        provider = new ScriptedStreamProvider(open);

        return new AudioClipFactory(engine, [provider]);
    }

    /// <summary>A stream this package's synthetic provider claims, of a length the test decides.</summary>
    private static byte[] Claimed(int length) => ScriptedStreamProvider.Bytes(length);

    [TestMethod]
    public async Task OpeningAFormatThatCannotStreamDecodesItWholeAndClosesTheStream()
    {
        // A WAV has no stream provider, and OpenAsync does not refuse it: it decodes, and the clip
        // says so. Ownership was taken at the call, so the stream is released once it has been read.
        using var engine = new AudioEngine(platform: null, manual: true);
        var stream = new TrackingStream(Wav.Pcm(new short[200], sampleRate: 8000));

        using var clip = await engine.OpenAsync(stream);

        Assert.IsFalse(clip.IsStreamed, "a WAV is decoded whole, whatever was asked for");
        Assert.IsTrue(clip.CanSeek);
        Assert.AreEqual(TimeSpan.FromSeconds(200d / 8000), clip.Duration);
        Assert.AreEqual("WAV", clip.Codec);
        Assert.IsTrue(stream.Closed, "OpenAsync takes ownership, so the stream goes when it is no longer needed");
    }

    [TestMethod]
    public async Task LeaveOpenKeepsTheCallersStreamOpen()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var stream = new TrackingStream(Wav.Pcm(new short[200], sampleRate: 8000));

        using var clip = await engine.OpenAsync(stream, new AudioLoadOptions { LeaveOpen = true });

        Assert.IsFalse(stream.Closed, "the caller said it would close its own stream");
        Assert.AreEqual(200, clip.Frames);
    }

    [TestMethod]
    public async Task AStreamedClipReportsItsFormatDurationAndCodecBeforeASampleIsRead()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var decoder = new SyntheticDecoder(new float[4_410], rate: Rate, duration: TimeSpan.FromSeconds(1));
        var factory = Openable(engine, _ => decoder, out var provider);

        var stream = new TrackingStream(Claimed(4_410), seekable: false);

        using var clip = await factory.OpenAsync(stream);

        Assert.AreEqual(1, provider.Opens, "the claim search found the provider that streams");
        Assert.IsTrue(clip.IsStreamed);
        Assert.AreEqual(new AudioFormat(Rate, 1), clip.Format);
        Assert.AreEqual(TimeSpan.FromSeconds(1), clip.Duration);
        Assert.IsTrue(clip.CanSeek, "this decoder can seek, so the clip can");
        Assert.AreEqual(0, decoder.Reads, "nothing is decoded until something plays");
    }

    [TestMethod]
    public async Task AStreamedClipThatCannotSeekSaysSo()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var decoder = new SyntheticDecoder(new float[1_000], rate: Rate, canSeek: false);
        var factory = Openable(engine, _ => decoder, out _);

        using var clip = await factory.OpenAsync(new TrackingStream(Claimed(1_000), seekable: false));

        Assert.IsFalse(clip.CanSeek);
        Assert.IsNull(clip.Duration, "a stream that declares no length reports none rather than guessing");
    }

    [TestMethod]
    public async Task AStreamedVoicePlaysFromTheRingAndReportsItsBuffering()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var samples = new float[4_096];

        for (int frame = 0; frame < samples.Length; frame++)
        {
            samples[frame] = 0.5f;
        }

        var decoder = new SyntheticDecoder(samples, rate: Rate);
        var factory = Openable(engine, _ => decoder, out _);
        var clip = await factory.OpenAsync(new TrackingStream(Claimed(4_096), seekable: false));

        var voice = clip.Start();

        Assert.IsNotNull(clip.ActiveStream, "the voice took the clip for its one streamed decoder");
        Assert.AreEqual(0, decoder.Reads, "a manual engine starts no feeder, so nothing has been read");

        clip.ActiveStream!.Fill();
        TestGraph.Pump(engine.GetContext(), 1);

        Assert.AreEqual(256, (int)Math.Round(voice.Position.TotalSeconds * Rate), "the position is the frames it played");
        Assert.IsFalse(voice.IsBuffering, "the ring had frames for the whole block");
        Assert.AreEqual(0, voice.Underruns);

        voice.Dispose();
        clip.Dispose();
    }

    [TestMethod]
    public async Task ASecondStartThrowsUntilTheFirstVoiceStops()
    {
        // A decoder has one position, so a streamed clip plays on one voice at a time - stated at the
        // call rather than discovered as silence.
        using var engine = new AudioEngine(platform: null, manual: true);
        var decoder = new SyntheticDecoder(new float[4_096], rate: Rate);
        var factory = Openable(engine, _ => decoder, out _);
        var clip = await factory.OpenAsync(new TrackingStream(Claimed(4_096)));

        var first = clip.Start();
        var failure = Assert.ThrowsExactly<InvalidOperationException>(() => clip.Start());

        StringAssert.Contains(failure.Message, "one voice at a time");

        first.Stop();

        // With the decoder free again a second pass is allowed, and because it can seek it starts from
        // the beginning rather than carrying on from where the first one stopped.
        using var second = clip.Start();

        Assert.IsNotNull(clip.ActiveStream);
        Assert.AreEqual(0, clip.ActiveStream!.FramesPlayed);
        Assert.AreEqual(1, decoder.Seeks, "the clip rewound the decoder before the second pass");
        Assert.AreEqual(0, decoder.Position);

        clip.Dispose();
    }

    [TestMethod]
    public async Task PausingAStreamedVoiceParksItAndResumingContinuesWithoutASeek()
    {
        // The reason a live stream can be paused at all: the node stops consuming, the audio stays in
        // the decoder, and resuming carries on exactly where the read stopped.
        using var engine = new AudioEngine(platform: null, manual: true);
        var decoder = new SyntheticDecoder(new float[8_192], rate: Rate);
        var factory = Openable(engine, _ => decoder, out _);
        var clip = await factory.OpenAsync(new TrackingStream(Claimed(8_192)));

        var voice = clip.Start();

        clip.ActiveStream!.Fill();
        TestGraph.Pump(engine.GetContext(), 1);

        Assert.AreEqual(256, (int)Math.Round(voice.Position.TotalSeconds * Rate));

        voice.Pause();
        TestGraph.Pump(engine.GetContext(), 2);

        Assert.AreEqual(256, (int)Math.Round(voice.Position.TotalSeconds * Rate), "a paused voice does not advance");

        voice.Resume();
        TestGraph.Pump(engine.GetContext(), 1);

        Assert.AreEqual(512, (int)Math.Round(voice.Position.TotalSeconds * Rate), "the sound carried on from the park");
        Assert.AreEqual(0, decoder.Seeks, "a park is not a seek");

        voice.Dispose();
        clip.Dispose();
    }

    [TestMethod]
    public async Task AStreamedClipCanBePlayedAgainAfterItFinishesWhenItsDecoderCanSeek()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var decoder = new SyntheticDecoder(new float[128], rate: Rate);
        var factory = Openable(engine, _ => decoder, out _);
        var clip = await factory.OpenAsync(new TrackingStream(Claimed(128)));

        var first = clip.Start();

        clip.ActiveStream!.Fill();
        TestGraph.Pump(engine.GetContext(), 2);
        clip.ActiveStream.Fill();
        TestGraph.Pump(engine.GetContext(), 2);

        Assert.AreEqual(PlaybackEndReason.StreamEnded, first.EndReason);

        using var second = clip.Start();

        Assert.AreEqual(1, decoder.Seeks, "the second pass rewinds the decoder");
        Assert.AreEqual(0, decoder.Position);

        first.Dispose();
        clip.Dispose();
    }

    [TestMethod]
    public async Task AStreamThatCannotSeekIsSpentAfterOnePass()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var decoder = new SyntheticDecoder(new float[128], rate: Rate, canSeek: false);
        var factory = Openable(engine, _ => decoder, out _);
        var clip = await factory.OpenAsync(new TrackingStream(Claimed(128), seekable: false));

        var voice = clip.Start();

        // Play the whole stream out: one block for the frames, one read to learn it is over, one
        // quantum to end on.
        clip.ActiveStream!.Fill();
        TestGraph.Pump(engine.GetContext(), 2);
        clip.ActiveStream.Fill();
        TestGraph.Pump(engine.GetContext(), 2);

        Assert.IsTrue(voice.IsFinished);
        Assert.AreEqual(PlaybackEndReason.StreamEnded, voice.EndReason, "a stream that runs out has streamed its end");

        var failure = Assert.ThrowsExactly<InvalidOperationException>(() => clip.Start());

        StringAssert.Contains(failure.Message, "spent");

        voice.Dispose();
        clip.Dispose();
    }

    [TestMethod]
    public async Task AStreamedVoiceThatFaultsReportsTheDecodersMessage()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var factory = Openable(engine, _ => new FailingDecoder(new SyntheticDecoder(new float[4_096])), out _);        var clip = await factory.OpenAsync(new TrackingStream(Claimed(4_096)));

        var voice = clip.Start();
        var finished = 0;

        voice.AddFinishedHandler(_ => finished++);

        clip.ActiveStream!.Fill();
        TestGraph.Pump(engine.GetContext(), 1);
        clip.ActiveStream.Fill();
        TestGraph.Pump(engine.GetContext(), 1);

        Assert.AreEqual(PlaybackEndReason.Faulted, voice.EndReason, "a fault is a reason, not a silent stop");
        Assert.AreEqual(1, finished, "the handler hears about it, which a stop would not do");
        StringAssert.Contains(voice.Failure ?? string.Empty, "the connection dropped");

        voice.Dispose();
        clip.Dispose();
    }

    [TestMethod]
    public async Task ASeekOnAStreamedVoiceReachesTheDecoderAndLeavesSilenceBehind()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var decoder = new SyntheticDecoder(new float[8_192], rate: Rate);
        var factory = Openable(engine, _ => decoder, out _);
        var clip = await factory.OpenAsync(new TrackingStream(Claimed(8_192)));

        var voice = clip.Start();

        clip.ActiveStream!.Fill();
        TestGraph.Pump(engine.GetContext(), 1);

        voice.Seek(TimeSpan.FromSeconds(0.5));

        // The feeder's half: the decoder is moved and the ring is renumbered, but not yet refilled.
        clip.ActiveStream.Fill();
        TestGraph.Pump(engine.GetContext(), 1);

        Assert.AreEqual(1, decoder.Seeks, "the decoder was asked to move, once");
        Assert.AreEqual(22_050, (int)Math.Round(voice.Position.TotalSeconds * Rate), "the position is where it sought");

        voice.Dispose();
        clip.Dispose();
    }

    [TestMethod]
    public async Task AnOpenCancelledBeforeTheFirstBytesReturnsCancelled()
    {
        // A live stream whose first bytes never arrive: without the token this is a task nobody can
        // abandon, so the assertion is that the open ends as cancelled rather than as nothing.
        using var engine = new AudioEngine(platform: null, manual: true);
        var stream = new NeverDeliveringStream([]);
        using var cancel = new CancellationTokenSource();

        var open = engine.OpenAsync(stream, cancellationToken: cancel.Token);

        Assert.IsTrue(stream.Entered.Wait(TimeSpan.FromSeconds(10)), "the open is inside a read and cannot finish");

        cancel.Cancel();

        var cancelled = false;

        try
        {
            await open;
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Assert.IsTrue(cancelled, "the open returned cancelled rather than hanging");
    }

    [TestMethod]
    public async Task DisposingAClipClosesItsStreamWhichAbortsTheReadInIt()
    {
        // The clause the plan says decides the design: a dispose cannot wait for a read, because .NET
        // cannot interrupt one - so it closes the source, and the read ends on the resulting exception.
        // A dispose that waited would deadlock this test rather than fail it, which is the honest way
        // to assert "does not block" without reading a clock.
        using var engine = new AudioEngine(platform: null, manual: true);
        var stream = new StallingStream(Padding());
        var decoder = new StreamReadingDecoder(stream);
        var factory = new AudioClipFactory(engine, [new ScriptedStreamProvider(_ => decoder)]);

        var clip = await factory.OpenAsync(stream);
        var reader = Feed(decoder, stream);

        clip.Dispose();

        Assert.IsTrue(reader.Join(TimeSpan.FromSeconds(10)), "the reader was released by the close");
        Assert.IsTrue(stream.Closed, "the clip owned the stream, so disposing the clip closed it");
        Assert.IsTrue(stream.Aborted, "the parked read ended because the stream was closed");
        Assert.IsTrue(decoder.Threw, "and it ended the way a real decode does: by throwing");
    }

    [TestMethod]
    public async Task WithLeaveOpenOnlyClosingTheCallersStreamAbortsTheRead()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var stream = new StallingStream(Padding());
        var decoder = new StreamReadingDecoder(stream);
        var factory = new AudioClipFactory(engine, [new ScriptedStreamProvider(_ => decoder)]);

        var clip = await factory.OpenAsync(stream, new AudioLoadOptions { LeaveOpen = true });
        var reader = Feed(decoder, stream);

        clip.Dispose();

        Assert.IsFalse(reader.Join(TimeSpan.FromMilliseconds(1)), "with LeaveOpen the clip closes nothing, so the read is still parked");
        Assert.IsFalse(stream.Closed, "the caller holds the only lever, and has not used it");
        Assert.IsFalse(stream.Aborted);

        stream.Dispose();

        Assert.IsTrue(reader.Join(TimeSpan.FromSeconds(10)), "closing the caller's own stream is what aborts the read");
        Assert.IsTrue(stream.Aborted);

        reader.Join(TimeSpan.FromSeconds(10));
    }

    /// <summary>The bytes the claim needs, and nothing that would make the read stall before it.</summary>
    private static byte[] Padding()
    {
        var bytes = new byte[AudioClipFactory.HeaderLength];

        ScriptedStreamProvider.Magic.CopyTo(bytes, 0);

        return bytes;
    }

    /// <summary>Runs the read a feeder would, on a thread this test joins.</summary>
    private static Thread Feed(IAudioStreamDecoder decoder, StallingStream stream)
    {
        var scratch = new float[256];
        var reader = new Thread(() =>
        {
            try
            {
                while (decoder.Read(scratch) > 0)
                {
                }
            }
            catch (Exception)
            {
                // The abort reaches the reader as an exception, which is the point of the test.
            }
        })
        {
            IsBackground = true,
            Name = "streamed-clip read stand-in",
        };

        reader.Start();

        Assert.IsTrue(stream.Entered.Wait(TimeSpan.FromSeconds(10)), "the read is parked");

        return reader;
    }

    /// <summary>A decoder that fails on its second read, which is a stream that breaks mid-playback.</summary>
    private sealed class FailingDecoder(IAudioStreamDecoder inner) : IAudioStreamDecoder
    {
        private int _reads;

        public AudioFormat Format => inner.Format;

        public TimeSpan? Duration => inner.Duration;

        public AudioTags Tags => inner.Tags;

        public string Codec => inner.Codec;

        public bool CanSeek => inner.CanSeek;

        public int Read(Span<float> destination)
        {
            if (++_reads > 1)
            {
                throw new IOException("the connection dropped");
            }

            return inner.Read(destination);
        }

        public void Seek(TimeSpan position) => inner.Seek(position);

        public void Dispose() => inner.Dispose();
    }
}
