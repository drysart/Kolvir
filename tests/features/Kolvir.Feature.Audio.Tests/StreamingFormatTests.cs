using System.Buffers.Binary;
using System.Text;

namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The regression tests for "every clip streams": a WAV larger than the old decoded-size limit opens
/// and plays, the path overload delegates and still closes its file, and both uncompressed stream
/// decoders report their duration and seek by arithmetic.
/// </summary>
/// <remarks>
/// The large fixture is generated rather than committed: its data chunk is 72 MiB of silence, which
/// decodes to 144 MiB - comfortably past the 64 MiB the removed buffered path refused - and costs
/// the test no memory at all.
/// </remarks>
[TestClass]
public sealed class StreamingFormatTests
{
    private const int FramesPerBlock = AudioGraphConstants.QuantaPerBlock * AudioGraphConstants.FramesPerQuantum;

    [TestMethod]
    public async Task AWavBeyondTheOldBufferLimitOpensStreamsAndPlays()
    {
        const int dataBytes = 72 * 1024 * 1024;   // 16-bit stereo: 144 MiB of decoded float32.
        using var stream = new GeneratedWavStream(dataBytes);
        using var engine = new AudioEngine(platform: null, manual: true);

        using var clip = await engine.OpenAsync(stream);

        Assert.AreEqual("WAV", clip.Codec);
        Assert.AreEqual(48_000, clip.SampleRate);
        Assert.AreEqual(2, clip.Channels);
        Assert.IsTrue(clip.CanSeek, "a generated file can be repositioned");

        long frames = dataBytes / (2 * sizeof(short));

        Assert.AreEqual(TimeSpan.FromSeconds((double)frames / 48_000), clip.Duration);

        using var voice = clip.Start();
        var context = engine.GetContext();

        clip.ActiveStream!.Fill();
        TestGraph.Pump(context, 1);

        Assert.IsTrue(voice.Position > TimeSpan.Zero, "the clip played from its stream");
        Assert.AreEqual(0L, clip.ActiveStream.Underruns, "the ring never ran dry");
    }

    [TestMethod]
    public async Task OpenFromPathAsyncDelegatesAndClosesItsFile()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var path = Path.Combine(Path.GetTempPath(), $"kolvir-stream-{Guid.NewGuid():N}.wav");

