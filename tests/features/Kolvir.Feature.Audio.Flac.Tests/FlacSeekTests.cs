namespace Kolvir.Feature.Audio.Flac.Tests;

/// <summary>
/// Seeking a streamed FLAC, which is a rebuild rather than a reposition: PureFlac cannot be told to
/// move, so the decoder is replaced with one constructed at a frame boundary.
/// </summary>
/// <remarks>
/// <para>
/// <b>What is asserted.</b> A streamed FLAC over a seekable stream can seek. A seek to half a second
/// returns exactly the sample the clip holds at half a second, and the samples after it continue from
/// there - so the rebuild lands on the right frame and the discard lands on the right sample, not
/// merely somewhere near it. A forward-only stream cannot seek and says so. A file with a
/// <c>SEEKTABLE</c> is indexed from it and lands on the same sample as the walk does.
/// </para>
/// <para>
/// <b>The fixtures are built here.</b> 44 frames of 512 samples is 22,528 samples, just over half a
/// second at 44.1 kHz, and every sample is a different value so an off-by-one is a failed assertion
/// rather than a rounding difference.
/// </para>
/// </remarks>
[TestClass]
public sealed class FlacSeekTests
{
    private const int Rate = 44_100;

    private static FlacAudioFormatProvider Provider => FlacAudioFormatProvider.Shared;

    [TestMethod]
    public void AStreamedFlacOverASeekableStreamCanSeek()
    {
        var decoder = Open(Flac.Build(Flac.Counting()));

        using (decoder)
        {
            Assert.IsTrue(decoder.CanSeek, "the source can be repositioned, so the decoder can");
        }
    }

    [TestMethod]
    public void ASeekLandsOnTheExactSampleTheHalfSecondHolds()
    {
        // Seeking is not "get close": the decoder rebuilds at the frame containing the target and
        // discards the samples before it, so the next sample read is the one at the requested time.
        var samples = Flac.Counting();
        var decoder = Open(Flac.Build(samples));
        int target = Rate / 2;

        using (decoder)
        {
            decoder.Seek(TimeSpan.FromSeconds(0.5));

            var after = new float[64];
            int read = decoder.Read(after);

            Assert.AreEqual(64, read);

            for (int at = 0; at < read; at++)
            {
                Assert.AreEqual(
                    samples[target + at] / 32768f,
                    after[at],
                    0f,
                    $"sample {target + at} is the sample half a second in");
            }
        }
    }

    [TestMethod]
    public void ASeekBackwardsLandsExactlyAsAForwardOne()
    {
        // The rebuild does not care which way the move is, which is the property a scrubber drag relies
        // on: the same target gives the same samples from either direction.
        var samples = Flac.Counting();
        var decoder = Open(Flac.Build(samples));
        int target = Rate / 4;

        using (decoder)
        {
            decoder.Seek(TimeSpan.FromSeconds(0.9));
            decoder.Read(new float[1_024]);

            decoder.Seek(TimeSpan.FromSeconds(0.25));

            var after = new float[32];

            Assert.AreEqual(32, decoder.Read(after));
            Assert.AreEqual(samples[target] / 32768f, after[0], 0f, "the same sample as a forward seek");
        }
    }

    [TestMethod]
    public void ASeekTableIsIndexedAndLandsOnTheSameSample()
    {
        // The same samples, the same target, and a file that says where its frames are: the answer must
        // be identical, because a seek table is a shortcut to the frame and not a different contract.
        var samples = Flac.Counting();

        // That the table was parsed at all is asserted directly, since a seek that ignored it would
        // still land correctly by walking - and then this test would prove nothing about the table.
        var withTable = new MemoryStream(Flac.Build(samples, seekEvery: 4));

        var index = FlacSeekIndex.Read(withTable);

        Assert.IsNotNull(index);
        Assert.AreEqual(11, index.Points.Count, "44 frames with a point every four is eleven points");
        Assert.AreEqual(0L, index.Points[0].Sample);
        Assert.AreEqual((long)Flac.BlockSize * 4, index.Points[1].Sample);

        withTable.Position = 0;

        var decoder = Open(withTable.ToArray());
        int target = Rate / 2;

        using (decoder)
        {
            decoder.Seek(TimeSpan.FromSeconds(0.5));

            var after = new float[32];

            Assert.AreEqual(32, decoder.Read(after));

            for (int at = 0; at < after.Length; at++)
            {
                Assert.AreEqual(samples[target + at] / 32768f, after[at], 0f, $"sample {target + at}");
            }
        }
    }

