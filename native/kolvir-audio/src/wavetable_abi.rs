//! The wavetable bank's C ABI.
//!
//! The bank is not a node and not a graph: it is the tables an oscillator reads, and it exists on this
//! side of the boundary so the oscillator's tables are built once, natively, rather than copied. What
//! these entry points are for today is measurement: the parity harness builds a bank on each side and
//! compares every sample of every table, which is the only way to know that a ported oscillator will
//! read the same numbers rather than merely sound the same.

use crate::wavetable::{WaveTableBank, Waveform, BANDS, TABLE_SIZE};

/// The samples in one table, so a caller sizes its copy without guessing.
#[no_mangle]
pub extern "C" fn kolvir_wavetable_table_size() -> u32 {
    TABLE_SIZE as u32
}

/// How many octave bands a bank holds at most.
#[no_mangle]
pub extern "C" fn kolvir_wavetable_bands() -> u32 {
    BANDS as u32
}

/// Builds a bank for one of the four standard waveforms, and hands over its ownership.
///
/// Returns null for a waveform that is not one of the four, or a rate of zero.
#[no_mangle]
pub extern "C" fn kolvir_wavetable_create(sample_rate: u32, waveform: u32) -> *mut WaveTableBank {
    if sample_rate == 0 {
        return std::ptr::null_mut();
    }

    let Some(waveform) = Waveform::from_u32(waveform) else {
        return std::ptr::null_mut();
    };

    Box::into_raw(Box::new(WaveTableBank::for_builtin(sample_rate, waveform)))
}

/// Drops a bank. Null is a no-op, so a failed create needs no branch.
///
/// # Safety
/// `bank` must be a pointer this module returned and not already destroyed.
#[no_mangle]
pub unsafe extern "C" fn kolvir_wavetable_destroy(bank: *mut WaveTableBank) {
    if !bank.is_null() {
        drop(unsafe { Box::from_raw(bank) });
    }
}

/// The highest band that has a table.
///
/// # Safety
/// `bank` must be a live bank pointer, or null.
#[no_mangle]
pub unsafe extern "C" fn kolvir_wavetable_highest(bank: *const WaveTableBank) -> i32 {
    if bank.is_null() {
        return -1;
    }

    unsafe { (*bank).highest() as i32 }
}

/// One band's samples: `kolvir_wavetable_table_size() + 1` of them, the last being a copy of the first.
///
/// Returns null for a band the bank does not have, which is what a rate too low for the octave means.
///
/// # Safety
/// `bank` must be a live bank pointer, and the samples it hands out live as long as the bank does.
#[no_mangle]
pub unsafe extern "C" fn kolvir_wavetable_table(bank: *const WaveTableBank, band: u32) -> *const f32 {
    if bank.is_null() {
        return std::ptr::null();
    }

    match unsafe { (*bank).table(band as usize) } {
        Some(samples) => samples.as_ptr(),
        None => std::ptr::null(),
    }
}

/// The octave band a frequency belongs to, or -1 when it has no table.
///
/// # Safety
/// `bank` must be a live bank pointer, or null.
#[no_mangle]
pub unsafe extern "C" fn kolvir_wavetable_band_for(bank: *const WaveTableBank, frequency: f64) -> i32 {
    if bank.is_null() {
        return -1;
    }

    match unsafe { (*bank).band_for(frequency) } {
        Some(band) => band as i32,
        None => -1,
    }
}

/// One sample of one band at a phase, interpolated.
///
/// # Safety
/// `bank` must be a live bank pointer, or null.
#[no_mangle]
pub unsafe extern "C" fn kolvir_wavetable_read(bank: *const WaveTableBank, band: i32, phase: f64) -> f32 {
    if bank.is_null() || band < 0 {
        return 0.0;
    }

    unsafe { (*bank).read(band as usize, phase) }
}
