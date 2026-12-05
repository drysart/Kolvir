namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The filters and the shaper: the specification's coefficients, the specification's curves, and the
/// one node that refuses to ship a sound nobody else has.
/// </summary>
/// <remarks>
/// Everything renders offline, so every assertion is about samples. Magnitudes are checked against
/// the numbers the cookbook promises - half power at a cutoff, the gain at a peak, unity at DC -
/// rather than against a golden file that would only restate the implementation.
/// </remarks>
[TestClass]
public sealed class FilterTests
{
    private const int Rate = 8000;

    [TestMethod]
    public async Task ALowpassPassesDcAndAHighpassBlocksIt()
    {
        var lowpass = await RenderThrough(
            filter => filter.Type = BiquadFilterType.Lowpass,
            offset: 1f,
            frames: 512);

        var highpass = await RenderThrough(
            filter => filter.Type = BiquadFilterType.Highpass,
            offset: 1f,
            frames: 512);

        Assert.AreEqual(1f, lowpass[^1], 1e-3, "a low-pass settles at unity for a constant input");
        Assert.AreEqual(0f, highpass[^1], 1e-3, "a high-pass settles at zero");
    }

    [TestMethod]
    public void TheMagnitudeAtTheCutoffIsHalfPower()
    {
        // Q is in decibels here, which is the trap: half power at the cutoff is -3.0103 dB of Q, and\n        // the 0 dB a caller might expect from a linear reading would give a magnitude of 1.
        using var context = new OfflineAudioContext(1, 128, Rate);
        var filter = new BiquadFilterNode(context)
        {
            Type = BiquadFilterType.Lowpass,
            Frequency = { Value = 1000f },
            Q = { Value = -3.0103f },
        };

        Span<float> frequencies = [100f, 1000f, 3000f];
        Span<float> magnitude = stackalloc float[3];
        Span<float> phase = stackalloc float[3];

        filter.GetFrequencyResponse(frequencies, magnitude, phase);

        Assert.AreEqual(1.0, magnitude[0], 0.02, "well below the cutoff it passes");
        Assert.AreEqual(0.7071, magnitude[1], 0.02, "and at it, half the power");
        Assert.IsTrue(magnitude[2] < 0.2, $"above it, attenuated: {magnitude[2]}");
        Assert.AreEqual(0.7071, magnitude[1], 0.02, "and at it, half the power");
        Assert.IsTrue(magnitude[2] < 0.2, $"above it, attenuated: {magnitude[2]}");
    }

    [TestMethod]
    public void APeakingFilterBoostsOnlyItsOwnBandByItsGain()
    {
        using var context = new OfflineAudioContext(1, 128, Rate);
        var filter = new BiquadFilterNode(context)
        {
            Type = BiquadFilterType.Peaking,
            Frequency = { Value = 1000f },
            Q = { Value = 1f },
            Gain = { Value = 6f },
        };

        Span<float> frequencies = [100f, 1000f];
        Span<float> magnitude = stackalloc float[2];
        Span<float> phase = stackalloc float[2];

        filter.GetFrequencyResponse(frequencies, magnitude, phase);

        Assert.AreEqual(1.0, magnitude[0], 0.05, "far from the peak it is flat");
        Assert.IsTrue(magnitude[1] > 1.8, $"at the peak it boosts by about six decibels: {magnitude[1]}");
    }

    [TestMethod]
    public void TheShelfFiltersMoveOnlyTheirOwnSideOfTheCutoff()
    {
        using var context = new OfflineAudioContext(1, 128, Rate);
        var shelf = new BiquadFilterNode(context)
        {
            Type = BiquadFilterType.Lowshelf,
            Frequency = { Value = 1000f },
            Gain = { Value = 6f },
        };

        Span<float> frequencies = [100f, 4000f - 1f];
        Span<float> magnitude = stackalloc float[2];
        Span<float> phase = stackalloc float[2];

        shelf.GetFrequencyResponse(frequencies, magnitude, phase);

        Assert.AreEqual(Math.Pow(10, 6 / 20.0), magnitude[0], 0.1, "below the shelf it is boosted");
        Assert.AreEqual(1.0, magnitude[1], 0.1, "and above it, untouched");
    }

    [TestMethod]
    public async Task AnIdentityIirFilterPassesItsInputThrough()
    {
        var samples = await RenderThroughIir([1], [1], offset: 0.25f, frames: 256);

        Assert.AreEqual(0.25f, samples[^1], 1e-5);
    }

    [TestMethod]
    public async Task AMovingAverageSmoothsAStepOverTwoFrames()
    {
        // b = [0.5, 0.5] halves the step on the frame it arrives and completes it on the next, which
        // is what a two-tap feed-forward filter is.
        var samples = await RenderThroughIir([0.5, 0.5], [1], offset: 1f, frames: 16);

        Assert.AreEqual(0.5f, samples[0], 1e-5);
        Assert.AreEqual(1f, samples[1], 1e-5);
    }

