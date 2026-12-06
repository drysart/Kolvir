namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The streaming source node: what it plays, what it does when the decoder has not caught up, how it
/// seeks, and the guarantee that it never resamples a stream differently from a buffer.
/// </summary>
/// <remarks>
/// <para>
/// <b>No test here starts a feeder thread.</b> Every node is built with the feeding mode off and is
/// filled by the test between quanta, which is exactly what the feeder thread does in a loop - the
/// node's <c>Fill</c> step is shared between the two paths, so a test drives the same code a
/// production build runs and nothing depends on how fast the machine is.
/// </para>
/// <para>
/// The render assertions step the graph by hand, so a result is a value rather than a race.
/// </para>
/// </remarks>
[TestClass]
public sealed class StreamSourceNodeTests
{
    private const int Rate = 44_100;

    /// <summary>A ramp that stays exactly representable in float, so interpolation can be asserted exactly.</summary>
    private static float[] Ramp(int frames)
    {
        var samples = new float[frames];

        for (int frame = 0; frame < frames; frame++)
        {
            samples[frame] = (frame % 512) / 512f;
        }

        return samples;
    }

    [TestMethod]
    public void TheRingIsBoundedSoAFeederCannotDecodeTheWholeStream()
    {
        // The bound is the ring, not the file: filling without consuming has to stop at the ring's
        // capacity, which is what makes a stream of any length playable in fixed memory.
        var (context, _) = TestGraph.Realtime(Rate);
        using (context)
        {
            var decoder = new SyntheticDecoder(Ramp(1_000_000), rate: Rate);
            var node = new StreamSourceNode(context, decoder, thread: false);
            node.Connect(context.Destination);
            node.Start();

            for (int fill = 0; fill < 200; fill++)
            {
                node.Fill();
            }

            int capacity = node.CapacityFrames;

            Assert.AreEqual(capacity, decoder.Position, "the feeder stopped exactly when the ring was full");
            Assert.IsTrue(capacity < 100_000, $"the ring holds about half a second, not the file ({capacity} frames)");

            node.Dispose();
        }
    }

    [TestMethod]
    public void AnUnderrunWritesZerosAndCountsItAndNeverBlocks()
    {
        // The stated trade: when the decoder is behind, the render thread plays what it has, leaves
        // the rest silent and counts it. It does not wait - and this test completing at all is the
        // assertion that it did not.
        var (context, sink) = TestGraph.Realtime(Rate);
        using (context)
        {
            var samples = Ramp(200);
            var decoder = new SyntheticDecoder(samples, rate: Rate);
            var node = new StreamSourceNode(context, decoder, thread: false);
            node.Connect(context.Destination);
            node.Start();

            node.Fill();
            context.ResumeAsync().GetAwaiter().GetResult();
            TestGraph.Pump(context, 2);

            var played = sink.Floats();

            Assert.AreEqual(512, played.Length);

            for (int frame = 0; frame < 200; frame++)
            {
                Assert.AreEqual(samples[frame], played[frame], 0f, $"frame {frame} is the decoded sample");
            }

            for (int frame = 200; frame < 512; frame++)
            {
                Assert.AreEqual(0f, played[frame], 0f, $"frame {frame} is the underrun's silence");
            }

            Assert.AreEqual(3, node.Underruns, "one quantum was partly dry and two were silent entirely");
            Assert.IsTrue(node.IsBuffering, "the last quantum played silence for want of frames");

            node.Dispose();
        }
    }

    [TestMethod]
    public void AStreamAtADifferentRateIsResampledExactlyAsABufferIs()
    {
        // The plan's rule: a 48 kHz stream in a 44.1 kHz context must land on the same samples a 48 kHz
        // buffer does. Asserted sample for sample rather than "close", because the two nodes are
        // supposed to be one interpolation in two places.
        const int sourceRate = 48_000;
        var samples = Ramp(9_600);

        var streamed = RenderStream(context => new StreamSourceNode(context, new SyntheticDecoder(samples, rate: sourceRate), thread: false));
        var buffered = RenderBuffer(samples, sourceRate);

        Assert.AreEqual(buffered.Length, streamed.Length);

        for (int frame = 0; frame < buffered.Length; frame++)
        {
            Assert.AreEqual(buffered[frame], streamed[frame], 0f, $"frame {frame}");
        }

        Assert.IsTrue(streamed[^1] != 0f, "the stream was actually resampled rather than left empty");
    }

