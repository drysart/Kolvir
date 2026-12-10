//! Where the blocks go: a real device, or a paced thread with no device behind it.
//!
//! The null sink is not a test stub - it is the mode that makes this prototype runnable on a
//! machine with no output hardware, which is exactly what a CI runner is. It paces itself with the
//! same block period the device would impose, so the deadline arithmetic is exercised.

use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

#[cfg(feature = "device")]
use cpal::traits::StreamTrait;

use crate::engine::{Device, Options, Shared};
use crate::render::Renderer;

pub struct Sink {
    kind: Kind,
}

enum Kind {
    Null {
        stop: Arc<AtomicBool>,
        join: Option<JoinHandle<()>>,
    },
    #[cfg(feature = "device")]
    Device(cpal::Stream),
}

// The stream is only ever touched from the control thread: it is created there, started there and
// dropped there. Nothing hands it to the render thread.
unsafe impl Send for Sink {}

impl Sink {
    pub fn close(mut self) {
        match &mut self.kind {
            Kind::Null { stop, join } => {
                stop.store(true, Ordering::Release);
                if let Some(join) = join.take() {
                    let _ = join.join();
                }
            }
            #[cfg(feature = "device")]
            Kind::Device(stream) => {
                let _ = stream.pause();
            }
        }
    }
}

pub fn open(renderer: Renderer, options: &Options, shared: &Arc<Shared>) -> Result<Sink, String> {
    match options.device {
        Device::Null => Ok(null_sink(renderer, options)),
        Device::System => device_sink(renderer, options, shared),
    }
}

fn null_sink(mut renderer: Renderer, options: &Options) -> Sink {
    let stop = Arc::new(AtomicBool::new(false));
    let signal = Arc::clone(&stop);
    let frame_count = options.frames_per_block as usize;
    let channel_count = options.channels as usize;
    let block_ns = (frame_count as u64 * 1_000_000_000) / options.sample_rate.max(1) as u64;

    let join = thread::Builder::new()
        .name("kolvir audio (null)".to_string())
        .spawn(move || {
            // Allocated once, outside the loop: this is the buffer the render fills for the life of
            // the thread.
            let mut block = vec![0f32; frame_count * channel_count];
            let mut deadline = Instant::now();
            let period = Duration::from_nanos(block_ns);

            while !signal.load(Ordering::Relaxed) {
                renderer.render(&mut block);

                deadline += period;
                let now = Instant::now();

                if deadline > now {
                    thread::sleep(deadline - now);
                } else {
                    // Fell behind: skip the missed periods rather than trying to catch up forever.
                    deadline = now;
                }
            }
        })
        .expect("spawn the null sink thread");

    Sink {
        kind: Kind::Null {
            stop,
            join: Some(join),
        },
    }
}

#[cfg(feature = "device")]
fn device_sink(
    renderer: Renderer,
    options: &Options,
    shared: &Arc<Shared>,
) -> Result<Sink, String> {
    use cpal::traits::{DeviceTrait, HostTrait, StreamTrait};

    let host = cpal::default_host();
    let device = host
        .default_output_device()
        .ok_or_else(|| "the platform reports no default output device".to_string())?;

    let supported = device
        .default_output_config()
        .map_err(|e| format!("the default output configuration was refused: {e}"))?;

    let format = supported.sample_format();
    if format != cpal::SampleFormat::F32 {
        return Err(format!(
            "the default output is {format:?}, and this prototype only renders f32 without a conversion stage"
        ));
    }

    let config: cpal::StreamConfig = supported.into();
    if config.channels as u32 != options.channels {
        return Err(format!(
            "the output device has {} channels and the engine is configured for {}",
            config.channels, options.channels
        ));
    }

    let mut renderer = renderer;
    let errors = Arc::clone(shared);

    let stream = device
        .build_output_stream(
            &config,
            move |data: &mut [f32], _: &cpal::OutputCallbackInfo| {
                renderer.render(data);
            },
            move |error| {
                errors.stats.overruns.fetch_add(1, Ordering::Relaxed);
                let _ = error;
            },
            None,
        )
        .map_err(|e| format!("the output stream could not be built: {e}"))?;

    stream
        .play()
        .map_err(|e| format!("the output stream could not be started: {e}"))?;

    Ok(Sink {
        kind: Kind::Device(stream),
    })
}

#[cfg(not(feature = "device"))]
fn device_sink(
    _renderer: Renderer,
    _options: &Options,
    _shared: &Arc<Shared>,
) -> Result<Sink, String> {
    Err("this build has no device support; use the null device".to_string())
}
