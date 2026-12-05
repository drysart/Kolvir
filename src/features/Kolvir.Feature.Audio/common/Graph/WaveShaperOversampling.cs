namespace Kolvir.Feature.Audio;

/// <summary>How many times a <see cref="WaveShaperNode"/> oversamples its input before shaping it.</summary>
/// <remarks>
/// Only <see cref="None"/> is supported: oversampling means resampling up, shaping and resampling
/// down, and the specification prescribes no filter for either conversion. Implementing it would
/// ship a sound that differs from every browser's for the same curve, so <see cref="X2"/> and
/// <see cref="X4"/> throw <see cref="NotSupportedException"/> where they are set rather than
/// pretending.
/// </remarks>
public enum WaveShaperOversampling
{
    /// <summary>Shape at the context's own rate, which is what every curve was written for.</summary>
    None,

    /// <summary>Not supported: the specification prescribes no filter for the resampling.</summary>
    X2,

    /// <summary>Not supported: the specification prescribes no filter for the resampling.</summary>
    X4,
}