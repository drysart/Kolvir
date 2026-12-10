//! The render thread's own state: the oscillator, the parameter ramps, and the worklet call.
//!
//! Everything here is allocated once in [`Renderer::new`], on the caller's thread. Nothing in
//! [`Renderer::render`] allocates, locks or blocks, which is what the allocation counter exists to
//! keep honest.

use std::os::raw::c_void;
use std::sync::atomic::Ordering;
use std::sync::Arc;
use std::time::Instant;

use crate::alloc_probe;
use crate::engine::{Options, Shared, PARAM_COUNT};
use crate::{KolvirWorkletCallV1, KolvirWorkletProcess};

/// A native function called in place on the render thread.
#[derive(Clone, Copy)]
pub struct Worklet {
    pub process: KolvirWorkletProcess,
    pub user_state: *mut c_void,
}

/// One parameter's current value and, if one is running, the ramp carrying it.
struct Param {
    value: f32,
    ramp: Option<Ramp>,
    generation: u32,
}

struct Ramp {
    start: f32,
    end: f32,
    position: u32,
    frames: u32,
}

impl Param {
    fn new(value: f32) -> Self {
        Self {
            value,
            ramp: None,
            generation: 0,
        }
    }

    /// Starts a ramp if the cell holds one this renderer has not already consumed.
    fn accept(&mut self, generation: u32, start: f32, end: f32, frames: u32) {
        if generation == self.generation {
            return;
        }

        self.generation = generation;
        self.ramp = Some(Ramp {
            start,
            end,
            position: 0,
            frames: frames.max(1),
        });
    }

    /// The value this parameter holds at the next frame, advancing the ramp by one frame.
    #[inline]
    fn tick(&mut self) -> f32 {
        if let Some(ramp) = &mut self.ramp {
            let t = if ramp.frames <= 1 {
                1.0
            } else {
                ramp.position as f32 / (ramp.frames - 1) as f32
            };

            self.value = ramp.start + (ramp.end - ramp.start) * t;
            ramp.position += 1;

            if ramp.position >= ramp.frames {
                self.value = ramp.end;
                self.ramp = None;
            }
        }

        self.value
    }
}

pub struct Renderer {
    shared: Arc<Shared>,
    sample_rate: f64,
    channels: usize,
    frames: usize,
    phase: f64,
    frequency: Param,
    gain: Param,
    /// `param_values[param][frame]`, handed to the worklet as a pointer per param.
    values: Vec<Vec<f32>>,
    pointers: Vec<*const f32>,
}

// The renderer lives on whichever thread renders; the pointers it holds are to its own storage.
unsafe impl Send for Renderer {}

impl Renderer {
    pub fn new(options: Options, shared: Arc<Shared>) -> Self {
        let frames = options.frames_per_block as usize;
        let channel_count = options.channels as usize;

        let values: Vec<Vec<f32>> = (0..PARAM_COUNT).map(|_| vec![0f32; frames]).collect();
        let pointers: Vec<*const f32> = values.iter().map(|v| v.as_ptr()).collect();

        Self {
            shared,
            sample_rate: options.sample_rate as f64,
            channels: channel_count,
            frames,
            phase: 0.0,
            frequency: Param::new(440.0),
            gain: Param::new(0.0),
            values,
            pointers,
        }
    }

    /// Fills `out` with one block of interleaved samples and runs the worklet over it.
    ///
    /// `out` may be longer than a block; the remainder is left untouched.
    pub fn render(&mut self, out: &mut [f32]) {
        alloc_probe::begin();
        let started = Instant::now();

        // Snapshot the ramps first: a writer is a control-thread call, and the seqlock read either
        // sees a whole ramp or sees none, never half of one.
        for (index, param) in [(0usize, &mut self.frequency), (1, &mut self.gain)] {
            if let Some((generation, start, end, frames)) = self.shared.params[index].read() {
                param.accept(generation, start, end, frames);
            }
        }

        let frames = self.frames.min(out.len() / self.channels.max(1));

        for frame in 0..frames {
            let frequency = self.frequency.tick();
            let gain = self.gain.tick();

            self.values[0][frame] = frequency;
            self.values[1][frame] = gain;

            let sample = (self.phase * std::f64::consts::TAU).sin() as f32 * gain;
            self.phase = (self.phase + frequency as f64 / self.sample_rate).fract();

            let base = frame * self.channels;
            for channel in 0..self.channels {
                out[base + channel] = sample;
            }
        }

        let process = self.shared.process.load(Ordering::Relaxed);
        if !process.is_null() {
            // SAFETY: the pointer was stored by `set_worklet` from a `KolvirWorkletProcess`, and the
            // caller's contract keeps it callable while it is installed.
            let process: KolvirWorkletProcess = unsafe { std::mem::transmute(process) };

            let call = KolvirWorkletCallV1 {
                size: std::mem::size_of::<KolvirWorkletCallV1>() as u32,
                frames: frames as u32,
                channels: self.channels as u32,
                sample_rate: self.sample_rate as u32,
                samples: out.as_mut_ptr(),
                param_count: PARAM_COUNT as u32,
                param_values: self.pointers.as_ptr(),
                user_state: self.shared.user_state.load(Ordering::Relaxed),
            };

            // SAFETY: the call struct lives for the duration of the call and points at this
            // renderer's own storage.
            unsafe { process(&call) };

            self.shared
                .stats
                .worklet_calls
                .fetch_add(1, Ordering::Relaxed);
        }

        let elapsed = started.elapsed().as_nanos() as u64;
        let allocations = alloc_probe::end();

        let stats = &self.shared.stats;
        stats.blocks.fetch_add(1, Ordering::Relaxed);
        stats.frames.fetch_add(frames as u64, Ordering::Relaxed);
        stats.max_render_ns.fetch_max(elapsed, Ordering::Relaxed);

        if allocations > 0 {
            stats
                .render_allocs
                .fetch_add(allocations, Ordering::Relaxed);
        }

        // The deadline the block itself sets: a render slower than this could not keep up.
        let budget_ns = (frames as u64 * 1_000_000_000) / self.sample_rate.max(1.0) as u64;
        if elapsed > budget_ns {
            stats.overruns.fetch_add(1, Ordering::Relaxed);
        }
    }
}
