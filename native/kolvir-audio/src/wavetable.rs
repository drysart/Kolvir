//! Band-limited wavetables: the part of the oscillator that is not realtime.
//!
//! An oscillator reads a table of one cycle of its waveform at a phase that advances by its frequency.
//! A naive table aliases - a sawtooth's harmonics fold back down the spectrum - so the specification's
//! answer, and this one, is a table per octave band, each built from only the harmonics that fit below
//! the band's Nyquist frequency. Eleven bands of 2048 samples cover 20 Hz to 40 kHz.
//!
//! Transcribed from `WaveTableBank`, whose shape is deliberate in three places:
//!
//! - a table has one extra sample, a copy of its first, so a read at the very end interpolates into the
//!   start without a branch;
//! - a harmonic is added by walking a rotating phasor round its cycle rather than by a sine per sample,
//!   renormalised every sixty-four samples so rounding cannot accumulate into an amplitude the harmonic
//!   never had;
//! - a band whose bottom is above Nyquist is left as silence rather than built, and its index is never
//!   a band the bank reports.

/// Samples in one table, one cycle of the waveform.
pub const TABLE_SIZE: usize = 2048;

/// The frequency the first band starts at, in hertz.
pub const BASE_FREQUENCY: f64 = 20.0;

/// How many octave bands a bank holds.
pub const BANDS: usize = 11;

/// The most harmonics a table can express, which is one per two samples.
pub const MAX_PARTIALS: usize = TABLE_SIZE / 2;

/// The four waveforms a bank can be built for, in the order the managed `OscillatorType` declares them.
///
/// `Custom` is not here: it is a caller's own coefficients, which travel through [`WaveTableBank::create`]
/// rather than through a name.
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Waveform {
    Sine,
    Square,
    Sawtooth,
    Triangle,
}

impl Waveform {
    /// The waveform an ABI or a command carries.
    pub const fn from_u32(value: u32) -> Option<Self> {
        match value {
            0 => Some(Self::Sine),
            1 => Some(Self::Square),
            2 => Some(Self::Sawtooth),
            3 => Some(Self::Triangle),
            _ => None,
        }
    }
}

/// One sample rate's tables for one waveform.
pub struct WaveTableBank {
    /// `BANDS` tables of `TABLE_SIZE + 1` samples, one after another.
    tables: Vec<f32>,
    /// The highest band that has a table, which is zero for a rate so low that only the first fits.
    highest: usize,
    nyquist: f64,
}

impl WaveTableBank {
    /// Builds a bank from the specification's Fourier coefficients.
    ///
    /// `real` holds the cosine coefficients and `imag` the sine ones, both indexed by harmonic with the
    /// DC term at zero ignored. `normalize` scales each table so its peak is exactly one, which is what
    /// makes the four standard waveforms comparable in loudness.
    pub fn create(sample_rate: u32, real: &[f32], imag: &[f32], normalize: bool) -> Self {
        let mut tables = vec![0.0f32; BANDS * (TABLE_SIZE + 1)];
        let mut highest: Option<usize> = None;
        let nyquist = sample_rate as f64 / 2.0;

        for band in 0..BANDS {
            let bottom = BASE_FREQUENCY * 2f64.powf(band as f64);
            let top = BASE_FREQUENCY * 2f64.powf(band as f64 + 1.0);

            // A band that starts above Nyquist has nothing to play. One that straddles Nyquist keeps
            // its fundamental: a tone between half the Nyquist frequency and Nyquist is a tone, and
            // dropping its fundamental would leave the top octave silent.
            if bottom >= nyquist {
                continue;
            }

            let mut partials = (nyquist / top).floor().max(1.0) as usize;
            partials = partials.min(real.len().min(imag.len()) - 1);
            partials = partials.min(MAX_PARTIALS);

            highest = Some(band);

            let offset = band * (TABLE_SIZE + 1);

            for harmonic in 1..=partials {
                let cosine = real[harmonic] as f64;
                let sine = imag[harmonic] as f64;

                if cosine == 0.0 && sine == 0.0 {
                    continue;
                }

                add_partial(&mut tables[offset..offset + TABLE_SIZE], harmonic, cosine, sine);
            }

            if normalize {
                normalize_table(&mut tables[offset..offset + TABLE_SIZE]);
            }

            // The wrap sample, so a read at the very end interpolates into the start.
            tables[offset + TABLE_SIZE] = tables[offset];
        }

        Self {
            tables,
            highest: highest.unwrap_or(0),
            nyquist,
        }
    }

