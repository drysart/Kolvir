namespace Kolvir.Feature.Audio;

/// <summary>
/// One waveform as a bank of band-limited tables: a table per octave, each holding only the
/// harmonics that fit below the Nyquist frequency at the top of that octave.
/// </summary>
/// <remarks>
/// <para>
/// <b>Band-limiting is what an oscillator is, not an optimisation.</b> A naive sawtooth at 220 Hz has
/// harmonics that fold back down the spectrum and are audible as a wrong pitch, and it is the first
/// thing anyone tries. Generating each octave's table from the harmonics that fit under Nyquist means
/// the waveform can never alias, at the cost of a table that is slightly dull at the bottom of its
/// band - which is why the table changes per octave rather than per frequency.
/// </para>
/// <para>
/// The tables are built once, by additive synthesis, and then read with linear interpolation: a
/// table is 2048 samples, so one lookup per sample reproduces a partial at any frequency to within a
/// fraction of a decibel. Building them is a few million multiply-accumulates, which is why a bank is
/// shared by every oscillator of its type and rate rather than built per node.
/// </para>
/// </remarks>
internal sealed class WaveTableBank
{
    /// <summary>How many samples one band's table holds, before the wrap sample appended to it.</summary>
    internal const int TableSize = 2048;

    /// <summary>The lowest frequency a band covers: the bottom of the first octave.</summary>
    internal const double BaseFrequency = 20;

    /// <summary>How many octaves are tabulated, which covers 20 Hz to 40 kHz.</summary>
    internal const int Bands = 11;

    /// <summary>How many harmonics a table can express, which is half its length.</summary>
    internal const int MaxPartials = TableSize / 2;

    private static readonly object Gate = new();
    private static readonly Dictionary<(int Rate, OscillatorType Type), WaveTableBank> BuiltIn = new();

    private readonly float[] _tables;
    private readonly int _highest;
    private readonly double _nyquist;

    private WaveTableBank(float[] tables, int highest, double nyquist)
    {
        _tables = tables;
        _highest = highest;
        _nyquist = nyquist;
    }

    /// <summary>Builds a bank from the specification's Fourier coefficients.</summary>
    /// <param name="sampleRate">The rate the bank is tabulated for.</param>
    /// <param name="real">The cosine coefficients, index 0 - the DC term - ignored.</param>
    /// <param name="imag">The sine coefficients, index 0 - the DC term - ignored.</param>
    /// <param name="normalize">Whether to scale the waveform so its peak is 1.</param>
    public static WaveTableBank Create(int sampleRate, ReadOnlySpan<float> real, ReadOnlySpan<float> imag, bool normalize)
    {
        var tables = new float[Bands * (TableSize + 1)];
        int highest = -1;
        double nyquist = sampleRate / 2.0;

        for (int band = 0; band < Bands; band++)
        {
            double bottom = BaseFrequency * Math.Pow(2, band);
            double top = BaseFrequency * Math.Pow(2, band + 1);

            // A band that starts above Nyquist has nothing to play. One that straddles it keeps its
            // fundamental: a tone between half the Nyquist frequency and Nyquist is a tone, and
            // dropping its fundamental would leave the top octave silent.
            if (bottom >= nyquist)
            {
                continue;
            }

            int partials = Math.Max(1, (int)Math.Floor(nyquist / top));
            partials = Math.Min(partials, Math.Min(real.Length, imag.Length) - 1);
            partials = Math.Min(partials, MaxPartials);

            highest = band;
            int offset = band * (TableSize + 1);

            for (int k = 1; k <= partials; k++)
            {
                double a = real[k];
                double b = imag[k];

                if (a == 0 && b == 0)
                {
                    continue;
                }

                AddPartial(tables.AsSpan(offset, TableSize), k, a, b);
            }

            if (normalize)
            {
                Normalize(tables.AsSpan(offset, TableSize));
            }

            // A wrap sample, so a read at the very end interpolates into the start without a branch.
            tables[offset + TableSize] = tables[offset];
        }

        return new WaveTableBank(tables, Math.Max(0, highest), nyquist);
    }

    /// <summary>The bank for one of the standard waveforms, shared by every oscillator that asks.</summary>
    /// <param name="sampleRate">The rate to tabulate for.</param>
    /// <param name="type">The waveform, which must not be <see cref="OscillatorType.Custom"/>.</param>
    public static WaveTableBank ForBuiltIn(int sampleRate, OscillatorType type)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(type, OscillatorType.Custom);

