namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The native wavetable bank against the managed one, sample for sample.
/// </summary>
/// <remarks>
/// <para>
/// An oscillator reads its table at a phase and interpolates, so a table that differs in its last place
/// is a different sample and not a rounding difference anyone would hear - but the harness does not have
/// a tolerance to hide it in, and the oscillator port depends on these numbers agreeing exactly rather
/// than approximately. This file exists before the oscillator does for that reason: it is cheaper to
/// find out here than after wiring a node onto a table that turned out to be built one ULP differently.
/// </para>
/// <para>
/// The tables are built by walking a rotating phasor round a cycle, so the interesting question is not
/// whether the arithmetic is transcribed but whether the two runtimes' <c>sin</c>, <c>cos</c>, <c>sqrt</c>
/// and <c>log2</c> agree - the same question the compressor asked about <c>exp</c> and <c>pow</c>. The
/// answer is "everywhere but at a cancellation": see <see cref="AssertSameSample"/>, which is where the
/// one platform difference this harness has ever found is described.
/// </para>
/// </remarks>
[TestClass]
public sealed class WaveTableParityTests
{
    private static readonly (OscillatorType Type, uint Native)[] Waveforms =
    [
        (OscillatorType.Sine, 0),
        (OscillatorType.Square, 1),
        (OscillatorType.Sawtooth, 2),
        (OscillatorType.Triangle, 3),
    ];

    [TestMethod]
    public void EveryTableOfEveryWaveformIsTheSameOnBothSides()
    {
        foreach (var (type, native) in Waveforms)
        {
            foreach (var rate in new[] { 44_100, 48_000, 96_000 })
            {
                var managed = WaveTableBank.ForBuiltIn(rate, type);
                var bank = Create(rate, native);

                try
                {
                    var size = (int)KolvirAudioAbi.WaveTableSize();

                    Assert.AreEqual(
                        ExpectedHighestBand(rate),
                        HighestOf(bank),
                        $"{type}'s highest band at {rate}");

                    for (var band = 0; band <= HighestOf(bank); band++)
                    {
                        // Read through the managed bank's own interpolator at exact phases, which lands
                        // on the samples themselves: the phase times the table size is an integer.
                        // A table's wrap sample is never read that way - the managed read wraps the
                        // phase first - so the comparison is of the samples a reader can reach.
                        for (var index = 0; index < size; index++)
                        {
                            var expected = managed.Read(band, index / (double)size);
                            var actual = NativeRead(bank, band, index / (double)size);

                            AssertSameSample(
                                expected,
                                actual,
                                $"{type} at {rate}, band {band}, sample {index}");
                        }
                    }
                }
                finally
                {
                    KolvirAudioAbi.WaveTableDestroy(bank);
                }
            }
        }
    }

    [TestMethod]
    public void EveryFrequencyFindsTheSameBandOnBothSides()
    {
        var managed = WaveTableBank.ForBuiltIn(48_000, OscillatorType.Sine);
        var bank = Create(48_000, 0);

        try
        {
            // Across and beyond the audible range, in steps that straddle every band boundary as well
            // as landing on them.
            for (var frequency = -10.0; frequency <= 30_000; frequency += 7.3)
            {
                Assert.AreEqual(
                    managed.BandFor(frequency),
                    NativeBandFor(bank, frequency),
                    $"the band for {frequency} Hz");
            }
        }
        finally
        {
            KolvirAudioAbi.WaveTableDestroy(bank);
        }
    }

    [TestMethod]
    public void ReadingAtAnArbitraryPhaseIsTheSameOnBothSides()
    {
        // Phases that are not exact sample positions, so the interpolation itself is compared rather
        // than only the tables.
        var managed = WaveTableBank.ForBuiltIn(48_000, OscillatorType.Sawtooth);
        var bank = Create(48_000, 2);

        try
        {
            for (var band = 0; band <= HighestOf(bank); band++)
            {
                for (var step = 0; step < 997; step++)
                {
                    // An irrational-ish spread of phases, wrapping outside [0, 1) as well.
                    var phase = (step * 0.6180339887498949) - 0.25;

                    AssertSameSample(
                        managed.Read(band, phase),
                        NativeRead(bank, band, phase),
                        $"band {band} at phase {phase}");
                }
            }
        }
        finally
        {
            KolvirAudioAbi.WaveTableDestroy(bank);
        }
    }

    [TestMethod]
    public void ABankForAWaveformNobodyNamesIsRefused()
    {
        KolvirAudioNative.EnsureLoaded();

        Assert.AreEqual(IntPtr.Zero, KolvirAudioAbi.WaveTableCreate(48_000, 4), "a fifth waveform");
        Assert.AreEqual(IntPtr.Zero, KolvirAudioAbi.WaveTableCreate(0, 0), "and no rate at all");
    }

    private static IntPtr Create(int rate, uint waveform)
    {
        KolvirAudioNative.EnsureLoaded();

        var bank = KolvirAudioAbi.WaveTableCreate((uint)rate, waveform);

        Assert.AreNotEqual(IntPtr.Zero, bank, "the bank was built");

        return bank;
    }

    /// <summary>The largest disagreement a table sample is allowed, and only where it is a cancellation.</summary>
    /// <remarks>
    /// <para>
    /// A table is a sum of hundreds of harmonics, each walked by a phasor whose step is the sine and
    /// cosine of an argument in the thousands of radians. Where that sum cancels to nearly nothing - the
    /// middle of a square wave, the end of a sawtooth - the residual is the accumulated last-place error
    /// of every term, and the two runtimes do not agree there: on arm64 macOS, .NET's <c>Math.Sin</c> and
    /// <c>Math.Cos</c> differ from the platform libm's in the last place for large arguments, which puts
    /// a square wave's zero crossing at 4.11e-14 instead of 4.07e-14.
    /// </para>
    /// <para>
    /// That is 270 dB below full scale and it is the only place the two disagree; on Windows they agree
    /// exactly, and every sample away from a cancellation agrees exactly on both. So a sample within
    /// this floor of zero is compared within the floor and every other sample is compared as an
    /// equality - which keeps the harness able to say "the port is wrong" while not saying it about two
    /// libms disagreeing about nothing.
    /// </para>
    /// </remarks>
    private static void AssertSameSample(float expected, float actual, string message)
    {
        const float Floor = 1e-9f;

        if (Math.Abs(expected) <= Floor && Math.Abs(actual) <= Floor)
        {
            Assert.AreEqual(0f, Math.Abs(expected - actual), 2 * Floor, message);
            return;
        }

        Assert.AreEqual(expected, actual, message);
    }

    /// <summary>The last band whose bottom is below Nyquist, stated independently of either side.</summary>
    private static int ExpectedHighestBand(int rate)
    {
        var nyquist = rate / 2.0;
        var highest = 0;

        for (var band = 0; band < 11; band++)
        {
            if (20.0 * Math.Pow(2, band) < nyquist)
            {
                highest = band;
            }
        }

        return highest;
    }

    private static int HighestOf(IntPtr bank) => KolvirAudioAbi.WaveTableHighest(bank);

    private static int NativeBandFor(IntPtr bank, double frequency) =>
        KolvirAudioAbi.WaveTableBandFor(bank, frequency);

    private static float NativeRead(IntPtr bank, int band, double phase) =>
        KolvirAudioAbi.WaveTableRead(bank, band, phase);
}