    /// The bank for one of the four standard waveforms, which are the only coefficients that are not a
    /// caller's.
    pub fn for_builtin(sample_rate: u32, waveform: Waveform) -> Self {
        let (real, imag) = coefficients(waveform);

        Self::create(sample_rate, &real, &imag, true)
    }

    /// The highest band that has a table.
    pub fn highest(&self) -> usize {
        self.highest
    }

    /// The rate this bank was tabulated for, halved - the frequency above which nothing has a table.
    pub fn nyquist(&self) -> f64 {
        self.nyquist
    }

    /// One band's `TABLE_SIZE + 1` samples, the last being a copy of the first.
    pub fn table(&self, band: usize) -> Option<&[f32]> {
        if band > self.highest {
            return None;
        }

        let offset = band * (TABLE_SIZE + 1);

        Some(&self.tables[offset..offset + TABLE_SIZE + 1])
    }

    /// The octave band a frequency belongs to, or none when it has no table.
    ///
    /// A frequency at or above Nyquist reads as silence: a tone whose own fundamental would alias is
    /// not a tone any table can rescue.
    pub fn band_for(&self, frequency: f64) -> Option<usize> {
        if !(frequency > 0.0) || frequency >= self.nyquist {
            return None;
        }

        let band = (frequency / BASE_FREQUENCY).log2().floor();

        if !band.is_finite() {
            return None;
        }

        Some((band.max(0.0) as usize).min(self.highest))
    }

    /// Reads one band at a phase, interpolating between samples.
    ///
    /// A phase outside `[0, 1)` wraps rather than clamping: a negative phase is a phase.
    pub fn read(&self, band: usize, phase: f64) -> f32 {
        if band > self.highest {
            return 0.0;
        }

        let offset = band * (TABLE_SIZE + 1);
        let position = (phase - phase.floor()) * TABLE_SIZE as f64;
        let index = position as usize;
        let fraction = position - index as f64;

        if index >= TABLE_SIZE {
            return self.tables[offset + TABLE_SIZE];
        }

        let first = self.tables[offset + index];
        let second = self.tables[offset + index + 1];

        // The difference between two samples stays `f32` until it meets the fraction, which is what the
        // managed expression's types say and what keeps the last place right.
        let difference = second - first;

        (first as f64 + ((difference as f64) * fraction)) as f32
    }
}

/// The specification's coefficients for a standard waveform, and the DC term with them.
fn coefficients(waveform: Waveform) -> (Vec<f32>, Vec<f32>) {
    // One array long enough for every partial a table can express.
    let real = vec![0.0f32; MAX_PARTIALS + 1];
    let mut imag = vec![0.0f32; MAX_PARTIALS + 1];

    for harmonic in 1..=MAX_PARTIALS {
        let n = harmonic as f64;

        imag[harmonic] = match waveform {
            Waveform::Sine => {
                if harmonic == 1 {
                    1.0
                } else {
                    0.0
                }
            }

            // 2/(n*pi) * (1 - cos(n*pi)): zero on even harmonics, 4/(n*pi) on odd ones.
            Waveform::Square => (2.0 / (n * std::f64::consts::PI)
                * (1.0 - (n * std::f64::consts::PI).cos())) as f32,

            Waveform::Sawtooth => {
                let sign = if harmonic % 2 == 1 { 1.0 } else { -1.0 };

                (sign * 2.0 / (n * std::f64::consts::PI)) as f32
            }

            // Note the order and the integer square: `n * n * PI * PI` is `((n*n)*PI)*PI`, and it is
            // written that way for the same reason the managed one is.
            Waveform::Triangle => {
                let squared = (harmonic * harmonic) as f64;

                (8.0 * (n * std::f64::consts::PI / 2.0).sin()
                    / (squared * std::f64::consts::PI * std::f64::consts::PI)) as f32
            }
        };
    }

    (real, imag)
}

/// Adds one harmonic to a table by walking a rotating phasor round its cycle.
///
/// A phasor rather than a sine per sample, because the alternative is 2048 transcendentals per harmonic
/// per band. It is renormalised every sixty-four samples, so rounding cannot accumulate into an
/// amplitude the harmonic did not have.
fn add_partial(table: &mut [f32], harmonic: usize, cosine: f64, sine: f64) {
    let step = 2.0 * std::f64::consts::PI * harmonic as f64 / TABLE_SIZE as f64;
    let step_cos = step.cos();
    let step_sin = step.sin();
    let mut cos = 1.0f64;
    let mut sin = 0.0f64;

    for (index, sample) in table.iter_mut().enumerate() {
        *sample += ((cosine * cos) + (sine * sin)) as f32;

        let next_cos = (cos * step_cos) - (sin * step_sin);
        let next_sin = (sin * step_cos) + (cos * step_sin);

        cos = next_cos;
        sin = next_sin;

        if index & 63 == 63 {
            let magnitude = ((cos * cos) + (sin * sin)).sqrt();

            if magnitude > 0.0 {
                cos /= magnitude;
                sin /= magnitude;
            }
        }
    }
}