    [TestMethod]
    public async Task AnUnstableFilterIsSilencedAndReportedRatherThanSpreadingNaN()
    {
        // y[n] = x[n] + 2*y[n-1] doubles every sample until the sample is not a number any more. A
        // browser lets it through and everything downstream goes silent with no explanation.
        var context = new OfflineAudioContext(1, 4096, Rate);
        var source = new ConstantSourceNode(context);
        source.Start();

        var filter = new IIRFilterNode(context, [1], [1, -2]);
        source.Connect(filter).Connect(context.Destination);

        using var rendered = await context.StartRenderingAsync();
        var samples = rendered.GetChannelData(0).ToArray();

        Assert.AreEqual(1, context.Renderer.FaultCount, "the fault is reported once");
        Assert.IsTrue(context.Renderer.LastFault!.Contains("IIRFilterNode"), "and it names the node");
        Assert.AreEqual(0f, samples[^1], 0f, "the node is silent afterwards");
        Assert.IsTrue(samples.All(float.IsFinite), "and nothing non-finite reached the output");
    }

    [TestMethod]
    public void AnIirFilterRefusesCoefficientsItCannotUse()
    {
        using var context = new OfflineAudioContext(1, 128, Rate);

        Assert.ThrowsExactly<ArgumentException>(() => new IIRFilterNode(context, new double[21], [1.0]));
        Assert.ThrowsExactly<ArgumentException>(() => new IIRFilterNode(context, [1.0], [0.0]));
    }

    [TestMethod]
    public async Task ACurveIsInterpolatedBetweenItsEntries()
    {
        // Three entries, so the curve is -1 at the bottom, 0 in the middle and 1 at the top: an input
        // of 0.5 lands half way between the middle and the top.
        var samples = await RenderThroughShaper([-1f, 0f, 1f], offset: 0.5f, frames: 8);

        Assert.AreEqual(0.5f, samples[0], 1e-5);
    }

    [TestMethod]
    public async Task AnInputOutsideTheCurveUsesItsEnd()
    {
        // A curve of two equal entries is hard clip to that value, whatever arrives.
        var samples = await RenderThroughShaper([0.5f, 0.5f], offset: 4f, frames: 8);

        Assert.AreEqual(0.5f, samples[0], 1e-5);
    }

    [TestMethod]
    public async Task WithNoCurveTheShaperPassesEverythingThrough()
    {
        var context = new OfflineAudioContext(1, 8, Rate);
        var source = new ConstantSourceNode(context) { Offset = { Value = 0.3f } };
        source.Start();

        var shaper = new WaveShaperNode(context);
        source.Connect(shaper).Connect(context.Destination);

        using var rendered = await context.StartRenderingAsync();

        Assert.AreEqual(0.3f, rendered.GetChannelData(0)[0], 1e-6);
    }

    [TestMethod]
    public void OversamplingIsRefusedRatherThanGuessedAt()
    {
        using var context = new OfflineAudioContext(1, 128, Rate);
        var shaper = new WaveShaperNode(context);

        var error = Assert.ThrowsExactly<NotSupportedException>(
            () => shaper.Oversample = WaveShaperOversampling.X2);

        Assert.IsTrue(error.Message.Contains("specification"), "the message says why nobody agrees");
        Assert.AreEqual(WaveShaperOversampling.None, shaper.Oversample, "and the node is unchanged");
    }

    private static async Task<float[]> RenderThrough(
        Action<BiquadFilterNode> setup,
        float offset,
        int frames)
    {
        var context = new OfflineAudioContext(1, frames, Rate);
        var source = new ConstantSourceNode(context) { Offset = { Value = offset } };
        source.Start();

        var filter = new BiquadFilterNode(context)
        {
            Frequency = { Value = 1000f },
            Q = { Value = 0f },
        };

        setup(filter);
        source.Connect(filter).Connect(context.Destination);

        using var rendered = await context.StartRenderingAsync();

        return rendered.GetChannelData(0).ToArray();
    }

    private static async Task<float[]> RenderThroughIir(double[] feedforward, double[] feedback, float offset, int frames)
    {
        var context = new OfflineAudioContext(1, frames, Rate);
        var source = new ConstantSourceNode(context) { Offset = { Value = offset } };
        source.Start();

        var filter = new IIRFilterNode(context, feedforward, feedback);
        source.Connect(filter).Connect(context.Destination);

        using var rendered = await context.StartRenderingAsync();

        return rendered.GetChannelData(0).ToArray();
    }

    private static async Task<float[]> RenderThroughShaper(float[] curve, float offset, int frames)
    {
        var context = new OfflineAudioContext(1, frames, Rate);
        var source = new ConstantSourceNode(context) { Offset = { Value = offset } };
        source.Start();

        var shaper = new WaveShaperNode(context) { Curve = curve };
        source.Connect(shaper).Connect(context.Destination);

        using var rendered = await context.StartRenderingAsync();

        return rendered.GetChannelData(0).ToArray();
    }
}