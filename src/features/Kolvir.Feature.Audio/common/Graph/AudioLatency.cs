namespace Kolvir.Feature.Audio;

/// <summary>
/// A latency a context can report, and whether it is measured or worked out.
/// </summary>
/// <remarks>
/// The flag is what keeps the number honest. A platform that can measure the delay between writing
/// a sample and hearing it reports a measured value; one that cannot reports the base latency plus
/// one sink block and says so here. <c>null</c> is deliberately not an option: a caller aligning
/// anything to the audio has nothing to subtract against a missing number, and an estimate it can
/// see is a number it can use with its eyes open.
/// </remarks>
public readonly record struct AudioLatency
{
    /// <summary>One latency, and where it came from.</summary>
    /// <param name="value">How long the delay is.</param>
    /// <param name="isEstimate">
    /// True when the platform could not measure it and the value is the context's own arithmetic.
    /// </param>
    public AudioLatency(TimeSpan value, bool isEstimate)
    {
        Value = value;
        IsEstimate = isEstimate;
    }

    /// <summary>How long the delay is.</summary>
    public TimeSpan Value { get; }

    /// <summary>True when <see cref="Value"/> is an estimate rather than a measurement.</summary>
    public bool IsEstimate { get; }

    /// <inheritdoc/>
    public override string ToString() =>
        $"{Value.TotalMilliseconds:0.###} ms{(IsEstimate ? " (estimated)" : string.Empty)}";
}