    [TestMethod]
    public void ASeekTableCostsNoProbesAtAll()
    {
        // The proof that the table was used rather than fallen through: a file with one answers without
        // validating a single frame header, and one without it has to probe.
        var samples = Flac.Counting();

        var withTable = FlacSeekIndex.Read(new MemoryStream(Flac.Build(samples, seekEvery: 4)))!;
        var byTable = new MemoryStream(Flac.Build(samples, seekEvery: 4));

        Assert.IsTrue(withTable.TryLocate(byTable, Rate / 2, out long offset, out long start));

        Assert.AreEqual(0, withTable.Probes, "a seek table answers without probing");
        Assert.IsTrue(start <= Rate / 2, "and the frame it names is at or before the target");
        Assert.AreEqual(0L, start % Flac.BlockSize, "on a frame boundary");

        var withoutTable = FlacSeekIndex.Read(new MemoryStream(Flac.Build(samples)))!;
        var byProbe = new MemoryStream(Flac.Build(samples));

        Assert.IsTrue(withoutTable.TryLocate(byProbe, Rate / 2, out _, out _));
        Assert.IsTrue(withoutTable.Probes > 0, "without a table the frames have to be found");
        Assert.IsTrue(withoutTable.Probes <= 4, $"and an estimate lands close ({withoutTable.Probes} probes)");
    }

    [TestMethod]
    public void RepeatedSeeksConvergeBecauseTheProbesAreCached()
    {
        // A scrubber drag is many seeks a fraction of a second apart. Each probe is an exact pair, so the
        // second seek near the first costs one or two probes rather than starting the search again.
        var samples = Flac.Counting(88);
        var index = FlacSeekIndex.Read(new MemoryStream(Flac.Build(samples)))!;
        var stream = new MemoryStream(Flac.Build(samples));

        Assert.IsTrue(index.TryLocate(stream, Rate / 2, out _, out _));
        int first = index.Probes;

        Assert.IsTrue(index.TryLocate(stream, (Rate / 2) + 900, out _, out _));
        int second = index.Probes;

        Assert.IsTrue(index.TryLocate(stream, (Rate / 2) + 1_800, out _, out _));
        int third = index.Probes;

        Assert.IsTrue(
            second <= first && third <= Math.Max(second, 2),
            $"a nearby seek is cheaper than the first ({first}, {second}, {third} probes)");
    }

    [TestMethod]
    public void AForwardOnlyFlacStreamCannotSeekAndSaysSo()
    {
        var decoder = Open(Flac.Build(Flac.Counting(8)), forwardOnly: true);

        using (decoder)
        {
            Assert.IsFalse(decoder.CanSeek, "there is nothing to reposition on a forward-only stream");

            var block = new float[1_024];
            int read = decoder.Read(block);

            Assert.IsTrue(read > 0, "and it still decodes");
            Assert.AreEqual(Flac.Counting(8)[0] / 32768f, block[0], 0f, "from the first sample of the file");

            Assert.ThrowsExactly<NotSupportedException>(
                () => decoder.Seek(TimeSpan.FromSeconds(0.5)),
                "a seek it cannot perform throws rather than lying");
        }
    }

    [TestMethod]
    public void ASeekPastTheEndStopsAtTheLastSampleRatherThanThrowing()
    {
        var samples = Flac.Counting();
        var decoder = Open(Flac.Build(samples));

        using (decoder)
        {
            decoder.Seek(TimeSpan.FromHours(1));

            var after = new float[16];

            // The clip clamps a seek to what it has, so the last block is decoded and the stream ends;
            // either a few samples or an immediate end is correct, and a throw is not.
            int read = decoder.Read(after);

            Assert.IsTrue(read >= 0 && read < after.Length, $"the stream ends rather than overruns ({read})");
        }
    }

