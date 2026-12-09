//! Prototype: the realtime audio render thread in Rust, behind a versioned C ABI.
//!
//! This exists to answer two questions with code rather than opinion:
//!
//! 1. Does a Rust render thread keep its block deadline while the CLR is stopping threads for a
//!    collection?
//! 2. Can a C# application drive the engine through an ABI small enough to keep?
//!
//! Every struct that crosses the boundary starts with `size`, so a caller built against ABI 1
//! keeps working when ABI 2 appends a field: the callee reads what the size implies and nothing
//! else. That rule is worth adopting whatever happens to this prototype.

mod alloc_probe;
mod engine;
mod graph_abi;
pub mod fft;
mod fft_abi;
pub mod graph;
mod render;
mod sink;
pub mod wavetable;
mod wavetable_abi;

use std::os::raw::c_void;
use std::ptr;

pub use engine::{Device, Engine, Options, PARAM_COUNT, PARAM_FREQUENCY, PARAM_GAIN};
use render::Worklet;

/// The ABI this build speaks. A caller checks it once before anything else.
pub const KOLVIR_AUDIO_ABI_VERSION: u32 = 1;

/// The ABI this build speaks, for a caller that checks it by name.
#[no_mangle]
pub extern "C" fn kolvir_audio_abi_version() -> u32 {
    KOLVIR_AUDIO_ABI_VERSION
}

/// One render call's worth of parameters, already resolved per frame by the engine.
///
/// `param_values[param][frame]` is the value that param holds at that frame, so a caller that
/// wants sample-accurate automation does not have to reimplement the ramp arithmetic the engine
/// already did. The engine owns the storage; it is stable for the duration of the call only.
#[repr(C)]
pub struct KolvirWorkletCallV1 {
    pub size: u32,
    pub frames: u32,
    pub channels: u32,
    pub sample_rate: u32,
    /// Interleaved, `frames * channels` long, edited in place by the worklet.
    pub samples: *mut f32,
    pub param_count: u32,
    /// `param_count` pointers, each to `frames` values.
    pub param_values: *const *const f32,
    pub user_state: *mut c_void,
}

/// The application's own processing, as a native function the render thread calls in place.
///
/// This is the realtime-safe alternative to a C# worklet: nothing here enters the CLR, so a
/// collection cannot pause the thread that is holding the device's deadline. Passing null for
/// `process` uninstalls the worklet.
///
/// It is a parameter of [`kolvir_engine_set_worklet`] rather than a field of a struct: a nullable
/// function pointer inside a `#[repr(C)]` struct has no portable C spelling, and the header
/// generator is right to refuse to invent one.
pub type KolvirWorkletProcess = unsafe extern "C" fn(*const KolvirWorkletCallV1);

/// A per-frame ramp on one parameter, the shape that makes automation sample-accurate.
#[repr(C)]
pub struct KolvirParamRampV1 {
    pub size: u32,
    pub param: u32,
    pub start: f32,
    pub end: f32,
    pub frames: u32,
}

/// What the render thread has done, read from any thread.
#[repr(C)]
pub struct KolvirStatsV1 {
    pub size: u32,
    pub running: u32,
    pub blocks: u64,
    pub frames: u64,
    pub worklet_calls: u64,
    /// Allocations made by the render thread itself. Zero is the contract.
    pub render_allocs: u64,
    pub max_render_ns: u64,
    /// Blocks whose render took longer than the block itself, where the sink can tell.
    pub overruns: u64,
    pub device_latency_us: u64,
}

#[repr(C)]
pub struct KolvirEngineOptionsV1 {
    pub size: u32,
    pub sample_rate: u32,
    pub channels: u32,
    pub frames_per_block: u32,
    /// 0 opens the system's default output, 1 renders against a paced null sink.
    pub device: u32,
}

fn fits<T>(size: u32) -> bool {
    size as usize >= std::mem::size_of::<T>()
}

