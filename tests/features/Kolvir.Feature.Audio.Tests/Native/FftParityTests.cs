namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The native transform against the managed one, bin for bin.
/// </summary>
/// <remarks>
/// <para>
/// The convolver multiplies two transforms and inverts the product, so a transform that differs in the
/// last place is not a rounding difference anyone would hear - it is the same difference, in every
/// output sample, for the rest of the buffer. That is why this file exists before either node that
/// needs it: it is cheaper to find out here than after wiring a multiply onto a transform that turned
/// out to be built one ULP differently.
/// </para>
/// <para>
/// It is also the first comparison in the harness that needs no tolerance at all, and the reason is
/// worth recording: a twiddle's argument is within one turn of zero, which is the range where the two
/// runtimes' <c>cos</c> and <c>sin</c> agree exactly. The wavetable could not say that, because a
/// phasor's step for a high harmonic is an argument in the thousands of radians - see
/// <see cref="SampleParity"/>.
/// </para>
/// </remarks>
[TestClass]
public sealed class FftParityTests
{
    [TestMethod]
    public void EverySizeTransformsTheSameOnBothSides()
    {
        // Every power of two a graph could ask for: the convolver's partitions, the analyser's window,
        // and the sizes between them.
        for (var size = 2; size <= 4096; size <<= 1)
        {
            var input = Input(size);

            var (managedReal, managedImaginary) = TransformManaged(size, input, inverse: false);
            var (nativeReal, nativeImaginary) = TransformNative(size, input, inverse: false);

            CollectionAssert.AreEqual(managedReal, nativeReal, $"forward, size {size}, real parts");
            CollectionAssert.AreEqual(managedImaginary, nativeImaginary, $"forward, size {size}, imaginary");
        }
    }

    [TestMethod]
    public void EverySizeInvertsTheSameOnBothSides()
    {
        // The inverse and the forward are one loop with a sign and a scale swapped, which is exactly the
        // kind of difference a test of the forward alone would miss.
        for (var size = 2; size <= 4096; size <<= 1)
        {
            var input = Input(size);

            var (managedReal, managedImaginary) = TransformManaged(size, input, inverse: true);
            var (nativeReal, nativeImaginary) = TransformNative(size, input, inverse: true);

            CollectionAssert.AreEqual(managedReal, nativeReal, $"inverse, size {size}, real parts");
            CollectionAssert.AreEqual(managedImaginary, nativeImaginary, $"inverse, size {size}, imaginary");
        }
    }

    [TestMethod]
    public void ARoundTripIsTheSameOnBothSides()
    {
        // Forward then inverse, on each side, compared sample for sample: the identity for any input,
        // which means the two sides are the identity in the same way rather than merely close to it.
        const int Size = 256;

        var input = Input(Size);

        var managedReal = input.ToArray();
        var managedImaginary = new float[Size];

        var fft = new Fft(Size);
        fft.Forward(managedReal, managedImaginary);
        fft.Inverse(managedReal, managedImaginary);

        KolvirAudioNative.EnsureLoaded();

        var native = KolvirAudioAbi.FftCreate(Size);
        var nativeReal = input.ToArray();
        var nativeImaginary = new float[Size];

        try
        {
            Assert.AreEqual(0, KolvirAudioAbi.FftForward(native, nativeReal, nativeImaginary, Size));
            Assert.AreEqual(0, KolvirAudioAbi.FftInverse(native, nativeReal, nativeImaginary, Size));
        }
        finally
        {
            KolvirAudioAbi.FftDestroy(native);
        }

        CollectionAssert.AreEqual(managedReal, nativeReal, "the round trip's real parts");
        CollectionAssert.AreEqual(managedImaginary, nativeImaginary, "and its imaginary");
    }

    [TestMethod]
    public void ASizeThatIsNotAPowerOfTwoIsRefusedByBothSides()
    {
        KolvirAudioNative.EnsureLoaded();

        foreach (var size in new[] { 0u, 1u, 3u, 24u, 1000u })
        {
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new Fft((int)size), $"managed, {size}");
            Assert.AreEqual(IntPtr.Zero, KolvirAudioAbi.FftCreate(size), $"native, {size}");
        }
    }

    [TestMethod]
    public void AShortSpanIsRefusedByBothSides()
    {
        const int Size = 16;

        KolvirAudioNative.EnsureLoaded();

        var fft = new Fft(Size);
        var shortReal = new float[Size - 1];
        var shortImaginary = new float[Size - 1];

        Assert.ThrowsExactly<ArgumentException>(() => fft.Forward(shortReal, shortImaginary));

        var native = KolvirAudioAbi.FftCreate(Size);

        try
        {
            Assert.AreEqual(
                -1,
                KolvirAudioAbi.FftForward(native, shortReal, shortImaginary, Size - 1),
                "the native transform refuses a short span");
        }
        finally
        {
            KolvirAudioAbi.FftDestroy(native);
        }
    }

    /// <summary>One deterministic input, so both sides transform the same numbers rather than two guesses.</summary>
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

    private static (float[] Real, float[] Imaginary) TransformManaged(int size, float[] input, bool inverse)
    {
        var real = input.ToArray();
        var imaginary = new float[size];
        var fft = new Fft(size);

        if (inverse)
        {
            fft.Inverse(real, imaginary);
        }
        else
        {
            fft.Forward(real, imaginary);
        }

        return (real, imaginary);
    }

    private static (float[] Real, float[] Imaginary) TransformNative(int size, float[] input, bool inverse)
    {
        KolvirAudioNative.EnsureLoaded();

        var fft = KolvirAudioAbi.FftCreate((uint)size);

        Assert.AreNotEqual(IntPtr.Zero, fft, $"a transform of {size} points was built");
        Assert.AreEqual((uint)size, KolvirAudioAbi.FftSize(fft), "and reports its own size");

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