    [TestMethod]
    public void AStereoStreamKeepsBothChannelsAtTheDestinationAtEitherRate()
    {
        // The same assertion as the buffer source's, through the node the demo plays, and at the rate
        // where a resampler that read interleaved frames as contiguous per-channel samples would mix
        // L into R: one fractional position, one plane at a time. A constant per plane therefore
        // survives 48 kHz -> 44.1 kHz exactly, which no interleaved-as-contiguous read can do.
        foreach (int contextRate in new[] { 48_000, 44_100 })
        {
            var (context, sink) = TestGraph.Realtime(contextRate, channels: 2);
            using (context)
            {
                const int sourceRate = 48_000;
                var interleaved = new float[4_096 * 2];

                for (int sample = 0; sample < interleaved.Length; sample += 2)
                {
                    interleaved[sample] = 0.5f;
                    interleaved[sample + 1] = -0.25f;
                }

                var decoder = new SyntheticDecoder(interleaved, channels: 2, rate: sourceRate);
                var node = new StreamSourceNode(context, decoder, thread: false);

                node.Connect(context.Destination);
                node.Start();
                context.ResumeAsync().GetAwaiter().GetResult();

                for (int block = 0; block < 4; block++)
                {
                    node.Fill();
                    TestGraph.Pump(context, 1);
                }

                var left = sink.Channel(0);
                var right = sink.Channel(1);

                Assert.AreEqual(0.5f, left[^1], 1e-6f, $"the left plane stays left at {contextRate} Hz");
                Assert.AreEqual(-0.25f, right[^1], 1e-6f, $"and the right plane stays right at {contextRate} Hz");

                node.Dispose();
            }
        }
    }

    [TestMethod]
    public void ASeekPlaysSilenceUntilTheRefillAndThenTheFrameItAskedFor()
    {
        // The command the plan describes: the render thread plays silence while the feeder seeks and
        // refills, and the frame after the gap is the one the seek asked for.
        var (context, sink) = TestGraph.Realtime(Rate);
        using (context)
        {
            var samples = Ramp(8_192);
            var decoder = new SyntheticDecoder(samples, rate: Rate);
            var node = new StreamSourceNode(context, decoder, thread: false);
            node.Connect(context.Destination);
            node.Start();

            node.Fill();
            context.ResumeAsync().GetAwaiter().GetResult();
            TestGraph.Pump(context, 1);

            const int target = 1_000;
            node.Seek(TimeSpan.FromSeconds((double)target / Rate));

            // The feeder's half of the seek, then a quantum that has nothing to play.
            node.Fill();
            TestGraph.Pump(context, 1);

            // And the refill.
            node.Fill();
            TestGraph.Pump(context, 1);

            var played = sink.Floats();

            Assert.AreEqual(768, played.Length, "three blocks were rendered");

            for (int frame = 256; frame < 512; frame++)
            {
                Assert.AreEqual(0f, played[frame], 0f, $"frame {frame} of the gap is silence");
            }

            for (int frame = 0; frame < 256; frame++)
            {
                Assert.AreEqual(samples[frame], played[frame], 0f, $"frame {frame} of the first block");
            }

            for (int frame = 512; frame < 768; frame++)
            {
                int expected = target + (frame - 512);

                Assert.AreEqual(samples[expected % samples.Length], played[frame], 0f, $"frame {frame} follows the seek");
            }

            Assert.AreEqual(1, decoder.Seeks, "the decoder was asked once, by the feeder");
        }
    }

    [TestMethod]
    public void ASeekBackwardsPlaysTheFrameItAskedForRatherThanTheOneItLeft()
    {
        // The same command as a forward seek, in the direction that has a ring position to renumber
        // downwards: the decoder moves back, the ring is renumbered at the target, and the quantum after
        // the refill is the frame the seek asked for. A node that renumbered forwards only would play
        // silence here, which a decoder-level test cannot see.
        var (context, sink) = TestGraph.Realtime(Rate);
        using (context)
        {
            var samples = Ramp(8_192);
            var decoder = new SyntheticDecoder(samples, rate: Rate);
            var node = new StreamSourceNode(context, decoder, thread: false);
            node.Connect(context.Destination);
            node.Start();

            context.ResumeAsync().GetAwaiter().GetResult();

            // Play a while first, so the read position is well ahead of where the seek lands.
            for (int at = 0; at < 6; at++)
            {
                node.Fill();
                TestGraph.Pump(context, 1);
            }

            const int target = 700;
            node.Seek(TimeSpan.FromSeconds((double)target / Rate));

            node.Fill();
            TestGraph.Pump(context, 1);

            node.Fill();
            TestGraph.Pump(context, 1);

            var played = sink.Floats();
            int last = played.Length - 256;

            for (int frame = last; frame < played.Length; frame++)
            {
                int expected = target + (frame - last);

                Assert.AreEqual(samples[expected], played[frame], 0f, $"frame {frame} follows the backwards seek");
            }

            Assert.AreEqual(1, decoder.Seeks, "the decoder was asked once, by the feeder");
        }
    }

    [TestMethod]
    public void AStreamEndsAtItsLastFrameAndRaisesEndedOnce()
    {
        var (context, sink) = TestGraph.Realtime(Rate);
        using (context)
        {
            var samples = Ramp(300);
            var decoder = new SyntheticDecoder(samples, rate: Rate);
            var node = new StreamSourceNode(context, decoder, thread: false);
            var ended = 0;

            node.Ended += () => ended++;
            node.Connect(context.Destination);
            node.Start();

            node.Fill();
            context.ResumeAsync().GetAwaiter().GetResult();
            TestGraph.Pump(context, 2);

            Assert.AreEqual(0, ended, "the ring has not played out yet");

            // The read that learns there is nothing more, then the quantum that plays the end.
            node.Fill();
            TestGraph.Pump(context, 2);

            Assert.AreEqual(1, ended, "the end is raised once");

            var played = sink.Floats();

            for (int frame = 0; frame < 300; frame++)
            {
                Assert.AreEqual(samples[frame], played[frame], 0f, $"frame {frame}");
            }

            Assert.AreEqual(300, node.FramesPlayed, "the node reports the frames it handed to the graph");
            Assert.IsFalse(node.Faulted, "reaching the end is not a fault");

            node.Dispose();
        }
    }