        lock (Gate)
        {
            if (BuiltIn.TryGetValue((sampleRate, type), out var bank))
            {
                return bank;
            }

            var (real, imag) = Coefficients(type);
            bank = Create(sampleRate, real, imag, normalize: true);
            BuiltIn[(sampleRate, type)] = bank;

            return bank;
        }
    }

    /// <summary>The specification's coefficients for a standard waveform, and the DC term with them.</summary>
    private static (float[] Real, float[] Imag) Coefficients(OscillatorType type)
    {
        // One array long enough for every partial a table can express.
        var real = new float[MaxPartials + 1];
        var imag = new float[MaxPartials + 1];

        for (int n = 1; n <= MaxPartials; n++)
        {
            switch (type)
            {
                case OscillatorType.Sine:
                    imag[n] = n == 1 ? 1f : 0f;
                    break;

                case OscillatorType.Square:
                    // 2/(n*pi) * (1 - cos(n*pi)): zero on even harmonics, 4/(n*pi) on odd ones.
                    imag[n] = (float)(2 / (n * Math.PI) * (1 - Math.Cos(n * Math.PI)));
                    break;

                case OscillatorType.Sawtooth:
                    imag[n] = (float)((n % 2 == 1 ? 1 : -1) * 2 / (n * Math.PI));
                    break;

                case OscillatorType.Triangle:
                    imag[n] = (float)(8 * Math.Sin(n * Math.PI / 2) / (n * n * Math.PI * Math.PI));
                    break;

                default:
                    break;
            }
        }

        return (real, imag);
    }

    /// <summary>The octave band a frequency belongs to, or -1 when it has no table.</summary>
    /// <param name="frequency">The frequency in Hz.</param>
    public int BandFor(double frequency)
    {
        // A frequency at or above Nyquist has no table and reads as silence: a tone whose own
        // fundamental would alias is not a tone any table can rescue.
        if (!(frequency > 0) || frequency >= _nyquist)
        {
            return -1;
        }

        int band = (int)Math.Floor(Math.Log2(frequency / BaseFrequency));

        return Math.Clamp(band, 0, _highest);
    }

    /// <summary>Reads the band's table at a phase in [0, 1), interpolating between samples.</summary>
    /// <param name="band">The band to read, as returned by <see cref="BandFor"/>.</param>
    /// <param name="phase">Where in the cycle the read is.</param>
    public float Read(int band, double phase)
    {
        if ((uint)band > (uint)_highest)
        {
            return 0f;
        }

        int offset = band * (TableSize + 1);
        double position = (phase - Math.Floor(phase)) * TableSize;
        int index = (int)position;
        double fraction = position - index;

        if (index >= TableSize)
        {
            return _tables[offset + TableSize];
        }

        float first = _tables[offset + index];
        float second = _tables[offset + index + 1];

        return (float)(first + ((second - first) * fraction));
    }

    /// <summary>Adds one harmonic to a table by walking a rotating phasor round its cycle.</summary>
    /// <remarks>
    /// A phasor rather than a sine per sample, because the alternative is 2048 transcendentals per
    /// harmonic per band and the tables are the one part of the oscillator that is not realtime.
    /// It is renormalised periodically, so rounding cannot accumulate into an amplitude the
    /// harmonic did not have.
    /// </remarks>
    private static void AddPartial(Span<float> table, int harmonic, double cosine, double sine)
    {
        double step = 2 * Math.PI * harmonic / TableSize;
        double stepCos = Math.Cos(step);
        double stepSin = Math.Sin(step);
        double cos = 1;
        double sin = 0;

        for (int i = 0; i < TableSize; i++)
        {
            table[i] += (float)((cosine * cos) + (sine * sin));

            double nextCos = (cos * stepCos) - (sin * stepSin);
            double nextSin = (sin * stepCos) + (cos * stepSin);
            cos = nextCos;
            sin = nextSin;

            if ((i & 63) == 63)
            {
                double magnitude = Math.Sqrt((cos * cos) + (sin * sin));

                if (magnitude > 0)
                {
                    cos /= magnitude;
                    sin /= magnitude;
                }
            }
        }
    }

    /// <summary>Scales a table so its largest excursion is exactly one.</summary>
    private static void Normalize(Span<float> table)
    {
        float peak = 0f;

        for (int i = 0; i < table.Length; i++)
        {
            float magnitude = Math.Abs(table[i]);

            if (magnitude > peak)
            {
                peak = magnitude;
            }
        }

        if (peak <= 0f)
        {
            return;
        }

        float scale = 1f / peak;

        for (int i = 0; i < table.Length; i++)
        {
            table[i] *= scale;
        }
    }
}