namespace Kolvir.Feature.Audio;

/// <summary>The waveform an <see cref="OscillatorNode"/> generates.</summary>
/// <remarks>
/// <see cref="Custom"/> is not a waveform of its own: it means "whatever <see
/// cref="OscillatorNode.SetPeriodicWave"/> was last given", which is what the specification's
/// <c>type</c> of <c>"custom"</c> means.
/// </remarks>
public enum OscillatorType
{
    /// <summary>A pure tone.</summary>
    Sine,

    /// <summary>Odd harmonics at 1/n, band-limited to the Nyquist frequency.</summary>
    Square,

    /// <summary>Every harmonic at 1/n, band-limited to the Nyquist frequency.</summary>
    Sawtooth,

    /// <summary>Odd harmonics at 1/n squared, which is a soft, hollow tone.</summary>
    Triangle,

    /// <summary>The waveform of the node's <see cref="PeriodicWave"/>.</summary>
    Custom,
}