        try
        {
            File.WriteAllBytes(path, Wav.Pcm(new short[800], sampleRate: 8000));

            using (var clip = await engine.OpenFromPathAsync(path))
            {
                Assert.AreEqual("WAV", clip.Codec);
                Assert.AreEqual(TimeSpan.FromMilliseconds(100), clip.Duration);
                Assert.IsTrue(clip.CanSeek, "the file the path overload opened can seek");
            }

            // The clip owned the file, so disposing it released the handle.
            File.Delete(path);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [TestMethod]
    public async Task OpenFromPathAsyncClosesTheFileWhenTheOpenFails()
    {
        using var engine = new AudioEngine(platform: null, manual: true);
        var path = Path.Combine(Path.GetTempPath(), $"kolvir-stream-{Guid.NewGuid():N}.wav");

        try
        {
            File.WriteAllBytes(path, Wav.NotRiff());

            await Assert.ThrowsExactlyAsync<AudioFormatException>(
                () => engine.OpenFromPathAsync(path).AsTask());

            // A failed open never handed the file to a clip, so the overload closed it itself.
            File.Delete(path);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [TestMethod]
    public async Task TheWavStreamDecoderSeeksBothWaysAndKnowsItsDuration()
    {
        var samples = new short[1000];

        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = (short)((i * 32) - 16_000);
        }

        using var stream = new MemoryStream(Wav.Pcm(samples, sampleRate: 8000));
        using var decoder = await WavAudioFormatProvider.Shared.OpenAsync(stream, ".wav", null, CancellationToken.None);

        Assert.AreEqual(TimeSpan.FromSeconds(1000d / 8000), decoder.Duration);
        Assert.IsTrue(decoder.CanSeek);

        var head = new float[200];

        Assert.AreEqual(200, decoder.Read(head));
        Assert.AreEqual(samples[0] / 32768f, head[0], 1e-7);

        decoder.Seek(TimeSpan.FromMilliseconds(50));   // frame 400 at 8 kHz

        var after = new float[100];

        Assert.AreEqual(100, decoder.Read(after));
        Assert.AreEqual(samples[400] / 32768f, after[0], 1e-7, "the seek landed on the frame asked for");

        decoder.Seek(TimeSpan.Zero);

        var again = new float[10];

        Assert.AreEqual(10, decoder.Read(again));
        Assert.AreEqual(samples[0] / 32768f, again[0], 1e-7, "a backward seek returns to the start");
    }

    [TestMethod]
    public async Task TheRawPcmStreamDecoderSeeksBothWaysAndKnowsItsDuration()
    {
        var bytes = new byte[1000 * sizeof(short)];

        for (int i = 0; i < 1000; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * sizeof(short), sizeof(short)), (short)((i * 32) - 16_000));
        }

        var options = new RawPcmOptions
        {
            SampleRate = 8000,
            Channels = 1,
            Encoding = RawPcmEncoding.Int16,
        };

        using (var seekable = await RawPcmFormatProvider.Shared.OpenAsync(new MemoryStream(bytes), null, options, CancellationToken.None))
        {
            Assert.AreEqual(TimeSpan.FromSeconds(1000d / 8000), seekable.Duration);
            Assert.IsTrue(seekable.CanSeek);

            var head = new float[200];

            Assert.AreEqual(200, seekable.Read(head));

            seekable.Seek(TimeSpan.FromMilliseconds(50));

            var after = new float[100];

            Assert.AreEqual(100, seekable.Read(after));
            Assert.AreEqual(
                BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(400 * sizeof(short), sizeof(short))) / 32768f,
                after[0],
                1e-7);

            seekable.Seek(TimeSpan.Zero);

            var again = new float[10];

            Assert.AreEqual(10, seekable.Read(again));
            Assert.AreEqual(
                BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(0, sizeof(short))) / 32768f,
                again[0],
                1e-7);
        }

        using var forward = new ForwardOnlyStream(bytes);
        using var live = await RawPcmFormatProvider.Shared.OpenAsync(forward, null, options, CancellationToken.None);

        Assert.IsFalse(live.CanSeek, "a declaration cannot make a live source seek");
        Assert.IsNull(live.Duration, "a source with no length reports none");
        Assert.ThrowsExactly<NotSupportedException>(() => live.Seek(TimeSpan.Zero));

        var scratch = new float[64];

        Assert.IsTrue(live.Read(scratch) > 0, "the stream still decodes");
    }

    [TestMethod]
    public async Task ALoopedWavWrapsWithNoMissingOrDuplicatedFrames()
    {
        // A ramp that is unique per frame, so a dropped or repeated frame is a different value.
        const int frames = 8000;
        const int rate = 8000;
        var samples = new float[frames];

        for (int frame = 0; frame < frames; frame++)
        {
            samples[frame] = frame / (float)frames;
        }

        var platform = new RecordingPlatform();
        platform.Devices.Add(new PlatformDevice("speakers", "Speakers", IsDefault: true));
        platform.PreferredRate = rate;

        using var engine = new AudioEngine(platform, manual: true);
        using var clip = await engine.OpenAsync(new MemoryStream(Wav.Flats(samples, sampleRate: rate)));
        var context = engine.GetContext();

        using var voice = clip.Start(loop: true);
        var node = clip.ActiveStream!;

        int blocks = ((3 * frames) + FramesPerBlock - 1) / FramesPerBlock;

        for (int block = 0; block < blocks; block++)
        {
            node.Fill();
            TestGraph.Pump(context, 1);
        }

        var played = platform.Sinks[0].Channel(0);

        Assert.AreEqual(0L, node.Underruns, "the reserve covered the wrap, so the ring never ran dry");
        Assert.IsTrue(node.Wraps >= 2, $"the loop wrapped at least twice (wrapped {node.Wraps})");
        Assert.AreEqual(
            node.CapacityFrames - StreamSourceNode.BlockFrames,
            node.LoopReserveFrames,
            "the reserve is the ring's depth less one block - 3 072 frames, 384 ms at 8 kHz - and it was never spent");

        for (int frame = 0; frame < 3 * frames; frame++)
        {
            Assert.AreEqual(
                samples[frame % frames],
                played[frame],
                1e-6f,
                $"frame {frame} is pass frame {frame % frames}: nothing missing, nothing duplicated");
        }
    }

    /// <summary>
    /// A RIFF WAVE file of a declared data-chunk size whose samples are generated on demand, so a
    /// fixture larger than the old buffer limit costs no memory.
    /// </summary>
    private sealed class GeneratedWavStream : Stream
    {
        private readonly byte[] _header;
        private readonly int _dataBytes;
        private long _position;

        public GeneratedWavStream(int dataBytes)
        {
            _dataBytes = dataBytes;
            _header = Header(dataBytes);
        }

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => _header.Length + _dataBytes;

        public override long Position
        {
            get => _position;
            set => _position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            long total = Length;
            int take = (int)Math.Min(buffer.Length, total - _position);

            if (take <= 0)
            {
                return 0;
            }

            long start = _position;
            int headerPart = 0;

            if (start < _header.Length)
            {
                headerPart = (int)Math.Min(take, _header.Length - start);
                _header.AsSpan((int)start, headerPart).CopyTo(buffer);
            }

            buffer.Slice(headerPart, take - headerPart).Clear();
            _position += take;

            return take;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                _ => Length + offset,
            };

            _position = Math.Clamp(target, 0, Length);

            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException("The stream is read-only.");

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("The stream is read-only.");

        private static byte[] Header(int dataBytes)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);

            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + dataBytes);
            writer.Write(Encoding.ASCII.GetBytes("WAVE"));
            writer.Write(Encoding.ASCII.GetBytes("fmt "));
            writer.Write(16);
            writer.Write((ushort)1);
            writer.Write((ushort)2);
            writer.Write(48_000);
            writer.Write(48_000 * 2 * 2);
            writer.Write((ushort)(2 * 2));
            writer.Write((ushort)16);
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(dataBytes);

            return stream.ToArray();
        }
    }
}
