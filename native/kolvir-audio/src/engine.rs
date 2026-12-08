//! The engine handle: options, the shared state the render thread reads, and start/stop.
//!
//! The split is deliberate. Everything the control side calls takes a lock, which is fine because
//! it is not the render thread. Everything the render thread touches is an atomic or a seqlock
//! read, so a control call is never able to block a block.

use std::ffi::CString;
use std::os::raw::{c_char, c_void};
use std::ptr;
use std::sync::atomic::{AtomicPtr, AtomicU32, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};

use crate::render::{Renderer, Worklet};
use crate::sink::{self, Sink};

/// Parameter indices. A real engine would allocate these from a descriptor table.
pub const PARAM_FREQUENCY: u32 = 0;
pub const PARAM_GAIN: u32 = 1;
pub const PARAM_COUNT: usize = 2;

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Device {
    /// The system's default output, through the platform's own API.
    System,
    /// A paced thread with no device behind it, so the pipeline runs where there is no audio
    /// hardware - a CI runner, or this VM.
    Null,
}

#[derive(Clone, Copy)]
pub struct Options {
    pub sample_rate: u32,
    pub channels: u32,
    pub frames_per_block: u32,
    pub device: Device,
}

impl Options {
    fn validate(&self) -> Result<(), String> {
        if !(8_000..=384_000).contains(&self.sample_rate) {
            return Err(format!(
                "sample rate {} is outside 8000..=384000",
                self.sample_rate
            ));
        }

        if !(1..=8).contains(&self.channels) {
            return Err(format!("channel count {} is outside 1..=8", self.channels));
        }

        if !(16..=8192).contains(&self.frames_per_block) {
            return Err(format!(
                "block of {} frames is outside 16..=8192",
                self.frames_per_block
            ));
        }

        Ok(())
    }
}

#[derive(Default)]
pub struct Stats {
    pub blocks: AtomicU64,
    pub frames: AtomicU64,
    pub worklet_calls: AtomicU64,
    pub render_allocs: AtomicU64,
    pub max_render_ns: AtomicU64,
    pub overruns: AtomicU64,
    pub running: AtomicU32,
    pub device_latency_us: AtomicU64,
}

pub struct StatsSnapshot {
    pub running: u32,
    pub blocks: u64,
    pub frames: u64,
    pub worklet_calls: u64,
    pub render_allocs: u64,
    pub max_render_ns: u64,
    pub overruns: u64,
    pub device_latency_us: u64,
}

/// One parameter, written by the control thread and read by the render thread.
///
/// A seqlock rather than a lock or a queue: the writer is a rare control call, the reader runs
/// every block, and the reader must never wait. An odd sequence number means a write is in
/// flight, and the reader simply keeps what it had for one more block.
pub struct ParamCell {
    sequence: AtomicU32,
    start: AtomicU32,
    end: AtomicU32,
    frames: AtomicU32,
}

impl ParamCell {
    const fn new(value: f32) -> Self {
        let bits = value.to_bits();
        Self {
            sequence: AtomicU32::new(0),
            start: AtomicU32::new(bits),
            end: AtomicU32::new(bits),
            frames: AtomicU32::new(1),
        }
    }

    pub(crate) fn write(&self, start: f32, end: f32, frames: u32) {
        self.sequence.fetch_add(1, Ordering::Relaxed);
        self.start.store(start.to_bits(), Ordering::Relaxed);
        self.end.store(end.to_bits(), Ordering::Relaxed);
        self.frames.store(frames.max(1), Ordering::Relaxed);
        self.sequence.fetch_add(1, Ordering::Release);
    }

    /// The ramp, with the generation it belongs to, or None when a write is in flight.
    ///
    /// The generation is what stops the renderer replaying a ramp it has already run: the cell
    /// keeps its last value, and only a new write produces a new generation.
    pub(crate) fn read(&self) -> Option<(u32, f32, f32, u32)> {
        let first = self.sequence.load(Ordering::Acquire);
        if first & 1 != 0 {
            return None;
        }

        let start = f32::from_bits(self.start.load(Ordering::Relaxed));
        let end = f32::from_bits(self.end.load(Ordering::Relaxed));
        let frames = self.frames.load(Ordering::Relaxed);
        let second = self.sequence.load(Ordering::Acquire);

        if first != second {
            return None;
        }

        Some((second / 2, start, end, frames))
    }
}