/// Scales a table so its largest excursion is exactly one.
fn normalize_table(table: &mut [f32]) {
    let mut peak = 0.0f32;

    for sample in table.iter() {
        let magnitude = sample.abs();

        if magnitude > peak {
            peak = magnitude;
        }
    }

    if peak <= 0.0 {
        return;
    }

    let scale = 1.0f32 / peak;

    for sample in table.iter_mut() {
        *sample *= scale;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const RATE: u32 = 48_000;

    fn sine() -> WaveTableBank {
        WaveTableBank::for_builtin(RATE, Waveform::Sine)
    }

    #[test]
    fn a_sine_table_is_a_sine() {
        let bank = sine();

        // Band nine spans 10240 Hz to 20480 Hz, against a Nyquist of 24000: one partial fits, which is
        // the fundamental alone - so the table is a sine and nothing else.
        let table = bank.table(9).expect("a table");

        assert!(table[0].abs() < 1e-6, "a sine starts at zero: {}", table[0]);
        assert!((table[TABLE_SIZE / 4] - 1.0).abs() < 1e-6, "and peaks a quarter of the way round");
    }

    #[test]
    fn every_standard_waveform_peaks_at_full_scale() {
        for waveform in [Waveform::Sine, Waveform::Square, Waveform::Sawtooth, Waveform::Triangle] {
            let bank = WaveTableBank::for_builtin(RATE, waveform);
            let table = bank.table(4).expect("a table");
            let peak = table.iter().fold(0.0f32, |peak, sample| peak.max(sample.abs()));

            assert!(
                (peak - 1.0).abs() < 1e-6,
                "{waveform:?} peaks at {peak} rather than at full scale"
            );
        }
    }

    #[test]
    fn a_table_ends_with_a_copy_of_its_first_sample() {
        let bank = sine();
        let table = bank.table(3).expect("a table");

        assert_eq!(table[0], table[TABLE_SIZE], "the wrap sample");
    }

    #[test]
    fn band_selection_follows_the_octaves_from_twenty_hertz() {
        let bank = sine();

        assert_eq!(Some(0), bank.band_for(20.0));
        assert_eq!(Some(0), bank.band_for(39.9));
        assert_eq!(Some(1), bank.band_for(40.0));
        assert_eq!(Some(9), bank.band_for(10_240.0));
    }

    #[test]
    fn a_frequency_with_no_table_selects_none() {
        let bank = sine();

        assert_eq!(None, bank.band_for(0.0), "silence");
        assert_eq!(None, bank.band_for(-20.0), "and a negative frequency");
        assert_eq!(None, bank.band_for(24_000.0), "Nyquist itself");
    }

    #[test]
    fn a_band_above_nyquist_is_never_selected() {
        // At 1000 Hz the Nyquist is 500, so only bands whose bottom is under it exist: bands 0 to 4
        // start at 20, 40, 80, 160 and 320 Hz, and band 5 starts at 640.
        let bank = WaveTableBank::for_builtin(1_000, Waveform::Sine);

        assert_eq!(4, bank.highest(), "the last band that fits");
        assert_eq!(None, bank.table(5));
        assert_eq!(Some(4), bank.band_for(499.0));
    }

    #[test]
    fn reading_at_a_phase_interpolates_between_neighbouring_samples() {
        let bank = sine();
        let table = bank.table(9).expect("a table");
        let half = bank.read(9, 0.5 / TABLE_SIZE as f64);

        assert_eq!(table[0], bank.read(9, 0.0), "an exact phase is an exact sample");
        assert!((half - (table[0] + table[1]) * 0.5).abs() < 1e-6, "and half way is half way");
    }

    #[test]
    fn reading_a_band_the_bank_does_not_have_is_silence() {
        // At 48 kHz every band exists, so this needs a bank too slow to have them all: at 1000 Hz the
        // last table is band four and a read above it is silence rather than a stray sample.
        let slow = WaveTableBank::for_builtin(1_000, Waveform::Sine);

        assert_eq!(0.0, slow.read(5, 0.25), "above the highest band");
        assert_ne!(0.0, slow.read(4, 0.25), "and a band that is in range is not silent");

        // The fast bank has all eleven, and the last of them is a real table.
        assert_ne!(0.0, sine().read(BANDS - 1, 0.25), "band ten at 48 kHz");
    }
}
