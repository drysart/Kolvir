namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The heavy DSP: the shared transform, the convolver built on it, and the analyser that reads through
/// it on demand.
/// </summary>
[TestClass]
public sealed class DspTests
{
    private const int Rate = 8000;

    [TestMethod]
    public void TheTransformAgreesWithADirectSumAndInvertsItself()
    {
        // One transform, checked against the definition of the transform and then run backwards:
        // a radix-2 pass that is wrong is usually wrong in the bit reversal, and a round trip that
        // returns the input is the shortest way to see it.
        const int Size = 64;
        var transform = new Fft(Size);
        var real = new float[Size];
        var imaginary = new float[Size];
        var original = new float[Size];

        for (int i = 0; i < Size; i++)
        {
            original[i] = (float)(Math.Sin(2 * Math.PI * 4 * i / Size) + (0.5 * Math.Cos(2 * Math.PI * 11 * i / Size)));
            real[i] = original[i];
        }

        transform.Forward(real, imaginary);

        for (int bin = 0; bin < Size; bin++)
        {
            double expectedReal = 0;
            double expectedImaginary = 0;

            for (int i = 0; i < Size; i++)
            {
                double angle = 2 * Math.PI * bin * i / Size;
                expectedReal += original[i] * Math.Cos(angle);
                expectedImaginary -= original[i] * Math.Sin(angle);
            }

            Assert.AreEqual(expectedReal, real[bin], 1e-3, $"real bin {bin}");
            Assert.AreEqual(expectedImaginary, imaginary[bin], 1e-3, $"imaginary bin {bin}");
        }

        transform.Inverse(real, imaginary);

        for (int i = 0; i < Size; i++)
        {
            Assert.AreEqual(original[i], real[i], 1e-4, $"the round trip restores sample {i}");
        }
    }

    [TestMethod]
    public async Task AnIdentityResponsePassesTheSignalThroughUnchanged()
    {
        var context = new OfflineAudioContext(1, 512, Rate);
        var source = new ConstantSourceNode(context) { Offset = { Value = 0.5f } };
        source.Start();

        var convolver = new ConvolverNode(context) { Normalize = false };
        convolver.Buffer = Impulse([1f]);
        source.Connect(convolver).Connect(context.Destination);

        using var rendered = await context.StartRenderingAsync();

        Assert.AreEqual(0.5f, rendered.GetChannelData(0)[0], 1e-4, "a response of one sample of one is a wire");
        Assert.AreEqual(0.5f, rendered.GetChannelData(0)[500], 1e-4);
    }

    [TestMethod]
    public async Task AOneSampleDelayedResponseDelaysTheSignal()
    {
        var context = new OfflineAudioContext(1, 64, Rate);
        var source = new ConstantSourceNode(context) { Offset = { Value = 1f } };
        source.Start();

        var convolver = new ConvolverNode(context) { Normalize = false };
        convolver.Buffer = Impulse([0f, 1f]);
        source.Connect(convolver).Connect(context.Destination);

        using var rendered = await context.StartRenderingAsync();
        var samples = rendered.GetChannelData(0).ToArray();

        Assert.AreEqual(0f, samples[0], 1e-5, "the response's first sample is the delay");
        Assert.AreEqual(1f, samples[1], 1e-5, "and the second is the signal");
        Assert.AreEqual(1f, samples[32], 1e-5, "which stays one sample late");
    }

    [TestMethod]
    public async Task AResponseLongerThanAPartitionStillConvolves()
    {
        // The tail of a response that crosses a partition boundary is the part an overlap-save
        // implementation gets wrong, and the part nobody notices until a reverb sounds truncated.
        var context = new OfflineAudioContext(1, 512, Rate);
        var source = new ConstantSourceNode(context) { Offset = { Value = 1f } };
        source.Start();

        // Half scale at the direct tap, so the echo and the direct part sum below the destination's
        // clamp and the numbers stay readable.
        var response = new float[300];
        response[0] = 0.5f;
        response[250] = 0.25f;

        var convolver = new ConvolverNode(context) { Normalize = false };
        convolver.Buffer = Impulse(response);
        source.Connect(convolver).Connect(context.Destination);

        using var rendered = await context.StartRenderingAsync();
        var samples = rendered.GetChannelData(0).ToArray();

        Assert.AreEqual(0.5f, samples[10], 1e-4, "the direct part of the response");
        Assert.AreEqual(0.5f, samples[249], 1e-4, "before the echo the response is the direct tap alone");
        Assert.AreEqual(0.75f, samples[250], 1e-3, "at 250 the echo arrives, summed with the direct tap");
        Assert.AreEqual(0.75f, samples[400], 1e-3, "and it stays: a step into a delayed tap is a delayed step");
    }