/// Creates an engine. The handle owns the render thread until it is destroyed.
///
/// # Safety
/// `options` must point to a `KolvirEngineOptionsV1` whose `size` covers it.
#[no_mangle]
pub unsafe extern "C" fn kolvir_engine_create(
    options: *const KolvirEngineOptionsV1,
) -> *mut Engine {
    if options.is_null() {
        return ptr::null_mut();
    }

    let options = &*options;
    if !fits::<KolvirEngineOptionsV1>(options.size) {
        return ptr::null_mut();
    }

    let device = match options.device {
        0 => Device::System,
        1 => Device::Null,
        _ => return ptr::null_mut(),
    };

    match Engine::new(Options {
        sample_rate: options.sample_rate,
        channels: options.channels,
        frames_per_block: options.frames_per_block,
        device,
    }) {
        Ok(engine) => Box::into_raw(Box::new(engine)),
        Err(_) => ptr::null_mut(),
    }
}

/// # Safety
/// `engine` must be a handle from [`kolvir_engine_create`] that has not been destroyed.
#[no_mangle]
pub unsafe extern "C" fn kolvir_engine_destroy(engine: *mut Engine) {
    if !engine.is_null() {
        drop(Box::from_raw(engine));
    }
}

/// # Safety
/// `engine` must be a live handle.
#[no_mangle]
pub unsafe extern "C" fn kolvir_engine_start(engine: *mut Engine) -> i32 {
    if engine.is_null() {
        return -1;
    }
    match (*engine).start() {
        Ok(()) => 0,
        Err(message) => {
            (*engine).record_error(message);
            -2
        }
    }
}

/// # Safety
/// `engine` must be a live handle.
#[no_mangle]
pub unsafe extern "C" fn kolvir_engine_stop(engine: *mut Engine) {
    if !engine.is_null() {
        (*engine).stop();
    }
}

/// Installs the native worklet. May be called before or between starts.
///
/// # Safety
/// `engine` must be a live handle; `process`, when not null, must stay callable and free of
/// allocation, locking and blocking for as long as it is installed. It runs on the render thread.
#[no_mangle]
pub unsafe extern "C" fn kolvir_engine_set_worklet(
    engine: *mut Engine,
    // Written inline rather than as `Option<KolvirWorkletProcess>`: the header generator turns a
    // nullable alias into an opaque struct, but an inline nullable function pointer into the C
    // function pointer a caller can actually assign.
    process: Option<unsafe extern "C" fn(*const KolvirWorkletCallV1)>,
    user_state: *mut c_void,
) -> i32 {
    if engine.is_null() {
        return -1;
    }

    match process {
        Some(process) => {
            (*engine).set_worklet(Worklet {
                process,
                user_state,
            });
            0
        }
        None => {
            (*engine).clear_worklet();
            0
        }
    }
}

/// Schedules a per-frame ramp. `frames` of 1 sets the value immediately.
///
/// # Safety
/// `engine` must be a live handle.
#[no_mangle]
pub unsafe extern "C" fn kolvir_engine_set_param_ramp(
    engine: *mut Engine,
    ramp: *const KolvirParamRampV1,
) -> i32 {
    if engine.is_null() || ramp.is_null() {
        return -1;
    }

    let ramp = &*ramp;
    if !fits::<KolvirParamRampV1>(ramp.size) {
        return -1;
    }

    if (*engine).set_param_ramp(ramp.param, ramp.start, ramp.end, ramp.frames) {
        0
    } else {
        -1
    }
}

/// Reads the counters. Safe to call while the engine is running.
///
/// # Safety
/// `engine` must be a live handle and `stats` must point to a writable `KolvirStatsV1`.
#[no_mangle]
pub unsafe extern "C" fn kolvir_engine_stats(
    engine: *mut Engine,
    stats: *mut KolvirStatsV1,
) -> i32 {
    if engine.is_null() || stats.is_null() {
        return -1;
    }

    if !fits::<KolvirStatsV1>((*stats).size) {
        return -1;
    }

    let snapshot = (*engine).stats();
    let size = (*stats).size;

    ptr::write(
        stats,
        KolvirStatsV1 {
            size,
            running: snapshot.running,
            blocks: snapshot.blocks,
            frames: snapshot.frames,
            worklet_calls: snapshot.worklet_calls,
            render_allocs: snapshot.render_allocs,
            max_render_ns: snapshot.max_render_ns,
            overruns: snapshot.overruns,
            device_latency_us: snapshot.device_latency_us,
        },
    );

    0
}

