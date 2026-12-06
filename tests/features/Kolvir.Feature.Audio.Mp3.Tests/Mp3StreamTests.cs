namespace Kolvir.Feature.Audio.Mp3.Tests;

/// <summary>
/// The streaming half of the MP3 package: the same frames, read on demand, with the length taken from
/// the file's own tag rather than from a pass over it.
/// </summary>
/// <remarks>
/// <para>
/// <b>What is compared here, and what is compared elsewhere.</b> These tests compare the decoder's
/// declared length with what its frames actually produce, and the frames of a second pass after a
/// seek with the first - because that is what this package owns. The rendering equality of a loop
/// junction, including the reserve that covers a wrap, is asserted in the audio feature's own suite
/// over samples that carry a signal: a fixture built by hand here is silence (this machine has no
/// MPEG encoder), and comparing silence with silence would prove nothing about either path.
/// </para>
/// <para>
/// The provider is driven through its public methods rather than through a factory, as the rest of
/// this suite does: a factory needs an engine, and an engine is the feature's rather than the
/// package's.
/// </para>
/// </remarks>
[TestClass]
public sealed class Mp3StreamTests
{
    private static Mp3AudioFormatProvider Provider => Mp3AudioFormatProvider.Shared;

    [TestMethod]
    public async Task ASeekBackToTheStartIsExactAndCheaperThanTheLoopReserve()
    {
        // The MP3 half of the loop junction. The frames after a seek are the same frames, and the
        // seek plus one block of refill is the cost the wrap has to cover. The reserve is the ring's
        // depth less one block - 0.5 s at this rate - and the measurement has to sit under it.
        const int frames = 200;
        const int rate = 48_000;
        var file = Mp3.Cbr(frames, sampleRate: rate);
        var decoder = await Open(file);

        var first = await ReadAll(decoder);

        Assert.AreEqual(frames * Mp3.SamplesPerFrame, first.Length);

        // The elapsed time is the quantity under test: what a wrap's seek and refill really cost,
        // against a reserve expressed in audio time. It is decoder CPU work, so there is no clock to
        // inject in its place.
        // wall-clock-exempt: the seek cost is what is being measured
        var clock = System.Diagnostics.Stopwatch.StartNew();

        decoder.Seek(TimeSpan.Zero);
        _ = decoder.Read(new float[4_096]);

        clock.Stop();

        // Rewind again so the content comparison starts from the same place as the first pass.
        decoder.Seek(TimeSpan.Zero);

        var second = await ReadAll(decoder);

        Assert.AreEqual(first.Length, second.Length, "a wrap neither drops nor repeats frames");

        for (int sample = 0; sample < first.Length; sample++)
        {
            Assert.AreEqual(first[sample], second[sample], 0f, $"sample {sample}");
        }

        // The ring holds half a second at this rate and the feeder stops one block short of full.
        var reserve = TimeSpan.FromSeconds((24_000d - 1_024d) / rate);

        Assert.IsTrue(
            clock.Elapsed < reserve,
            $"the seek and refill took {clock.ElapsedMilliseconds} ms, under the {reserve.TotalMilliseconds:0} ms reserve");

        decoder.Dispose();
    }

    [TestMethod]
    public async Task TheStreamedDurationIsTheDeclaredCountAndNotAScanOfTheFramesThatFollow()
    {
        // The header claims a thousand frames and forty follow. A decoder that believed the header
        // reports a thousand; one that walked the stream would report forty. The stream is required to
        // believe it, because walking the stream is the whole cost this path exists to avoid.
        var file = Mp3.VbrWithXing(audioFrames: 40, declaredFrames: 1_000);
        var decoder = await Open(file);

        Assert.AreEqual(
            TimeSpan.FromSeconds((double)(1_000 * Mp3.SamplesPerFrame) / 44_100),
            decoder.Duration,
            "the declaration is the answer, and nothing was decoded to find it");

        decoder.Dispose();
    }

