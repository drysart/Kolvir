//! The transform's C ABI.
//!
//! Like the wavetable bank, this exists on this side of the boundary for measurement: the parity
//! harness builds a transform on each side and compares every bin of every size, which is the only way
//! to know that a ported convolver will produce the same samples rather than merely the same sound.
//!
//! A transform is a number of points and three arrays derived from it, so it is built here, on the
//! calling thread, and handed over as an opaque pointer: building one on the render thread would be the
//! one allocation the render thread is forbidden.

use crate::fft::Fft;

/// Builds a transform for `size` points and hands over its ownership.
///
/// Returns null for a size a radix-2 transform cannot express, which is anything below two points or
/// not a power of two.
#[no_mangle]
pub extern "C" fn kolvir_fft_create(size: u32) -> *mut Fft {
    match Fft::new(size as usize) {
        Some(fft) => Box::into_raw(Box::new(fft)),
        None => std::ptr::null_mut(),
    }
}

/// Drops a transform. Null is a no-op, so a failed create needs no branch.
///
/// # Safety
/// `fft` must be a pointer [`kolvir_fft_create`] returned and not already dropped, or null.
#[no_mangle]
pub unsafe extern "C" fn kolvir_fft_destroy(fft: *mut Fft) {
    if !fft.is_null() {
        // SAFETY: the pointer came from `Box::into_raw` in `kolvir_fft_create`, and dropping it here is
        // the only place it is freed.
        drop(unsafe { Box::from_raw(fft) });
    }
}

/// How many complex points a transform takes, or zero for a null pointer.
///
/// # Safety
/// `fft` must be a live transform pointer, or null.
#[no_mangle]
pub unsafe extern "C" fn kolvir_fft_size(fft: *mut Fft) -> u32 {
    if fft.is_null() {
        0
    } else {
        unsafe { (*fft).size() as u32 }
    }
}

/// Transforms time domain to frequency domain, in place, over `size` points.
///
/// # Returns
/// Zero on success, and a negative code when the transform is null or the spans are shorter than the
/// transform is: a caller with fewer samples than points has a bug rather than a short buffer.
///
/// # Safety
/// `fft` must be a live transform pointer, and each pointer must name at least `size` writable
/// `f32`s.
#[no_mangle]
pub unsafe extern "C" fn kolvir_fft_forward(
    fft: *mut Fft,
    real: *mut f32,
    imaginary: *mut f32,
    size: u32,
) -> i32 {
    if fft.is_null() || real.is_null() || imaginary.is_null() {
        return -1;
    }

    let size = size as usize;
    let transform = unsafe { &*fft };

    if size < transform.size() {
        return -1;
    }

    // SAFETY: the caller promises `size` writable floats behind each pointer, and `size` is at least
    // the transform's own, which is all the transform reads or writes.
    let real = unsafe { std::slice::from_raw_parts_mut(real, size) };
    let imaginary = unsafe { std::slice::from_raw_parts_mut(imaginary, size) };

    if transform.forward(real, imaginary) {
        0
    } else {
        -1
    }
}

/// Transforms frequency domain back to time domain, in place, and scales by one over the size.
///
/// # Returns
/// Zero on success, and a negative code under the same conditions `kolvir_fft_forward` refuses.
///
/// # Safety
/// `fft` must be a live transform pointer, and each pointer must name at least `size` writable
/// `f32`s.
#[no_mangle]
pub unsafe extern "C" fn kolvir_fft_inverse(
    fft: *mut Fft,
    real: *mut f32,
    imaginary: *mut f32,
    size: u32,
) -> i32 {
    if fft.is_null() || real.is_null() || imaginary.is_null() {
        return -1;
    }

    let size = size as usize;
    let transform = unsafe { &*fft };

    if size < transform.size() {
        return -1;
    }

    // SAFETY: the caller promises `size` writable floats behind each pointer, and `size` is at least
    // the transform's own.
    let real = unsafe { std::slice::from_raw_parts_mut(real, size) };
    let imaginary = unsafe { std::slice::from_raw_parts_mut(imaginary, size) };

    if transform.inverse(real, imaginary) {
        0
    } else {
        -1
    }
}