    [TestMethod]
    public void AStreamThatCannotBeSeekedIgnoresASeekRatherThanThrowing()
    {
        // A slider event on a live stream must not throw: the node says it cannot seek, and the seek
        // is a no-op - the same rule the facade follows.
        var (context, sink) = TestGraph.Realtime(Rate);
        using (context)
        {
            var samples = Ramp(4_096);
            var decoder = new SyntheticDecoder(samples, rate: Rate, canSeek: false);
            var node = new StreamSourceNode(context, decoder, thread: false);
            node.Connect(context.Destination);
            node.Start();

            node.Fill();
            context.ResumeAsync().GetAwaiter().GetResult();
            TestGraph.Pump(context, 1);

            Assert.IsFalse(node.CanSeek);

            node.Seek(TimeSpan.FromSeconds(0.5));

            node.Fill();
            TestGraph.Pump(context, 1);

            Assert.AreEqual(0, decoder.Seeks, "nothing asked the decoder to move");
            Assert.AreEqual(samples[256], sink.Floats()[256], 0f, "the stream carried on where it was");
        }
    }

    [TestMethod]
    public void ADecoderThatThrowsMidStreamFaultsTheNodeInsteadOfKillingTheRenderThread()
    {
        var (context, sink) = TestGraph.Realtime(Rate);
        using (context)
        {
            var decoder = new FallingDecoder(Ramp(4_096), failAfterReads: 1);
            var node = new StreamSourceNode(context, decoder, thread: false);
            var ended = 0;

            node.Ended += () => ended++;
            node.Connect(context.Destination);
            node.Start();

            context.ResumeAsync().GetAwaiter().GetResult();
            node.Fill();
            TestGraph.Pump(context, 1);
            node.Fill();
            TestGraph.Pump(context, 2);

            Assert.IsTrue(node.Faulted);
            StringAssert.Contains(node.Failure ?? string.Empty, "the decoder gave up");
            Assert.AreEqual(1, ended, "a fault ends the sound, once");
            Assert.IsTrue(sink.Floats().Length > 0, "the rest of the graph kept rendering");
        }
    }

    /// <summary>Renders one block through a streaming source over a 44.1 kHz context.</summary>
    /// <remarks>
    /// The ring is primed beyond what the render consumes, because the comparison is with a buffer
    /// that has the whole sound available: at the very last frame the ring holds, the node has no
    /// next sample to interpolate towards, and that edge is a property of the test's feeding rather
    /// than of the resampling.
    /// </remarks>
    private static float[] RenderStream(Func<AudioContext, StreamSourceNode> build, int rate = Rate)
    {
        var (context, sink) = TestGraph.Realtime(rate);
        using (context)
        {
            var node = build(context);

            node.Connect(context.Destination);
            node.Start();
            node.Fill();
            node.Fill();
            context.ResumeAsync().GetAwaiter().GetResult();
            TestGraph.Pump(context, 4);
            node.Dispose();

            return sink.Floats();
        }
    }

    /// <summary>Renders the same block through a buffer source, for the comparison the plan asks for.</summary>
    private static float[] RenderBuffer(float[] samples, int sourceRate)
    {
        var (context, sink) = TestGraph.Realtime(Rate);
        using (context)
        using (var buffer = new AudioBuffer(1, samples.Length, sourceRate))
        {
            samples.CopyTo(buffer.GetChannelData(0));

            var node = new AudioBufferSourceNode(context, buffer);

            node.Connect(context.Destination);
            node.Start();
            context.ResumeAsync().GetAwaiter().GetResult();
            TestGraph.Pump(context, 4);
            node.Dispose();

            return sink.Floats();
        }
    }

    /// <summary>A decoder that fails after its first read, which is a broken stream mid-playback.</summary>
    private sealed class FallingDecoder(float[] samples, int failAfterReads) : IAudioStreamDecoder
    {
        private readonly SyntheticDecoder _inner = new(samples);
        private int _reads;

        public AudioFormat Format => _inner.Format;

        public TimeSpan? Duration => null;

        public AudioTags Tags => AudioTags.Empty;

        public string Codec => "SYNTH";

        public bool CanSeek => true;

        public int Read(Span<float> destination)
        {
            if (++_reads > failAfterReads)
            {
                throw new IOException("the decoder gave up");
            }

            return _inner.Read(destination);
        }

        public void Seek(TimeSpan position) => _inner.Seek(position);

        public void Dispose() => _inner.Dispose();
    }
}
