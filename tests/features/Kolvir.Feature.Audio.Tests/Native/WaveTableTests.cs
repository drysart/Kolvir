namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The native wavetable bank: bands, tables, and reads at arbitrary phases.
/// </summary>
[TestClass]
public sealed class WaveTableTests
{
    private static readonly (OscillatorType Type, uint Native)[] Waveforms =
    [
        (OscillatorType.Sine, 0),
        (OscillatorType.Square, 1),
        (OscillatorType.Sawtooth, 2),
        (OscillatorType.Triangle, 3),
    ];

    [TestMethod]
    public void EveryWaveformAndRateBuildsItsTables()
    {
        foreach (var (type, native) in Waveforms)
        {
            foreach (var rate in new[] { 44_100, 48_000, 96_000 })
            {
                var bank = Create(rate, native);

                try
                {
                    var size = (int)KolvirAudioAbi.WaveTableSize();
                    int highest = HighestOf(bank);

                    Assert.AreEqual(size, 2048, "a table is 2048 samples");
                    Assert.AreEqual(
                        ExpectedHighestBand(rate),
                        highest,
                        $"{type}'s highest band at {rate}");

                    for (var band = 0; band <= highest; band++)
                    {
                        var peak = 0f;

                        for (var index = 0; index < size; index++)
                        {
                            var sample = NativeRead(bank, band, index / (double)size);

                            Assert.IsFalse(float.IsNaN(sample), $"{type} at {rate}, band {band}, sample {index}");
                            peak = Math.Max(peak, Math.Abs(sample));
                        }

                        Assert.AreEqual(1f, peak, 1e-3f, $"{type} at {rate}, band {band} is normalised to a unit peak");
                    }

                    // The wrap sample is never read through the phase, so it is pinned directly.
                    Assert.AreEqual(
                        NativeRead(bank, highest, 0.0),
                        NativeRead(bank, highest, 1.0),
                        $"{type} at {rate} wraps where it started");
                }
                finally
                {
                    KolvirAudioAbi.WaveTableDestroy(bank);
                }
            }
        }
    }

    [TestMethod]
    public void EveryFrequencyFindsItsBand()
    {
        var bank = Create(48_000, 0);

        try
        {
            // Across and beyond the audible range, in steps that straddle every band boundary as well
            // as landing on them.
            for (var frequency = -10.0; frequency <= 30_000; frequency += 7.3)
            {
                Assert.AreEqual(
                    ExpectedBandFor(48_000, frequency),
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
    public void ReadingAtAnArbitraryPhaseWrapsRatherThanClamping()
    {
        var bank = Create(48_000, 2);

        try
        {
            for (var band = 0; band <= HighestOf(bank); band++)
            {
                for (var step = 0; step < 997; step++)
                {
                    // An irrational-ish spread of phases, wrapping outside [0, 1) as well.
                    var phase = (step * 0.6180339887498949) - 0.25;
                    var wrapped = phase - Math.Floor(phase);

                    Assert.AreEqual(
                        NativeRead(bank, band, wrapped),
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

    /// <summary>The last band whose bottom is below Nyquist, stated independently of the library.</summary>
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

    private static int ExpectedBandFor(int rate, double frequency)
    {
        if (!(frequency > 0.0) || frequency >= rate / 2.0)
        {
            return -1;
        }

        var band = Math.Max(0.0, Math.Floor(Math.Log(frequency / 20.0, 2)));

        return (int)Math.Min(band, ExpectedHighestBand(rate));
    }

    private static int HighestOf(IntPtr bank) => KolvirAudioAbi.WaveTableHighest(bank);

    private static int NativeBandFor(IntPtr bank, double frequency) =>
        KolvirAudioAbi.WaveTableBandFor(bank, frequency);

    private static float NativeRead(IntPtr bank, int band, double phase) =>
        KolvirAudioAbi.WaveTableRead(bank, band, phase);
}
