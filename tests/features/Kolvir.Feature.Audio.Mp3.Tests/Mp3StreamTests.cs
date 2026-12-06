namespace Kolvir.Feature.Audio.Mp3.Tests;

/// <summary>
/// The streaming half of the MP3 package: the same frames, read on demand, with the length taken from
/// the file's own tag rather than from a pass over it.
/// </summary>
/// <remarks>
/// <para>
/// <b>What is compared here, and what is compared elsewhere.</b> These tests compare a streamed decode
/// with a whole one at the decode boundary - the same frames, the same sample count, the same declared
/// length - because that is what this package owns. The rendering equality the plan asks for, a
/// streamed clip sounding sample-for-sample like a loaded one, is asserted in the audio feature's own
/// suite over samples that carry a signal: a fixture built by hand here is silence (this machine has
/// no MPEG encoder), and comparing silence with silence would prove nothing about either path.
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
    public async Task AStreamedDecodeIsTheSameFramesAsALoadedOne()
    {
        const int frames = 40;
        var file = Mp3.VbrWithXing(frames);

        var held = Provider.Create(new MemoryStream(file), null, null);
        var decoder = await Open(file);

        Assert.AreEqual(held.Format, decoder.Format, "the same rate and channels, before a sample is read");
        Assert.AreEqual("MP3", decoder.Codec);

        var streamed = await ReadAll(decoder);

        Assert.AreEqual(held.Buffer.Length, streamed.Length / held.Format.Channels, "the same frame count");
        Assert.AreEqual(held.Buffer.Length, streamed.Length, "and the same sample count");

        for (int sample = 0; sample < streamed.Length; sample++)
        {
            Assert.AreEqual(held.Buffer.GetChannelData(0)[sample], streamed[sample], 0f, $"sample {sample}");
        }

        Assert.AreEqual(held.Duration, decoder.Duration, "both report the length the file declared");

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
    public async Task AStreamWithNoDeclaredLengthReportsNoneRatherThanScanning()
    {
        var file = Mp3.Cbr(40);
        var decoder = await Open(file);

        Assert.IsNull(decoder.Duration, "no tag, no length - and no scan either");

        var streamed = await ReadAll(decoder);

        Assert.AreEqual(40 * Mp3.SamplesPerFrame, streamed.Length, "the audio is all there, whatever the length");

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