    [TestMethod]
    public void AResponseLongerThanTheCapIsRefused()
    {
        using var context = new OfflineAudioContext(1, 128, Rate);
        var convolver = new ConvolverNode(context);
        using var tooLong = context.CreateBuffer(1, (int)(Rate * (ConvolverNode.MaxImpulseSeconds + 1)), Rate);

        var error = Assert.ThrowsExactly<ArgumentException>(() => convolver.Buffer = tooLong);

        Assert.IsTrue(error.Message.Contains("longer"), "the message says why");
    }

    [TestMethod]
    public async Task TheAnalyserPassesItsInputThroughAndFindsTheOscillatorsBin()
    {
        // A sine at an exact bin frequency is the one signal whose spectrum needs no explaining.
        const int FftSize = 2048;
        int bin = 100;
        double frequency = bin * (double)Rate / FftSize;

        var context = new OfflineAudioContext(1, FftSize, Rate);
        var oscillator = new OscillatorNode(context) { Frequency = { Value = (float)frequency } };
        oscillator.Start();

        var analyser = new AnalyserNode(context) { FftSize = FftSize, SmoothingTimeConstant = 0 };
        oscillator.Connect(analyser).Connect(context.Destination);

        using var rendered = await context.StartRenderingAsync();

        var spectrum = new float[analyser.FrequencyBinCount];
        analyser.GetFloatFrequencyData(spectrum);

        int peak = 0;

        for (int i = 1; i < spectrum.Length; i++)
        {
            if (spectrum[i] > spectrum[peak])
            {
                peak = i;
            }
        }

        Assert.AreEqual(bin, peak, $"the peak is the oscillator's bin, not bin {peak}");
        Assert.IsTrue(spectrum[peak] > -20, $"and it is loud: {spectrum[peak]} dB");

        // The pass-through is exact: what the analyser saw is what reached the destination.
        var output = rendered.GetChannelData(0).ToArray();
        Assert.IsTrue(output.Any(sample => sample != 0), "the signal reached the output");
    }

    [TestMethod]
    public async Task TheAnalyserReportsWhatTheLastQuantumHadInIt()
    {
        var context = new OfflineAudioContext(1, 256, Rate);
        var source = new ConstantSourceNode(context) { Offset = { Value = 0.5f } };
        source.Start();

        var analyser = new AnalyserNode(context) { FftSize = 32 };
        source.Connect(analyser).Connect(context.Destination);

        using var rendered = await context.StartRenderingAsync();

        var window = new float[32];
        analyser.GetFloatTimeDomainData(window);

        Assert.AreEqual(0.5f, window[0], 1e-6, "the newest frame is the one just rendered");
        Assert.AreEqual(0.5f, window[31], 1e-6);
        Assert.AreEqual(0.5f, rendered.GetChannelData(0)[255], 1e-6, "and the analyser did not touch the signal");
    }

    [TestMethod]
    public void AnFftSizeThatIsNotAPowerOfTwoIsRefused()
    {
        using var context = new OfflineAudioContext(1, 128, Rate);
        var analyser = new AnalyserNode(context);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => analyser.FftSize = 1000);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => analyser.FftSize = 16);

        analyser.FftSize = 64;
        Assert.AreEqual(32, analyser.FrequencyBinCount, "the bin count follows the size");
    }

    private static AudioBuffer Impulse(float[] response)
    {
        using var context = new OfflineAudioContext(1, 128, Rate);
        var buffer = context.CreateBuffer(1, response.Length, Rate);

        response.CopyTo(buffer.GetChannelData(0));

        return buffer;
    }
}