    [TestMethod]
    public async Task ATaglessCbrStreamReportsTheLengthItsFramesAdd()
    {
        // 48 kHz, where every bitrate in the table divides into a whole frame: a frame of 128 kbit/s at
        // 48 kHz is 384 bytes with no padding, so the file's length over a frame's length is its frame
        // count and the arithmetic lands exactly on the sample count. This is what a browser shows for
        // a tagless constant-bitrate file, and it is not a scan: four frame headers are read.
        const int frames = 40;
        var file = Mp3.Cbr(frames, sampleRate: 48_000);
        var decoder = await Open(file);

        Assert.AreEqual(
            TimeSpan.FromSeconds((double)(frames * Mp3.SamplesPerFrame) / 48_000),
            decoder.Duration,
            "no tag, but the file is constant-bitrate, so its length is its duration");

        var streamed = await ReadAll(decoder);

        Assert.AreEqual(frames * Mp3.SamplesPerFrame, streamed.Length, "and the audio is all there");

        decoder.Dispose();
    }

    [TestMethod]
    public async Task TheShapeOfFileThatPromptedThisIsMeasuredExactly()
    {
        // 320 kbit/s, 48 kHz, stereo, no tag: a frame of 960 bytes and 1152 samples, 6169 of them. That
        // is 5,922,240 bytes, and the two routes to the length agree exactly - 5,922,240 bytes times
        // eight over 320,000 bits a second, and 6169 frames of 1152 samples at 48 kHz, both 148.056 s.
        // This is the file a browser shows a duration for and this package used to report as unknown.
        const int frames = 6_169;
        var file = Mp3.Cbr(frames, sampleRate: 48_000, stereo: true, bitrateIndex: 14);

        Assert.AreEqual(5_922_240, file.Length, "6169 frames of 960 bytes");

        var decoder = await Open(file);

        Assert.AreEqual(148.056, decoder.Duration!.Value.TotalSeconds, 1e-9);
        Assert.AreEqual(
            TimeSpan.FromSeconds((double)(frames * Mp3.SamplesPerFrame) / 48_000),
            decoder.Duration,
            "the arithmetic lands on the sample count, not near it");

        decoder.Dispose();
    }

    [TestMethod]
    public async Task ATaglessVbrStreamReportsNoLengthRatherThanScanning()
    {
        // The frames alternate between two bitrates, so their total is not a whole number of frames of
        // the first one's length and the last frame is a different size - the two checks that make the
        // constant-bitrate arithmetic arithmetic rather than a guess about file size.
        var file = Mp3.VbrWithoutXing(25);
        var decoder = await Open(file);

        Assert.IsNull(decoder.Duration, "a variable-bitrate file with no tag has no length to divide");

        var streamed = await ReadAll(decoder);

        Assert.AreEqual(25 * Mp3.SamplesPerFrame, streamed.Length, "the audio is all there, whatever the length");

        decoder.Dispose();
    }

    [TestMethod]
    public async Task AStreamThatCannotSeekReportsNoLengthBecauseThereIsNothingToDivide()
    {
        // The same constant-bitrate bytes through a stream with no length and no way back: the
        // measurement needs both, so the answer is null rather than a different one.
        var file = Mp3.Cbr(20, sampleRate: 48_000);
        var decoder = await Open(file, forwardOnly: true);

        Assert.IsFalse(decoder.CanSeek);
        Assert.IsNull(decoder.Duration, "a stream that cannot be measured is not measured");

        Assert.AreEqual(20 * Mp3.SamplesPerFrame, (await ReadAll(decoder)).Length);

        decoder.Dispose();
    }

    [TestMethod]
    public async Task ACbrStreamThatIsNotAWholeNumberOfFramesReportsNoLength()
    {
        // Three bytes past the last frame: a length that is not a multiple of the frame length is the
        // divisibility check failing, and the honest answer is that this cannot be measured.
        var file = Mp3.Cbr(20, sampleRate: 48_000);
        var decoder = await Open([.. file, 0x00, 0x00, 0x00]);

        Assert.IsNull(decoder.Duration, "the audio region is not a whole number of frames");

        decoder.Dispose();
    }

