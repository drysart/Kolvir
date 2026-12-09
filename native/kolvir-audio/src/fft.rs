//! The radix-2 fast Fourier transform, and the only one in the crate.
//!
//! Two nodes need a transform - the convolver, which needs it every quantum in both directions, and
//! the analyser, which needs it whenever someone reads a meter - and a second transform is a second
//! thing to get wrong. It is transcribed from `Fft`, because the two have to produce the same bits
//! rather than merely the same spectrum: a convolution multiplies two transforms and inverts the
//! product, so a twiddle that differs in the last place lands in every output sample.
//!
//! It is iterative rather than recursive because it runs on the render thread, and it allocates
//! nothing after construction: the bit-reversal order and the twiddle factors are computed once, for
//! the size it was built with.

/// One size's bit-reversal order and twiddles.
pub struct Fft {
    size: usize,
    /// Where each index moves to when the input is reordered, before the butterflies begin.
    reversed: Vec<u32>,
    /// The cosine of each twiddle, as `f32` because every product it enters is one.
    cosine: Vec<f32>,
    /// Its sine, negated at use for an inverse rather than stored twice.
    sine: Vec<f32>,
}

impl Fft {
    /// Builds a transform for one size, which must be a power of two of at least two points.
    ///
    /// Returns none for a size a radix-2 transform cannot express.
    pub fn new(size: usize) -> Option<Self> {
        if size < 2 || !size.is_power_of_two() {
            return None;
        }

        // The managed `Fft` takes its bit count from `Math.Log2`, which is exact on a power of two;
        // counting trailing zeros says the same thing without a float in the way.
        let bits = size.trailing_zeros() as usize;
        let mut reversed = Vec::with_capacity(size);
        let mut cosine = Vec::with_capacity(size / 2);
        let mut sine = Vec::with_capacity(size / 2);

        for index in 0..size {
            let mut value = index as u32;
            let mut flipped = 0u32;

            for _ in 0..bits {
                flipped = (flipped << 1) | (value & 1);
                value >>= 1;
            }

            reversed.push(flipped);
        }

        for index in 0..size / 2 {
            // The managed expression's own order: `-2 * PI * i / size`, associated to the left. The
            // argument is within one turn, which is the range where the two runtimes' `cos` and `sin`
            // agree exactly - unlike the wavetable's phasor steps, which do not.
            let angle = -2.0 * std::f64::consts::PI * index as f64 / size as f64;

            cosine.push(angle.cos() as f32);
            sine.push(angle.sin() as f32);
        }

        Some(Self {
            size,
            reversed,
            cosine,
            sine,
        })
    }

    /// How many complex points one transform takes.
    pub fn size(&self) -> usize {
        self.size
    }

    /// Transforms time domain to frequency domain, in place.
    ///
    /// A span shorter than the transform is refused rather than padded: a caller with fewer samples
    /// than points has a bug, and zeroing the rest silently would hide it.
    pub fn forward(&self, real: &mut [f32], imaginary: &mut [f32]) -> bool {
        self.transform(real, imaginary, false)
    }

    /// Transforms frequency domain back to time domain, in place, and scales by one over the size.
    pub fn inverse(&self, real: &mut [f32], imaginary: &mut [f32]) -> bool {
        self.transform(real, imaginary, true)
    }