    [TestMethod]
    public void ABackwardSeekCostsTheFrameItLandsOnRatherThanTheTail()
    {
        // Copying the rest of the file into memory on every seek is the defect this asserts against: it
        // reads the same samples the quick version does, so only a cost assertion can tell them apart.
        // A seek from ninety percent to ten percent of an eight-megabyte file reads about 7.4 MB when
        // the tail is copied and a couple of hundred kilobytes when it is wrapped, and the counting
        // stream below refuses to let the difference hide.
        var samples = Flac.Counting(8_000);
        var counting = new CountingStream(Flac.Build(samples));

        using var decoder = Provider.OpenAsync(counting, null, null, CancellationToken.None)
            .AsTask()
            .GetAwaiter()
            .GetResult();

        // Named positions rather than fractions of a duration, so the sample this asserts against is the
        // one the seek lands on and not a rounding apart from it.
        int tenth = samples.Length / 10;
        int nineteenth = samples.Length * 9 / 10;

        decoder.Seek(TimeSpan.FromSeconds(nineteenth / (double)Rate));
        decoder.Read(new float[1_024]);

        counting.Reset();
        counting.Budget = 512 * 1024;

        long before = GC.GetAllocatedBytesForCurrentThread();

        decoder.Seek(TimeSpan.FromSeconds(tenth / (double)Rate));

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        int target = tenth;
        var after = new float[64];

        Assert.AreEqual(64, decoder.Read(after), "the seek leaves the decoder reading");
        Assert.AreEqual(samples[target] / 32768f, after[0], 0f, $"and on the sample at {target}");

        Assert.IsTrue(
            counting.BytesRead < 512 * 1024,
            $"a backward seek reads the frame it lands on, not the tail ({counting.BytesRead} bytes)");

        Assert.IsTrue(
            allocated < 512 * 1024,
            $"and it does not allocate the tail either ({allocated} bytes)");
    }

    [TestMethod]
    public void AFileStreamSeeksBothWaysRepeatedlyAndStaysExact()
    {
        // The app's conditions rather than the tidiest ones: a FileStream instead of a MemoryStream,
        // frame bodies that look like compressed audio, no seek table, and the sequence a scrubber
        // actually makes - seeks in both directions with reads in between - because "one forward seek
        // then one backward one" is the case that already worked.
        var samples = Flac.Noise(400);
        var path = Path.Combine(Path.GetTempPath(), $"kolvir-seek-{Environment.ProcessId}.flac");

        File.WriteAllBytes(path, Flac.Build(samples));

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var decoder = Provider.OpenAsync(stream, null, null, CancellationToken.None)
                .AsTask()
                .GetAwaiter()
                .GetResult();

            foreach (double seconds in new[] { 2.0, 0.5, 3.0, 0.1, 4.0, 0.25, 1.5 })
            {
                decoder.Seek(TimeSpan.FromSeconds(seconds));

                var block = new float[64];

                Assert.AreEqual(64, decoder.Read(block), $"the seek to {seconds}s leaves it reading");

                int target = (int)Math.Round(seconds * Rate);

                for (int at = 0; at < block.Length; at++)
                {
                    Assert.AreEqual(
                        samples[target + at] / 32768f,
                        block[at],
                        0f,
                        $"sample {target + at} after seeking to {seconds}s");
                }
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>A stream that counts what is read from it, and refuses to be read past a budget.</summary>
    private sealed class CountingStream(byte[] data) : MemoryStream(data, writable: false)
    {
        /// <summary>How many bytes have been read since the last <see cref="Reset"/>.</summary>
        public long BytesRead { get; private set; }

        /// <summary>A ceiling that throws rather than let an implementation copy the whole stream.</summary>
        public long Budget { get; set; } = long.MaxValue;

        /// <summary>Forgets what was read, which is how "after the seek returns" is measured.</summary>
        public void Reset()
        {
            BytesRead = 0;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = base.Read(buffer, offset, count);

            Charge(read);

            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            int read = base.Read(buffer);

            Charge(read);

            return read;
        }

        public override int ReadByte()
        {
            int value = base.ReadByte();

            Charge(value < 0 ? 0 : 1);

            return value;
        }

        private void Charge(int read)
        {
            BytesRead += read;

            if (BytesRead > Budget)
            {
                throw new InvalidOperationException(
                    $"The stream was read {BytesRead} bytes past its budget of {Budget}: a seek is copying it.");
            }
        }
    }

    private static IAudioStreamDecoder Open(byte[] file, bool forwardOnly = false)
    {
        Stream stream = forwardOnly ? new ForwardOnlyStream(file) : new MemoryStream(file);

        return Provider.OpenAsync(stream, null, null, CancellationToken.None)
            .AsTask()
            .GetAwaiter()
            .GetResult();
    }

    /// <summary>A stream that can be read once and never repositioned, which is what a live source is.</summary>
    private sealed class ForwardOnlyStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException("The stream cannot seek.");

        public override long Position
        {
            get => base.Position;
            set => throw new NotSupportedException("The stream cannot seek.");
        }

        public override long Seek(long offset, SeekOrigin loc) =>
            throw new NotSupportedException("The stream cannot seek.");
    }
}
