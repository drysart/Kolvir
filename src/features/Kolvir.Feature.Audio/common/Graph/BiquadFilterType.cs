namespace Kolvir.Feature.Audio;

/// <summary>The eight responses a <see cref="BiquadFilterNode"/> can take.</summary>
public enum BiquadFilterType
{
    /// <summary>Passes below the cutoff and rolls off above it; <c>Q</c> is in decibels.</summary>
    Lowpass,

    /// <summary>Passes above the cutoff and rolls off below it; <c>Q</c> is in decibels.</summary>
    Highpass,

    /// <summary>Passes a band around the cutoff and attenuates both sides; <c>Q</c> is linear.</summary>
    Bandpass,

    /// <summary>Boosts or cuts everything below the cutoff, by <c>Gain</c>.</summary>
    Lowshelf,

    /// <summary>Boosts or cuts everything above the cutoff, by <c>Gain</c>.</summary>
    Highshelf,

    /// <summary>Boosts or cuts a band around the cutoff, by <c>Gain</c>.</summary>
    Peaking,

    /// <summary>Rejects a band around the cutoff and passes both sides.</summary>
    Notch,

    /// <summary>Passes everything and shifts the phase, which is a delay that is not one.</summary>
    Allpass,
}