    [TestMethod]
    public async Task AStreamThatCannotSeekSaysSoAndStillDecodes()
    {
        var file = Mp3.Cbr(10);
        var decoder = await Open(file, forwardOnly: true);

        Assert.IsFalse(decoder.CanSeek, "the decoder's answer is a fact about its stream");

        var streamed = await ReadAll(decoder);

        Assert.AreEqual(10 * Mp3.SamplesPerFrame, streamed.Length);

        Assert.ThrowsExactly<NotSupportedException>(() => decoder.Seek(TimeSpan.Zero));

        decoder.Dispose();
    }

    [TestMethod]
    public async Task ASeekLandsWithinOneFrameAndLeavesTheRestOfTheStream()
    {
        const int frames = 40;
        var file = Mp3.Cbr(frames);
        var decoder = await Open(file);

        // Ten frames in, which is a frame boundary because MPEG-1 Layer III is 1152 samples a frame.
        const int skip = 10;
        decoder.Seek(TimeSpan.FromSeconds((double)(skip * Mp3.SamplesPerFrame) / 44_100));

        var streamed = await ReadAll(decoder);
        int expected = (frames - skip) * Mp3.SamplesPerFrame;

        // The move happens, and it lands on a frame boundary rather than on the sample asked for:
        // MPEG frames carry their own decoding history, so a seek decodes the frame it lands in and
        // starts there. That quantisation is the "compressed-seek granularity" the plan names as a
        // risk, and one frame either way is what it costs.
        Assert.IsTrue(
            Math.Abs(streamed.Length - expected) <= Mp3.SamplesPerFrame,
            $"a seek lands within one frame of the target: asked for {expected} samples, got {streamed.Length}");

        Assert.IsLessThan(frames * Mp3.SamplesPerFrame, streamed.Length, "the seek actually moved the decoder");

        decoder.Dispose();
    }

    [TestMethod]
    public async Task AnOpenOverBytesWithNoFrameInThemIsRefused()
    {
        // The claim accepted the tag, and the frames behind it are not there: that is the case the
        // open has to refuse rather than hand to NLayer as a stream of nothing.
        var file = Mp3.WithId3v2(Mp3.NotMp3());
        var stream = new MemoryStream(file);

        var failure = await Assert.ThrowsExactlyAsync<AudioFormatException>(
            async () => await Provider.OpenAsync(stream, null, null, CancellationToken.None));

        StringAssert.Contains(failure.Message, "MP3");
    }

    private static async Task<IAudioStreamDecoder> Open(byte[] file, bool forwardOnly = false)
    {
        var stream = forwardOnly ? (Stream)new ForwardOnly(file) : new MemoryStream(file);

        return await Provider.OpenAsync(stream, ".mp3", null, CancellationToken.None);
    }

    private static async Task<float[]> ReadAll(IAudioStreamDecoder decoder)
    {
        var all = new List<float>();
        var scratch = new float[4_096];

        while (true)
        {
            int read = decoder.Read(scratch);

            if (read <= 0)
            {
                return [.. all];
            }

            all.AddRange(scratch.AsSpan(0, read).ToArray());
        }
    }

    /// <summary>A stream the decoder can read but not rewind, which is what a live source is.</summary>
    private sealed class ForwardOnly(byte[] data) : Stream
    {
        private readonly byte[] _data = data;
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException("The stream cannot seek.");

        public override long Position
        {
            get => throw new NotSupportedException("The stream cannot seek.");
            set => throw new NotSupportedException("The stream cannot seek.");
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int take = Math.Min(Math.Min(count, 401), _data.Length - _position);

            if (take <= 0)
            {
                return 0;
            }

            Array.Copy(_data, _position, buffer, offset, take);
            _position += take;

            return take;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException("The stream cannot seek.");

        public override void SetLength(long value) => throw new NotSupportedException("The stream is read-only.");

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("The stream is read-only.");
    }
}
