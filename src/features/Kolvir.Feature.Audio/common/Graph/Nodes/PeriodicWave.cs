namespace Kolvir.Feature.Audio;

/// <summary>
/// A waveform given as Fourier coefficients, which is what an oscillator's <c>custom</c> type plays.
/// </summary>
/// <remarks>
/// <para>
/// The specification's shape, so the arithmetic is the specification's: the waveform is the sum of
/// <c>real[k] * cos(2*pi*k*t) + imag[k] * sin(2*pi*k*t)</c> over <c>k</c> from 1, and index 0 - the DC
/// term - is ignored, because a waveform with an offset is a waveform plus a
/// <see cref="ConstantSourceNode"/>.
/// </para>
/// <para>
/// <b>Normalised by default, so a wave made from big coefficients is not a wave that clips.</b>
/// <c>disableNormalization</c> is the specification's escape hatch for a caller who is summing
/// oscillators and wants their relative levels to be the coefficients rather than the peaks.
/// </para>
/// <para>
/// A wave belongs to a context, because the tables are tabulated for its sample rate - and it is
/// immutable once built, so one wave may be played by many oscillators at once, which is what the
/// specification's <c>setPeriodicWave</c> is for.
/// </para>
/// </remarks>
public sealed class PeriodicWave
{
    /// <summary>Builds the tables once, for the life of the wave.</summary>
    /// <param name="context">The context whose rate the tables are tabulated for.</param>
    /// <param name="real">The cosine coefficients; index 0 is the ignored DC term.</param>
    /// <param name="imag">The sine coefficients; index 0 is the ignored DC term.</param>
    /// <param name="disableNormalization">True to keep the coefficients' own amplitudes.</param>
    /// <exception cref="ArgumentException">The two coefficient lists differ in length.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Either list is longer than a table can express.</exception>
    public PeriodicWave(
        AudioContext context,
        ReadOnlySpan<float> real,
        ReadOnlySpan<float> imag,
        bool disableNormalization = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfDisposed();

        if (real.Length != imag.Length)
        {
            throw new ArgumentException(
                "A periodic wave is given one cosine and one sine coefficient per harmonic, so the two " +
                "lists have to be the same length.",
                nameof(imag));
        }

        if (real.Length is < 2 or > WaveTableBank.MaxPartials + 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(real),
                real.Length,
                $"A periodic wave carries between 2 and {WaveTableBank.MaxPartials + 1} coefficients.");
        }

        var copyReal = real.ToArray();
        var copyImag = imag.ToArray();

        Bank = WaveTableBank.Create(context.SampleRate, copyReal, copyImag, normalize: !disableNormalization);
        Real = copyReal;
        Imag = copyImag;
        Normalized = !disableNormalization;
    }

    /// <summary>Whether the tables are scaled to unit energy.</summary>
    /// <remarks>
    /// A native graph builds its own tables and has to be told: a wave the caller asked to keep its own
    /// amplitudes sounds at the level its coefficients named, and one scaled to unit energy sounds at the
    /// level its peak allows. They are not the same wave.
    /// </remarks>
    internal bool Normalized { get; }

    /// <summary>The cosine coefficients it was built from.</summary>
    internal float[] Real { get; }

    /// <summary>The sine coefficients it was built from.</summary>
    internal float[] Imag { get; }

    /// <summary>The tabulated waveform the oscillator reads.</summary>
    internal WaveTableBank Bank { get; }

    /// <summary>Builds the sine wave an oscillator starts on, as a wave rather than as a special case.</summary>
    /// <param name="context">The context whose rate the tables are tabulated for.</param>
    internal static PeriodicWave Sine(AudioContext context) =>
        new(context, [0f, 0f], [0f, 1f], disableNormalization: false);
}