/// The last start failure, as a NUL-terminated string the engine owns until the next failure.
///
/// # Safety
/// `engine` must be a live handle.
#[no_mangle]
pub unsafe extern "C" fn kolvir_engine_last_error(
    engine: *mut Engine,
) -> *const std::os::raw::c_char {
    if engine.is_null() {
        return ptr::null();
    }

    (*engine).last_error_ptr()
}

/// The ABI is shared with the C# side through a header generated by `cbindgen`; this keeps the
/// crate honest about the layout it promises.
#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn every_boundary_struct_leads_with_its_size() {
        // Hand-written because a test that recomputes the offsets would agree with a mistake.
        assert_eq!(std::mem::size_of::<KolvirEngineOptionsV1>(), 20);
        assert_eq!(std::mem::size_of::<KolvirParamRampV1>(), 20);
        assert_eq!(std::mem::size_of::<KolvirStatsV1>(), 64);
        assert_eq!(std::mem::size_of::<KolvirWorkletCallV1>(), 48);
        // The graph's worklet call and the descriptor it is registered with. A worklet reads its planes
        // through the first of these, so a layout that drifted from the C# struct would not fail - it
        // would silently read the wrong field. The managed side pins the same numbers.
        assert_eq!(std::mem::size_of::<crate::graph::KolvirGraphWorkletCallV1>(), 80);
        assert_eq!(std::mem::size_of::<crate::graph::KolvirWorkletParamV1>(), 16);
        assert_eq!(KOLVIR_AUDIO_ABI_VERSION, 1);
    }

    #[test]
    fn the_size_field_is_first_in_every_struct() {
        assert_eq!(std::mem::offset_of!(KolvirEngineOptionsV1, size), 0);
        assert_eq!(std::mem::offset_of!(KolvirParamRampV1, size), 0);
        assert_eq!(std::mem::offset_of!(KolvirStatsV1, size), 0);
        assert_eq!(std::mem::offset_of!(KolvirWorkletCallV1, size), 0);
        assert_eq!(
            std::mem::offset_of!(crate::graph::KolvirGraphWorkletCallV1, size),
            0
        );
    }

    static CALLS: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
    static FIRST_FREQUENCY: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);
    static LAST_FREQUENCY: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);

    unsafe extern "C" fn record(call: *const KolvirWorkletCallV1) {
        use std::sync::atomic::Ordering;

        let call = unsafe { &*call };

        if CALLS.fetch_add(1, Ordering::Relaxed) == 0 && call.param_count >= 1 {
            let first = unsafe { **call.param_values };
            let last = unsafe { *(*call.param_values).add(call.frames as usize - 1) };
            FIRST_FREQUENCY.store(first.to_bits(), Ordering::Relaxed);
            LAST_FREQUENCY.store(last.to_bits(), Ordering::Relaxed);
        }

        let samples = (call.frames * call.channels) as usize;
        for index in 0..samples {
            unsafe { *call.samples.add(index) *= 0.5 };
        }
    }

    fn null_engine() -> Engine {
        Engine::new(Options {
            sample_rate: 48_000,
            channels: 2,
            frames_per_block: 128,
            device: Device::Null,
        })
        .expect("the null sink needs no device")
    }

    /// The end-to-end claim: a native worklet runs on the render thread, sees the ramp the engine
    /// resolved per frame, and the thread neither allocates nor misses a deadline.
    #[test]
    fn the_render_thread_calls_the_worklet_with_per_frame_values_and_does_not_allocate() {
        let engine = null_engine();

        assert!(engine.set_param_ramp(PARAM_GAIN, 1.0, 1.0, 1));
        assert!(engine.set_param_ramp(PARAM_FREQUENCY, 440.0, 880.0, 128));
        assert!(!engine.set_param_ramp(PARAM_COUNT as u32, 0.0, 0.0, 1));

        engine.set_worklet(Worklet {
            process: record,
            user_state: ptr::null_mut(),
        });

        engine.start().expect("the null sink starts");
        std::thread::sleep(std::time::Duration::from_millis(100));
        engine.stop();

        let stats = engine.stats();

        assert!(
            stats.blocks > 1,
            "expected several blocks, got {}",
            stats.blocks
        );
        assert_eq!(
            stats.worklet_calls, stats.blocks,
            "the worklet ran on every block"
        );
        assert_eq!(stats.render_allocs, 0, "the render thread allocated");

        // The ramp is resolved by the engine, not reimplemented by the worklet: the first block
        // sees 440 Hz at frame 0 and 880 Hz at the last frame of a 128-frame ramp.
        assert_eq!(
            f32::from_bits(FIRST_FREQUENCY.load(std::sync::atomic::Ordering::Relaxed)),
            440.0
        );
        assert_eq!(
            f32::from_bits(LAST_FREQUENCY.load(std::sync::atomic::Ordering::Relaxed)),
            880.0
        );

        // A block budget of 128 frames at 48 kHz is 2.67 ms; a render here is microseconds.
        assert_eq!(stats.overruns, 0, "a block missed its deadline");
    }

    #[test]
    fn another_threads_allocations_are_not_attributed_to_the_render_thread() {
        use std::sync::atomic::{AtomicBool, Ordering};
        use std::sync::Arc;

        // The probe counted process-wide once, which was only sound while nothing else allocated.
        // `cargo test` runs the other tests on their own threads, so a `Vec` built beside a render was
        // counted inside it and the render thread was reported as having allocated - which is how this
        // was found: the first CI run of this suite failed on two of three legs, with a library that
        // renders silence. This keeps an allocating thread busy for the whole render, which is the
        // condition that broke it.
        let stop = Arc::new(AtomicBool::new(false));
        let churn = std::thread::spawn({
            let stop = Arc::clone(&stop);
            move || {
                let mut keep: Vec<Vec<u8>> = Vec::new();

                while !stop.load(Ordering::Relaxed) {
                    keep.push(vec![0u8; 64]);

                    if keep.len() > 256 {
                        keep.clear();
                    }
                }
            }
        });

        let engine = null_engine();
        engine.start().expect("the null sink starts");
        std::thread::sleep(std::time::Duration::from_millis(100));
        engine.stop();

        stop.store(true, Ordering::Relaxed);
        churn.join().expect("the churning thread finishes");

        let stats = engine.stats();

        assert!(
            stats.blocks > 1,
            "expected several blocks, got {}",
            stats.blocks
        );
        assert_eq!(
            stats.render_allocs, 0,
            "another thread's allocations were counted against the render thread"
        );
    }

    #[test]
    fn a_handle_that_is_not_ours_is_rejected() {
        let engine = null_engine();

        unsafe {
            assert_eq!(kolvir_engine_start(ptr::null_mut()), -1);
            assert_eq!(kolvir_engine_stats(ptr::null_mut(), ptr::null_mut()), -1);
            assert_eq!(
                kolvir_engine_set_worklet(ptr::null_mut(), None, ptr::null_mut()),
                -1
            );
            assert_eq!(
                kolvir_engine_set_param_ramp(ptr::null_mut(), ptr::null_mut()),
                -1
            );
            assert_eq!(kolvir_engine_create(ptr::null()), ptr::null_mut());
            assert!(kolvir_engine_last_error(ptr::null_mut()).is_null());
            kolvir_engine_stop(ptr::null_mut());
            kolvir_engine_destroy(ptr::null_mut());
        }

        drop(engine);
    }
}