/// What the render thread and the control side both hold.
pub struct Shared {
    pub stats: Stats,
    pub params: [ParamCell; PARAM_COUNT],
    pub process: AtomicPtr<c_void>,
    pub user_state: AtomicPtr<c_void>,
}

struct Live {
    sink: Option<Sink>,
}

pub struct Engine {
    options: Options,
    shared: Arc<Shared>,
    live: Mutex<Live>,
    error: Mutex<CString>,
}

impl Engine {
    pub fn new(options: Options) -> Result<Self, String> {
        options.validate()?;

        Ok(Self {
            options,
            shared: Arc::new(Shared {
                stats: Stats::default(),
                params: [ParamCell::new(440.0), ParamCell::new(0.0)],
                process: AtomicPtr::new(ptr::null_mut()),
                user_state: AtomicPtr::new(ptr::null_mut()),
            }),
            live: Mutex::new(Live { sink: None }),
            error: Mutex::new(CString::new("").unwrap()),
        })
    }

    pub fn start(&self) -> Result<(), String> {
        let mut live = self.live.lock().map_err(|_| "engine lock poisoned")?;

        if live.sink.is_some() {
            return Ok(());
        }

        let renderer = Renderer::new(self.options, self.shared.clone());
        let sink = sink::open(renderer, &self.options, &self.shared)?;

        live.sink = Some(sink);
        self.shared.stats.running.store(1, Ordering::Relaxed);

        Ok(())
    }

    pub fn stop(&self) {
        if let Ok(mut live) = self.live.lock() {
            if let Some(sink) = live.sink.take() {
                sink.close();
            }
        }

        self.shared.stats.running.store(0, Ordering::Relaxed);
    }

    pub fn set_worklet(&self, worklet: Worklet) {
        // The state first, then the entry point with a release, so the render thread never sees a
        // live function pointer with a state that is not yet visible.
        self.shared
            .user_state
            .store(worklet.user_state, Ordering::Relaxed);
        self.shared
            .process
            .store(worklet.process as usize as *mut c_void, Ordering::Release);
    }

    pub fn clear_worklet(&self) {
        self.shared
            .process
            .store(ptr::null_mut(), Ordering::Release);
        self.shared
            .user_state
            .store(ptr::null_mut(), Ordering::Relaxed);
    }

    pub fn set_param_ramp(&self, param: u32, start: f32, end: f32, frames: u32) -> bool {
        match param as usize {
            index if index < PARAM_COUNT => {
                self.shared.params[index].write(start, end, frames);
                true
            }
            _ => false,
        }
    }

    pub fn stats(&self) -> StatsSnapshot {
        let stats = &self.shared.stats;

        StatsSnapshot {
            running: stats.running.load(Ordering::Relaxed),
            blocks: stats.blocks.load(Ordering::Relaxed),
            frames: stats.frames.load(Ordering::Relaxed),
            worklet_calls: stats.worklet_calls.load(Ordering::Relaxed),
            render_allocs: stats.render_allocs.load(Ordering::Relaxed),
            max_render_ns: stats.max_render_ns.load(Ordering::Relaxed),
            overruns: stats.overruns.load(Ordering::Relaxed),
            device_latency_us: stats.device_latency_us.load(Ordering::Relaxed),
        }
    }

    pub fn record_error(&self, message: String) {
        let cleaned = CString::new(message.replace('\0', " "))
            .unwrap_or_else(|_| CString::new("engine error").unwrap());

        if let Ok(mut slot) = self.error.lock() {
            *slot = cleaned;
        }
    }

    /// Valid until the next recorded error. The C# side copies it immediately.
    pub fn last_error_ptr(&self) -> *const c_char {
        match self.error.lock() {
            Ok(slot) => slot.as_ptr(),
            Err(_) => ptr::null(),
        }
    }
}

impl Drop for Engine {
    fn drop(&mut self) {
        self.stop();
    }
}