    fn transform(&self, real: &mut [f32], imaginary: &mut [f32], inverse: bool) -> bool {
        let size = self.size;

        if real.len() < size || imaginary.len() < size {
            return false;
        }

        for index in 0..size {
            let target = self.reversed[index] as usize;

            if target > index {
                real.swap(index, target);
                imaginary.swap(index, target);
            }
        }

        let mut width = 2;

        while width <= size {
            let half = width / 2;
            let step = size / width;

            let mut start = 0;

            while start < size {
                for k in 0..half {
                    let twiddle = k * step;
                    let cosine = self.cosine[twiddle];
                    let sine = if inverse {
                        -self.sine[twiddle]
                    } else {
                        self.sine[twiddle]
                    };

                    let a = start + k;
                    let b = a + half;

                    let b_real = (real[b] * cosine) - (imaginary[b] * sine);
                    let b_imaginary = (real[b] * sine) + (imaginary[b] * cosine);

                    real[b] = real[a] - b_real;
                    imaginary[b] = imaginary[a] - b_imaginary;
                    real[a] += b_real;
                    imaginary[a] += b_imaginary;
                }

                start += width;
            }

            width <<= 1;
        }

        if !inverse {
            return true;
        }

        let scale = 1.0f32 / size as f32;

        for index in 0..size {
            real[index] *= scale;
            imaginary[index] *= scale;
        }

        true
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const SIZE: usize = 8;

    fn transform() -> Fft {
        Fft::new(SIZE).expect("eight points")
    }

    #[test]
    fn a_size_that_is_not_a_power_of_two_is_refused() {
        assert!(Fft::new(0).is_none());
        assert!(Fft::new(1).is_none(), "one point is not a transform");
        assert!(Fft::new(3).is_none());
        assert!(Fft::new(24).is_none());
        assert!(Fft::new(2).is_some());
        assert!(Fft::new(2048).is_some());
    }

    #[test]
    fn an_impulse_transforms_to_one_in_every_bin() {
        // The one case with no twiddle arithmetic to hide behind: a single sample at zero is one at
        // every frequency, real parts and imaginary both.
        let fft = transform();
        let mut real = [0.0f32; SIZE];
        let mut imaginary = [0.0f32; SIZE];

        real[0] = 1.0;

        assert!(fft.forward(&mut real, &mut imaginary));

        for index in 0..SIZE {
            assert_eq!(1.0, real[index], "bin {index}");
            assert_eq!(0.0, imaginary[index], "bin {index}");
        }
    }

    #[test]
    fn a_dc_signal_transforms_to_the_zeroth_bin_alone() {
        let fft = transform();
        let mut real = [1.0f32; SIZE];
        let mut imaginary = [0.0f32; SIZE];

        assert!(fft.forward(&mut real, &mut imaginary));

        assert_eq!(SIZE as f32, real[0], "every sample, summed");

        for index in 1..SIZE {
            assert!(real[index].abs() < 1e-6, "bin {index} holds {}", real[index]);
            assert!(imaginary[index].abs() < 1e-6, "bin {index} holds {}", imaginary[index]);
        }
    }

    #[test]
    fn a_sine_transforms_to_its_own_bin_and_its_mirror() {
        // A sine of one whole cycle across the window is purely imaginary in bins one and seven, and
        // nothing anywhere else - which is what makes a transform's bin index mean a frequency.
        let fft = transform();
        let mut real = [0.0f32; SIZE];
        let mut imaginary = [0.0f32; SIZE];

        for index in 0..SIZE {
            real[index] = (2.0 * std::f64::consts::PI * index as f64 / SIZE as f64).sin() as f32;
        }

        assert!(fft.forward(&mut real, &mut imaginary));

        assert!(real[1].abs() < 1e-6, "bin one's real part");
        assert!(real[SIZE - 1].abs() < 1e-6, "and its mirror's");
        assert!((imaginary[1] + (SIZE as f32 / 2.0)).abs() < 1e-6, "the sine's own amplitude");
        assert!((imaginary[SIZE - 1] - (SIZE as f32 / 2.0)).abs() < 1e-6, "with the other sign");
    }

    #[test]
    fn an_inverse_undoes_a_forward() {
        let fft = transform();
        let mut real = [0.0f32; SIZE];
        let mut imaginary = [0.0f32; SIZE];

        for index in 0..SIZE {
            real[index] = (index as f32 * 0.37).sin();
            imaginary[index] = (index as f32 * 0.11).cos();
        }

        let (original_real, original_imaginary) = (real, imaginary);

        assert!(fft.forward(&mut real, &mut imaginary));
        assert!(fft.inverse(&mut real, &mut imaginary));

        for index in 0..SIZE {
            assert!(
                (real[index] - original_real[index]).abs() < 1e-6,
                "real {index}: {} for {}",
                real[index],
                original_real[index]
            );
            assert!(
                (imaginary[index] - original_imaginary[index]).abs() < 1e-6,
                "imaginary {index}"
            );
        }
    }

    #[test]
    fn a_span_shorter_than_the_transform_is_refused() {
        let fft = transform();
        let mut real = [0.0f32; SIZE - 1];
        let mut imaginary = [0.0f32; SIZE - 1];

        assert!(!fft.forward(&mut real, &mut imaginary));
    }

    #[test]
    fn a_longer_span_is_transformed_in_its_first_points() {
        // A caller with a bigger buffer than the transform is not a bug: the convolver keeps both
        // halves of a real signal in one span. Only the first `size` points take part.
        let fft = transform();
        let mut real = [0.0f32; SIZE * 2];
        let mut imaginary = [0.0f32; SIZE * 2];

        real[0] = 1.0;
        real[SIZE] = 99.0;

        assert!(fft.forward(&mut real, &mut imaginary));

        assert_eq!(1.0, real[0], "the impulse, transformed");
        assert_eq!(99.0, real[SIZE], "and the point past the transform, untouched");
    }

    #[test]
    fn a_transform_allocates_nothing_after_it_is_built() {
        let fft = Fft::new(2048).expect("a transform");
        let mut real = vec![0.0f32; 2048];
        let mut imaginary = vec![0.0f32; 2048];

        for index in 0..2048 {
            real[index] = (index as f32 * 0.01).sin();
        }

        crate::alloc_probe::begin();
        fft.forward(&mut real, &mut imaginary);
        fft.inverse(&mut real, &mut imaginary);
        let allocations = crate::alloc_probe::end();

        assert_eq!(0, allocations, "the transform allocated");
    }
}
