namespace Kolvir.Feature.Audio;

/// <summary>
/// The radix-2 fast Fourier transform, and the only one in the feature.
/// </summary>
/// <remarks>
/// <para>
/// Two nodes need a transform - the convolver, which needs it every quantum in both directions, and
/// the analyser, which needs it whenever someone reads a meter - and a second transform is a second
/// thing to get wrong. The test project reaches this one through the assembly's
/// <c>InternalsVisibleTo</c>, so the suite's spectral assertions do not ship a third.
/// </para>
/// <para>
/// It is iterative rather than recursive because it runs on the render thread, and it allocates
/// nothing after construction: the bit-reversal order and the twiddle factors are computed once for
/// the size it was built with.
/// </para>
/// </remarks>
internal sealed class Fft
{
    private readonly int _size;
    private readonly int _bits;
    private readonly int[] _reversed;
    private readonly float[] _cosine;
    private readonly float[] _sine;

    /// <summary>Builds a transform for one size.</summary>
    /// <param name="size">The number of complex points, which must be a power of two.</param>
    public Fft(int size)
    {
        if (size < 2 || (size & (size - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "A radix-2 transform is a power of two.");
        }

        _size = size;
        _bits = (int)Math.Log2(size);
        _reversed = new int[size];
        _cosine = new float[size / 2];
        _sine = new float[size / 2];

        for (int i = 0; i < size; i++)
        {
            int value = i;
            int reversed = 0;

            for (int bit = 0; bit < _bits; bit++)
            {
                reversed = (reversed << 1) | (value & 1);
                value >>= 1;
            }

            _reversed[i] = reversed;
        }

        for (int i = 0; i < size / 2; i++)
        {
            double angle = -2 * Math.PI * i / size;

            _cosine[i] = (float)Math.Cos(angle);
            _sine[i] = (float)Math.Sin(angle);
        }
    }

    /// <summary>The number of complex points in one transform.</summary>
    public int Size => _size;

    /// <summary>Transforms time domain to frequency domain, in place.</summary>
    /// <param name="real">The real parts.</param>
    /// <param name="imaginary">The imaginary parts.</param>
    public void Forward(Span<float> real, Span<float> imaginary) => Transform(real, imaginary, inverse: false);

    /// <summary>Transforms frequency domain back to time domain, in place, and scales by one over the size.</summary>
    /// <param name="real">The real parts.</param>
    /// <param name="imaginary">The imaginary parts.</param>
    public void Inverse(Span<float> real, Span<float> imaginary) => Transform(real, imaginary, inverse: true);

    private void Transform(Span<float> real, Span<float> imaginary, bool inverse)
    {
        if (real.Length < _size || imaginary.Length < _size)
        {
            throw new ArgumentException("A transform needs as many samples as it was built for.", nameof(real));
        }

        int size = _size;

        for (int i = 0; i < size; i++)
        {
            int j = _reversed[i];

            if (j > i)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imaginary[i], imaginary[j]) = (imaginary[j], imaginary[i]);
            }
        }

        for (int width = 2; width <= size; width <<= 1)
        {
            int half = width / 2;
            int step = size / width;

            for (int start = 0; start < size; start += width)
            {
                for (int k = 0; k < half; k++)
                {
                    int twiddle = k * step;
                    float cosine = _cosine[twiddle];
                    float sine = inverse ? -_sine[twiddle] : _sine[twiddle];
                    int a = start + k;
                    int b = a + half;
                    float bReal = (real[b] * cosine) - (imaginary[b] * sine);
                    float bImaginary = (real[b] * sine) + (imaginary[b] * cosine);

                    real[b] = real[a] - bReal;
                    imaginary[b] = imaginary[a] - bImaginary;
                    real[a] += bReal;
                    imaginary[a] += bImaginary;
                }
            }
        }

        if (!inverse)
        {
            return;
        }

        float scale = 1f / size;

        for (int i = 0; i < size; i++)
        {
            real[i] *= scale;
            imaginary[i] *= scale;
        }
    }
}