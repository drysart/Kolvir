namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The native transform, checked against its definition and run backwards.
/// </summary>
[TestClass]
public sealed class FftTests
{
    [TestMethod]
    public void TheTransformAgreesWithADirectSum()
    {
        // One transform, checked against the definition of the transform: a radix-2 pass that is
        // wrong is usually wrong in the bit reversal, and a direct sum catches it.
        const int Size = 64;
        var input = Input(Size);
        var (real, imaginary) = TransformNative(Size, input, inverse: false);

        for (int bin = 0; bin < Size; bin++)
        {
            double expectedReal = 0;
            double expectedImaginary = 0;

            for (int i = 0; i < Size; i++)
            {
                double angle = 2 * Math.PI * bin * i / Size;
                expectedReal += input[i] * Math.Cos(angle);
                expectedImaginary -= input[i] * Math.Sin(angle);
            }

            Assert.AreEqual(expectedReal, real[bin], 1e-3, $"real bin {bin}");
            Assert.AreEqual(expectedImaginary, imaginary[bin], 1e-3, $"imaginary bin {bin}");
        }
    }

    [TestMethod]
    public void EverySizeInvertsItself()
    {
        // Every power of two a graph could ask for: the convolver's partitions, the analyser's
        // window, and the sizes between them. The inverse and the forward are one loop with a sign
        // and a scale swapped, which is what a test of the forward alone would miss.
        for (var size = 2; size <= 4096; size <<= 1)
        {
            var input = Input(size);
            var real = input.ToArray();
            var imaginary = new float[size];

            KolvirAudioNative.EnsureLoaded();

            var fft = KolvirAudioAbi.FftCreate((uint)size);

            Assert.AreNotEqual(IntPtr.Zero, fft, $"a transform of {size} points was built");
            Assert.AreEqual((uint)size, KolvirAudioAbi.FftSize(fft), "and reports its own size");

            try
            {
                Assert.AreEqual(0, KolvirAudioAbi.FftForward(fft, real, imaginary, (uint)size), "forward");
                Assert.AreEqual(0, KolvirAudioAbi.FftInverse(fft, real, imaginary, (uint)size), "inverse");
            }
            finally
            {
                KolvirAudioAbi.FftDestroy(fft);
            }

            for (var index = 0; index < size; index++)
            {
                Assert.AreEqual(input[index], real[index], 1e-3, $"size {size}, sample {index} restored");
                Assert.AreEqual(0f, imaginary[index], 1e-3, $"size {size}, sample {index} imaginary cleared");
            }
        }
    }

    [TestMethod]
    public void ASizeThatIsNotAPowerOfTwoIsRefused()
    {
        KolvirAudioNative.EnsureLoaded();

        foreach (var size in new[] { 0u, 1u, 3u, 24u, 1000u })
        {
            Assert.AreEqual(IntPtr.Zero, KolvirAudioAbi.FftCreate(size), $"size {size}");
        }
    }

    [TestMethod]
    public void AShortSpanIsRefused()
    {
        const int Size = 16;

        KolvirAudioNative.EnsureLoaded();

        var shortReal = new float[Size - 1];
        var shortImaginary = new float[Size - 1];
        var native = KolvirAudioAbi.FftCreate(Size);

        try
        {
            Assert.AreEqual(
                -1,
                KolvirAudioAbi.FftForward(native, shortReal, shortImaginary, Size - 1),
                "the transform refuses a short span");
        }
        finally
        {
            KolvirAudioAbi.FftDestroy(native);
        }
    }

    /// <summary>One deterministic input, so the transform sees a spectrum with no bin empty.</summary>
    private static float[] Input(int size)
    {
        var samples = new float[size];

        for (var index = 0; index < size; index++)
        {
            // Two incommensurate tones and a decaying envelope: a spectrum with no bin empty and no bin
            // dominant, so a wrong twiddle or a swapped butterfly lands somewhere visible.
            var envelope = (float)Math.Exp(-3.0 * index / size);

            samples[index] = (float)(envelope * (Math.Sin(index * 0.7) + (0.5 * Math.Cos(index * 0.13))));
        }

        return samples;
    }

    private static (float[] Real, float[] Imaginary) TransformNative(int size, float[] input, bool inverse)
    {
        KolvirAudioNative.EnsureLoaded();

        var fft = KolvirAudioAbi.FftCreate((uint)size);

        Assert.AreNotEqual(IntPtr.Zero, fft, $"a transform of {size} points was built");

        var real = input.ToArray();
        var imaginary = new float[size];

        try
        {
            var code = inverse
                ? KolvirAudioAbi.FftInverse(fft, real, imaginary, (uint)size)
                : KolvirAudioAbi.FftForward(fft, real, imaginary, (uint)size);

            Assert.AreEqual(0, code, $"the transform of {size} points ran");
        }
        finally
        {
            KolvirAudioAbi.FftDestroy(fft);
        }

        return (real, imaginary);
    }
}
