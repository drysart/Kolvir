namespace Kolvir.Feature.Audio.Tests;

/// <summary>The one tolerance in the harness, so that it is one tolerance and not one per file.</summary>
/// <remarks>
/// <para>
/// The harness compares samples exactly, and this is the single place where it does not - because the
/// two runtimes' <c>sin</c> and <c>cos</c> are not the same function. A wavetable is a sum of hundreds
/// of harmonics, each walked by a phasor whose step is the sine and cosine of an argument in the
/// thousands of radians. Where that sum cancels to nearly nothing - the middle of a square wave, the end
/// of a sawtooth - the residual is the accumulated last-place error of every term, and on arm64 macOS
/// .NET's <c>Math.Sin</c> and <c>Math.Cos</c> differ from the platform libm's in the last place, which
/// puts a square wave's zero crossing at 4.11e-14 instead of 4.07e-14.
/// </para>
/// <para>
/// That is 270 dB below full scale and it is the only place the two disagree; on Windows they agree
/// exactly, and every sample away from a cancellation agrees exactly on both. So a sample within this
/// floor of zero is compared within the floor and every other sample is compared as an equality - which
/// keeps the harness able to say "the port is wrong" while not saying it about two libms disagreeing
/// about nothing.
/// </para>
/// </remarks>
internal static class SampleParity
{
    /// <summary>The largest disagreement allowed, and only where it is a cancellation.</summary>
    internal const float Floor = 1e-9f;

    /// <summary>Asserts that two samples are the same one, or that both are a cancellation.</summary>
    /// <param name="expected">The managed sample.</param>
    /// <param name="actual">The native sample.</param>
    /// <param name="message">What was being compared.</param>
    internal static void AssertSameSample(float expected, float actual, string message)
    {
        if (Math.Abs(expected) <= Floor && Math.Abs(actual) <= Floor)
        {
            Assert.AreEqual(0f, Math.Abs(expected - actual), 2 * Floor, message);
            return;
        }

        Assert.AreEqual(expected, actual, message);
    }

    /// <summary>Asserts that two decibel readings are the same one, to within its last place.</summary>
    /// <param name="expected">The managed reading.</param>
    /// <param name="actual">The native reading.</param>
    /// <param name="message">What was being compared.</param>
    /// <remarks>
    /// A decibel is a logarithm, and a logarithm's last place belongs to the platform's libm rather than
    /// to the node: a bin of a sine reads -1.5294925 on one side and -1.5294924 on the other, which is
    /// the arithmetic underneath agreeing and the two <c>log10</c> implementations not quite. The
    /// transform they sit on is compared exactly by the "every size" cases, so this allows one ulp of
    /// the result and nothing more - the reading and not the sound.
    /// </remarks>
    internal static void AssertSameDecibels(float expected, float actual, string message)
    {
        var tolerance = 2 * MathF.Abs(MathF.BitIncrement(expected) - expected);

        Assert.AreEqual(expected, actual, tolerance, message);
    }
}
