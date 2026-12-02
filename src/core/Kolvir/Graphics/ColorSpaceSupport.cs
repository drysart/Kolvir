namespace Kolvir;

/// <summary>
/// Whether a swap chain can present one colour space: the answer it gave, or the fact that it was
/// never asked.
/// </summary>
/// <remarks>
/// <see cref="Unknown"/> is the default and is deliberately not the same value as
/// <see cref="Unsupported"/>. The first means no answer was obtained - there was no chain to ask, the
/// chain refused the question, or the backend does not implement the query - while the second means
/// the chain was asked and said no. A present ladder must treat them differently: skipping a rung
/// nobody asked about drops HDR content on a display that would have accepted it, which is the exact
/// mistake the capability query exists to prevent.
/// </remarks>
public enum ColorSpaceSupport
{
    /// <summary>
    /// No answer was obtained. This is the default, so a capability that was never populated reads as
    /// unknown rather than as a refusal.
    /// </summary>
    Unknown = 0,

    /// <summary>The chain was asked and reported that it cannot present the colour space.</summary>
    Unsupported = 1,

    /// <summary>The chain was asked and reported that it can present the colour space.</summary>
    Supported = 2,
}
