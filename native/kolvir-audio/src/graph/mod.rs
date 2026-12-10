//! The native graph: ports, planes, a walk, the queue an application thread mutates it through, and
//! the nodes this slice ports.
//!
//! This is slice S0 of `dev-docs/NATIVE-AUDIO-PORT-SCOPE.md` - the render walk, the port planes, the
//! parameter resolution and the automation they read - plus the command ring, which is what makes the
//! whole thing usable from an application thread rather than only from a test.
//!
//! Ported today: `AudioNodeCore`'s planes and edges, `GraphRenderer`'s walk and parameter fill - and
//! its handling of a cycle through a delay,
//! `AudioParamTimeline`'s evaluation, `CommandRing`, the command application `ApplyCommands` does, the
//! channel mixer, and eleven processors - `ConstantSourceNode`, `GainNode`, `BiquadFilterNode`,
//! `StereoPannerNode`, `DelayNode`, `IIRFilterNode`, `WaveShaperNode`, `DynamicsCompressorNode`,
//! `AudioBufferSourceNode`, `ChannelSplitterNode` and `ChannelMergerNode`, and the wavetable bank an
//! oscillator will read once that node is ported.
//! Not ported, and named where it matters: five of the seventeen nodes.

pub mod automation;
pub mod command;
pub mod mixer;
pub mod ring;
pub mod stream;

use automation::Timeline;
use command::{Command, CommandKind};
pub use mixer::Interpretation;
use ring::{Ring, DRAIN_LIMIT, RING_CAPACITY};
use stream::StreamData;

use crate::fft::Fft;
use crate::wavetable::{WaveTableBank, Waveform, MAX_PARTIALS};

use std::cell::UnsafeCell;
use std::os::raw::c_void;
use std::sync::atomic::{AtomicPtr, AtomicU32, AtomicU64, AtomicUsize, Ordering};

/// Frames in one render quantum: the specification's 128, the same on every machine for ever.
pub const FRAMES_PER_QUANTUM: usize = 128;

/// The widest one port of one node can be, as `AudioGraphConstants.MaxChannelsPerPort`.
pub const MAX_CHANNELS_PER_PORT: usize = 16;

/// The most parameters any node has.
///
/// Five is a compressor's threshold, knee, ratio, attack and release. A worklet is the reason this is
/// not five: it declares its own descriptors, so the bound is the port's rather than a node's, and
/// sixteen is what a processor with a band's worth of controls reaches. A worklet that declares more
/// is refused at the boundary rather than truncated.
pub const MAX_PARAMS_PER_NODE: usize = 16;

/// The most coefficients an `IIRFilterNode` takes in each direction.
///
/// Twenty is the specification's limit and the managed node's, and it is also the stride of the
/// per-channel history: a tap can read at most this far back.
pub const MAX_IIR_TAPS: usize = 20;
/// The range a parameter accepts, as the managed `AudioParam` does.
///
/// A parameter's range is not decoration: `AssignValue` clamps to it, so a frequency asked for above
/// Nyquist is Nyquist and a pan asked for beyond hard right is hard right. A port that skipped the
/// clamp would diverge only for callers who asked for nonsense - which is exactly the kind of caller
/// a slider makes.
#[derive(Clone, Copy, Debug)]
pub struct Range {
    pub min: f32,
    pub max: f32,
}

impl Range {
    const UNBOUNDED: Self = Self {
        min: f32::MIN,
        max: f32::MAX,
    };

    const fn new(min: f32, max: f32) -> Self {
        Self { min, max }
    }

    pub fn clamp(&self, value: f32) -> f32 {
        value.clamp(self.min, self.max)
    }
}

/// The most ports a node has: a splitter's sixteen outputs or a merger's sixteen inputs.
pub const MAX_PORTS: usize = 16;

/// Plane slots per node: sixteen channels of input plus sixteen of output, however they are spread.
///
/// Doubled, because a worklet may be two inputs and two outputs - a crossfade or a sidechain - and
/// each of its ports is laid out as wide as one can be. A node that is not a worklet still uses at
/// most half of this.
pub const MAX_PORT_PLANES: usize = 4 * MAX_CHANNELS_PER_PORT;

/// How many nodes a graph holds unless its options say otherwise.
///
/// Every slot is allocated at construction and every slot's planes exist from then on, because
/// materializing a node on the render thread would be an allocation on the render thread. A graph of
/// this size costs about 128 KB of planes at two channels and 256 frames.
pub const DEFAULT_NODE_CAPACITY: usize = 64;

/// How many edges one node accepts.
pub const EDGE_CAPACITY: usize = 16;

/// What a node does with its input.
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum NodeKind {
    /// Mixes its input into the interleaved block the caller reads.
    Destination,
    /// Multiplies its input by its gain.
    Gain,
    /// Ignores its input and writes its offset.
    Constant,
    /// A two-pole, two-zero filter, with the eight responses the specification defines.
    Biquad,
    /// Splits an N-channel input into N mono outputs.
    Splitter,
    /// Merges N mono inputs into one N-channel output.
    Merger,
    /// Equal-power panning: one mono or stereo input in, stereo out.
    Panner,
    /// A delay line with a fixed maximum length and a delay time that may move while it runs.
    Delay,
    /// An arbitrary feed-forward, feed-back filter whose coefficients are fixed at construction.
    Iir,
    /// A transfer curve applied per sample, which the caller may replace while the graph runs.
    WaveShaper,
    /// A feed-forward compressor, with the specification's parameters and an algorithm that is ours.
    Compressor,
    /// Plays an `AudioBuffer` once or round and round, at a rate that may change while it plays.
    BufferSource,
    /// Reads a band-limited table at a frequency, which is a tone rather than a recording.
    Oscillator,
    /// Convolves its input with an impulse response, partitioned at the render quantum.
    Convolver,
    /// Passes its input through and keeps a recent copy that a meter can be read from.
    Analyser,
    /// The application's own processing, called back into once per quantum with its own ports.
    Worklet,
    /// Reads a ring its caller fills from a decoder, one frame at a time and in its own timeline.
    StreamSource,
}

/// What a node was built with, beyond its kind.
///
/// Two nodes take an argument at construction that nothing else can infer from the graph: a splitter
/// and a merger are built with a port count, and a delay is built with a length that is also the upper
/// bound of its one parameter. Both are needed before the node exists, so both travel with the
/// registration. A worklet takes three, for the same reason: the shape of a node whose shape its
/// author chose cannot be inferred from a graph that has not rendered it yet.
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Config {
    /// How many ports a splitter or a merger is built with. Ignored by every other kind.
    pub width: usize,
    /// How long a delay line is, in seconds. Ignored by every other kind.
    pub max_delay: f32,
    /// How many input ports a worklet has. Ignored by every other kind.
    pub inputs: usize,
    /// How many output ports it has.
    pub outputs: usize,
    /// How many parameters it declared, which is also its `param_count`.
    pub params: usize,
}

impl Config {
    /// A config for a node built one port wide, which is every node but a delay and a worklet.
    pub const fn plain() -> Self {
        Self {
            width: 1,
            max_delay: 0.0,
            inputs: 1,
            outputs: 1,
            params: 0,
        }
    }

    /// A config built `width` ports wide.
    pub const fn width(width: usize) -> Self {
        Self {
            width,
            ..Self::plain()
        }
    }

    /// A config for a delay line up to `max_delay` seconds long.
    pub const fn delay(max_delay: f32) -> Self {
        Self {
            max_delay,
            ..Self::plain()
        }
    }

    /// A config for a worklet with its own port counts and as many parameters as it declared.
    pub const fn worklet(inputs: usize, outputs: usize, params: usize) -> Self {
        Self {
            inputs,
            outputs,
            params,
            ..Self::plain()
        }
    }
}

impl NodeKind {
    /// How many input ports a node of this kind has for its `config`.
    pub fn input_ports(self, config: Config) -> usize {
        let width = config.width;

        match self {
            Self::Destination
            | Self::Gain
            | Self::Biquad
            | Self::Splitter
            | Self::Panner
            | Self::Delay
            | Self::Iir
            | Self::WaveShaper
            | Self::Compressor
            | Self::Convolver
            | Self::Analyser => 1,
            Self::Constant | Self::BufferSource | Self::Oscillator | Self::StreamSource => 0,
            Self::Merger => width.clamp(1, MAX_PORTS),
            Self::Worklet => config.inputs.min(MAX_PORTS),
        }
    }

    /// How many output ports a node of this kind has for its `config`.
    pub fn output_ports(self, config: Config) -> usize {
        let width = config.width;

        match self {
            Self::Destination => 0,
            Self::Constant
            | Self::Gain
            | Self::Biquad
            | Self::Merger
            | Self::Panner
            | Self::Delay
            | Self::Iir
            | Self::WaveShaper
            | Self::Compressor
            | Self::BufferSource
            | Self::Oscillator
            | Self::Convolver
            | Self::Analyser
            | Self::StreamSource => 1,
            Self::Splitter => width.clamp(1, MAX_PORTS),
            Self::Worklet => config.outputs.min(MAX_PORTS),
        }
    }

    /// The range one of this node's parameters accepts, per the managed `AudioParam`'s own bounds.
    ///
    /// A delay's ceiling is the line's own length rather than anything about the graph, which is why
    /// the node's `Config` is an argument here and not only a sample rate.
    fn param_range(self, index: usize, sample_rate: u32, config: Config) -> Range {
        match (self, index) {
            // A gain and an offset are unbounded in the managed node.
            (Self::Gain, 0) | (Self::Constant, 0) => Range::UNBOUNDED,
            // The specification's own bounds, which the managed constructor passes as Nyquist and
            // the widest detune a cent count can express.
            (Self::Biquad, 0) => Range::new(0.0, sample_rate as f32 / 2.0),
            (Self::Biquad, 1) => Range::new(-153_600.0, 153_600.0),
            (Self::Biquad, 2) => Range::new(-770.0, 770.0),
            (Self::Biquad, 3) => Range::new(-40.0, 40.0),
            (Self::Panner, 0) => Range::new(-1.0, 1.0),
            (Self::Delay, 0) => Range::new(0.0, config.max_delay.max(0.0)),
            // The compressor's five, which are the specification's own bounds: a threshold from
            // silence up to full scale, a knee of at most 40 dB, a ratio of at least one, and two time
            // constants from instantaneous to a second.
            (Self::Compressor, 0) => Range::new(-100.0, 0.0),
            (Self::Compressor, 1) => Range::new(0.0, 40.0),
            (Self::Compressor, 2) => Range::new(1.0, 20.0),
            (Self::Compressor, 3) | (Self::Compressor, 4) => Range::new(0.0, 1.0),
            // A playback rate and a detune are both unbounded in the managed node.
            (Self::BufferSource, 0) | (Self::BufferSource, 1) => Range::UNBOUNDED,
            // An oscillator's frequency is bounded by the rate it was built for, and its detune by
            // the widest cent count, which are the managed constructor's own arguments.
            (Self::Oscillator, 0) => {
                Range::new(-(sample_rate as f32) / 2.0, sample_rate as f32 / 2.0)
            }
            (Self::Oscillator, 1) => Range::new(-153_600.0, 153_600.0),
            // A worklet's parameter bounds are the ones its descriptor declared, which the control
            // half copies in when the registration arrives - so `attach_worklet` overwrites whatever
            // was here.
            (Self::Worklet, _) => Range::UNBOUNDED,
            _ => Range::UNBOUNDED,
        }
    }

    /// How many samples one channel of a delay line must hold to produce `max_delay` seconds of delay
    /// at `sample_rate`.
    ///
    /// The quantum and two samples of slack are the room a delay needs to read behind its own write
    /// head, and they are the managed line's own sizing rather than a tidier one: a capacity that
    /// differs by a sample moves every read position in the line.
    pub fn delay_capacity(max_delay: f32, sample_rate: u32) -> usize {
        ((max_delay.max(0.0) * sample_rate as f32).ceil() as usize)
            + FRAMES_PER_QUANTUM
            + 2
    }
}

/// The eight responses a biquad can take, in the order the managed `BiquadFilterType` declares them.
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum FilterType {
    Lowpass,
    Highpass,
    Bandpass,
    Lowshelf,
    Highshelf,
    Peaking,
    Notch,
    Allpass,
}

impl FilterType {
    /// The managed enum's values, which is what the ABI carries.
    pub const fn from_u32(value: u32) -> Option<Self> {
        match value {
            0 => Some(Self::Lowpass),
            1 => Some(Self::Highpass),
            2 => Some(Self::Bandpass),
            3 => Some(Self::Lowshelf),
            4 => Some(Self::Highshelf),
            5 => Some(Self::Peaking),
            6 => Some(Self::Notch),
            7 => Some(Self::Allpass),
            _ => None,
        }
    }
}

impl NodeKind {
    /// The kind an ABI or a command carries.
    pub const fn from_u32(value: u32) -> Option<Self> {
        match value {
            0 => Some(Self::Destination),
            1 => Some(Self::Gain),
            2 => Some(Self::Constant),
            3 => Some(Self::Biquad),
            4 => Some(Self::Splitter),
            5 => Some(Self::Merger),
            6 => Some(Self::Panner),
            7 => Some(Self::Delay),
            8 => Some(Self::Iir),
            9 => Some(Self::WaveShaper),
            10 => Some(Self::Compressor),
            11 => Some(Self::BufferSource),
            12 => Some(Self::Oscillator),
            13 => Some(Self::Convolver),
            14 => Some(Self::Analyser),
            15 => Some(Self::Worklet),
            16 => Some(Self::StreamSource),
            _ => None,
        }
    }

    fn param_count(self, config: Config) -> usize {
        match self {
            Self::Destination => 0,
            Self::Gain | Self::Constant | Self::Panner | Self::Delay => 1,
            Self::Splitter | Self::Merger | Self::Iir | Self::WaveShaper => 0,
            // A convolver has no parameters: its response is the whole of what it is.
            Self::Convolver => 0,
            // Neither does an analyser: what a meter is told is read by the meter, not by the walk.
            Self::Analyser => 0,
            // A stream's rate is its decoder's, not a parameter: nothing resamples it but the rate the
            // caller declared, so there is nothing for automation to move.
            Self::StreamSource => 0,
            // A worklet declares its own, which is the one count a kind cannot know.
            Self::Worklet => config.params.min(MAX_PARAMS_PER_NODE),
            // frequency, detune, Q, gain
            Self::Biquad => 4,
            // threshold, knee, ratio, attack, release
            Self::Compressor => 5,
            // playback rate, detune
            Self::BufferSource => 2,
            // frequency, detune
            Self::Oscillator => 2,
        }
    }

    /// The value a parameter holds before anything is scheduled on it.
    fn param_default(self, index: usize) -> f32 {
        match (self, index) {
            // An unset gain passes its input through, and an unset constant source sounds.
            (Self::Gain, 0) | (Self::Constant, 0) => 1.0,
            // Centred.
            (Self::Panner, 0) => 0.0,
            // No delay at all, which passes its input straight through.
            (Self::Delay, 0) => 0.0,
            // The specification's compressor defaults: -24 dB, a 30 dB knee, 12 to 1, and 3 ms of
            // attack letting go over 250 ms.
            (Self::Compressor, 0) => -24.0,
            (Self::Compressor, 1) => 30.0,
            (Self::Compressor, 2) => 12.0,
            (Self::Compressor, 3) => 0.003,
            (Self::Compressor, 4) => 0.25,
            // Play at the buffer's own speed, untuned.
            (Self::BufferSource, 0) => 1.0,
            (Self::BufferSource, 1) => 0.0,
            // The concert pitch, untuned - the specification's own default.
            (Self::Oscillator, 0) => 440.0,
            (Self::Oscillator, 1) => 0.0,
            // 350 Hz at no detune, Q of 1, no shelf gain: the specification's low-pass defaults.
            (Self::Biquad, 0) => 350.0,
            (Self::Biquad, 1) => 0.0,
            (Self::Biquad, 2) => 1.0,
            (Self::Biquad, 3) => 0.0,
            // A worklet's own, which travel with its descriptors.
            (Self::Worklet, _) => 0.0,
            _ => 0.0,
        }
    }
}

/// One port of one node: where its planes start in the node's arena, and how wide it is this quantum.
///
/// The arena is `MAX_PORT_PLANES` plane slots of 128 frames, which is enough for sixteen channels of
/// input and sixteen of output however they are spread - a gain's single input and output, or a
/// splitter's one wide input and sixteen mono outputs, which is the same thirty-two planes a different
/// way round.
#[derive(Clone, Copy, Debug, Default)]
pub struct Port {
    /// The first plane of this port within the node's arena.
    plane: u8,
    /// How many channels this port carries in the quantum being rendered.
    channels: u8,
}

impl Port {
    /// How many channels this port carries.
    pub fn channels(&self) -> usize {
        self.channels as usize
    }
}

/// One edge into a node: which output of which node feeds which input port.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Edge {
    pub source: usize,
    pub source_port: u8,
    pub target_port: u8,
}

/// An `IIRFilterNode`'s coefficients, normalized by `a0` before they get here.
///
/// Fixed arrays rather than slices: twenty is the most a filter can take, so one of these is the
/// biggest one there is and a graph can hold a slot for every node without asking the allocator for
/// anything at a quantum boundary.
#[derive(Clone, Copy)]
struct IirCoefficients {
    numerator: [f64; MAX_IIR_TAPS],
    denominator: [f64; MAX_IIR_TAPS],
    feeds: usize,
    feedback: usize,
}

impl IirCoefficients {
    const NONE: Self = Self {
        numerator: [0.0; MAX_IIR_TAPS],
        denominator: [0.0; MAX_IIR_TAPS],
        feeds: 0,
        feedback: 0,
    };
}

/// Where an `IIRFilterNode`'s coefficients are, and how many of each there are.
///
/// The coefficients are the control half's, like a delay's line and for the same reason: they arrive
/// before the node does, and a render thread may not allocate. They never change after the
/// registration, so this holds a shared pointer rather than a cell.
#[derive(Clone, Copy)]
struct IirState {
    coefficients: *const IirCoefficients,
    feeds: usize,
    feedback: usize,
}

impl IirState {
    const NONE: Self = Self {
        coefficients: std::ptr::null(),
        feeds: 0,
        feedback: 0,
    };

    fn is_attached(&self) -> bool {
        !self.coefficients.is_null()
    }
}

/// An `AudioBufferSourceNode`'s samples, and everything about them that the walk needs.
///
/// Planar, like the managed buffer: one plane of `frames` samples per channel. The control half
/// allocates it when the node is asked for and never touches it again, which is what lets the node
/// hold a shared pointer to it.
struct AudioBufferData {
    samples: Box<[f32]>,
    frames: usize,
    channels: usize,
    rate: u32,
}

impl AudioBufferData {
    /// One channel's samples.
    fn plane(&self, channel: usize) -> &[f32] {
        let start = channel * self.frames;

        &self.samples[start..start + self.frames]
    }
}

/// An `AudioBufferSourceNode`'s playback state, which is the whole of what carries between quanta.
#[derive(Clone, Copy)]
struct SourceState {
    /// The samples, owned by the control half.
    buffer: *const AudioBufferData,
    frames: usize,
    channels: usize,
    /// The buffer's own rate, which is what makes a clip play at its own speed on any context.
    rate: f64,
    started: bool,
    finished: bool,
    /// Where in the buffer the next frame reads from, in buffer frames.
    position: f64,
    start_time: f64,
    stop_time: f64,
    offset: f64,
    duration: f64,
    loop_on: bool,
    loop_start: f64,
    loop_end: f64,
}

impl SourceState {
    const NONE: Self = Self {
        buffer: std::ptr::null(),
        frames: 0,
        channels: 0,
        rate: 0.0,
        started: false,
        finished: false,
        position: 0.0,
        start_time: f64::INFINITY,
        stop_time: f64::INFINITY,
        offset: 0.0,
        duration: 0.0,
        loop_on: false,
        loop_start: 0.0,
        loop_end: 0.0,
    };

    fn is_attached(&self) -> bool {
        !self.buffer.is_null()
    }
}

/// How long a convolver's impulse response may be, in seconds.
///
/// The managed node's own limit, and it is a limit for a reason: a response is cut into partitions of
/// one quantum each and every partition is a spectrum, so ten seconds at 44.1 kHz is 1,724 partitions
/// and roughly 3.5 MB per channel. The specification sets no limit at all; accepting an hour-long file
/// and failing on the allocation would be worse than saying no.
pub const MAX_IMPULSE_SECONDS: f64 = 10.0;

/// The widest a convolver's response and output are, which the managed node fixes at a stereo pair.
pub const MAX_CONVOLVER_CHANNELS: usize = 2;

/// A convolver's transform size: one block in, one block of overlap out.
///
/// The response is partitioned at exactly the render quantum, which is what makes the node's own
/// latency zero - the output for block `n` uses the transform of block `n` immediately - and it is why
/// this is twice the quantum rather than something a caller chooses.
pub const CONVOLVER_SIZE: usize = FRAMES_PER_QUANTUM * 2;

/// The most recent frames an analyser keeps, which is also the largest transform it accepts.
pub const ANALYSER_CAPACITY: usize = 32_768;

/// The smallest transform an analyser accepts, as its own `FftSize` bound.
pub const ANALYSER_MIN_SIZE: usize = 32;

/// One transform's worth of what a read needs.
pub struct AnalyserSpectrum {
    /// The transform's size, which is also how many frames a time-domain read returns.
    size: usize,
    transform: Fft,
    /// The magnitudes of the last read, in decibels, which the smoothing leans on. Written by whoever
    /// reads the meter, which may be two threads at once - the managed node has the same property, and
    /// a meter read from two threads is a caller's business rather than a graph's.
    magnitudes: UnsafeCell<Box<[f32]>>,
}

impl AnalyserSpectrum {
    fn new(size: usize) -> Option<Self> {
        if size < ANALYSER_MIN_SIZE || size > ANALYSER_CAPACITY || !size.is_power_of_two() {
            return None;
        }

        Some(Self {
            size,
            transform: Fft::new(size)?,
            magnitudes: UnsafeCell::new(vec![0.0f32; size / 2].into_boxed_slice()),
        })
    }

    /// Computes the spectrum of the most recent frames, smoothed against the last read.
    ///
    /// Transcribed from the managed `Compute`, including the places where an expression's *types*
    /// decide the last place: the two products and their sum are `f32` and only the square root is
    /// taken in `f64`, and the smoothing is `f64` arithmetic over a widened `f32`.
    fn compute(&self, ring: *const f32, capacity: usize, write: usize, smoothing: f64) {
        let size = self.size;
        let mut real = vec![0.0f32; size];
        let mut imaginary = vec![0.0f32; size];

        for index in 0..size {
            // The Blackman window's own expression, with each argument inside two turns of zero -
            // which is the range where the two runtimes' `cos` agree exactly, unlike a phasor's.
            let turn = std::f64::consts::PI * 2.0 * index as f64 / size as f64;
            let window = 0.42 - (0.5 * turn.cos()) + (0.08 * (2.0 * turn).cos());

            // SAFETY: the ring is the walk's to write and this is a read of one `f32`; a reader is
            // allowed to see the quantum being rendered or the one before it, which is what the
            // specification says a read may do.
            let sample = unsafe { *ring.add(analyser_index(write, capacity, size - 1 - index)) };

            real[index] = (sample as f64 * window) as f32;
        }

        if !self.transform.forward(&mut real, &mut imaginary) {
            return;
        }

        // SAFETY: the magnitudes are this reader's to write, for the same reason the ring is the
        // walk's - a meter is a reading and not a mix.
        let magnitudes = unsafe { &mut *self.magnitudes.get() };

        for bin in 0..magnitudes.len() {
            let re = real[bin];
            let im = imaginary[bin];
            let power = (re * re) + (im * im);
            let magnitude = (power as f64).sqrt();
            let decibels = if magnitude > 0.0 {
                20.0 * (magnitude * 2.0 / size as f64).log10()
            } else {
                // The managed floor for silence, which is a reading nobody looks at rather than an
                // undefined one.
                -1000.0
            };

            magnitudes[bin] =
                ((smoothing * magnitudes[bin] as f64) + ((1.0 - smoothing) * decibels)) as f32;
        }
    }

    /// How many bins a read returns.
    fn bins(&self) -> usize {
        self.size / 2
    }

    /// The magnitudes' first element, for a reader that has just computed them.
    fn magnitudes(&self) -> *mut f32 {
        // SAFETY: a read of the pointer inside the cell, never of the samples - the same as `ring`.
        unsafe { (*self.magnitudes.get()).as_mut_ptr() }
    }
}

/// An analyser's shared state: the ring the walk writes, and the spectrum a reader asks for.
///
/// This is the first node whose state is read by a thread that is not the render thread. The spectrum
/// is computed when somebody asks for a meter, on the thread that asks, which is what keeps a
/// transform off the render thread and out of quanta nobody is looking at - and it makes three
/// different lifetimes in one struct, each separated by what protects it:
///
/// - the ring is written by the walk and read by a caller, one `f32` at a time;
/// - the write index is an atomic published at the end of every quantum, so a reader sees a whole
///   quantum or none of it rather than half of one;
/// - the spectrum is published by the control thread through an atomic pointer, and no spectrum is
///   ever freed while the graph lives - so a reader that has loaded one is reading settled memory
///   rather than racing a change of size.
pub struct AnalyserData {
    /// `ANALYSER_CAPACITY` mono frames, a ring.
    ring: UnsafeCell<Box<[f32]>>,
    /// Where the next frame goes.
    write: AtomicUsize,
    /// The spectrum reads use, which a change of size replaces.
    spectrum: AtomicPtr<AnalyserSpectrum>,
    /// Every spectrum this node has ever had, so the one a reader is inside is never freed under it -
    /// boxed, because pushing onto the list must not move a spectrum a reader is already inside.
    /// Written only by the control thread and never read by anybody else.
    retired: UnsafeCell<Vec<Box<AnalyserSpectrum>>>,
    /// How much of the previous read carries into the next, as `f64` bits.
    ///
    /// `f64` rather than `f32`, unlike the decibel bounds: the managed constant is a `double` and its
    /// default 0.8 is not representable in `f32`, so a widened `f32` moved every reading by a fraction
    /// of a decibel - `1 - 0.8f32` times the floor is `-199.99999` where the walk has `-200`. A meter
    /// is compared against the other renderer's, so the constant has to be the same number.
    smoothing: AtomicU64,
    /// The decibels a byte read maps to zero, and to 255, as `f32` bits.
    min_decibels: AtomicU32,
    max_decibels: AtomicU32,
}

impl AnalyserData {
    fn new(size: usize) -> Option<Box<Self>> {
        let spectrum = AnalyserSpectrum::new(size)?;

        Some(Box::new(Self {
            ring: UnsafeCell::new(vec![0.0f32; ANALYSER_CAPACITY].into_boxed_slice()),
            write: AtomicUsize::new(0),
            spectrum: AtomicPtr::new(Box::into_raw(Box::new(spectrum))),
            retired: UnsafeCell::new(Vec::new()),
            smoothing: AtomicU64::new(0.8f64.to_bits()),
            min_decibels: AtomicU32::new((-100.0f32).to_bits()),
            max_decibels: AtomicU32::new((-30.0f32).to_bits()),
        }))
    }

    /// The ring's first sample, for the walk to write and a reader to read.
    fn ring(&self) -> *mut f32 {
        // SAFETY: a read of the pointer inside the cell, never of the samples; both threads use the
        // pointer and neither of them holds a reference to the box.
        unsafe { (*self.ring.get()).as_mut_ptr() }
    }

    fn write(&self) -> usize {
        self.write.load(Ordering::Acquire)
    }

    fn set_write(&self, write: usize) {
        self.write.store(write, Ordering::Release);
    }

    /// The spectrum reads use, or none for a node that was never given one.
    fn spectrum(&self) -> Option<&AnalyserSpectrum> {
        let pointer = self.spectrum.load(Ordering::Acquire);

        if pointer.is_null() {
            return None;
        }

        // SAFETY: the pointer is one this node published, and no spectrum is ever freed while the graph
        // lives - which is why `retired` exists.
        Some(unsafe { &*pointer })
    }

    /// Replaces the spectrum with one for `size`, keeping the old one alive.
    fn replace_spectrum(&self, size: usize) -> bool {
        let Some(spectrum) = AnalyserSpectrum::new(size) else {
            return false;
        };

        let pointer = Box::into_raw(Box::new(spectrum));

        // SAFETY: only the control thread writes `retired`, and nothing else reads it.
        let retired = unsafe { &mut *self.retired.get() };
        let previous = self.spectrum.swap(pointer, Ordering::AcqRel);

        if !previous.is_null() {
            // SAFETY: the pointer came from `Box::into_raw` in this method or in `new`, and it is put
            // back in exactly one place - here.
            retired.push(unsafe { Box::from_raw(previous) });
        }

        true
    }

    fn smoothing(&self) -> f64 {
        f64::from_bits(self.smoothing.load(Ordering::Acquire))
    }

    fn set_smoothing(&self, value: f64) {
        // The managed setter clamps to the range a time constant may take.
        let clamped = value.clamp(0.0, 1.0);

        self.smoothing.store(clamped.to_bits(), Ordering::Release);
    }

    fn decibels(&self) -> (f64, f64) {
        (
            f32::from_bits(self.min_decibels.load(Ordering::Acquire)) as f64,
            f32::from_bits(self.max_decibels.load(Ordering::Acquire)) as f64,
        )
    }

    fn set_decibels(&self, min: f64, max: f64) {
        // The managed properties are plain `double`s with no clamping, so these are too - and they are
        // stored as `f32` bits because that is the width a byte read needs.
        self.min_decibels
            .store((min as f32).to_bits(), Ordering::Release);
        self.max_decibels
            .store((max as f32).to_bits(), Ordering::Release);
    }

    /// How many frames and bins a read of this analyser returns, which a caller needs before it can
    /// size a destination.
    pub fn size(&self) -> Option<usize> {
        self.spectrum().map(|spectrum| spectrum.size)
    }

    /// The most recent `size` frames in order, oldest first - which is the order the specification's
    /// `getFloatTimeDomainData` fills its array in, and the order a waveform is drawn in.
    fn time_domain(&self, destination: &mut [f32]) -> bool {
        let Some(spectrum) = self.spectrum() else {
            return false;
        };

        let size = spectrum.size;

        if destination.len() < size {
            return false;
        }

        let ring = self.ring();
        let write = self.write();

        for index in 0..size {
            // SAFETY: one `f32` read, as `compute` does, with the same allowance for the quantum in
            // flight.
            destination[index] =
                unsafe { *ring.add(analyser_index(write, ANALYSER_CAPACITY, size - 1 - index)) };
        }

        true
    }

    /// The same frames, scaled to bytes centred on 128.
    fn byte_time_domain(&self, destination: &mut [u8]) -> bool {
        let Some(spectrum) = self.spectrum() else {
            return false;
        };

        let size = spectrum.size;

        if destination.len() < size {
            return false;
        }

        let ring = self.ring();
        let write = self.write();

        for index in 0..size {
            // SAFETY: as `time_domain`.
            let sample =
                unsafe { *ring.add(analyser_index(write, ANALYSER_CAPACITY, size - 1 - index)) };
            let value = (128.0f32 + (127.0 * sample)) as i32;

            destination[index] = value.clamp(0, 255) as u8;
        }

        true
    }

    /// The spectrum in decibels, smoothed, which is what a meter draws.
    fn frequency_data(&self, destination: &mut [f32]) -> bool {
        if !self.compute() {
            return false;
        }

        let Some(spectrum) = self.spectrum() else {
            return false;
        };

        // SAFETY: this thread computed them a line ago, after `compute` returned; a meter read from two
        // threads at once is a caller's business rather than a graph's.
        let magnitudes =
            unsafe { std::slice::from_raw_parts_mut(spectrum.magnitudes(), spectrum.bins()) };

        if destination.len() < magnitudes.len() {
            return false;
        }

        destination[..magnitudes.len()].copy_from_slice(magnitudes);

        true
    }

    /// The same spectrum, scaled between the two decibel bounds as bytes.
    fn byte_frequency_data(&self, destination: &mut [u8]) -> bool {
        if !self.compute() {
            return false;
        }

        let Some(spectrum) = self.spectrum() else {
            return false;
        };

        // SAFETY: as `frequency_data` - computed here, one line ago.
        let magnitudes =
            unsafe { std::slice::from_raw_parts(spectrum.magnitudes(), spectrum.bins()) };
        let (min, max) = self.decibels();
        let range = max - min;
        let range = if range == 0.0 { 1.0 } else { range };

        if destination.len() < magnitudes.len() {
            return false;
        }

        for (index, magnitude) in magnitudes.iter().enumerate() {
            let scaled = 255.0 * (*magnitude as f64 - min) / range;

            destination[index] = (scaled as i32).clamp(0, 255) as u8;
        }

        true
    }

    /// Computes the spectrum, which every frequency read does first.
    fn compute(&self) -> bool {
        let Some(spectrum) = self.spectrum() else {
            return false;
        };

        spectrum.compute(
            self.ring(),
            ANALYSER_CAPACITY,
            self.write(),
            self.smoothing(),
        );

        true
    }
}

/// Where the frame `age` behind the newest sits in an analyser's ring.
///
/// The managed node's own arithmetic, including the loop: an `age` past one turn of the ring wraps
/// rather than clamping.
fn analyser_index(write: usize, capacity: usize, age: usize) -> usize {
    let mut index = write as isize - 1 - age as isize;

    while index < 0 {
        index += capacity as isize;
    }

    index as usize
}

/// An impulse response, transformed into partitions, and the tail line its contributions accumulate in.
///
/// Like a buffer source's samples this is allocated by the control half, because the walk may not
/// allocate and a response is megabytes. Unlike them it is also *written* by the walk: the tail line is
/// the node's running sum, shifted one block every quantum. The separation is the same one the delay
/// line uses - the response arrays are immutable once built and the tail is the walk's alone - which is
/// what makes a shared pointer to one sound.
struct ConvolverData {
    /// The transform the partitions were made with, which the walk reuses for the incoming block. It
    /// is a field here rather than shared with the graph because it belongs to the response's lifetime
    /// and costs two kilobytes beside the megabytes beside it.
    transform: Fft,
    /// How many quanta of response there are.
    partitions: usize,
    /// How many channels the response has, one or two: a mono response convolves every input channel.
    channels: usize,
    /// `channels * partitions` spectra, each `CONVOLVER_SIZE` values.
    response_real: Box<[f32]>,
    response_imaginary: Box<[f32]>,
    /// `MAX_CONVOLVER_CHANNELS` tail lines, each `partitions * FRAMES_PER_QUANTUM +
    /// FRAMES_PER_QUANTUM` samples.
    ///
    /// A cell because the walk writes it and the control half only ever hands out the pointer: a
    /// `&[f32]` a caller could reach would promise the values never change.
    tail: UnsafeCell<Box<[f32]>>,
}

impl ConvolverData {
    /// The tail line's first sample, for the render thread.
    fn tail(&self) -> *mut f32 {
        // SAFETY: the render thread is the only writer and the control half never reads the samples,
        // so the pointer is never used while a reference to them is live.
        unsafe { (*self.tail.get()).as_mut_ptr() }
    }
}

// SAFETY: the response arrays are written only by the control half, before the registration that
// names them is published through the ring, and never again. The tail is the render thread's alone.
unsafe impl Sync for ConvolverData {}

/// Transforms an impulse response into partitions, or refuses it.
///
/// `samples` is planar: `channels` planes of `frames` samples each. Every channel is scaled to unit
/// energy unless `normalize` says not to, which is the managed node's own rule - a response is a shape
/// rather than a level - and it is applied here, once, rather than per sample by the walk.
///
/// A response longer than ten seconds is refused rather than allocated: its partitions are megabytes,
/// and the specification's unlimited length is a way to run out of memory. More than two channels is
/// accepted and only the first two are used, which is what the managed node does with a third.
///
/// This is the one piece of a convolver that is not realtime, so it runs on whichever thread asked for
/// the response rather than on the one that convolves with it.
fn build_convolver(
    frames: usize,
    channels: usize,
    rate: u32,
    samples: &[f32],
    normalize: bool,
) -> Option<Box<ConvolverData>> {
    if frames == 0 || channels == 0 || rate == 0 {
        return None;
    }

    if frames as f64 / rate as f64 > MAX_IMPULSE_SECONDS {
        return None;
    }

    let count = channels.checked_mul(frames)?;

    if samples.len() < count {
        return None;
    }

    let transform = Fft::new(CONVOLVER_SIZE)?;
    let channels = channels.min(MAX_CONVOLVER_CHANNELS);
    let partitions = frames.div_ceil(FRAMES_PER_QUANTUM);
    let spectra = channels * partitions * CONVOLVER_SIZE;
    let mut response_real = vec![0.0f32; spectra].into_boxed_slice();
    let mut response_imaginary = vec![0.0f32; spectra].into_boxed_slice();

    let mut real = vec![0.0f32; CONVOLVER_SIZE];
    let mut imaginary = vec![0.0f32; CONVOLVER_SIZE];

    for channel in 0..channels {
        let plane = &samples[channel * frames..(channel + 1) * frames];
        let mut energy = 0.0f64;

        for sample in plane {
            // The managed accumulator's own types: each term is a `f32` widened, and the sum is an
            // `f64` because a long response's energy does not fit one.
            energy += *sample as f64 * *sample as f64;
        }

        let gain = if normalize && energy > 0.0 {
            1.0 / energy.sqrt()
        } else {
            1.0
        };

        for partition in 0..partitions {
            real.fill(0.0);
            imaginary.fill(0.0);

            let offset = partition * FRAMES_PER_QUANTUM;

            for index in 0..FRAMES_PER_QUANTUM {
                if offset + index < frames {
                    real[index] = (plane[offset + index] as f64 * gain) as f32;
                }
            }

            if !transform.forward(&mut real, &mut imaginary) {
                return None;
            }

            let start = ((channel * partitions) + partition) * CONVOLVER_SIZE;

            response_real[start..start + CONVOLVER_SIZE].copy_from_slice(&real);
            response_imaginary[start..start + CONVOLVER_SIZE].copy_from_slice(&imaginary);
        }
    }

    // One tail line per channel, the whole response plus a block of room: a partition's contribution
    // starts one partition-length further along, so the line has to be able to hold the last
    // partition's second half before the shift discards it.
    let line = (partitions * FRAMES_PER_QUANTUM) + FRAMES_PER_QUANTUM;

    Some(Box::new(ConvolverData {
        transform,
        partitions,
        channels,
        response_real,
        response_imaginary,
        tail: UnsafeCell::new(vec![0.0f32; MAX_CONVOLVER_CHANNELS * line].into_boxed_slice()),
    }))
}

/// An `OscillatorNode`'s tables and the phase it reads them at.
///
/// The bank is the control half's, like a buffer: it is built before the command that names it and
/// never written again, so a pointer to one is a pointer to settled memory. A node that changes its
/// waveform is handed a different bank; the one it was reading stays alive, because the walk may be
/// inside it when the change arrives.
#[derive(Clone, Copy)]
struct OscState {
    /// The tables to read, owned by the control half.
    bank: *const WaveTableBank,
    /// Where in one cycle the next frame reads, in turns rather than radians.
    phase: f64,
    started: bool,
    finished: bool,
    start_time: f64,
    stop_time: f64,
}

impl OscState {
    const NONE: Self = Self {
        bank: std::ptr::null(),
        phase: 0.0,
        started: false,
        finished: false,
        start_time: f64::INFINITY,
        stop_time: f64::INFINITY,
    };

    fn is_attached(&self) -> bool {
        !self.bank.is_null()
    }
}

/// A delay line's samples, and where in them the node is writing.
///
/// The samples are not owned here. A delay can be three hundred seconds long, which is far too much
/// to reserve for every slot in a graph, and a render thread may not allocate - so the graph's control
/// half allocates the line when the node is asked for and owns it from then on, and the node holds a
/// pointer to it. The control half never touches the samples again, which is what makes writing them
/// here a race with nothing.
#[derive(Clone, Copy)]
struct DelayState {
    samples: *mut f32,
    /// How many samples one channel's ring holds.
    capacity: usize,
    /// The longest delay in samples: the capacity less the quantum and the lookahead it needs.
    max_frames: usize,
    /// Where the next sample of every channel's ring is written.
    write: usize,
}

impl DelayState {
    const NONE: Self = Self {
        samples: std::ptr::null_mut(),
        capacity: 0,
        max_frames: 0,
        write: 0,
    };

    /// Whether a line has been attached, which a node registered as a delay always has and a node
    /// whose line was refused a slot might not.
    fn is_attached(&self) -> bool {
        !self.samples.is_null()
    }
}

/// What a worklet's caller declared about one of its parameters.
///
/// The managed `AudioParamDescriptor` is exactly these four numbers, and they are the ABI's because a
/// parameter's bounds are what `AssignValue` clamps to - a worklet's parameter is bounded by what its
/// author said rather than by anything the graph knows.
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct KolvirWorkletParamV1 {
    /// What the parameter holds before anything is scheduled on it.
    pub default_value: f32,
    /// The lowest value it accepts.
    pub min_value: f32,
    /// The highest value it accepts.
    pub max_value: f32,
    /// Zero for sample-accurate automation, one for one value per quantum, matching
    /// `AudioParamAutomationRate`.
    pub automation_rate: u32,
}

impl KolvirWorkletParamV1 {
    /// A parameter that is zero, unbounded and sample-accurate, for a slot nothing has filled in.
    ///
    /// Private because it is a Rust convenience rather than part of the boundary: the header generator
    /// would try to spell `f32::MIN` in C, and a C caller fills the fields itself.
    const NONE: Self = Self {
        default_value: 0.0,
        min_value: f32::MIN,
        max_value: f32::MAX,
        automation_rate: 0,
    };
}

/// One quantum as a worklet sees it: its planes, how wide they are, and its parameters.
///
/// The plane layout is the one a managed processor's `AudioQuantum` indexes - port-major and
/// channel-minor, sixteen planes per port - because it is the node's own arena and not a copy. That is
/// the whole reason this is a struct of pointers rather than of buffers: a worklet reads and writes the
/// memory the walk is going to read next, with nothing in between.
#[repr(C)]
pub struct KolvirGraphWorkletCallV1 {
    /// The size of this struct, as a caller checks it before reading past what it understands.
    pub size: u32,
    /// Frames in this quantum: 128.
    pub frames: u32,
    pub sample_rate: u32,
    /// How many input ports and how many output ports the node has.
    pub input_count: u32,
    pub output_count: u32,
    /// `input_count * MAX_CHANNELS_PER_PORT` plane pointers: inputs, summed and mixed, port-major and
    /// channel-minor within each port.
    pub inputs: *const *const f32,
    /// The same for the outputs, which the walk has already zeroed.
    pub outputs: *mut *mut f32,
    /// The channel count of each input port, then of each output port.
    pub input_channels: *const u32,
    pub output_channels: *const u32,
    pub param_count: u32,
    /// `param_count` pointers, each to `frames` values already resolved for this quantum, so a worklet
    /// that wants sample-accurate automation reads it rather than reimplementing the ramp arithmetic.
    pub param_values: *const *const f32,
    /// Whatever the caller registered with, handed back untouched.
    pub user_state: *mut c_void,
}

/// The application's own processing, as a function the walk calls once per quantum.
///
/// This is the callback the port exists to make: everything else in the graph is ours, and this is the
/// one place where the application's own code - in whatever language - runs on the render thread inside
/// a quantum. What it must not do is what the managed `AudioProcessor` must not do, for the same
/// reasons: allocate, block, or let an exception out.
pub type KolvirGraphWorkletProcess = unsafe extern "C" fn(*const KolvirGraphWorkletCallV1);

/// A worklet node's callback and the state it was registered with.
///
/// Held in the node rather than behind the control half's pointer because both are a word: a node that
/// had to chase a pointer for its own callback would be chasing it every quantum. The parameters it
/// declared are not here - they were copied into the node's own tables when the registration arrived.
#[derive(Clone, Copy)]
struct WorkletState {
    process: Option<KolvirGraphWorkletProcess>,
    state: *mut c_void,
}

impl WorkletState {
    const NONE: Self = Self {
        process: None,
        state: std::ptr::null_mut(),
    };
}

/// A stream source's ring and the position the walk has reached in it.
///
/// Almost all of a stream's state is the caller's as well as the walk's, so almost all of it is in
/// [`StreamData`]. What is here is the one thing only the walk touches: where it has read to.
#[derive(Clone, Copy)]
struct StreamState {
    /// The ring and the flags, which are the control half's: the caller is still filling it.
    data: *const StreamData,
    /// Where the walk is in the source's own timeline, which is a `f64` because a rate change makes it
    /// fractional.
    position: f64,
}

impl StreamState {
    const NONE: Self = Self {
        data: std::ptr::null(),
        position: 0.0,
    };

    /// The ring and its flags, once one is attached.
    fn data(&self) -> Option<&StreamData> {
        if self.data.is_null() {
            return None;
        }

        // SAFETY: the control half allocated it before the registration and never frees it while the
        // graph lives.
        Some(unsafe { &*self.data })
    }
}

/// One node: its parameters, the values they took for the quantum being rendered, its port planes,
/// the edges feeding it, and whatever state its processor carries between quanta.
pub struct Node {
    /// None until a `Register` command materializes the slot, or forever for an unused one.
    kind: Option<NodeKind>,
    params: [Timeline; MAX_PARAMS_PER_NODE],
    values: Vec<f32>,
    /// Every plane every one of this node's ports can use, allocated once at construction.
    arena: Vec<f32>,
    inputs: [Port; MAX_PORTS],
    outputs: [Port; MAX_PORTS],
    input_ports: usize,
    output_ports: usize,
    /// Channel counts a node fixes by name rather than by what arrives; zero means not fixed.
    fixed_inputs: [u8; MAX_PORTS],
    fixed_outputs: [u8; MAX_PORTS],
    mode: ChannelCountMode,
    channel_count: usize,
    interpretation: Interpretation,
    /// What each parameter accepts, captured when the node was materialized.
    param_ranges: [Range; MAX_PARAMS_PER_NODE],
    incoming: Vec<Edge>,
    filter_type: FilterType,
    /// `b0, b1, b2, a1, a2`, recomputed once per quantum from the values at its start.
    coefficients: [f64; 5],
    /// Per channel `x1, x2, y1, y2`: a stereo filter is two filters sharing one set of coefficients.
    history: Vec<f64>,
    /// The delay line, once one is attached.
    delay: DelayState,
    /// Its coefficients, once an `IIRFilterNode` registered here.
    iir: IirState,
    /// One channel's feed-forward history, `MAX_IIR_TAPS` per channel with the newest first - the
    /// managed filter's own layout, because the taps are read by their distance back.
    iir_x: Vec<f64>,
    /// One channel's feed-back history, the same way round.
    iir_y: Vec<f64>,
    /// Whether this node has already said that its output ran away.
    iir_faulted: bool,
    /// A wave shaper's transfer curve, which the node owns and a new curve's arrival replaces.
    curve: Option<Box<[f32]>>,
    /// A compressor's gain in decibels - zero or negative while it is compressing - which is the one
    /// number that carries from one frame to the next.
    compressor_gain: f64,
    /// The reduction it is applying, as the reading a meter would show.
    reduction: f32,
    /// A buffer source's samples and where in them it is, once one is attached.
    source: SourceState,
    /// An oscillator's tables and where in them it is, once one is attached.
    oscill: OscState,
    /// A convolver's response, or none: a convolver without one passes its input through, which is
    /// what the managed node does before its `Buffer` is given.
    ///
    /// The node owns the box, because the walk is the only thing that reads it and a box it can put
    /// down and pick up is one whose old contents travel back to the control half to be freed there -
    /// a response is megabytes, and freeing one on the render thread is the one thing worse than
    /// allocating one.
    convolver: Option<Box<ConvolverData>>,
    /// A worklet's callback, the state its caller gave it, and the parameters it declared.
    worklet: WorkletState,
    /// A stream source's ring and what the walk has done with it.
    stream: StreamState,
    /// How many parameters this node resolved when it was materialized, which a worklet decides for
    /// itself and every other kind decides by its kind.
    param_count: usize,
    /// Which parameters take one value for the whole quantum, as a descriptor's `k-rate` says.
    ///
    /// Nothing but a worklet declares one today, and the flag is kept per node rather than per kind
    /// because it is the descriptor's answer rather than the node's.
    k_rate: [bool; MAX_PARAMS_PER_NODE],
    /// A convolver's four working spectra, of `CONVOLVER_SIZE` each: the transformed block, and the
    /// product being inverted. The node's own, because they are a few kilobytes rather than megabytes
    /// - the response itself is the control half's.
    convolver_scratch: Vec<f32>,
    /// An analyser's ring and spectrum, which are the control half's: the ring is 128 KB and the
    /// spectrum is a transform, and a reader needs both.
    analyser: *const AnalyserData,
    /// Whether this node has said it ended and nobody has taken the note yet.
    ///
    /// The managed node raises an event from its processor, which is application code running inside the
    /// walk; a native graph has nowhere to run it, so the note is left here for a caller at a boundary.
    /// [`Graph::take_ended`] is what consumes it, and it may be consumed once.
    ended: bool,
}

/// How a node decides how wide its input is, as `ChannelCountMode`.
#[derive(Clone, Copy, PartialEq, Eq, Debug, Default)]
pub enum ChannelCountMode {
    /// As wide as the widest thing connected to it.
    #[default]
    Max,
    /// As wide as the widest thing connected, but no wider than `channel_count`.
    ClampedMax,
    /// Exactly `channel_count`, whatever arrives.
    Explicit,
}

impl ChannelCountMode {
    pub const fn from_u32(value: u32) -> Option<Self> {
        match value {
            0 => Some(Self::Max),
            1 => Some(Self::ClampedMax),
            2 => Some(Self::Explicit),
            _ => None,
        }
    }
}

impl Node {
    /// A slot holding nothing, sized for the widest node.
    ///
    /// Every slot a graph will ever use is one of these from construction, because a slot that had to
    /// allocate its planes when a node arrived would allocate on the render thread.
    fn placeholder() -> Self {
        Self {
            kind: None,
            params: [Timeline::new(0.0); MAX_PARAMS_PER_NODE],
            values: vec![0.0; MAX_PARAMS_PER_NODE * FRAMES_PER_QUANTUM],
            arena: vec![0.0; MAX_PORT_PLANES * FRAMES_PER_QUANTUM],
            inputs: [Port::default(); MAX_PORTS],
            outputs: [Port::default(); MAX_PORTS],
            input_ports: 0,
            output_ports: 0,
            fixed_inputs: [0; MAX_PORTS],
            fixed_outputs: [0; MAX_PORTS],
            mode: ChannelCountMode::Max,
            channel_count: 2,
            interpretation: Interpretation::Speakers,
            param_ranges: [Range::UNBOUNDED; MAX_PARAMS_PER_NODE],
            incoming: Vec::with_capacity(EDGE_CAPACITY),
            filter_type: FilterType::Lowpass,
            coefficients: [1.0, 0.0, 0.0, 0.0, 0.0],
            history: vec![0.0; MAX_CHANNELS_PER_PORT * 4],
            delay: DelayState::NONE,
            iir: IirState::NONE,
            iir_x: vec![0.0; MAX_CHANNELS_PER_PORT * MAX_IIR_TAPS],
            iir_y: vec![0.0; MAX_CHANNELS_PER_PORT * MAX_IIR_TAPS],
            iir_faulted: false,
            curve: None,
            // One decibel, which is where the managed compressor starts - not unity. It is a quirk of
            // that implementation rather than a design, and it is visible on the very first frame as a
            // slight boost before the first update brings the gain towards its target.
            compressor_gain: 1.0,
            reduction: 0.0,
            source: SourceState::NONE,
            oscill: OscState::NONE,
            convolver: None,
            worklet: WorkletState::NONE,
            stream: StreamState::NONE,
            param_count: 0,
            k_rate: [false; MAX_PARAMS_PER_NODE],
            convolver_scratch: vec![0.0; 4 * CONVOLVER_SIZE],
            analyser: std::ptr::null(),
            ended: false,
        }
    }

    /// Fills a slot with a node of `kind`, told what the graph's sample rate is so a parameter's
    /// bounds - a filter's frequency tops out at Nyquist - are the ones the managed node would use.
    ///
    /// `config` is what the node was built with beyond its kind: a splitter's port count, a delay's
    /// length. Laying the ports out here rather than at render time is what keeps a registration from
    /// allocating: the arena exists, so materializing is a handful of writes into it.
    fn materialize_at(&mut self, kind: NodeKind, config: Config, sample_rate: u32) {
        let width = config.width.clamp(1, MAX_PORTS);
        let config = Config { width, ..config };

        self.kind = Some(kind);
        self.incoming.clear();
        self.filter_type = FilterType::Lowpass;
        self.coefficients = [1.0, 0.0, 0.0, 0.0, 0.0];
        self.fixed_inputs = [0; MAX_PORTS];
        self.fixed_outputs = [0; MAX_PORTS];
        self.mode = ChannelCountMode::Max;
        self.channel_count = 2;
        self.interpretation = Interpretation::Speakers;
        // A slot that held a delay keeps no line and no head: the line belongs to the registration
        // that asked for it, and `attach_delay` is what hands the new one over.
        self.delay = DelayState::NONE;
        self.iir = IirState::NONE;
        self.iir_faulted = false;
        self.compressor_gain = 1.0;
        self.reduction = 0.0;
        // A slot that held a source keeps none of its playback: a new registration begins from the
        // beginning, unstarted, which is what a freshly built node is.
        self.source = SourceState::NONE;
        self.oscill = OscState::NONE;
        // A slot is registered once per node, and may be registered again after the node that held it
        // was retired - so the pieces a node owns are put down here before its successor's are handed
        // over. A response is the largest of them, and a curve is the one with no mailbox to travel
        // back in: a slot that held a shaper keeps no transfer function for whatever is registered
        // next.
        self.convolver = None;
        self.curve = None;
        self.analyser = std::ptr::null();
        // A worklet's callback is the registration's, and `attach_worklet` hands it over. Until then
        // there is nothing to call, which the walk renders as silence.
        self.worklet = WorkletState::NONE;
        self.stream = StreamState::NONE;
        self.param_count = kind.param_count(config);
        self.k_rate = [false; MAX_PARAMS_PER_NODE];
        // A new node has not ended, whatever the slot's previous occupant said about itself.
        self.ended = false;

        for sample in self.convolver_scratch.iter_mut() {
            *sample = 0.0;
        }

        for sample in self.iir_x.iter_mut() {
            *sample = 0.0;
        }

        for sample in self.iir_y.iter_mut() {
            *sample = 0.0;
        }

        for (index, range) in self.param_ranges.iter_mut().enumerate() {
            *range = kind.param_range(index, sample_rate, config);
        }

        for sample in self.history.iter_mut() {
            *sample = 0.0;
        }

        for (index, param) in self.params.iter_mut().enumerate() {
            param.clear();
            param.set_intrinsic(if index < self.param_count {
                self.param_ranges[index].clamp(kind.param_default(index))
            } else {
                0.0
            });
        }

        self.layout(kind, config);
    }

    /// Hands this node the callback the control half installed for it.
    ///
    /// The parameters are re-seeded from the descriptors here rather than in `materialize_at`, because
    /// a worklet's bounds and defaults are its author's numbers and the walk has no way to know them
    /// until the registration arrives. `materialize_at` has already given every parameter a slot.
    fn attach_worklet(&mut self, data: *const WorkletSlot) {
        // SAFETY: the control half installed this before the registration was enqueued and never
        // frees it while the graph lives.
        let data = unsafe { &*data };

        self.worklet = WorkletState {
            process: Some(data.process),
            state: data.state,
        };

        for index in 0..self.param_count.min(MAX_PARAMS_PER_NODE) {
            let param = data.params[index];
            let range = Range::new(param.min_value, param.max_value);

            self.param_ranges[index] = range;
            self.k_rate[index] = param.automation_rate != 0;
            self.params[index].clear();
            self.params[index].set_intrinsic(range.clamp(param.default_value));
        }
    }

    /// Hands this node the ring the control half built for it.
    ///
    /// The registration's, so a slot that already had one must have been materialized again - which
    /// starts the new stream from its own beginning rather than continuing the old position.
    fn attach_stream(&mut self, data: *const StreamData) {
        self.stream = StreamState {
            data,
            position: 0.0,
        };
    }

    /// Hands this node the delay line the control half allocated for it.
    ///
    /// The line is the registration's, so a slot that already had one must have been materialized
    /// again - which clears the old head rather than continuing it.
    fn attach_delay(&mut self, samples: *mut f32, capacity: usize) {
        self.delay = DelayState {
            samples,
            capacity,
            // The managed line's own arithmetic: the capacity less the quantum, less two samples of
            // lookahead. A delay is clamped to this before it is ever read.
            max_frames: capacity.saturating_sub(FRAMES_PER_QUANTUM + 2),
            write: 0,
        };
    }

    /// Hands this node the coefficients the control half copied for it.
    fn attach_iir(&mut self, coefficients: *const IirCoefficients, feeds: usize, feedback: usize) {
        self.iir = IirState {
            coefficients,
            feeds,
            feedback,
        };
    }

    /// Hands this node the buffer the control half allocated for it.
    fn attach_source(&mut self, buffer: *const AudioBufferData) {
        // SAFETY: the control half allocated this buffer before the registration that names it was
        // enqueued, and never writes it again - so reading its shape here is reading settled memory.
        let (frames, channels, rate) = unsafe { ((*buffer).frames, (*buffer).channels, (*buffer).rate) };

        self.source = SourceState {
            buffer,
            frames,
            channels,
            rate: rate as f64,
            ..SourceState::NONE
        };
    }

    /// Hands this node the tables the control half built for it.
    ///
    /// A waveform change arrives the same way a first wave does: a different bank, with the phase it
    /// has reached left alone, which is what makes a type change audible as a change of shape rather
    /// than as a click back to the start of the cycle.
    fn attach_wave(&mut self, bank: *const WaveTableBank) {
        self.oscill.bank = bank;
    }

    /// Hands this node an analyser's ring and spectrum.
    fn attach_analyser(&mut self, data: *const AnalyserData) {
        self.analyser = data;
    }

    /// The analyser state this node was registered with, or none.
    pub fn analyser_data(&self) -> *const AnalyserData {
        self.analyser
    }

    /// Hands this node a convolver's response - or none - and gives back the one it was using.
    fn set_convolver(&mut self, data: Option<Box<ConvolverData>>) -> Option<Box<ConvolverData>> {
        std::mem::replace(&mut self.convolver, data)
    }

    /// Takes a new curve, and gives up the one this node was shaping with.
    ///
    /// The old box becomes the caller's; a node that never had one gives nothing back.
    fn take_curve(&mut self, curve: Box<[f32]>) -> Option<Box<[f32]>> {
        self.curve.replace(curve)
    }

    /// One parameter's value, clamped the way the managed `AudioParam` clamps it.
    fn clamp_param(&self, index: usize, value: f32) -> f32 {
        self.param_ranges
            .get(index)
            .map(|range| range.clamp(value))
            .unwrap_or(value)
    }

    /// Places the ports in the arena. Sixteen channels of input and sixteen of output is the widest
    /// any layout can be, and a splitter spends the input half on one wide port and the output half on
    /// sixteen mono ones.
    fn layout(&mut self, kind: NodeKind, config: Config) {
        let width = config.width;
        self.inputs = [Port::default(); MAX_PORTS];
        self.outputs = [Port::default(); MAX_PORTS];
        self.input_ports = kind.input_ports(config);
        self.output_ports = kind.output_ports(config);

        let mut plane = 0usize;

        for port in 0..self.input_ports {
            self.inputs[port].plane = plane as u8;

            plane += match kind {
                // A merger's inputs are one channel each; everything else takes what arrives.
                NodeKind::Merger => 1,
                NodeKind::Splitter => MAX_CHANNELS_PER_PORT,
                _ => MAX_CHANNELS_PER_PORT,
            }
            .max(1);
        }

        for port in 0..self.output_ports {
            self.outputs[port].plane = plane as u8;
            plane += match kind {
                // A splitter's outputs are one channel each.
                NodeKind::Splitter => 1,
                _ => MAX_CHANNELS_PER_PORT,
            };
        }

        match kind {
            NodeKind::Splitter => {
                self.fixed_inputs[0] = width as u8;

                for port in 0..self.output_ports {
                    self.fixed_outputs[port] = 1;
                }
            }

            NodeKind::Merger => {
                for port in 0..self.input_ports {
                    self.fixed_inputs[port] = 1;
                }

                self.fixed_outputs[0] = width as u8;
            }

            // A source has no input to take its width from, so it says what it produces.
            NodeKind::Constant => {
                self.fixed_outputs[0] = 1;
            }

            // A panner always produces a stereo pair, whatever arrives at it.
            NodeKind::Panner => {
                self.fixed_outputs[0] = 2;
            }

            // A source has no input to take its width from, so the buffer says how wide it is. Without
            // this the port is mono and a stereo clip plays into one plane and then out of both
            // speakers.
            NodeKind::BufferSource => {
                self.fixed_outputs[0] = width as u8;
            }

            // A stream's decoder says how wide it is, for the same reason: a stereo stream is a
            // stereo output port, so its two planes reach the destination as two channels rather than
            // one plane spread across both speakers.
            NodeKind::StreamSource => {
                self.fixed_outputs[0] = width as u8;
            }

            // A tone is mono however many speakers are on the far end of it: the up-mix is the
            // connection's job, not the oscillator's.
            NodeKind::Oscillator => {
                self.fixed_outputs[0] = 1;
            }

            _ => {}
        }
    }

    /// What this node does with its input, or None for a slot nothing has been registered in.
    pub fn kind(&self) -> Option<NodeKind> {
        self.kind
    }

    /// How many input ports this node has.
    pub fn input_ports(&self) -> usize {
        self.input_ports
    }

    /// How many output ports this node has.
    pub fn output_ports(&self) -> usize {
        self.output_ports
    }

    /// How many channels one input port carries in the quantum being rendered.
    pub fn input_channels(&self, port: usize) -> usize {
        self.inputs.get(port).map(Port::channels).unwrap_or(0)
    }

    /// How many channels one output port carries in the quantum being rendered.
    pub fn output_channels(&self, port: usize) -> usize {
        self.outputs.get(port).map(Port::channels).unwrap_or(0)
    }

    /// The gain reduction a compressor is applying, in decibels - zero or negative.
    ///
    /// This is a reading rather than a parameter: it is what a meter shows, and it is only meaningful
    /// for a node that compresses.
    pub fn reduction(&self) -> f32 {
        self.reduction
    }

    /// Whether a filter node has diverged and been silenced, which is a note it makes once.
    ///
    /// A runaway recursive filter multiplies itself into a non-finite sample and would take everything
    /// downstream with it, so the walk stops it and clears its histories. That is a contained failure
    /// rather than a parameter, and it is reported once because the note is sticky: a filter that
    /// diverged once keeps answering yes until it is reconfigured.
    pub fn iir_faulted(&self) -> bool {
        self.iir_faulted
    }

    /// One channel of one input port, channel-major.
    pub fn input(&self, port: usize, channel: usize) -> &[f32] {
        self.plane(self.inputs[port].plane as usize + channel)
    }

    /// One channel of one output port, for a processor writing it.
    pub fn output(&mut self, port: usize, channel: usize) -> &mut [f32] {
        let plane = self.outputs[port].plane as usize + channel;
        let start = plane * FRAMES_PER_QUANTUM;

        &mut self.arena[start..start + FRAMES_PER_QUANTUM]
    }

    /// One channel of one output port, as a reader sees it.
    pub fn output_plane(&self, port: usize, channel: usize) -> &[f32] {
        self.plane(self.outputs[port].plane as usize + channel)
    }

    fn plane(&self, plane: usize) -> &[f32] {
        let start = plane * FRAMES_PER_QUANTUM;

        &self.arena[start..start + FRAMES_PER_QUANTUM]
    }

    /// Every plane of one input port, for the mixer to add an edge into, at the port's own width.
    fn input_port_arena(&mut self, port: usize) -> &mut [f32] {
        let first = self.inputs[port].plane as usize * FRAMES_PER_QUANTUM;
        let channels = self.inputs[port].channels().max(1);
        let last = first + (channels * FRAMES_PER_QUANTUM);

        &mut self.arena[first..last]
    }

    /// Every plane of one output port, for the mixer to read an edge from, at the port's own width.
    fn output_port_arena(&self, port: usize) -> &[f32] {
        let first = self.outputs[port].plane as usize * FRAMES_PER_QUANTUM;
        let channels = self.outputs[port].channels().max(1);
        let last = first + (channels * FRAMES_PER_QUANTUM);

        &self.arena[first..last]
    }

    /// Every plane of one output port, for clearing it.
    fn output_port_arena_mut(&mut self, port: usize) -> &mut [f32] {
        let first = self.outputs[port].plane as usize * FRAMES_PER_QUANTUM;
        let channels = self.outputs[port].channels().max(1);
        let last = first + (channels * FRAMES_PER_QUANTUM);

        &mut self.arena[first..last]
    }

    /// Records this quantum's port widths.
    fn resolve_ports(&mut self, inputs: &[u8; MAX_PORTS], outputs: &[u8; MAX_PORTS]) {
        for port in 0..self.input_ports {
            self.inputs[port].channels = inputs[port];
        }

        for port in 0..self.output_ports {
            self.outputs[port].channels = outputs[port];
        }
    }

    /// How this node decides its input's width, and what it says its width is when it says so.
    fn width_policy(&self) -> (ChannelCountMode, usize) {
        (self.mode, self.channel_count)
    }

    /// The width a node fixes for a port by name, or zero when the port takes what arrives.
    fn fixed_width(&self, port: usize, output: bool) -> usize {
        let table = if output { &self.fixed_outputs } else { &self.fixed_inputs };

        table[port] as usize
    }

    /// How many parameters this node has.
    pub fn param_count(&self) -> usize {
        self.param_count
    }

    /// One parameter's scheduled changes, for the control side to schedule on.
    pub fn param_mut(&mut self, index: usize) -> Option<&mut Timeline> {
        if index >= self.param_count() {
            return None;
        }

        self.params.get_mut(index)
    }

    /// One parameter's scheduled changes, for a reader.
    pub fn param(&self, index: usize) -> Option<&Timeline> {
        if index >= self.param_count() {
            return None;
        }

        self.params.get(index)
    }

    /// Which response this node has, for the control side to choose.
    pub fn set_filter_type(&mut self, filter_type: FilterType) {
        self.filter_type = filter_type;
    }

    /// Which response this node has.
    pub fn filter_type(&self) -> FilterType {
        self.filter_type
    }

    /// The values a parameter took for the frame at `frame` of the last quantum rendered.
    pub fn param_value(&self, index: usize, frame: usize) -> Option<f32> {
        self.values.get((index * FRAMES_PER_QUANTUM) + frame).copied()
    }

    /// Every plane of one output port after the last quantum rendered.
    pub fn rendered_output(&self, port: usize, channel: usize) -> &[f32] {
        let plane = self.outputs[port].plane as usize + channel;

        &self.arena[plane * FRAMES_PER_QUANTUM..(plane + 1) * FRAMES_PER_QUANTUM]
    }
}

/// One time constant as a per-frame one-pole coefficient, and never a jump.
///
/// Zero seconds is instantaneous rather than a division by zero, which is the managed compressor's own
/// reading of "attack and release may be zero".
fn one_pole(seconds: f64, sample_rate: f64) -> f64 {
    if !(seconds > 0.0) {
        return 1.0;
    }

    1.0 - (-1.0 / (seconds * sample_rate)).exp()
}

/// Wraps a read position into a buffer source's loop region.
///
/// The region is the two points the caller set, each clamped to the buffer and to each other. A
/// region of no width is a position rather than a division by zero.
fn wrap_loop(source: &SourceState, position: f64) -> f64 {
    let buffer_end = source.frames as f64;

    let end = if source.loop_end > 0.0 {
        source.loop_end.min(buffer_end / source.rate) * source.rate
    } else {
        buffer_end
    };

    let start = if source.loop_start > 0.0 {
        (source.loop_start * source.rate).min(end)
    } else {
        0.0
    };

    if end <= start {
        return start;
    }

    if position < start {
        return start;
    }

    let span = end - start;

    if position < end {
        return position;
    }

    start + ((position - start) % span)
}

/// One sample at a fractional position, interpolated between its neighbours.
///
/// The last sample interpolates towards itself rather than reading past the buffer, which is the
/// managed node's own reading and the reason a buffer's final frame does not click.
fn read_sample(buffer: &AudioBufferData, channel: usize, position: f64) -> f32 {
    let plane = buffer.plane(channel);
    let index = position as usize;

    if index >= buffer.frames {
        return 0.0;
    }

    let fraction = position - index as f64;
    let next = if index + 1 < buffer.frames { index + 1 } else { index };
    let first = plane[index];
    let second = plane[next];

    // The difference between two samples is a subtraction of two `f32`s and stays one until it meets
    // the fraction, which is what the managed expression's types say.
    let difference = second - first;

    (first as f64 + ((difference as f64) * fraction)) as f32
}

/// Shifts one channel's history down by a slot and puts the newest sample at the front.///
/// A move rather than a ring, which is the managed filter's own layout: the taps are read by how far
/// back they reach, so the newest sample is the one every tap is measured from.
fn push_history(history: &mut [f64], offset: usize, value: f64, span: usize) {
    let last = span.min(MAX_IIR_TAPS) - 1;

    for i in (1..=last).rev() {
        history[offset + i] = history[offset + i - 1];
    }

    history[offset] = value;
}

/// Where a graph keeps the wavetables its oscillators read.
///
/// A bank is a list of samples rather than a number, so it cannot ride in a command the way a delay's
/// length can: the control half builds it and the command names it by index. Every bank a graph has
/// ever built stays built, because the walk may be inside one when a waveform changes and freeing it
/// on this thread would be freeing memory another thread is reading. A bank is about ninety kilobytes
/// and the four standard waveforms are shared, so a graph that never sets a custom wave holds four.
///
/// The indices are stable because a bank lives in a box: adding a fifth moves the handles around, not
/// the tables they point at, which is what lets an oscillator hold a pointer to one.
#[derive(Default)]
struct WaveBanks {
    /// Every bank, by index.
    banks: Vec<Box<WaveTableBank>>,
    /// The shared bank for each of the four standard waveforms, in `Waveform`'s own order.
    builtin: [Option<usize>; 4],
}

impl WaveBanks {
    fn new() -> Self {
        Self {
            // Room for the four standard waveforms, so a graph that is handed one of each never grows
            // this list while it runs.
            banks: Vec::with_capacity(4),
            builtin: [None; 4],
        }
    }

    /// The shared bank for one standard waveform, built once.
    fn builtin(&mut self, sample_rate: u32, waveform: Waveform) -> usize {
        let index = waveform as usize;

        if let Some(existing) = self.builtin[index] {
            return existing;
        }

        let bank = WaveTableBank::for_builtin(sample_rate, waveform);
        let bank = self.push(bank);

        self.builtin[index] = Some(bank);

        bank
    }

    /// Keeps one bank and answers with its index.
    fn push(&mut self, bank: WaveTableBank) -> usize {
        self.banks.push(Box::new(bank));

        self.banks.len() - 1
    }

    /// One bank's tables, for the render side to attach.
    fn pointer(&self, index: usize) -> Option<*const WaveTableBank> {
        self.banks.get(index).map(|bank| bank.as_ref() as *const WaveTableBank)
    }
}

/// Where a wave shaper's curve travels from the thread that sets it to the thread that shapes with it.
///
/// The travelling is [`Mailbox`]'s; what is here is the reuse. A box that comes back is refilled rather
/// than dropped, so a curve that changes constantly allocates nothing after the first few changes - and
/// a box from one slot can serve any other, which matters because consecutive sets always land in
/// different slots.
struct CurveMailbox {
    /// The slots a curve travels in.
    boxes: Mailbox<[f32]>,
    /// Boxes taken back and ready to be filled again. A box that came back from one slot can serve any
    /// other, which matters because consecutive sets always land in different slots.
    spare: Vec<Box<[f32]>>,
}

impl CurveMailbox {
    fn new() -> Self {
        Self {
            boxes: Mailbox::new(),
            // Room for every spare it holds, so handing a box back never grows the list on a thread
            // that is meant to be done allocating.
            spare: Vec::with_capacity(8),
        }
    }
}

/// A payload that changes while the graph runs, carried in a box that one thread owns at a time.
///
/// A list is not a number and cannot ride in a command the way a gain can, so the payload travels in a
/// box instead and the box is owned by exactly one thread: the control half fills one and enqueues a
/// command naming its slot, the render half takes that box and puts the one it was holding back in the
/// same slot. Neither thread ever writes bytes the other is reading.
///
/// The slots are indexed by the *ordinal* of the command, so a command and its box are the same slot
/// and the same number: `RING_CAPACITY` of them is enough, because no more than that many commands can
/// be waiting. `sent` and `consumed` are what tell the control half when a slot is its own again.
///
/// Two payloads use this now - a wave shaper's curve and a convolver's impulse response - and they
/// differ only in what they do with a box that comes back: a curve's is refilled, and a response's is
/// megabytes of spectra that are dropped.
///
/// `?Sized` because a curve is a slice and a response is a struct: the box, not the payload, is what
/// has one owner at a time.
struct Mailbox<T: ?Sized> {
    /// Filled by the control half, taken by the render half.
    incoming: Vec<Option<Box<T>>>,
    /// Published by the render half, taken back by the control half, with the ordinal of the command
    /// that finished with the box.
    returned: Vec<Option<(u64, Box<T>)>>,
    /// Which ordinal last used each slot.
    sent: Vec<Option<u64>>,
}

impl<T: ?Sized> Mailbox<T> {
    fn new() -> Self {
        Self {
            incoming: (0..RING_CAPACITY).map(|_| None).collect(),
            returned: (0..RING_CAPACITY).map(|_| None).collect(),
            sent: (0..RING_CAPACITY).map(|_| None).collect(),
        }
    }

    /// Whether the slot may be filled: nothing sent through it is still in flight.
    fn is_free(&self, index: usize, consumed: u64) -> bool {
        match self.sent[index] {
            Some(previous) => consumed > previous,
            None => true,
        }
    }

    /// Hands a box to the render half, through the slot named by the ordinal it will travel with.
    fn put(&mut self, index: usize, ordinal: u64, boxed: Box<T>) {
        self.incoming[index] = Some(boxed);
        self.sent[index] = Some(ordinal);
    }

    /// Marks a slot as in flight without a box in it, which is what a command that *removes* a payload
    /// needs: it still has to own a slot, because the half that was holding the old box has to put it
    /// somewhere.
    fn reserve(&mut self, index: usize, ordinal: u64) {
        self.sent[index] = Some(ordinal);
    }

    /// One slot's box, for the render half to take.
    fn take(&mut self, index: usize) -> Option<Box<T>> {
        self.incoming.get_mut(index).and_then(Option::take)
    }

    /// Puts a box the render half has finished with back, for the control half.
    fn give_back(&mut self, index: usize, ordinal: u64, boxed: Box<T>) {
        if let Some(entry) = self.returned.get_mut(index) {
            *entry = Some((ordinal, boxed));
        }
    }

    /// Visits every box the render half has finished with, so the caller can refill or drop each.
    fn sweep(&mut self, consumed: u64, mut each: impl FnMut(Box<T>)) {
        for slot in self.returned.iter_mut() {
            if let Some((tag, _)) = slot {
                if *tag < consumed {
                    if let Some((_, boxed)) = slot.take() {
                        each(boxed);
                    }
                }
            }
        }
    }
}

/// The graph: a destination, the nodes, and the order the walk visits them in.
pub struct Graph {
    /// The application thread's half, in its own allocation.
    ///
    /// A pointer rather than a field, and that is the whole point: the render thread holds `&mut
    /// Graph` for the length of a quantum while the application thread holds `&Control`, and because
    /// the two are separate allocations those references do not overlap. A field would make the pair
    /// a data race the type system could not see.
    control: *mut Control,
    sample_rate: u32,
    channels: usize,
    nodes: Vec<Node>,
    /// How many slots have been claimed, which is also the length of the live prefix of `nodes`.
    slots: usize,
    /// Commands that arrived for a state the render thread was not in, refused and counted.
    refused: u64,
    order: Vec<usize>,
    visited: Vec<bool>,
    stack: Vec<(usize, usize)>,
    /// Scratch for the cycle check: which nodes it has already looked at, and what is left to look at.
    cycle_marks: Vec<bool>,
    cycle_stack: Vec<(usize, bool)>,
    scratch: Vec<f32>,
    block: Vec<f32>,
    order_dirty: bool,
    frames_rendered: u64,
    /// How many `IIRFilterNode`s have said that their output ran away.
    iir_faults: u64,
    /// How many buffer sources have played to the end on their own.
    ///
    /// The managed node raises an `Ended` event after the walk; a native graph has no application
    /// callback in the render region, so it counts and a caller polling at a boundary can see it.
    ended: u64,
}

/// Everything an application thread is allowed to touch, and the reason the two halves are separate.
///
/// A graph is used from two threads at once: the application claims slots, makes edges and schedules
/// parameters, while the render thread walks. Nothing in this struct is touched by the walk, so a
/// shared reference to it and a unique reference to the render half are references to disjoint memory
/// rather than a data race - which is the whole reason it is one struct and not fields spread across
/// the graph.
pub struct Control {
    commands: Ring<Command>,
    next_slot: AtomicUsize,
    node_capacity: usize,
    sample_rate: u32,
    /// One delay line per slot, allocated here because a render thread may not allocate and a line
    /// is far too large to reserve for every slot up front.
    ///
    /// Written by this thread only, and only for a slot before the registration that names it is
    /// enqueued; the samples themselves are written by the render thread only. Both are what make the
    /// cell necessary and sufficient rather than a hole in the safety story.
    delay_lines: UnsafeCell<Vec<Option<DelayLine>>>,
    /// One coefficient set per slot, for the same reason and with the same lifetime as the lines: it
    /// arrives before the registration and never changes after it.
    iir: UnsafeCell<Vec<Option<IirCoefficients>>>,
    /// Curves in flight, and the boxes they travel in.
    curves: UnsafeCell<CurveMailbox>,
    /// Every parameter value curve this control half has handed to the render thread, kept for the
    /// graph's life because the last sample of a curve is the value in force after its window.
    curves_owned: UnsafeCell<Vec<Box<crate::graph::automation::Curve>>>,
    /// One buffer per slot, for a source node. Like a delay's line it is far too large to reserve for
    /// every slot, and like the coefficients it arrives before the registration and never changes.
    buffers: UnsafeCell<Vec<Option<AudioBufferData>>>,
    /// One impulse response per slot, transformed into partitions here. Far too large to reserve for
    /// every slot, and it arrives before the registration that names it - which then moves the box into
    /// the node, so a response has exactly one owner at a time.
    convolvers: UnsafeCell<Vec<Option<Box<ConvolverData>>>>,
    /// Responses on their way to a convolver that is already rendering, and the old ones on their way
    /// back to be freed here.
    impulses: UnsafeCell<Mailbox<ConvolverData>>,
    /// One analyser per slot: a ring the walk writes and a spectrum a reader transforms. Far too large
    /// to reserve for every slot, and it arrives before the registration that names it.
    analysers: UnsafeCell<Vec<Option<Box<AnalyserData>>>>,
    /// One published analyser pointer per slot, for a reader.
    ///
    /// The node's own copy is attached by the render thread when it applies the registration, and a
    /// meter read must not have to wait for a quantum boundary to find it - a page that builds an
    /// analyser and reads it in the same click would otherwise be reading a graph that has not run.
    /// This is the same pointer, published here when the analyser is built, and it is cleared as a slot
    /// is claimed so a reader can never find the previous occupant's.
    analyser_reads: UnsafeCell<Vec<AtomicPtr<AnalyserData>>>,
    /// The wavetables an oscillator reads, built here because a render thread may not allocate and a
    /// bank is far too large to reserve for every slot.
    ///
    /// Written by this thread only. What the walk reads is a bank's *samples*, which never change once
    /// it is built - the table is immutable, so a pointer into one is a pointer to settled memory.
    waves: UnsafeCell<WaveBanks>,
    /// Which bank each slot's oscillator reads, by index into `waves`.
    osc_waves: UnsafeCell<Vec<Option<usize>>>,
    /// One callback per slot, for a worklet. Small enough to reserve for every slot, unlike a line or a
    /// response, but it still arrives before the registration that names it.
    worklets: UnsafeCell<Vec<Option<WorkletSlot>>>,
    /// One ring per slot, for a stream source. Its depth is half a second of the source's rate, which
    /// is far too much to reserve for every slot - and it arrives before the registration that names it.
    streams: UnsafeCell<Vec<Option<Box<StreamData>>>>,
    /// Slots the render thread has given up, waiting for the application thread to claim them.
    ///
    /// The one queue in the graph that runs the other way: the render thread is its producer and the
    /// application thread its consumer, which is why it is a separate ring rather than a field - the
    /// push and the pop still happen on one thread each, and that is all a ring needs. A node is a
    /// claim on a slot for as long as it renders, so without this a graph that makes and breaks nodes -
    /// which is one stream source per playback for a voice - would run out of slots no matter how
    /// briefly each node lived.
    released: Ring<u32>,
    /// How many commands have been pushed, and how many consumed. The pair is what tells the control
    /// half when a box it handed over has come back.
    pushed: AtomicU64,
    consumed: AtomicU64,
}

/// Whether a worklet of this shape fits a node's planes and parameters.
///
/// Every port of a worklet is laid out as wide as a port can be, so the arena's whole plane budget is
/// `(inputs + outputs) * MAX_CHANNELS_PER_PORT`. Checked before a slot is claimed rather than in the
/// walk, because a node whose ports did not fit would write past its own planes.
fn worklet_fits(inputs: usize, outputs: usize, params: usize) -> bool {
    inputs <= MAX_PORTS
        && outputs <= MAX_PORTS
        && params <= MAX_PARAMS_PER_NODE
        && (inputs + outputs) * MAX_CHANNELS_PER_PORT <= MAX_PORT_PLANES
}

/// One slot's worklet, as the control half installed it.
///
/// The callback and the state are the caller's; the descriptors are copied out of the array it passed,
/// because that array is the caller's memory and may be freed the moment the registration returns.
#[derive(Clone, Copy)]
struct WorkletSlot {
    process: KolvirGraphWorkletProcess,
    state: *mut c_void,
    params: [KolvirWorkletParamV1; MAX_PARAMS_PER_NODE],
}

/// One node's delay line: an allocation nobody but the render thread touches.
///
/// The samples are handed out as a pointer because that is what the render half stores and writes;
/// the cell is what says so honestly, since a `&[f32]` a caller could reach would promise the values
/// never change.
struct DelayLine {
    samples: UnsafeCell<Box<[f32]>>,
    capacity: usize,
}

impl DelayLine {
    fn new(capacity: usize) -> Self {
        let capacity = capacity.max(1);

        Self {
            // Every channel of the widest a port can be, which is what the managed line allocates:
            // a delay's width comes from its input, so the line cannot be sized to whatever happens to
            // arrive at it.
            samples: UnsafeCell::new(
                vec![0.0; MAX_CHANNELS_PER_PORT * capacity].into_boxed_slice(),
            ),
            capacity,
        }
    }

    /// Where one channel's ring starts, for the render thread.
    fn samples(&self) -> *mut f32 {
        // SAFETY: the render thread is the only writer and the control thread never reads the
        // samples, so the pointer is never used while a reference to them is live.
        unsafe { (*self.samples.get()).as_mut_ptr() }
    }
}

// SAFETY: the samples are written only by the render thread, after the registration that named the
// line has been published through the ring, and the control thread touches only the pointer and the
// capacity - which are immutable once the line exists.
unsafe impl Sync for DelayLine {}

// SAFETY: the ring carries the synchronisation, the counter is atomic, and the capacity is immutable
// after construction. There is nothing here a second thread could observe half-written.
unsafe impl Sync for Control {}

impl Control {
    fn new(node_capacity: usize, sample_rate: u32) -> Self {
        Self {
            commands: Ring::with_capacity(Command::empty, RING_CAPACITY),
            next_slot: AtomicUsize::new(0),
            node_capacity,
            sample_rate,
            delay_lines: UnsafeCell::new((0..node_capacity).map(|_| None).collect()),
            iir: UnsafeCell::new((0..node_capacity).map(|_| None).collect()),
            curves: UnsafeCell::new(CurveMailbox::new()),
            curves_owned: UnsafeCell::new(Vec::new()),
            buffers: UnsafeCell::new((0..node_capacity).map(|_| None).collect()),
            convolvers: UnsafeCell::new((0..node_capacity).map(|_| None).collect()),
            impulses: UnsafeCell::new(Mailbox::new()),
            analysers: UnsafeCell::new((0..node_capacity).map(|_| None).collect()),
            analyser_reads: UnsafeCell::new(
                (0..node_capacity)
                    .map(|_| AtomicPtr::new(std::ptr::null_mut()))
                    .collect(),
            ),
            waves: UnsafeCell::new(WaveBanks::new()),
            osc_waves: UnsafeCell::new((0..node_capacity).map(|_| None).collect()),
            worklets: UnsafeCell::new((0..node_capacity).map(|_| None).collect()),
            streams: UnsafeCell::new((0..node_capacity).map(|_| None).collect()),
            released: Ring::with_capacity(|| 0, RING_CAPACITY),
            pushed: AtomicU64::new(0),
            consumed: AtomicU64::new(0),
        }
    }

    /// Copies one slot's coefficients, normalized by `a0`.
    ///
    /// Normalizing here rather than in the walk is the managed constructor's own division, done once
    /// where it is allowed to be slow.
    fn install_iir(&self, slot: usize, feedforward: &[f64], feedback: &[f64]) -> bool {
        if feedforward.is_empty()
            || feedback.is_empty()
            || feedforward.len() > MAX_IIR_TAPS
            || feedback.len() > MAX_IIR_TAPS
            || feedback[0] == 0.0
        {
            return false;
        }

        let a0 = feedback[0];
        let mut coefficients = IirCoefficients {
            feeds: feedforward.len(),
            feedback: feedback.len(),
            ..IirCoefficients::NONE
        };

        for (index, value) in feedforward.iter().enumerate() {
            coefficients.numerator[index] = value / a0;
        }

        for (index, value) in feedback.iter().enumerate() {
            coefficients.denominator[index] = value / a0;
        }

        // SAFETY: this thread is the only writer, and the slot it writes is one no registration has
        // yet been enqueued for.
        let sets = unsafe { &mut *self.iir.get() };

        match sets.get_mut(slot) {
            Some(entry) => {
                *entry = Some(coefficients);
                true
            }

            None => false,
        }
    }

    /// Gives one slot a buffer to play.
    ///
    /// `samples` is planar: `channels` planes of `frames` samples. Returns false when the slot is not
    /// a slot, or when the buffer is one nothing can be read from.
    fn install_buffer(&self, slot: usize, frames: usize, channels: usize, rate: u32, samples: &[f32]) -> bool {
        if frames == 0 || channels == 0 || rate == 0 || samples.len() < frames * channels {
            return false;
        }

        // SAFETY: this thread is the only writer, and only for a slot no registration has named yet.
        let buffers = unsafe { &mut *self.buffers.get() };

        match buffers.get_mut(slot) {
            Some(entry) => {
                *entry = Some(AudioBufferData {
                    samples: samples[..frames * channels].to_vec().into_boxed_slice(),
                    frames,
                    channels,
                    rate,
                });

                true
            }

            None => false,
        }
    }

    /// One slot's buffer, for the render side to attach when the registration arrives.
    fn buffer_of(&self, slot: usize) -> Option<*const AudioBufferData> {
        // SAFETY: only this thread writes the vector, before the registration, so an entry read here
        // is one this thread has already published.
        let buffers = unsafe { &*self.buffers.get() };

        buffers
            .get(slot)
            .and_then(|buffer| buffer.as_ref())
            .map(|buffer| buffer as *const AudioBufferData)
    }

    /// Points one slot at the bank at `index`.
    fn install_wave(&self, slot: usize, index: usize) -> bool {
        // SAFETY: this thread is the only writer of the cell, and it writes only the slot's index.
        let slots = unsafe { &mut *self.osc_waves.get() };

        match slots.get_mut(slot) {
            Some(entry) => {
                *entry = Some(index);
                true
            }

            None => false,
        }
    }

    /// One slot's tables, for the render side to attach when the registration arrives.
    fn wave_of(&self, slot: usize) -> Option<*const WaveTableBank> {
        // SAFETY: only this thread writes the cell, before the registration or in the command that
        // carries a change, so an index read here is one this thread has already published. The bank
        // itself is immutable once built, which is what makes the pointer safe to keep.
        let slots = unsafe { &*self.osc_waves.get() };
        let index = slots.get(slot).copied().flatten()?;

        self.wave_at(index)
    }

    /// The bank at `index`, which is what a `SetWave` command names.
    fn wave_at(&self, index: usize) -> Option<*const WaveTableBank> {
        // SAFETY: this thread is the only writer, and a bank's tables never change after it is built.
        let banks = unsafe { &*self.waves.get() };

        banks.pointer(index)
    }

    /// Keeps one bank, built here, and answers with its index.
    fn push_wave(&self, build: impl FnOnce(u32) -> WaveTableBank) -> usize {
        // SAFETY: this thread is the only writer of the cell.
        let banks = unsafe { &mut *self.waves.get() };

        banks.push(build(self.sample_rate))
    }

    /// Keeps the shared bank for one standard waveform, and answers with its index.
    fn built_in_wave(&self, waveform: Waveform) -> usize {
        // SAFETY: this thread is the only writer of the cell.
        let banks = unsafe { &mut *self.waves.get() };

        banks.builtin(self.sample_rate, waveform)
    }

    /// Transforms an impulse response into partitions, for one slot.
    ///
    /// `samples` is planar: `channels` planes of `frames` samples each. Every channel is scaled to unit
    /// energy unless `normalize` says not to, which is the managed node's own rule - a response is a
    /// shape rather than a level - and it is applied here, once, rather than per sample by the walk.
    ///
    /// A response longer than ten seconds is refused rather than allocated: its partitions are
    /// megabytes, and the specification's unlimited length is a way to run out of memory.
    fn install_convolver(
        &self,
        slot: usize,
        frames: usize,
        channels: usize,
        rate: u32,
        samples: &[f32],
        normalize: bool,
    ) -> bool {
        let Some(data) = build_convolver(frames, channels, rate, samples, normalize) else {
            return false;
        };

        // SAFETY: this thread is the only writer, and only for a slot no registration has named yet.
        let slots = unsafe { &mut *self.convolvers.get() };

        match slots.get_mut(slot) {
            Some(entry) => {
                *entry = Some(data);
                true
            }

            None => false,
        }
    }

    /// One slot's built response, moved into the node that the registration names.
    fn convolver_of(&self, slot: usize) -> Option<Box<ConvolverData>> {
        // SAFETY: only this thread writes the vector, before the registration, and it takes the entry
        // out here so the box has one owner from this point on.
        let slots = unsafe { &mut *self.convolvers.get() };

        slots.get_mut(slot).and_then(Option::take)
    }

    /// Gives one slot an analyser's ring and spectrum, built here.
    fn install_analyser(&self, slot: usize, size: usize) -> bool {
        let Some(data) = AnalyserData::new(size) else {
            return false;
        };

        // SAFETY: this thread is the only writer, and only for a slot no registration has named yet.
        let slots = unsafe { &mut *self.analysers.get() };

        match slots.get_mut(slot) {
            Some(entry) => {
                *entry = Some(data);

                // Published after the box is in place, so a reader that gets here early either sees the
                // node's own pointer or this one - never a half-built analyser.
                // SAFETY: `entry` now holds a box, which does not move while the graph lives.
                let pointer = entry
                    .as_ref()
                    .map(|boxed| boxed.as_ref() as *const AnalyserData as *mut AnalyserData)
                    .unwrap_or(std::ptr::null_mut());

                // SAFETY: the same thread that installs is the only one that publishes, and this is a
                // store into an atomic this slot owns.
                let reads = unsafe { &*self.analyser_reads.get() };
                reads[slot].store(pointer, Ordering::Release);

                true
            }

            None => false,
        }
    }

    /// One slot's analyser, for the render side to attach when the registration arrives.
    fn analyser_of(&self, slot: usize) -> Option<*const AnalyserData> {
        // SAFETY: only this thread writes the vector, before the registration, so an entry read here
        // is one this thread has already published.
        let slots = unsafe { &*self.analysers.get() };

        slots
            .get(slot)
            .and_then(|data| data.as_ref())
            .map(|data| data.as_ref() as *const AnalyserData)
    }

    /// One slot's analyser, for a read.
    ///
    /// A read is not a command: it happens on whichever thread reads a meter, at whatever moment it
    /// reads, and it must not wait for a quantum boundary or the meter would be a frame behind the
    /// sound it describes.
    fn analyser_for_read(&self, node: usize) -> Option<&AnalyserData> {
        // SAFETY: the published pointer is one this thread stored from a box that lives as long as the
        // graph, and it is read here through the atomic that says it may change.
        let reads = unsafe { &*self.analyser_reads.get() };
        let pointer = reads.get(node)?.load(Ordering::Acquire);

        if pointer.is_null() {
            return None;
        }

        // SAFETY: the box was published by this thread and nothing frees it while the graph lives.
        Some(unsafe { &*pointer })
    }

    /// Claims a slot for an analyser with a transform of `size` points.
    ///
    /// The ring is 128 KB and the transform is a table per size, so both are built here, on this
    /// thread, and never reserved for every slot.
    ///
    /// # Returns
    /// The slot, or None when the size is not one a transform can take, the graph is full or the queue
    /// is.
    pub fn reserve_analyser(&self, size: usize) -> Option<usize> {
        let slot = self.claim()?;

        if !self.install_analyser(slot, size) {
            self.next_slot.fetch_sub(1, Ordering::AcqRel);
            return None;
        }

        if !self.push(Command::register(slot, NodeKind::Analyser, Config::plain())) {
            self.next_slot.fetch_sub(1, Ordering::AcqRel);
            return None;
        }

        Some(slot)
    }

    /// Changes how many points an analyser's transform takes.
    ///
    /// Not a command: the walk never reads the spectrum, so the change is a pointer the reader picks up
    /// on its next read rather than something that has to wait for a quantum boundary.
    pub fn set_analyser_size(&self, node: usize, size: usize) -> bool {
        match self.analyser_for_read(node) {
            Some(data) => data.replace_spectrum(size),
            None => false,
        }
    }

    /// Changes how much of an analyser's previous reading carries into the next.
    pub fn set_analyser_smoothing(&self, node: usize, value: f64) -> bool {
        match self.analyser_for_read(node) {
            Some(data) => {
                data.set_smoothing(value);
                true
            }
            None => false,
        }
    }

    /// Changes the decibels an analyser's byte reads map to zero and to 255.
    pub fn set_analyser_decibels(&self, node: usize, min: f64, max: f64) -> bool {
        match self.analyser_for_read(node) {
            Some(data) => {
                data.set_decibels(min, max);
                true
            }
            None => false,
        }
    }

    /// Copies one slot's worklet callback and the parameters it declared.
    ///
    /// The descriptors are the caller's array and are copied here, because the caller may free them the
    /// moment this returns - and because the walk may not allocate a place to put them.
    fn install_worklet(
        &self,
        slot: usize,
        process: KolvirGraphWorkletProcess,
        state: *mut c_void,
        params: &[KolvirWorkletParamV1],
    ) -> bool {
        if params.len() > MAX_PARAMS_PER_NODE {
            return false;
        }

        let mut slot_params = [KolvirWorkletParamV1::NONE; MAX_PARAMS_PER_NODE];

        slot_params[..params.len()].copy_from_slice(params);

        // SAFETY: this thread is the only writer, and only for a slot no registration has named yet.
        let slots = unsafe { &mut *self.worklets.get() };

        match slots.get_mut(slot) {
            Some(entry) => {
                *entry = Some(WorkletSlot {
                    process,
                    state,
                    params: slot_params,
                });

                true
            }

            None => false,
        }
    }

    /// One slot's worklet, for the render side to attach when the registration arrives.
    fn worklet_of(&self, slot: usize) -> Option<*const WorkletSlot> {
        // SAFETY: only this thread writes the vector, before the registration, so an entry read here
        // is one this thread has already published.
        let slots = unsafe { &*self.worklets.get() };

        slots
            .get(slot)
            .and_then(|data| data.as_ref())
            .map(|data| data as *const WorkletSlot)
    }

    /// Claims a slot for a stream source: a ring the caller will fill from a decoder.
    ///
    /// The ring is built here, on this thread, at half a second of the source's own rate - which is
    /// megabytes at 96 kHz and is why it is never reserved for every slot.
    ///
    /// # Returns
    /// The slot, or None when the shape is not a stream (no channels, no rate, a negative pass length),
    /// the graph is full or the queue is.
    pub fn reserve_stream_source(
        &self,
        channels: usize,
        source_rate: u32,
        loop_frames: i64,
        looping: bool,
    ) -> Option<usize> {
        if channels == 0
            || channels > MAX_CHANNELS_PER_PORT
            || source_rate == 0
            || loop_frames < 0
        {
            return None;
        }

        let slot = self.claim()?;

        if !self.install_stream(slot, channels, source_rate, loop_frames, looping) {
            self.next_slot.fetch_sub(1, Ordering::AcqRel);
            return None;
        }

        if !self.push(Command::register(
            slot,
            NodeKind::StreamSource,
            Config::width(channels),
        )) {
            self.next_slot.fetch_sub(1, Ordering::AcqRel);
            return None;
        }

        Some(slot)
    }

    /// Gives one slot a ring, built here.
    fn install_stream(
        &self,
        slot: usize,
        channels: usize,
        source_rate: u32,
        loop_frames: i64,
        looping: bool,
    ) -> bool {
        let Some(data) = StreamData::new(channels, source_rate, loop_frames, looping) else {
            return false;
        };

        // SAFETY: this thread is the only writer, and only for a slot no registration has named yet.
        let slots = unsafe { &mut *self.streams.get() };

        match slots.get_mut(slot) {
            Some(entry) => {
                *entry = Some(data);
                true
            }

            None => false,
        }
    }

    /// One slot's ring, for the render side to attach when the registration arrives.
    fn stream_of(&self, slot: usize) -> Option<*const StreamData> {
        // SAFETY: only this thread writes the vector, before the registration, so an entry read here
        // is one this thread has already published.
        let slots = unsafe { &*self.streams.get() };

        slots
            .get(slot)
            .and_then(|data| data.as_deref())
            .map(|data| data as *const StreamData)
    }

    /// One slot's ring, for the caller that fills it.
    ///
    /// A write is not a command: the caller fills between quanta at whatever moment its decoder
    /// returns, and the ring is the thing that makes the two threads safe to be in the same place.
    fn stream_for_write(&self, node: usize) -> Option<&StreamData> {
        // SAFETY: the box is the graph's for as long as the graph lives, and every part of it a caller
        // touches is behind an atomic that says it changes.
        let slots = unsafe { &*self.streams.get() };

        slots.get(node).and_then(|data| data.as_deref())
    }

    /// Claims a slot for a worklet: a callback, the state it is given, and the parameters it declared.
    ///
    /// The port counts are checked against the arena here rather than in the walk, because a node whose
    /// ports do not fit would write past its own planes - and because a registration that cannot be laid
    /// out is a caller's bug, worth refusing loudly at the call that made it.
    ///
    /// # Returns
    /// The slot, or None when the shape is one the arena cannot hold, the graph is full or the queue is.
    pub fn reserve_worklet(
        &self,
        process: KolvirGraphWorkletProcess,
        state: *mut c_void,
        inputs: usize,
        outputs: usize,
        params: &[KolvirWorkletParamV1],
    ) -> Option<usize> {
        // Every port of a worklet is laid out as wide as a port can be, so the arena's whole plane
        // budget is `(inputs + outputs) * MAX_CHANNELS_PER_PORT`.
        if !worklet_fits(inputs, outputs, params.len()) {
            return None;
        }

        let slot = self.claim()?;

        if !self.install_worklet(slot, process, state, params) {
            self.next_slot.fetch_sub(1, Ordering::AcqRel);
            return None;
        }

        let config = Config::worklet(inputs, outputs, params.len());

        if !self.push(Command::register(slot, NodeKind::Worklet, config)) {
            self.next_slot.fetch_sub(1, Ordering::AcqRel);
            return None;
        }

        Some(slot)
    }

    /// Claims a slot for a convolver whose response travels with the claim.
    ///
    /// The partitions are transformed here, on this thread, because a response is megabytes and the
    /// render thread may not allocate one.
    ///
    /// # Returns
    /// The slot, or None when the response cannot be used, the graph is full or the queue is.
    pub fn reserve_convolver(
        &self,
        frames: usize,
        channels: usize,
        rate: u32,
        samples: &[f32],
        normalize: bool,
    ) -> Option<usize> {
        let slot = self.claim()?;

        if !self.install_convolver(slot, frames, channels, rate, samples, normalize) {
            self.next_slot.fetch_sub(1, Ordering::AcqRel);
            return None;
        }

        if !self.push(Command::register(slot, NodeKind::Convolver, Config::plain())) {
            self.next_slot.fetch_sub(1, Ordering::AcqRel);
            return None;
        }

        Some(slot)
    }

    /// Asks a convolver to convolve with a new response, which takes effect at the next quantum
    /// boundary.
    ///
    /// The partitions are transformed here, because a response is megabytes and the render thread may
    /// not allocate one. The box travels through the mailbox, and the response the node was using
    /// travels back the same way to be freed here - freeing one on the render thread is the one thing
    /// worse than allocating one.
    ///
    /// # Returns
    /// False when the response cannot be used, or when the slot this set would travel in is still
    /// holding a command the render thread has not consumed - which needs a queue's worth of sets to
    /// happen at all, and is a refusal rather than an overwrite.
    pub fn set_impulse(
        &self,
        node: usize,
        frames: usize,
        channels: usize,
        rate: u32,
        samples: &[f32],
        normalize: bool,
    ) -> bool {
        let Some(data) = build_convolver(frames, channels, rate, samples, normalize) else {
            return false;
        };

        self.send_impulse(node, Some(data))
    }

    /// Asks a convolver to pass its input through again, which is what setting the managed node's
    /// `Buffer` to null does.
    pub fn clear_impulse(&self, node: usize) -> bool {
        self.send_impulse(node, None)
    }

    /// Sends one response, or the absence of one, through the mailbox.
    fn send_impulse(&self, node: usize, data: Option<Box<ConvolverData>>) -> bool {
        // The ordinal this push will take. Single producer, so nothing else can claim it first.
        let ordinal = self.pushed.load(Ordering::Acquire);
        let index = (ordinal % RING_CAPACITY as u64) as usize;

        // SAFETY: the mailbox has one writer per slot at a time - this thread fills a slot only when
        // the render thread has finished with the command that used it last.
        let mailbox = unsafe { &mut *self.impulses.get() };

        if !mailbox.is_free(index, self.consumed()) {
            return false;
        }

        // Every response the render thread has finished with is dropped here, on a thread where a free
        // is a thing that may happen. They are not kept for reuse: a response's parts are its own, and
        // a second one is a second transform rather than a refill.
        mailbox.sweep(self.consumed(), drop);

        let command = match data {
            Some(data) => {
                mailbox.put(index, ordinal, data);

                Command::set_impulse(node, index as u32)
            }

            // A removal still owns a slot: the half holding the old response has to put it somewhere.
            None => {
                mailbox.reserve(index, ordinal);

                Command::clear_impulse(node, index as u32)
            }
        };

        self.push(command)
    }

    /// One slot's response, for the render thread to take.
    fn take_impulse(&self, index: usize) -> Option<Box<ConvolverData>> {
        // SAFETY: the control thread filled this slot before enqueuing the command naming it, and the
        // release on the queue is what published it; nothing else touches the slot until this command
        // is consumed.
        let mailbox = unsafe { &mut *self.impulses.get() };

        mailbox.take(index)
    }

    /// Puts a response the render thread has finished with back, for the control thread to free.
    fn return_impulse(&self, index: usize, ordinal: u64, data: Box<ConvolverData>) {
        // SAFETY: the same slot, now written by the render thread and read by the control thread only
        // after it sees this command's ordinal consumed.
        let mailbox = unsafe { &mut *self.impulses.get() };

        mailbox.give_back(index, ordinal, data);
    }

    /// Claims a slot for an oscillator playing one of the standard waveforms.
    ///
    /// The bank is built here, on this thread: a standard waveform's tables are the same for every
    /// oscillator that asks for them, so the second one costs nothing.
    ///
    /// # Returns
    /// The slot, or None when the graph is full or the queue is.
    pub fn reserve_oscillator(&self, waveform: Waveform) -> Option<usize> {
        let slot = self.claim()?;

        let bank = self.built_in_wave(waveform);

        if !self.install_wave(slot, bank)
            || !self.push(Command::register(slot, NodeKind::Oscillator, Config::plain()))
        {
            self.next_slot.fetch_sub(1, Ordering::AcqRel);
            return None;
        }

        Some(slot)
    }

    /// Claims a slot for an oscillator playing a waveform given as Fourier coefficients.
    ///
    /// # Returns
    /// The slot, or None when the coefficients cannot make a table, the graph is full or the queue is.
    pub fn reserve_oscillator_of_wave(&self, real: &[f32], imag: &[f32]) -> Option<usize> {
        let bank = self.install_periodic_wave(real, imag, true)?;
        let slot = self.claim()?;

        if !self.install_wave(slot, bank)
            || !self.push(Command::register(slot, NodeKind::Oscillator, Config::plain()))
        {
            self.next_slot.fetch_sub(1, Ordering::AcqRel);
            return None;
        }

        Some(slot)
    }

    /// Builds and keeps a bank from Fourier coefficients, and answers with its index.
    ///
    /// The coefficients are the specification's: a cosine and a sine amplitude per harmonic, index zero
    /// the DC term, which is ignored. A table needs at least the first harmonic and no more than it can
    /// express, so a list outside that is refused rather than truncated.
    fn install_periodic_wave(&self, real: &[f32], imag: &[f32], normalize: bool) -> Option<usize> {
        if real.len() != imag.len() || real.len() < 2 || real.len() > MAX_PARTIALS + 1 {
            return None;
        }

        let index = self.push_wave(|rate| WaveTableBank::create(rate, real, imag, normalize));

        Some(index)
    }

    /// Asks an oscillator to play one of the standard waveforms, at the next quantum boundary.
    pub fn set_oscillator_wave(&self, node: usize, waveform: Waveform) -> bool {
        let bank = self.built_in_wave(waveform);

        self.install_wave(node, bank) && self.push(Command::set_wave(node, bank))
    }

    /// Asks an oscillator to play a waveform given as Fourier coefficients.
    ///
    /// `normalize` is the flag the wave was built with: a wave the caller asked to keep its own
    /// amplitudes must not be scaled to unit energy here, which is the difference between a harmonic at
    /// the level the coefficient named and one at the level the table's peak forced it to.
    ///
    /// # Returns
    /// False when the coefficients cannot make a table, or when the queue is full.
    pub fn set_periodic_wave(&self, node: usize, real: &[f32], imag: &[f32], normalize: bool) -> bool {
        match self.install_periodic_wave(real, imag, normalize) {
            Some(bank) => self.install_wave(node, bank) && self.push(Command::set_wave(node, bank)),
            None => false,
        }
    }

    /// Claims a slot for a buffer source playing `samples`, which is planar and kept by the graph.
    ///
    /// # Returns
    /// The slot, or None when the buffer is unplayable, the graph is full or the queue is.
    pub fn reserve_source(&self, frames: usize, channels: usize, rate: u32, samples: &[f32]) -> Option<usize> {
        let slot = self.claim()?;

        if !self.install_buffer(slot, frames, channels, rate, samples) {
            self.next_slot.fetch_sub(1, Ordering::AcqRel);
            return None;
        }

        // The buffer decides the node's width, which is why it travels as the registration's config.
        let config = Config::width(channels);

        if !self.push(Command::register(slot, NodeKind::BufferSource, config)) {
            self.next_slot.fetch_sub(1, Ordering::AcqRel);
            return None;
        }

        Some(slot)
    }

    /// Asks for a buffer source to begin at `when`, from `offset` seconds in, for `duration` seconds.
    pub fn start_source(&self, node: usize, when: f64, offset: f64, duration: f64) -> bool {
        self.push(Command::start_source(node, when, offset, duration))
    }

    /// Asks for a slot's node to be given up, along with every edge to and from it.
    ///
    /// The slot comes back through [`Control::claim`] once the render thread has applied this, so a
    /// graph that retires a node may make a new one in the same slot - which is what a voice does, one
    /// stream source per playback.
    pub fn retire_node(&self, node: usize) -> bool {
        self.push(Command::retire(node))
    }

    /// Asks for a buffer source to stop at `when`.
    pub fn stop_source(&self, node: usize, when: f64) -> bool {
        self.push(Command::stop_source(node, when))
    }

    /// Asks for a buffer source to repeat, or to stop repeating.
    pub fn set_loop(&self, node: usize, enabled: bool) -> bool {
        self.push(Command::set_loop(node, enabled))
    }

    /// Asks for a buffer source's loop region to change.
    pub fn set_loop_points(&self, node: usize, start: f64, end: f64) -> bool {
        self.push(Command::set_loop_points(node, start, end))
    }

    /// One slot's coefficients: where they are, and how many there are of each.
    fn iir_of(&self, slot: usize) -> Option<(*const IirCoefficients, usize, usize)> {        // SAFETY: only this thread writes the vector, before the registration, so an entry read here
        // is one this thread has already published.
        let sets = unsafe { &*self.iir.get() };
        let coefficients = sets.get(slot).and_then(|set| set.as_ref())?;

        Some((coefficients as *const IirCoefficients, coefficients.feeds, coefficients.feedback))
    }

    /// Gives one slot a delay line, size for `capacity` samples per channel.
    ///
    /// The old line, if any, is dropped here - on this thread, where an allocation or a free is a
    /// thing that may happen.
    fn install_delay(&self, slot: usize, capacity: usize) {
        // SAFETY: this thread is the only writer, and the slot it writes is one no registration has
        // yet been enqueued for - so the render thread cannot be reading it.
        let lines = unsafe { &mut *self.delay_lines.get() };

        if let Some(entry) = lines.get_mut(slot) {
            *entry = Some(DelayLine::new(capacity));
        }
    }

    /// One slot's delay line: where it starts, and how many samples make up one channel of it.
    fn delay_of(&self, slot: usize) -> Option<(*mut f32, usize)> {
        // SAFETY: only this thread writes the vector, and it does so before the registration is
        // enqueued, so an entry read here is one this thread has already published.
        let lines = unsafe { &*self.delay_lines.get() };

        lines
            .get(slot)
            .and_then(|line| line.as_ref())
            .map(|line| (line.samples(), line.capacity))
    }

    /// Claims a slot for a node of `kind`, built with `config`, without materializing it.
    ///
    /// The slot is a valid name for an edge immediately: the queue is first in, first out, so the
    /// render thread registers the slot before it sees any edge to it.
    ///
    /// # Returns
    /// The slot, or None when the graph has no room left or the queue is full.
    pub fn reserve(&self, kind: NodeKind, config: Config) -> Option<usize> {
        let slot = self.claim()?;

        // Before the command that will use it: the release on the queue is what publishes the line,
        // and a registration the render thread sees is one whose line it can already see.
        if kind == NodeKind::Delay {
            self.install_delay(slot, NodeKind::delay_capacity(config.max_delay, self.sample_rate));
        }

        if !self.push(Command::register(slot, kind, config)) {
            // A claimed slot nothing will fill would leave a hole in the numbering that every later
            // registration would have to step over, so give it back - and its line with it.
            self.install_delay(slot, 1);
            self.next_slot.fetch_sub(1, Ordering::AcqRel);
            return None;
        }

        Some(slot)
    }

    /// Claims a slot for an `IIRFilterNode` whose coefficients travel with the claim.
    ///
    /// Its coefficients are a list rather than a number, so they cannot ride in the command the way a
    /// delay's length does: they are copied here, and the registration only names the node.
    ///
    /// # Returns
    /// The slot, or None when the coefficients are impossible, the graph is full or the queue is.
    pub fn reserve_iir(&self, feedforward: &[f64], feedback: &[f64]) -> Option<usize> {
        let slot = self.claim()?;

        if !self.install_iir(slot, feedforward, feedback) {
            self.next_slot.fetch_sub(1, Ordering::AcqRel);
            return None;
        }

        if !self.push(Command::register(slot, NodeKind::Iir, Config::plain())) {
            self.next_slot.fetch_sub(1, Ordering::AcqRel);
            return None;
        }

        Some(slot)
    }

    /// How many slots the graph has in all, which is the range a node may be named in.
    pub fn node_capacity(&self) -> usize {
        self.node_capacity
    }

    /// The next slot, or None when the graph has no room left for one.
    ///
    /// A slot the render thread gave up comes first: it is already inside `node_capacity`, and reusing
    /// it is what keeps a graph that churns nodes from exhausting the capacity it has.
    fn claim(&self) -> Option<usize> {
        let slot = if let Some(released) = self.released.pop() {
            released as usize
        } else {
            let slot = self.next_slot.fetch_add(1, Ordering::AcqRel);

            if slot >= self.node_capacity {
                self.next_slot.fetch_sub(1, Ordering::AcqRel);
                return None;
            }

            slot
        };

        // Whatever lived here is gone, so nothing may read it: a reader that gets in before this slot's
        // new analyser is installed must not find the previous occupant's.
        // SAFETY: this thread is the only one that changes a published read, and this is a store.
        let reads = unsafe { &*self.analyser_reads.get() };
        reads[slot].store(std::ptr::null_mut(), Ordering::Release);

        Some(slot)
    }

    /// Gives a slot back, from the render thread, once its node has been retired.
    ///
    /// # Returns
    /// False when the queue of released slots is full, in which case the slot is not reused - it is
    /// spent, which is the one thing this may do rather than grow.
    fn release_slot(&self, slot: usize) -> bool {
        debug_assert!(slot < self.node_capacity, "a slot the graph never had");

        self.released.push(slot as u32)
    }

    /// Queues one command, stamped with its ordinal. Returns false when the queue was full.
    ///
    /// The ordinal is what pairs a command with the box a curve travels in, and what lets a box be
    /// known-finished-with. A push that the queue refuses does not consume one, so the ordinals stay
    /// dense - which needs the single producer the ring itself assumes.
    fn push(&self, command: Command) -> bool {
        let ordinal = self.pushed.fetch_add(1, Ordering::AcqRel);

        if self.commands.push(Command { ordinal, ..command }) {
            return true;
        }

        self.pushed.fetch_sub(1, Ordering::AcqRel);

        false
    }

    /// How many commands the render thread has consumed, which is how far behind it is.
    fn consumed(&self) -> u64 {
        self.consumed.load(Ordering::Acquire)
    }

    /// Counts one command consumed by the render thread.
    ///
    /// Released *after* the command has been applied, so a control thread that sees the count pass an
    /// ordinal can rely on everything that command published.
    fn mark_consumed(&self) {
        self.consumed.fetch_add(1, Ordering::Release);
    }

    /// Asks a wave shaper to use `curve`, which has at least two entries.
    ///
    /// Returns false when the queue is full, when the curve is too short, or when the slot this set
    /// would travel in is still holding a command the render thread has not consumed - which needs a
    /// queue's worth of curve sets to happen at all, and is a refusal rather than an overwrite.
    pub fn set_curve(&self, node: usize, curve: &[f32]) -> bool {
        if curve.len() < 2 {
            return false;
        }

        // The ordinal this push will take. Single producer, so nothing else can claim it first.
        let ordinal = self.pushed.load(Ordering::Acquire);
        let index = (ordinal % RING_CAPACITY as u64) as usize;

        // SAFETY: the mailbox has one writer per slot at a time - this thread fills a slot only when
        // the render thread has finished with the command that used it last, which is what the check
        // below establishes.
        let mailbox = unsafe { &mut *self.curves.get() };

        if !mailbox.boxes.is_free(index, self.consumed()) {
            return false;
        }

        // Every box the render thread has finished with, whatever slot it came back through. A box is
        // only taken once the command that returned it has been consumed, which is the same condition
        // that makes the slot above safe to reuse.
        let consumed = self.consumed();
        let spare = &mut mailbox.spare;

        mailbox.boxes.sweep(consumed, |buffer| spare.push(buffer));

        // A box of the right length, or a new one; a spare of the wrong length is kept for a curve that
        // does fit it. Only a handful are held, because a caller with a hundred different lengths is a
        // caller who should be paying for the worst of them.
        let mut buffer = match mailbox
            .spare
            .iter()
            .position(|buffer| buffer.len() == curve.len())
        {
            Some(found) => mailbox.spare.swap_remove(found),
            None => vec![0.0; curve.len()].into_boxed_slice(),
        };

        buffer.copy_from_slice(curve);

        while mailbox.spare.len() > 8 {
            mailbox.spare.pop();
        }

        mailbox.boxes.put(index, ordinal, buffer);

        let pushed = self.push(Command::set_curve(node, index as u32));

        debug_assert!(pushed || self.pushed.load(Ordering::Acquire) == ordinal);

        pushed
    }

    /// One slot's curve, for the render thread to take.
    fn take_curve(&self, index: usize) -> Option<Box<[f32]>> {
        // SAFETY: the control thread filled this slot before enqueuing the command naming it, and the
        // release on the queue is what published it; nothing else touches the slot until this command
        // is consumed.
        let mailbox = unsafe { &mut *self.curves.get() };

        mailbox.boxes.take(index)
    }

    /// Puts a box the render thread has finished with back, for the control thread to reuse.
    fn return_curve(&self, index: usize, ordinal: u64, buffer: Box<[f32]>) {
        // SAFETY: the same slot, now written by the render thread and read by the control thread only
        // after it sees this command's ordinal consumed. The slot was taken by this command, so it is
        // empty and this is not overwriting anybody's box.
        let mailbox = unsafe { &mut *self.curves.get() };

        mailbox.boxes.give_back(index, ordinal, buffer);
    }

    /// Asks for an edge between one output port and one input port. Returns false when the queue was
    /// full.
    pub fn connect(&self, source: usize, source_port: usize, destination: usize, destination_port: usize) -> bool {
        self.push(Command::connect(source, source_port, destination, destination_port))
    }

    /// Asks for one edge to be removed. Returns false when the queue was full.
    pub fn disconnect(
        &self,
        source: usize,
        source_port: usize,
        destination: usize,
        destination_port: usize,
    ) -> bool {
        self.push(Command::disconnect(source, source_port, destination, destination_port))
    }

    /// Changes how a node decides its own width. Returns false when the queue was full.
    pub fn set_channel_count(&self, node: usize, mode: ChannelCountMode, count: usize) -> bool {
        self.push(Command::set_channel_count(node, mode as u32, count as u32))
    }

    /// Changes how a node mixes what arrives when the widths differ.
    pub fn set_interpretation(&self, node: usize, interpretation: Interpretation) -> bool {
        self.push(Command::set_interpretation(node, interpretation))
    }

    /// Asks for a parameter to step to a value as soon as it arrives.
    pub fn set_value(&self, node: usize, param: usize, value: f32) -> bool {
        self.push(Command::set_intrinsic(node, param, value))
    }

    /// Asks for a parameter to step to a value at a time.
    pub fn set_value_at(&self, node: usize, param: usize, value: f32, time: f64) -> bool {
        self.push(Command::set_value(node, param, value, time))
    }

    /// Asks for a parameter to ramp to a value, arriving at a time.
    pub fn linear_ramp(&self, node: usize, param: usize, value: f32, time: f64) -> bool {
        self.push(Command::linear_ramp(node, param, value, time))
    }

    /// Asks for a parameter to ramp geometrically to a value, arriving at a time.
    pub fn exponential_ramp(&self, node: usize, param: usize, value: f32, time: f64) -> bool {
        self.push(Command::exponential_ramp(node, param, value, time))
    }

    /// Asks for a parameter to forget its events at or after a time.
    pub fn cancel_scheduled_values(&self, node: usize, param: usize, time: f64) -> bool {
        self.push(Command::cancel_scheduled_values(node, param, time))
    }

    /// Asks for a parameter to forget its events at or after a time and hold the value reached there.
    pub fn cancel_and_hold(&self, node: usize, param: usize, time: f64) -> bool {
        self.push(Command::cancel_and_hold(node, param, time))
    }

    /// Asks for a parameter to approach a value from a time.
    pub fn set_target(
        &self,
        node: usize,
        param: usize,
        value: f32,
        time: f64,
        time_constant: f64,
    ) -> bool {
        self.push(Command::set_target(node, param, value, time, time_constant))
    }

    /// Asks for a parameter to follow a curve from a time, for the curve's own duration.
    ///
    /// The samples are copied into a box that this half keeps for as long as the graph lives, and the
    /// command carries its address. That is the one lifetime that works: an event is a fixed record and
    /// a curve is as long as the application made it, and the value in force after the window is the
    /// curve's last sample - so there is no moment at which the render thread could be told the box is
    /// no longer needed.
    ///
    /// # Returns
    /// False when the curve is unusable - fewer than two samples, or a duration that is not positive -
    /// or when the queue is full. Nothing is boxed in that case.
    pub fn set_value_curve(
        &self,
        node: usize,
        param: usize,
        samples: &[f32],
        time: f64,
        duration: f64,
    ) -> bool {
        if samples.len() < 2 || !(duration > 0.0) {
            return false;
        }

        let curve = Box::new(crate::graph::automation::Curve {
            duration,
            samples: samples.into(),
        });

        // The address of the box's contents, which does not move: the box is kept in a `Vec` of boxes.
        let pointer = &*curve as *const crate::graph::automation::Curve;

        // SAFETY: written here and only here, on the thread that owns the control half; the render
        // thread only ever appends through this same call.
        unsafe { &mut *self.curves_owned.get() }.push(curve);

        self.push(Command::set_value_curve(node, param, pointer, time))
    }

    /// Asks for a filter's response to change.
    pub fn set_filter_type(&self, node: usize, filter_type: FilterType) -> bool {
        self.push(Command::set_filter_type(node, filter_type))
    }

    /// How many commands are waiting for the render thread.
    pub fn pending(&self) -> usize {
        self.commands.len()
    }

    /// Commands dropped because the queue was full.
    pub fn dropped(&self) -> u64 {
        self.commands.dropped()
    }
}

/// The index of the destination, which every graph has from construction.
pub const DESTINATION: usize = 0;

impl Drop for Graph {
    fn drop(&mut self) {
        // SAFETY: the control half was leaked out of a box when the graph was built, nothing else
        // frees it, and a graph that is being dropped is one no thread is inside.
        unsafe { drop(Box::from_raw(self.control)) };
    }
}

impl Graph {
    /// Builds a graph whose destination mixes `channels` channels at `sample_rate`.
    pub fn new(sample_rate: u32, channels: usize) -> Self {
        Self::with_capacity(sample_rate, channels, DEFAULT_NODE_CAPACITY)
    }

    /// Builds a graph with room for `node_capacity` nodes.
    ///
    /// Every slot is allocated here, once, which is the price of a render thread that may not
    /// allocate: a node arriving at a quantum boundary is a kind stamped into an existing slot.
    pub fn with_capacity(sample_rate: u32, channels: usize, node_capacity: usize) -> Self {
        assert!(channels > 0 && channels <= MAX_CHANNELS_PER_PORT, "0 < channels <= 16");
        assert!(sample_rate > 0, "a graph needs a sample rate");
        assert!(node_capacity > 1, "a graph needs the destination and room for one more");

        let mut graph = Self {
            control: Box::into_raw(Box::new(Control::new(node_capacity, sample_rate))),
            sample_rate,
            channels,
            nodes: (0..node_capacity).map(|_| Node::placeholder()).collect(),
            slots: 0,
            refused: 0,
            order: Vec::with_capacity(node_capacity),
            visited: vec![false; node_capacity],
            stack: Vec::with_capacity(node_capacity),
            cycle_marks: vec![false; node_capacity],
            cycle_stack: Vec::with_capacity(node_capacity),
            scratch: vec![0.0; MAX_CHANNELS_PER_PORT * FRAMES_PER_QUANTUM],
            block: vec![0.0; channels * FRAMES_PER_QUANTUM],
            order_dirty: true,
            frames_rendered: 0,
            iir_faults: 0,
            ended: 0,
        };

        graph.add_node(NodeKind::Destination);

        // The destination is as wide as the device, not as wide as what happens to be connected: a
        // mono source in a stereo context is up-mixed into both channels, which is what a listener
        // with two speakers hears.
        graph.nodes[DESTINATION].mode = ChannelCountMode::Explicit;
        graph.nodes[DESTINATION].channel_count = channels;

        graph.rebuild_order();

        graph
    }

    /// The half an application thread may use without disturbing the walk.
    ///
    /// Handing this out is what lets an application mutate a graph that is rendering: the borrower
    /// can claim slots and schedule parameters, and cannot reach a node plane, a walk order or the
    /// block.
    pub fn control(&self) -> &Control {
        // SAFETY: the control half is a live allocation for as long as the graph is, and it is never
        // mutated through the graph - its own methods take `&self`.
        unsafe { &*self.control }
    }

    /// The control half's own allocation, for the ABI to hand out as a pointer.
    pub fn control_pointer(&self) -> *mut Control {
        self.control
    }

    /// The rate this graph renders at.
    pub fn sample_rate(&self) -> u32 {
        self.sample_rate
    }

    /// How many channels the destination mixes.
    pub fn channels(&self) -> usize {
        self.channels
    }

    /// How many nodes the graph holds, the destination included.
    pub fn node_count(&self) -> usize {
        self.slots
    }

    /// How many more nodes the graph has room for.
    pub fn node_capacity(&self) -> usize {
        self.nodes.len()
    }

    /// How many quanta have been rendered.
    pub fn frames_rendered(&self) -> u64 {
        self.frames_rendered
    }

    /// The interleaved output of the last quantum rendered.
    pub fn block(&self) -> &[f32] {
        &self.block
    }

    /// Commands that have arrived for a state the render thread could not apply them in.
    pub fn refused_commands(&self) -> u64 {
        self.refused
    }

    /// How many `IIRFilterNode`s have reported a non-finite sample and been silenced.
    ///
    /// The managed node reports through the renderer's diagnostic; a native graph has no diagnostic
    /// channel, so it counts instead and a caller that wants to say something can ask.
    pub fn iir_faults(&self) -> u64 {
        self.iir_faults
    }

    /// How many buffer sources have reached the end of their buffer on their own.
    pub fn ended(&self) -> u64 {
        self.ended
    }

    /// Takes the note that a node ended, if it left one, and returns whether it had.
    ///
    /// The count [`Self::ended`] answers is the tally; this answers *which* node, which is what an
    /// application needs, because the note is what its `Ended` event is raised from. A second call for
    /// the same end returns false: the note is taken rather than read.
    pub fn take_ended(&mut self, node: usize) -> bool {
        match self.nodes.get_mut(node) {
            Some(entry) => std::mem::take(&mut entry.ended),
            None => false,
        }
    }

    /// Claims a slot and returns its index, which is what edges and parameters are named by.
    ///
    /// This is the single-threaded form: it materializes the node here. [`Self::reserve_node`] is the
    /// form an application thread uses, and it defers the materialization to the render thread.
    pub fn add_node(&mut self, kind: NodeKind) -> usize {
        self.add_node_of_config(kind, Config::plain())
    }

    /// Claims a slot for a node of `kind` with `width` ports, materializing it here.
    ///
    /// `width` is what a splitter or a merger is built with, and is ignored by every other node.
    pub fn add_node_of_width(&mut self, kind: NodeKind, width: usize) -> usize {
        self.add_node_of_config(kind, Config::width(width))
    }

    /// Claims a slot for a node built with `config`, materializing it here.
    pub fn add_node_of_config(&mut self, kind: NodeKind, config: Config) -> usize {
        let slot = self.slots;

        assert!(slot < self.nodes.len(), "the graph is out of node slots");
        assert_eq!(
            self.control().next_slot.load(Ordering::Acquire),
            slot,
            "a node cannot be added directly while slots are reserved and waiting for a quantum"
        );

        let delay = if kind == NodeKind::Delay {
            // The line is the control half's, even here: one owner for one lifetime rule.
            self.control().install_delay(
                slot,
                NodeKind::delay_capacity(config.max_delay, self.sample_rate),
            );
            self.control().delay_of(slot)
        } else {
            None
        };

        self.nodes[slot].materialize_at(kind, config, self.sample_rate);

        if let Some((samples, capacity)) = delay {
            self.nodes[slot].attach_delay(samples, capacity);
        }

        self.slots += 1;
        self.control().next_slot.store(self.slots, Ordering::Release);
        self.order_dirty = true;

        slot
    }

    /// Claims a slot for an `IIRFilterNode`, materializing it here.
    ///
    /// # Returns
    /// The slot, or None when the coefficients are impossible or the graph has no room.
    pub fn add_node_of_iir(&mut self, feedforward: &[f64], feedback: &[f64]) -> Option<usize> {
        let slot = self.slots;

        assert!(slot < self.nodes.len(), "the graph is out of node slots");

        if !self.control().install_iir(slot, feedforward, feedback) {
            return None;
        }

        let coefficients = self.control().iir_of(slot);

        self.nodes[slot].materialize_at(NodeKind::Iir, Config::plain(), self.sample_rate);

        if let Some((pointer, feeds, feedback_taps)) = coefficients {
            self.nodes[slot].attach_iir(pointer, feeds, feedback_taps);
        }

        self.slots += 1;
        self.control().next_slot.store(self.slots, Ordering::Release);
        self.order_dirty = true;

        Some(slot)
    }

    /// One node, for the control side to schedule on.
    pub fn node(&self, index: usize) -> Option<&Node> {
        self.nodes.get(index).filter(|_| index < self.slots)
    }

    /// One node, mutably.
    pub fn node_mut(&mut self, index: usize) -> Option<&mut Node> {
        self.nodes.get_mut(index).filter(|_| index < self.slots)
    }

    /// Claims a slot for a node of `kind`, without materializing it.
    ///
    /// This is the application thread's form: it touches the queue and a counter, never the nodes, so
    /// it cannot race the walk. See [`Control::reserve`].
    pub fn reserve_node(&self, kind: NodeKind) -> Option<usize> {
        self.control().reserve(kind, Config::plain())
    }

    /// Claims a slot for a node of `kind` with `width` ports, from an application thread.
    pub fn reserve_node_of_width(&self, kind: NodeKind, width: usize) -> Option<usize> {
        self.control().reserve(kind, Config::width(width))
    }

    /// Claims a slot for a node built with `config`, from an application thread.
    ///
    /// A delay's line is allocated here, on this thread, before the registration is enqueued: the
    /// render thread attaches it and never allocates anything.
    pub fn reserve_node_of_config(&self, kind: NodeKind, config: Config) -> Option<usize> {
        self.control().reserve(kind, config)
    }

    /// Claims a slot for an `IIRFilterNode` whose coefficients travel with the claim.
    pub fn reserve_node_of_iir(&self, feedforward: &[f64], feedback: &[f64]) -> Option<usize> {
        self.control().reserve_iir(feedforward, feedback)
    }

    /// Claims a slot for a buffer source playing `samples`, which is planar.
    pub fn reserve_node_of_buffer(
        &self,
        frames: usize,
        channels: usize,
        rate: u32,
        samples: &[f32],
    ) -> Option<usize> {
        self.control().reserve_source(frames, channels, rate, samples)
    }

    /// Claims a slot for a buffer source, materializing it here.
    pub fn add_node_of_buffer(
        &mut self,
        frames: usize,
        channels: usize,
        rate: u32,
        samples: &[f32],
    ) -> Option<usize> {
        let slot = self.slots;

        assert!(slot < self.nodes.len(), "the graph is out of node slots");

        if !self.control().install_buffer(slot, frames, channels, rate, samples) {
            return None;
        }

        let buffer = self.control().buffer_of(slot);

        self.nodes[slot].materialize_at(NodeKind::BufferSource, Config::width(channels), self.sample_rate);

        let buffer = buffer?;

        self.nodes[slot].attach_source(buffer);

        self.slots += 1;
        self.control().next_slot.store(self.slots, Ordering::Release);
        self.order_dirty = true;

        Some(slot)
    }

    /// Claims a slot for an oscillator playing one of the standard waveforms, from an application
    /// thread.
    pub fn reserve_node_of_oscillator(&self, waveform: Waveform) -> Option<usize> {
        self.control().reserve_oscillator(waveform)
    }

    /// Claims a slot for an oscillator playing Fourier coefficients, from an application thread.
    pub fn reserve_node_of_wave(&self, real: &[f32], imag: &[f32]) -> Option<usize> {
        self.control().reserve_oscillator_of_wave(real, imag)
    }

    /// Claims a slot for an oscillator playing one of the standard waveforms, materializing it here.
    pub fn add_node_of_oscillator(&mut self, waveform: Waveform) -> Option<usize> {
        let slot = self.slots;

        assert!(slot < self.nodes.len(), "the graph is out of node slots");

        let bank = self.control().built_in_wave(waveform);

        if !self.control().install_wave(slot, bank) {
            return None;
        }

        let wave = self.control().wave_of(slot);

        self.nodes[slot].materialize_at(NodeKind::Oscillator, Config::plain(), self.sample_rate);
        self.nodes[slot].attach_wave(wave?);

        self.slots += 1;
        self.control().next_slot.store(self.slots, Ordering::Release);
        self.order_dirty = true;

        Some(slot)
    }

    /// Claims a slot for a convolver with an impulse response, materializing it here.
    pub fn add_node_of_convolver(
        &mut self,
        frames: usize,
        channels: usize,
        rate: u32,
        samples: &[f32],
        normalize: bool,
    ) -> Option<usize> {
        let slot = self.slots;

        assert!(slot < self.nodes.len(), "the graph is out of node slots");

        if !self
            .control()
            .install_convolver(slot, frames, channels, rate, samples, normalize)
        {
            return None;
        }

        let data = self.control().convolver_of(slot);

        self.nodes[slot].materialize_at(NodeKind::Convolver, Config::plain(), self.sample_rate);
        self.nodes[slot].set_convolver(data);

        self.slots += 1;
        self.control().next_slot.store(self.slots, Ordering::Release);
        self.order_dirty = true;

        Some(slot)
    }

    /// Claims a slot for a convolver with an impulse response, from an application thread.
    pub fn reserve_node_of_convolver(
        &self,
        frames: usize,
        channels: usize,
        rate: u32,
        samples: &[f32],
        normalize: bool,
    ) -> Option<usize> {
        self.control()
            .reserve_convolver(frames, channels, rate, samples, normalize)
    }

    /// Claims a slot for an analyser whose transform takes `size` points.
    pub fn reserve_node_of_analyser(&self, size: usize) -> Option<usize> {
        self.control().reserve_analyser(size)
    }

    /// Claims a slot for an analyser, materializing it here.
    pub fn add_node_of_analyser(&mut self, size: usize) -> Option<usize> {
        let slot = self.slots;

        assert!(slot < self.nodes.len(), "the graph is out of node slots");

        if !self.control().install_analyser(slot, size) {
            return None;
        }

        let data = self.control().analyser_of(slot);

        self.nodes[slot].materialize_at(NodeKind::Analyser, Config::plain(), self.sample_rate);
        self.nodes[slot].attach_analyser(data?);

        self.slots += 1;
        self.control().next_slot.store(self.slots, Ordering::Release);
        self.order_dirty = true;

        Some(slot)
    }

    /// Claims a slot for a worklet, from an application thread. See [`Control::reserve_worklet`].
    #[allow(clippy::too_many_arguments)]
    pub fn reserve_node_of_worklet(
        &self,
        process: KolvirGraphWorkletProcess,
        state: *mut c_void,
        inputs: usize,
        outputs: usize,
        params: &[KolvirWorkletParamV1],
    ) -> Option<usize> {
        self.control()
            .reserve_worklet(process, state, inputs, outputs, params)
    }

    /// Claims a slot for a worklet, materializing it here.
    #[allow(clippy::too_many_arguments)]
    pub fn add_node_of_worklet(
        &mut self,
        process: KolvirGraphWorkletProcess,
        state: *mut c_void,
        inputs: usize,
        outputs: usize,
        params: &[KolvirWorkletParamV1],
    ) -> Option<usize> {
        let slot = self.slots;
        let config = Config::worklet(inputs, outputs, params.len());

        assert!(slot < self.nodes.len(), "the graph is out of node slots");

        if !worklet_fits(inputs, outputs, params.len()) {
            return None;
        }

        if !self.control().install_worklet(slot, process, state, params) {
            return None;
        }

        let data = self.control().worklet_of(slot);

        self.nodes[slot].materialize_at(NodeKind::Worklet, config, self.sample_rate);

        let data = data?;

        self.nodes[slot].attach_worklet(data);

        self.slots += 1;
        self.control().next_slot.store(self.slots, Ordering::Release);
        self.order_dirty = true;

        Some(slot)
    }

    /// Claims a slot for a stream source, from an application thread. See
    /// [`Control::reserve_stream_source`].
    pub fn reserve_node_of_stream(
        &self,
        channels: usize,
        source_rate: u32,
        loop_frames: i64,
        looping: bool,
    ) -> Option<usize> {
        self.control()
            .reserve_stream_source(channels, source_rate, loop_frames, looping)
    }

    /// Claims a slot for a stream source, materializing it here.
    pub fn add_node_of_stream(
        &mut self,
        channels: usize,
        source_rate: u32,
        loop_frames: i64,
        looping: bool,
    ) -> Option<usize> {
        let slot = self.slots;

        assert!(slot < self.nodes.len(), "the graph is out of node slots");

        if !self
            .control()
            .install_stream(slot, channels, source_rate, loop_frames, looping)
        {
            return None;
        }

        let data = self.control().stream_of(slot);

        self.nodes[slot].materialize_at(
            NodeKind::StreamSource,
            Config::width(channels),
            self.sample_rate,
        );

        let data = data?;

        self.nodes[slot].attach_stream(data);

        self.slots += 1;
        self.control()
            .next_slot
            .store(self.slots, Ordering::Release);
        self.order_dirty = true;

        Some(slot)
    }

    /// One stream source's ring and flags, for the caller that fills it or reads it.
    ///
    /// A caller's decoder thread reaches this while the walk is reading the same ring, which is the one
    /// place in this crate a third thread touches the graph's memory. What it may touch is the ring's
    /// samples and the flags, and each of those is an atomic with one writer - so the read of the table
    /// here is sound for the same reason the analyser's is: the vector's shape never changes after
    /// construction, and a slot is installed once, before the registration that makes it reachable.
    pub fn stream(&self, index: usize) -> Option<&StreamData> {
        self.control().stream_for_write(index)
    }

    /// Starts a stream source at `when`, which is the first call that does anything.
    ///
    /// Only the first call counts: a source that is already started keeps the time it was given, which
    /// is what makes a second `Start` from a voice that was resumed a no-op rather than a rewind.
    pub fn start_stream(&self, node: usize, when: f64) -> bool {
        let Some(data) = self.stream(node) else {
            return false;
        };

        if !data.started() {
            data.set_started();
            data.set_start_time(when);
        }

        true
    }

    /// Stops a stream source at `when`, which is not an end and raises nothing.
    pub fn stop_stream(&self, node: usize, when: f64) -> bool {
        match self.stream(node) {
            Some(data) => {
                data.set_stop_time(when);
                true
            }
            None => false,
        }
    }

    /// Continues a source that was stopped, from where it stopped.
    ///
    /// A stop is not an end, so this clears it and carries on with the same ring: there is no seek and
    /// no lost audio. It is only valid while there is input left - a source that ran out has ended, and
    /// resuming one would play silence that never finishes.
    pub fn resume_stream(&self, node: usize) -> bool {
        let Some(data) = self.stream(node) else {
            return false;
        };

        data.set_parked(false);

        if data.finished() && data.input_ended() {
            return true;
        }

        data.set_finished(false);
        data.set_stop_time(f64::INFINITY);

        true
    }

    /// Pauses the sound without stopping the caller or losing the position.
    pub fn pause_stream(&self, node: usize, paused: bool) -> bool {
        match self.stream(node) {
            Some(data) => {
                data.set_parked(paused);
                true
            }
            None => false,
        }
    }

    /// Chooses whether a stream wraps at the end of its input instead of ending.
    ///
    /// Turning it on also clears the ended flag, because a pass that ran to its end left the source
    /// believing the input was spent - and a source that believed that after a rewind would play
    /// nothing. A stream that cannot seek cannot wrap, which is the caller's to refuse: seeking is the
    /// caller's, so this crate has no way to know.
    pub fn set_stream_loop(&self, node: usize, looping: bool) -> bool {
        match self.stream(node) {
            Some(data) => {
                data.set_looping(looping);
                true
            }
            None => false,
        }
    }

    /// Asks a stream source to move to `frame` of its own timeline.
    ///
    /// The caller performs the seek and reports it with [`Graph::finish_stream_seek`]; until then the
    /// walk plays silence, which is the refill a seek is.
    pub fn seek_stream(&self, node: usize, frame: i64) -> bool {
        match self.stream(node) {
            Some(data) => {
                data.request_seek(frame);
                true
            }
            None => false,
        }
    }

    /// Records the seek the caller has performed and renumbers the ring to the frame it asked for.
    pub fn finish_stream_seek(&self, node: usize, frame: i64) -> bool {
        match self.stream(node) {
            Some(data) => {
                data.finish_seek(frame);
                true
            }
            None => false,
        }
    }

    /// Appends interleaved frames to a stream source's ring, as many as fit.
    ///
    /// The pass in progress is counted here rather than by the caller, because a frame in the ring is a
    /// frame in the pass: that count is what makes a wrap due.
    pub fn write_stream(&self, node: usize, interleaved: &[f32]) -> usize {
        match self.stream(node) {
            Some(data) => {
                let written = data.ring().write(interleaved);

                data.note_fed(written);

                written
            }
            None => 0,
        }
    }

    /// Marks the end of a stream's input as reached, which is how a spent pass stops waiting.
    pub fn mark_stream_input_ended(&self, node: usize) -> bool {
        match self.stream(node) {
            Some(data) => {
                data.mark_input_ended();
                true
            }
            None => false,
        }
    }

    /// Records that a stream's decoder failed, which is an end with a reason.
    pub fn fail_stream(&self, node: usize) -> bool {
        match self.stream(node) {
            Some(data) => {
                data.set_faulted();
                true
            }
            None => false,
        }
    }

    /// Records that the caller has wrapped: a pass of its own, counted.
    pub fn wrapped_stream(&self, node: usize) -> bool {
        match self.stream(node) {
            Some(data) => {
                data.wrapped();
                true
            }
            None => false,
        }
    }

    /// Whether the caller should wrap: a looping source whose whole pass has been fed.
    ///
    /// It checks that there is room for another block first, which is what keeps the wrap a refill
    /// behind the tail rather than a gap in it.
    pub fn wants_stream_wrap(&self, node: usize) -> bool {
        match self.stream(node) {
            Some(data) => data.wants_wrap(),
            None => false,
        }
    }

    /// The analyser behind one slot, for a read.
    pub fn analyser(&self, index: usize) -> Option<&AnalyserData> {
        if index < self.slots {
            let data = self.nodes[index].analyser_data();

            if !data.is_null() {
                // SAFETY: the analyser is the control half's and lives as long as the graph does.
                return Some(unsafe { &*data });
            }

            // A node that is here and has no analyser is not one, so the read is a mistake rather than
            // an early read.
            if self.nodes[index].kind.is_some() {
                return None;
            }
        }

        // The registration that carries the analyser has not been applied yet, and a meter read must
        // not wait for a quantum boundary to find one - a page that builds an analyser and reads it in
        // the same click would otherwise be reading a graph that has not run. The control half built
        // the analyser before it enqueued that registration, so this is the one the walk will attach.
        self.control().analyser_for_read(index)
    }

    /// How many frames and bins a read of the analyser behind one slot returns, or none for a slot
    /// that is not an analyser.
    pub fn analyser_size(&self, index: usize) -> Option<usize> {
        self.analyser(index)?.size()
    }

    /// Copies an analyser's most recent frames, oldest first.
    pub fn analyser_time_domain(&self, index: usize, destination: &mut [f32]) -> bool {
        match self.analyser(index) {
            Some(data) => data.time_domain(destination),
            None => false,
        }
    }

    /// Copies an analyser's most recent frames as bytes centred on 128.
    pub fn analyser_byte_time_domain(&self, index: usize, destination: &mut [u8]) -> bool {
        match self.analyser(index) {
            Some(data) => data.byte_time_domain(destination),
            None => false,
        }
    }

    /// Copies an analyser's spectrum in decibels, computing it first.
    pub fn analyser_frequency_data(&self, index: usize, destination: &mut [f32]) -> bool {
        match self.analyser(index) {
            Some(data) => data.frequency_data(destination),
            None => false,
        }
    }

    /// Copies an analyser's spectrum as bytes between its two decibel bounds.
    pub fn analyser_byte_frequency_data(&self, index: usize, destination: &mut [u8]) -> bool {
        match self.analyser(index) {
            Some(data) => data.byte_frequency_data(destination),
            None => false,
        }
    }

    /// Asks an oscillator to play one of the standard waveforms at the next quantum boundary.
    pub fn set_oscillator_wave(&self, node: usize, waveform: Waveform) -> bool {
        self.control().set_oscillator_wave(node, waveform)
    }

    /// Asks a convolver to convolve with a new response at the next quantum boundary.
    pub fn set_impulse(
        &self,
        node: usize,
        frames: usize,
        channels: usize,
        rate: u32,
        samples: &[f32],
        normalize: bool,
    ) -> bool {
        self.control()
            .set_impulse(node, frames, channels, rate, samples, normalize)
    }

    /// Asks a convolver to pass its input through again.
    pub fn clear_impulse(&self, node: usize) -> bool {
        self.control().clear_impulse(node)
    }
    /// Asks an oscillator to play Fourier coefficients at the next quantum boundary.
    pub fn set_periodic_wave(&self, node: usize, real: &[f32], imag: &[f32], normalize: bool) -> bool {
        self.control().set_periodic_wave(node, real, imag, normalize)
    }

    /// Asks a buffer source to begin at `when`.
    pub fn start_source(&self, node: usize, when: f64, offset: f64, duration: f64) -> bool {
        self.control().start_source(node, when, offset, duration)
    }

    /// Asks for a buffer source to stop at `when`.
    pub fn stop_source(&self, node: usize, when: f64) -> bool {
        self.control().stop_source(node, when)
    }

    /// Asks for a node to be given up, with every edge to and from it, from an application thread.
    ///
    /// The slot it held is the next one claimed, so a graph that makes and breaks nodes - a voice, one
    /// stream source per playback - does not grow past the capacity it had.
    pub fn retire_node(&self, node: usize) -> bool {
        self.control().retire_node(node)
    }

    /// Asks for a buffer source to repeat, or to stop repeating.
    pub fn set_loop(&self, node: usize, enabled: bool) -> bool {
        self.control().set_loop(node, enabled)
    }

    /// Asks for a buffer source's loop region to change.
    pub fn set_loop_points(&self, node: usize, start: f64, end: f64) -> bool {
        self.control().set_loop_points(node, start, end)
    }

    /// Asks a wave shaper to use `curve`, from an application thread.
    pub fn set_curve(&self, node: usize, curve: &[f32]) -> bool {
        self.control().set_curve(node, curve)
    }

    /// Asks for an edge between two nodes' first ports, from an application thread. See
    /// [`Control::connect`].
    pub fn enqueue_connect(&self, source: usize, destination: usize) -> bool {
        self.control().connect(source, 0, destination, 0)
    }

    /// Asks for an edge between two named ports, from an application thread.
    pub fn enqueue_connect_ports(
        &self,
        source: usize,
        source_port: usize,
        destination: usize,
        destination_port: usize,
    ) -> bool {
        self.control().connect(source, source_port, destination, destination_port)
    }

    /// Asks for one edge between two nodes' first ports to be removed.
    pub fn enqueue_disconnect(&self, source: usize, destination: usize) -> bool {
        self.control().disconnect(source, 0, destination, 0)
    }

    /// Asks for one edge between two named ports to be removed.
    pub fn enqueue_disconnect_ports(
        &self,
        source: usize,
        source_port: usize,
        destination: usize,
        destination_port: usize,
    ) -> bool {
        self.control().disconnect(source, source_port, destination, destination_port)
    }

    /// Asks for a parameter to step to a value as soon as the render thread sees it.
    pub fn enqueue_set_value(&self, node: usize, param: usize, value: f32) -> bool {
        self.control().set_value(node, param, value)
    }

    /// Asks for a parameter to step to a value at a time.
    pub fn enqueue_set_value_at(&self, node: usize, param: usize, value: f32, time: f64) -> bool {
        self.control().set_value_at(node, param, value, time)
    }

    /// Asks for a parameter to ramp to a value. See [`Control::linear_ramp`].
    pub fn enqueue_linear_ramp(&self, node: usize, param: usize, value: f32, time: f64) -> bool {
        self.control().linear_ramp(node, param, value, time)
    }

    /// Asks for a parameter to approach a value. See [`Control::set_target`].
    pub fn enqueue_set_target(
        &self,
        node: usize,
        param: usize,
        value: f32,
        time: f64,
        time_constant: f64,
    ) -> bool {
        self.control().set_target(node, param, value, time, time_constant)
    }

    /// Asks for a filter's response to change. See [`Control::set_filter_type`].
    pub fn enqueue_filter_type(&self, node: usize, filter_type: FilterType) -> bool {
        self.control().set_filter_type(node, filter_type)
    }

    /// How many commands are waiting for the render thread.
    pub fn pending_commands(&self) -> usize {
        self.control().pending()
    }

    /// Commands that have been dropped because the queue was full.
    pub fn dropped_commands(&self) -> u64 {
        self.control().dropped()
    }

    /// Applies the oldest commands, at most `limit` of them, and returns how many were applied.
    ///
    /// Nothing here allocates: a slot is a kind stamped into memory that already exists, an edge is a
    /// push into capacity a node reserved when it was built, and an event is a move inside a fixed
    /// array. What is left when the limit is reached waits for the next quantum, so a control thread
    /// in a loop cannot starve the walk.
    pub fn apply_commands(&mut self, limit: usize) -> usize {
        let now = self.frames_rendered as f64 / self.sample_rate as f64;
        let mut applied = 0;

        while applied < limit {
            let Some(command) = self.control().commands.pop() else {
                break;
            };

            applied += 1;
            self.apply(command, now);

            // After, so that a control thread which sees this ordinal consumed can rely on everything
            // the command published - a curve's box among them.
            self.control().mark_consumed();
        }

        applied
    }

    /// Applies one command.
    fn apply(&mut self, command: Command, now: f64) {
        let node = command.node as usize;

        match command.kind {
            CommandKind::Register => {
                let Some(kind) = NodeKind::from_u32(command.detail) else {
                    self.refused += 1;
                    return;
                };

                // Slots are claimed in order by one producer, so the next registration is either the
                // next slot or one a retirement handed back. Anything else means a command was lost,
                // reordered, or named a node that is still there - which is worth a count rather than a
                // guess.
                if node >= self.nodes.len()
                    || node > self.slots
                    || (node < self.slots && self.nodes[node].kind.is_some())
                {
                    self.refused += 1;
                    return;
                }

                if node == self.slots {
                    self.slots += 1;
                }

                let config = Config {
                    width: command.width as usize,
                    max_delay: command.max_delay,
                    inputs: command.inputs as usize,
                    outputs: command.outputs as usize,
                    params: command.params as usize,
                };

                // Read before the node is borrowed, because the control half and the nodes are
                // different memory and only one of them may be held mutably at a time.
                let delay = if kind == NodeKind::Delay {
                    self.control().delay_of(node)
                } else {
                    None
                };

                let coefficients = if kind == NodeKind::Iir {
                    self.control().iir_of(node)
                } else {
                    None
                };

                let buffer = if kind == NodeKind::BufferSource {
                    self.control().buffer_of(node)
                } else {
                    None
                };

                let wave = if kind == NodeKind::Oscillator {
                    self.control().wave_of(node)
                } else {
                    None
                };

                let convolver = if kind == NodeKind::Convolver {
                    self.control().convolver_of(node)
                } else {
                    None
                };

                let analyser = if kind == NodeKind::Analyser {
                    self.control().analyser_of(node)
                } else {
                    None
                };

                let worklet = if kind == NodeKind::Worklet {
                    self.control().worklet_of(node)
                } else {
                    None
                };

                let stream = if kind == NodeKind::StreamSource {
                    self.control().stream_of(node)
                } else {
                    None
                };

                let sample_rate = self.sample_rate;
                self.nodes[node].materialize_at(kind, config, sample_rate);

                match delay {
                    Some((samples, capacity)) => self.nodes[node].attach_delay(samples, capacity),

                    // A delay whose line was refused keeps no line at all, and renders silence
                    // rather than whatever the slot held before. It is counted, because a registration
                    // without the memory it asked for is a caller's bug and not a state to recover in.
                    None if kind == NodeKind::Delay => self.refused += 1,

                    None => {}
                }

                match coefficients {
                    Some((pointer, feeds, feedback)) => {
                        self.nodes[node].attach_iir(pointer, feeds, feedback)
                    }

                    None if kind == NodeKind::Iir => self.refused += 1,

                    None => {}
                }

                match buffer {
                    Some(buffer) => self.nodes[node].attach_source(buffer),
                    None if kind == NodeKind::BufferSource => self.refused += 1,
                    None => {}
                }

                match wave {
                    Some(bank) => self.nodes[node].attach_wave(bank),
                    // An oscillator with no table would be a node that renders silence for ever,
                    // which is a caller's bug rather than a quiet tone.
                    None if kind == NodeKind::Oscillator => self.refused += 1,
                    None => {}
                }

                // A convolver with no response is not the same mistake: it passes its input through,
                // which is what the managed node does until its `Buffer` is given - so a registration
                // without one is a legal node and not a refusal.
                if let Some(data) = convolver {
                    self.nodes[node].set_convolver(Some(data));
                }

                match analyser {
                    Some(data) => self.nodes[node].attach_analyser(data),

                    // An analyser with no ring is a meter that can never be read, which is a caller's
                    // bug rather than a quiet node.
                    None if kind == NodeKind::Analyser => self.refused += 1,
                    None => {}
                }

                match worklet {
                    Some(data) => self.nodes[node].attach_worklet(data),

                    // A worklet with nothing to call is a node that renders silence for ever, which is
                    // a caller's bug rather than a quiet node.
                    None if kind == NodeKind::Worklet => self.refused += 1,
                    None => {}
                }

                match stream {
                    Some(data) => self.nodes[node].attach_stream(data),

                    // A stream with no ring is a source that can never play, for the same reason.
                    None if kind == NodeKind::StreamSource => self.refused += 1,
                    None => {}
                }

                self.order_dirty = true;
            }

            CommandKind::Connect => {
                let other = command.other as usize;
                let source_port = command.port as usize;
                let target_port = command.target_port as usize;

                if node >= self.slots || other >= self.slots || node == other {
                    self.refused += 1;
                    return;
                }

                if source_port >= self.nodes[node].output_ports
                    || target_port >= self.nodes[other].input_ports
                {
                    self.refused += 1;
                    return;
                }

                if self.nodes[other].incoming.len() == EDGE_CAPACITY {
                    self.refused += 1;
                    return;
                }

                // Before the edge exists, so the check never sees the loop it is being asked about.
                if self.closes_an_unrenderable_cycle(node, other) {
                    self.refused += 1;
                    return;
                }

                self.nodes[other].incoming.push(Edge {
                    source: node,
                    source_port: source_port as u8,
                    target_port: target_port as u8,
                });
                self.order_dirty = true;
            }

            CommandKind::Retire => {
                if node >= self.slots {
                    self.refused += 1;
                    return;
                }

                // A node disposed twice is the same request twice rather than a fault, and a slot that
                // is already dead has nothing left to give up.
                if self.nodes[node].kind.is_none() {
                    return;
                }

                // The edges that leave it live on the nodes they arrive at, so the node cannot see them
                // itself - which is why this is a scan rather than a walk of its own lists.
                for other in 0..self.slots {
                    self.nodes[other].incoming.retain(|edge| edge.source != node);
                }

                // What makes it stop rendering is that nothing names it any more: the walk is built
                // from the destination backwards, so a slot with no edges is not in the order at all.
                // Its own state is left as it is, because nothing will read it - and clearing its
                // planes would be a write into memory a re-registration is about to write anyway.
                self.nodes[node].kind = None;
                self.nodes[node].incoming.clear();
                self.order_dirty = true;

                // The application thread is the one that hands slots out, so it has to be told: a node
                // that was retired is a slot that can be claimed again.
                if !self.control().release_slot(node) {
                    self.refused += 1;
                }
            }

            CommandKind::Disconnect => {
                let other = command.other as usize;
                let source_port = command.port as u8;
                let target_port = command.target_port as u8;

                if node >= self.slots || other >= self.slots {
                    self.refused += 1;
                    return;
                }

                let incoming = &mut self.nodes[other].incoming;
                let wanted = Edge {
                    source: node,
                    source_port,
                    target_port,
                };

                // One edge, the newest, as the managed disconnect removes one at a time.
                if let Some(position) = incoming.iter().rposition(|edge| *edge == wanted) {
                    incoming.remove(position);
                    self.order_dirty = true;
                } else {
                    self.refused += 1;
                }
            }

            CommandKind::SetChannelCount => {
                let Some(mode) = ChannelCountMode::from_u32(command.detail) else {
                    self.refused += 1;
                    return;
                };

                match self.node_mut(node) {
                    Some(entry) => {
                        entry.mode = mode;
                        entry.channel_count = (command.width as usize).clamp(1, MAX_CHANNELS_PER_PORT);
                    }
                    None => self.refused += 1,
                }
            }

            CommandKind::SetInterpretation => {
                let Some(interpretation) = Interpretation::from_u32(command.detail) else {
                    self.refused += 1;
                    return;
                };

                match self.node_mut(node) {
                    Some(entry) => entry.interpretation = interpretation,
                    None => self.refused += 1,
                }
            }

            CommandKind::SetCurve => {
                if node >= self.slots {
                    self.refused += 1;
                    return;
                }

                let Some(curve) = self.control().take_curve(command.detail as usize) else {
                    self.refused += 1;
                    return;
                };

                // The box the node was holding goes back for the control thread to reuse, so a curve
                // that changes constantly costs one allocation rather than one per change. A node that
                // had no curve has nothing to give back, and the next set allocates.
                if let Some(previous) = self.nodes[node].take_curve(curve) {
                    self.control()
                        .return_curve(command.detail as usize, command.ordinal, previous);
                }
            }

            CommandKind::SetWave => {
                if node >= self.slots {
                    self.refused += 1;
                    return;
                }

                let bank = self.control().wave_at(command.detail as usize);

                match (bank, self.nodes[node].kind) {
                    (Some(bank), Some(NodeKind::Oscillator)) => self.nodes[node].attach_wave(bank),
                    _ => self.refused += 1,
                }
            }

            CommandKind::SetImpulse => {
                if node >= self.slots {
                    self.refused += 1;
                    return;
                }

                let Some(data) = self.control().take_impulse(command.detail as usize) else {
                    self.refused += 1;
                    return;
                };

                if let Some(previous) = self.nodes[node].set_convolver(Some(data)) {
                    self.control().return_impulse(
                        command.detail as usize,
                        command.ordinal,
                        previous,
                    );
                }
            }

            CommandKind::ClearImpulse => {
                if node >= self.slots {
                    self.refused += 1;
                    return;
                }

                if let Some(previous) = self.nodes[node].set_convolver(None) {
                    self.control().return_impulse(
                        command.detail as usize,
                        command.ordinal,
                        previous,
                    );
                }
            }

            CommandKind::StartSource => {
                match self.node_mut(node) {
                    // An oscillator's start is a time and a phase of zero, and a second one is a
                    // no-op for the same reason it is on a buffer source.
                    Some(entry) if entry.kind == Some(NodeKind::Oscillator) => {
                        if !entry.oscill.started {
                            entry.oscill.started = true;
                            entry.oscill.start_time = command.time;
                            entry.oscill.phase = 0.0;
                        }
                    }

                    // A second start is ignored, which is what the managed node does: a source is
                    // started once and a caller who asks again has not changed anything.
                    Some(entry) if !entry.source.started => {
                        entry.source.started = true;
                        entry.source.start_time = command.time;
                        // An offset past the end is the end, and a negative one is the beginning.
                        let playable = entry.source.frames as f64 / entry.source.rate;

                        entry.source.offset = command.offset.clamp(0.0, playable.max(0.0));
                        entry.source.duration = command.duration.max(0.0);
                        entry.source.position = entry.source.offset * entry.source.rate;
                    }

                    Some(_) => {}

                    None => self.refused += 1,
                }
            }

            CommandKind::StopSource => {
                match self.node_mut(node) {
                    // An oscillator's stop is the earlier of the two times it was given, which is
                    // what makes a stop scheduled twice the first of them rather than the last.
                    Some(entry) if entry.kind == Some(NodeKind::Oscillator) => {
                        entry.oscill.stop_time = entry.oscill.stop_time.min(command.time);
                    }

                    // A stop is a time, not an end: nothing is raised when it arrives.
                    Some(entry) => entry.source.stop_time = command.time,
                    None => self.refused += 1,
                }
            }

            CommandKind::SetLoop => match self.node_mut(node) {
                Some(entry) => entry.source.loop_on = command.detail != 0,
                None => self.refused += 1,
            },

            CommandKind::SetLoopPoints => match self.node_mut(node) {
                Some(entry) => {
                    entry.source.loop_start = command.loop_start;
                    entry.source.loop_end = command.loop_end;
                }

                None => self.refused += 1,
            },

            CommandKind::SetIntrinsic => {
                match self.param_mut_and_clamp(node, command.detail as usize, command.value) {
                    Some((timeline, value)) => {
                        // Compaction first: the events this supersedes are behind the render thread's
                        // clock, and dropping them is what keeps an assignment from filling the
                        // timeline.
                        timeline.compact_for_step_at(now);
                        timeline.set_intrinsic(value);
                        timeline.set_value_at_time(value, now);
                    }
                    None => self.refused += 1,
                }
            }

            CommandKind::SetValue => {
                match self.param_mut_and_clamp(node, command.detail as usize, command.value) {
                    Some((timeline, value)) => {
                        timeline.set_value_at_time(value, command.time);
                    }
                    None => self.refused += 1,
                }
            }

            CommandKind::LinearRamp => {
                match self.param_mut_and_clamp(node, command.detail as usize, command.value) {
                    Some((timeline, value)) => {
                        timeline.linear_ramp_to_value_at_time(value, command.time);
                    }
                    None => self.refused += 1,
                }
            }

            CommandKind::ExponentialRamp => {
                match self.param_mut_and_clamp(node, command.detail as usize, command.value) {
                    Some((timeline, value)) => {
                        if !timeline.exponential_ramp_to_value_at_time(value, command.time) {
                            self.refused += 1;
                        }
                    }
                    None => self.refused += 1,
                }
            }

            CommandKind::CancelScheduledValues => {
                match self
                    .node_mut(node)
                    .and_then(|entry| entry.param_mut(command.detail as usize))
                {
                    Some(timeline) => {
                        timeline.cancel_from(command.time);
                    }
                    None => self.refused += 1,
                }
            }

            CommandKind::CancelAndHold => {
                match self
                    .node_mut(node)
                    .and_then(|entry| entry.param_mut(command.detail as usize))
                {
                    Some(timeline) => {
                        timeline.cancel_and_hold_from(command.time);
                    }
                    None => self.refused += 1,
                }
            }

            CommandKind::SetTarget => {
                match self.param_mut_and_clamp(node, command.detail as usize, command.value) {
                    Some((timeline, value)) => {
                        timeline.set_target_at_time(value, command.time, command.time_constant);
                    }
                    None => self.refused += 1,
                }
            }

            CommandKind::SetValueCurve => {
                // The curve travels by address, so there is nothing to take here: the box is the
                // control half's and lives as long as the graph does. The event it schedules is what
                // the parameter evaluates from.
                let timeline = if node >= self.slots {
                    None
                } else {
                    self.nodes[node].param_mut(command.detail as usize)
                };

                match timeline {
                    // SAFETY: the address names a box the control half keeps for the graph's life,
                    // and it was published before this command was enqueued.
                    Some(timeline) => {
                        if !timeline.set_value_curve_at_time(command.curve, command.time) {
                            self.refused += 1;
                        }
                    }
                    None => self.refused += 1,
                }
            }

            CommandKind::SetFilterType => {
                let filter_type = FilterType::from_u32(command.detail);

                match (self.node_mut(node), filter_type) {
                    (Some(entry), Some(filter_type)) if entry.kind == Some(NodeKind::Biquad) => {
                        entry.set_filter_type(filter_type);
                    }
                    _ => self.refused += 1,
                }
            }
        }
    }

    /// One node's parameter, when the node and the parameter both exist, and the value the parameter
    /// would accept.
    fn param_mut_and_clamp(
        &mut self,
        node: usize,
        param: usize,
        value: f32,
    ) -> Option<(&mut Timeline, f32)> {
        if node >= self.slots {
            return None;
        }

        let entry = &mut self.nodes[node];
        let clamped = entry.clamp_param(param, value);

        Some((entry.param_mut(param)?, clamped))
    }

    /// Chooses a biquad's response. A node of another kind ignores it.
    pub fn set_filter_type(&mut self, index: usize, filter_type: FilterType) -> bool {
        match self.nodes.get_mut(index) {
            Some(node) if node.kind == Some(NodeKind::Biquad) => {
                node.set_filter_type(filter_type);
                true
            }
            _ => false,
        }
    }

    /// Connects `source`'s output to `destination`'s input.
    ///
    /// Repeated connections sum, as the specification has them: two edges between the same pair are
    /// twice the signal, which is what makes a fan-in of one source into itself-audible.
    pub fn connect(&mut self, source: usize, destination: usize) -> Result<(), &'static str> {
        if source >= self.slots || destination >= self.slots {
            return Err("node index out of range");
        }

        if source == destination {
            return Err("a node cannot feed itself");
        }

        if self.nodes[destination].incoming.len() == EDGE_CAPACITY {
            return Err("too many edges into one node");
        }

        self.nodes[destination].incoming.push(Edge {
            source,
            source_port: 0,
            target_port: 0,
        });
        self.order_dirty = true;

        Ok(())
    }

    /// Renders one quantum into the block.
    pub fn render_quantum(&mut self) {
        // What the application thread asked for arrives here, at a boundary, and nothing else about
        // the graph changes during the walk.
        self.apply_commands(DRAIN_LIMIT);

        if self.order_dirty {
            self.rebuild_order();
        }

        let sample_rate = self.sample_rate as f64;
        let start = self.frames_rendered as f64 / sample_rate;
        let step = 1.0 / sample_rate;

        for position in 0..self.order.len() {
            let index = self.order[position];

            // Port widths first, because everything after this needs them: what the mixer up-mixes
            // to, how many planes a processor writes, and what an edge downstream will see.
            let (inputs, outputs) = Self::resolve_widths(&self.nodes, index);
            self.nodes[index].resolve_ports(&inputs, &outputs);

            self.mix_inputs(index);
            self.clear_outputs(index);

            let sample_rate = sample_rate;
            let (start, step) = (start, step);
            let node = &mut self.nodes[index];

            let Some(kind) = node.kind else {
                // A slot nothing registered in. It is never in the order - an edge to it cannot be
                // applied before its registration - but a graph that walked one anyway must not
                // render whatever the slot held before.
                continue;
            };

            // Parameters are resolved here, per frame, which is what makes automation
            // sample-accurate without a node interpolating anything.
            for param in 0..node.param_count {
                let base = param * FRAMES_PER_QUANTUM;

                // A k-rate parameter takes one value for the whole quantum, which is what its
                // descriptor asked for: the value at the quantum's first frame, held. That is the
                // specification's meaning rather than the managed node's, which fills the first value
                // and leaves the rest of the plane holding whatever the previous quantum put there.
                if node.k_rate[param] {
                    let value = node.params[param].evaluate(start);

                    for frame in 0..FRAMES_PER_QUANTUM {
                        node.values[base + frame] = value;
                    }

                    continue;
                }

                for frame in 0..FRAMES_PER_QUANTUM {
                    let value = node.params[param].evaluate(start + (frame as f64) * step);
                    node.values[base + frame] = value;
                }
            }

            match kind {
                NodeKind::Constant => {
                    // A constant is a source, so it is silent until it is started and silent again
                    // once it is stopped: what the parameter says is what it *would* emit, not what
                    // it emits before anybody asks. The oscillator has always been gated this way;
                    // this arm was not, which is what a native context playing a constant with no
                    // start() call revealed.
                    let source = node.source;

                    if !source.started || source.finished {
                        continue;
                    }

                    let quantum_start = start;
                    let quantum_end = quantum_start + (FRAMES_PER_QUANTUM as f64 / sample_rate);

                    if quantum_end <= source.start_time {
                        continue;
                    }

                    let channels = node.outputs[0].channels();

                    for channel in 0..channels {
                        let base = channel * FRAMES_PER_QUANTUM;

                        for frame in 0..FRAMES_PER_QUANTUM {
                            let time = quantum_start + (frame as f64 / sample_rate);

                            if time >= source.stop_time {
                                break;
                            }

                            if time < source.start_time {
                                continue;
                            }

                            node.arena[base + frame] = node.values[frame];
                        }
                    }
                }

                NodeKind::Gain => {
                    let channels = node.outputs[0].channels();
                    let in_plane = node.inputs[0].plane as usize;
                    let out_plane = node.outputs[0].plane as usize;

                    for channel in 0..channels {
                        let from = (in_plane + channel) * FRAMES_PER_QUANTUM;
                        let to = (out_plane + channel) * FRAMES_PER_QUANTUM;

                        for frame in 0..FRAMES_PER_QUANTUM {
                            node.arena[to + frame] = node.arena[from + frame] * node.values[frame];
                        }
                    }
                }

                NodeKind::Destination => {
                    // The destination is a limiter, exactly as the managed one is: the block is what a
                    // device takes, and a device takes full scale. Without this a ported node that runs
                    // hot would sound different on the two sides for a reason that has nothing to do
                    // with the node.
                    let channels = node.inputs[0].channels().min(self.channels);
                    let in_plane = node.inputs[0].plane as usize;
                    let block_channels = self.channels;
                    let block = &mut self.block;

                    for channel in 0..channels {
                        let from = (in_plane + channel) * FRAMES_PER_QUANTUM;

                        for frame in 0..FRAMES_PER_QUANTUM {
                            block[(frame * block_channels) + channel] =
                                node.arena[from + frame].clamp(-1.0, 1.0);
                        }
                    }

                    // A block wider than the mix is silence, not the last quantum's leftovers.
                    for channel in channels..block_channels {
                        for frame in 0..FRAMES_PER_QUANTUM {
                            block[(frame * block_channels) + channel] = 0.0;
                        }
                    }
                }

                NodeKind::Biquad => {
                    // Once per quantum, from the values at its start - the managed node's documented
                    // departure from the letter of the specification, and the same departure here.
                    update_biquad(node, sample_rate);

                    let [b0, b1, b2, a1, a2] = node.coefficients;
                    let channels = node.outputs[0].channels();
                    let in_plane = node.inputs[0].plane as usize;
                    let out_plane = node.outputs[0].plane as usize;

                    for channel in 0..channels {
                        let from = (in_plane + channel) * FRAMES_PER_QUANTUM;
                        let to = (out_plane + channel) * FRAMES_PER_QUANTUM;
                        let state = channel * 4;

                        let (mut x1, mut x2, mut y1, mut y2) = (
                            node.history[state],
                            node.history[state + 1],
                            node.history[state + 2],
                            node.history[state + 3],
                        );

                        for frame in 0..FRAMES_PER_QUANTUM {
                            let x = node.arena[from + frame] as f64;
                            let y = (b0 * x) + (b1 * x1) + (b2 * x2) - (a1 * y1) - (a2 * y2);

                            node.arena[to + frame] = y as f32;

                            x2 = x1;
                            x1 = x;
                            y2 = y1;
                            y1 = y;
                        }

                        node.history[state] = x1;
                        node.history[state + 1] = x2;
                        node.history[state + 2] = y1;
                        node.history[state + 3] = y2;
                    }
                }

                NodeKind::Splitter => {
                    // One channel of the input to each mono output, and nothing to a port the input is
                    // too narrow for - which is what makes a splitter after a mono node have one live
                    // output and the rest silent.
                    let inputs = node.inputs[0].channels();

                    for port in 0..node.output_ports {
                        if port >= inputs {
                            continue;
                        }

                        let from = (node.inputs[0].plane as usize + port) * FRAMES_PER_QUANTUM;
                        let to = node.outputs[port].plane as usize * FRAMES_PER_QUANTUM;

                        node.arena.copy_within(from..from + FRAMES_PER_QUANTUM, to);
                    }
                }

                NodeKind::Merger => {
                    // One input per channel, in port order, and an input nobody connected is silence
                    // rather than being skipped.
                    let channels = node.outputs[0].channels();

                    for port in 0..node.input_ports.min(channels) {
                        let from = node.inputs[port].plane as usize * FRAMES_PER_QUANTUM;
                        let to = (node.outputs[0].plane as usize + port) * FRAMES_PER_QUANTUM;

                        node.arena.copy_within(from..from + FRAMES_PER_QUANTUM, to);
                    }
                }

                NodeKind::Panner => {
                    // Equal power, and the two laws are different laws: a mono input is split by cos
                    // and sin of a quarter turn, while a stereo input folds one channel into the
                    // other as it moves. Getting them the wrong way round is inaudible in the middle
                    // and wrong at every edge.
                    const QUARTER_TURN: f64 = std::f64::consts::FRAC_PI_2;

                    let channels = node.inputs[0].channels();
                    let in_plane = node.inputs[0].plane as usize;
                    let out_plane = node.outputs[0].plane as usize;
                    let left = out_plane * FRAMES_PER_QUANTUM;
                    let right = (out_plane + 1) * FRAMES_PER_QUANTUM;

                    for frame in 0..FRAMES_PER_QUANTUM {
                        let position = node.values[frame] as f64;

                        if channels == 1 {
                            let x = (position + 1.0) / 2.0;
                            let sample = node.arena[in_plane * FRAMES_PER_QUANTUM + frame] as f64;

                            node.arena[left + frame] = (sample * (x * QUARTER_TURN).cos()) as f32;
                            node.arena[right + frame] = (sample * (x * QUARTER_TURN).sin()) as f32;
                            continue;
                        }

                        let in_left =
                            node.arena[(in_plane * FRAMES_PER_QUANTUM) + frame] as f64;
                        let in_right =
                            node.arena[((in_plane + 1) * FRAMES_PER_QUANTUM) + frame] as f64;

                        if position <= 0.0 {
                            // At -1 the right channel is gone into the left one.
                            let x = position + 1.0;

                            node.arena[left + frame] =
                                (in_left + (in_right * (x * QUARTER_TURN).cos())) as f32;
                            node.arena[right + frame] =
                                (in_right * (x * QUARTER_TURN).sin()) as f32;
                            continue;
                        }

                        node.arena[left + frame] =
                            (in_left * (position * QUARTER_TURN).cos()) as f32;
                        node.arena[right + frame] =
                            (in_right + (in_left * (position * QUARTER_TURN).sin())) as f32;
                    }
                }

                NodeKind::Delay => {
                    // Written first, then read behind the write head - so a delay of zero is the
                    // sample just written and the node is a passthrough rather than a silent one.
                    // The head advances by a quantum whether or not a channel was written, which is
                    // the managed line's arithmetic and the reason a line keeps running while its
                    // input is silent.
                    let delay = node.delay;

                    if !delay.is_attached() {
                        continue;
                    }

                    let channels = node.outputs[0].channels();
                    let in_plane = node.inputs[0].plane as usize;
                    let out_plane = node.outputs[0].plane as usize;
                    let capacity = delay.capacity;
                    let max_frames = delay.max_frames as f32;
                    let rate = sample_rate as f32;

                    for channel in 0..channels {
                        let from = (in_plane + channel) * FRAMES_PER_QUANTUM;
                        let to = (out_plane + channel) * FRAMES_PER_QUANTUM;

                        // SAFETY: the line holds `capacity` samples for each of the widest a port can
                        // be. The control half allocated it before this registration was enqueued and
                        // owns it for as long as the graph lives, only the render thread writes it,
                        // and `channel` is below the port's width - so every index below is inside.
                        let ring = unsafe { delay.samples.add(channel * capacity) };
                        let mut write = delay.write;

                        for frame in 0..FRAMES_PER_QUANTUM {
                            // The managed line clamps the delay in frames rather than in seconds, so a
                            // delay time beyond the line's length is its length and not the parameter's
                            // ceiling twice through.
                            let frames = (node.values[frame] * rate).clamp(0.0, max_frames) as f64;

                            unsafe { *ring.add(write) = node.arena[from + frame] };

                            let mut read = write as f64 - frames;

                            while read < 0.0 {
                                read += capacity as f64;
                            }

                            let index = read as usize;
                            let fraction = read - index as f64;
                            let first = index % capacity;
                            let second = if first + 1 == capacity { 0 } else { first + 1 };

                            // SAFETY: both are below `capacity`, which is the stride the line holds.
                            let (a, b) = unsafe { (*ring.add(first), *ring.add(second)) };

                            // In `f64` and cast once, which is the managed line's own arithmetic: a
                            // `f32` interpolation differs in the last place and would be a parity
                            // failure nobody could explain.
                            node.arena[to + frame] =
                                (a as f64 + (((b as f64) - (a as f64)) * fraction)) as f32;

                            write = if write + 1 == capacity { 0 } else { write + 1 };
                        }
                    }

                    node.delay.write = (delay.write + FRAMES_PER_QUANTUM) % capacity;
                }

                NodeKind::Iir => {
                    // The difference equation, one history per channel with the newest sample first,
                    // which is the managed layout: a tap is read by how far back it reaches.
                    let iir = node.iir;

                    if !iir.is_attached() {
                        continue;
                    }

                    // SAFETY: the coefficients were copied by the control half before this
                    // registration was enqueued, are never written again, and are owned by that half
                    // for as long as the graph lives.
                    let coefficients = unsafe { &*iir.coefficients };
                    let channels = node.outputs[0].channels();
                    let in_plane = node.inputs[0].plane as usize;
                    let out_plane = node.outputs[0].plane as usize;
                    let span = iir.feeds.max(iir.feedback);
                    let mut runaway = false;

                    for channel in 0..channels {
                        let from = (in_plane + channel) * FRAMES_PER_QUANTUM;
                        let to = (out_plane + channel) * FRAMES_PER_QUANTUM;
                        let history = channel * MAX_IIR_TAPS;

                        for frame in 0..FRAMES_PER_QUANTUM {
                            let x = node.arena[from + frame] as f64;
                            let mut y = 0.0;

                            for i in 0..iir.feeds {
                                y += coefficients.numerator[i]
                                    * if i == 0 {
                                        x
                                    } else {
                                        node.iir_x[history + i - 1]
                                    };
                            }

                            for i in 1..iir.feedback {
                                y -= coefficients.denominator[i] * node.iir_y[history + i - 1];
                            }

                            if !y.is_finite() {
                                // A runaway filter multiplies itself into a NaN and takes everything
                                // downstream with it, so it stops being a filter: the rest of the
                                // block is silence, both histories are cleared, and the node says so
                                // once.
                                for rest in frame..FRAMES_PER_QUANTUM {
                                    node.arena[to + rest] = 0.0;
                                }

                                for sample in node.iir_x.iter_mut() {
                                    *sample = 0.0;
                                }

                                for sample in node.iir_y.iter_mut() {
                                    *sample = 0.0;
                                }

                                runaway = true;
                                break;
                            }

                            node.arena[to + frame] = y as f32;

                            push_history(&mut node.iir_x, history, x, span);
                            push_history(&mut node.iir_y, history, y, span);
                        }

                        if runaway {
                            break;
                        }
                    }

                    if runaway && !node.iir_faulted {
                        node.iir_faulted = true;
                        self.iir_faults += 1;
                    }
                }

                NodeKind::WaveShaper => {
                    // The curve runs from -1 at its first entry to +1 at its last, linearly between
                    // them, and an input outside that range uses the nearest end rather than wrapping:
                    // that is what makes a curve predictable rather than periodic.
                    let channels = node.outputs[0].channels();
                    let in_plane = node.inputs[0].plane as usize;
                    let out_plane = node.outputs[0].plane as usize;

                    for channel in 0..channels {
                        let from = (in_plane + channel) * FRAMES_PER_QUANTUM;
                        let to = (out_plane + channel) * FRAMES_PER_QUANTUM;

                        // No curve is a node that has not been given one yet, and it passes its input
                        // through rather than silencing it - the managed node copies in this case.
                        let Some(curve) = node.curve.as_deref() else {
                            node.arena
                                .copy_within(from..from + FRAMES_PER_QUANTUM, to);
                            continue;
                        };

                        let last = curve.len() - 1;

                        for frame in 0..FRAMES_PER_QUANTUM {
                            // The sum before the position is `f32` and the scale after it is `f64`,
                            // which is exactly what the managed expression's types say. Doing the sum
                            // in `f64` moves the last place of some samples.
                            let position = ((node.arena[from + frame].clamp(-1.0, 1.0) + 1.0) as f64)
                                * 0.5
                                * last as f64;
                            let index = position as usize;

                            // At or past the last entry there is nothing to interpolate towards.
                            if index >= last {
                                node.arena[to + frame] = curve[last];
                                continue;
                            }

                            let fraction = position - index as f64;
                            let first = curve[index];

                            // The difference between two entries is a subtraction of two `f32`s and
                            // stays one until it meets the fraction: the managed expression says so,
                            // and widening it here is a different last place as well.
                            let difference = curve[index + 1] - first;

                            node.arena[to + frame] =
                                (first as f64 + ((difference as f64) * fraction)) as f32;
                        }
                    }
                }

                NodeKind::Compressor => {
                    // The one node whose arithmetic is ours rather than the specification's: a peak
                    // detector across the channels, a gain computer with a soft knee, and the two time
                    // constants applied to the gain rather than to the level.
                    //
                    // Its parameters are k-rate, so the curve and the coefficients are read once, from
                    // the values at the start of the quantum.
                    let channels = node.outputs[0].channels();
                    let in_plane = node.inputs[0].plane as usize;
                    let out_plane = node.outputs[0].plane as usize;

                    let limit = node.values[0] as f64;
                    let knee_width = node.values[FRAMES_PER_QUANTUM] as f64;
                    let ratio = node.values[2 * FRAMES_PER_QUANTUM];
                    let attack = node.values[3 * FRAMES_PER_QUANTUM] as f64;
                    let release = node.values[4 * FRAMES_PER_QUANTUM] as f64;

                    // The slope is `f32` and only then widened, which is what the managed expression
                    // says: `Math.Max(1, ratio)` binds to the `float` overload, so the reciprocal and
                    // the subtraction that follow are both single precision. Doing them in `f64` moves
                    // the last place of every gain the compressor computes.
                    let slope = (1.0f32 - (1.0f32 / ratio.max(1.0))) as f64;
                    let attack_coefficient = one_pole(attack, sample_rate);
                    let release_coefficient = one_pole(release, sample_rate);
                    let half_knee = knee_width / 2.0;

                    let mut gain = node.compressor_gain;

                    for frame in 0..FRAMES_PER_QUANTUM {
                        // One detector across every channel, so the stereo image does not shift under
                        // compression: the loudest channel decides the gain for all of them.
                        let mut peak = 0.0f64;

                        for channel in 0..channels {
                            let magnitude = (node.arena[(in_plane + channel) * FRAMES_PER_QUANTUM
                                + frame] as f64)
                                .abs();

                            if magnitude > peak {
                                peak = magnitude;
                            }
                        }

                        let level = if peak > 0.0 { 20.0 * peak.log10() } else { -1000.0 };
                        let over = level - limit;

                        let target = if over <= -half_knee || knee_width <= 0.0 && over <= 0.0 {
                            0.0
                        } else if knee_width > 0.0 && over < half_knee {
                            // The knee: from nothing at its lower edge to full compression at its
                            // upper one, quadratically, so a signal drifting over the threshold does
                            // not switch between compressed and not.
                            let inset = over + half_knee;

                            -slope * inset * inset / (2.0 * knee_width)
                        } else {
                            -slope * over
                        };

                        // Attack while the gain falls, release while it rises: it is the gain that is
                        // smoothed, not the level.
                        let coefficient = if target < gain {
                            attack_coefficient
                        } else {
                            release_coefficient
                        };

                        gain += (target - gain) * coefficient;

                        let factor = 10f64.powf(gain / 20.0);

                        for channel in 0..channels {
                            let from = (in_plane + channel) * FRAMES_PER_QUANTUM;
                            let to = (out_plane + channel) * FRAMES_PER_QUANTUM;

                            node.arena[to + frame] = (node.arena[from + frame] as f64 * factor) as f32;
                        }
                    }

                    node.compressor_gain = gain;
                    node.reduction = gain.min(0.0) as f32;
                }

                NodeKind::BufferSource => {
                    // A source is the node that has no input and a clock: it reads its buffer at a
                    // position that advances by the rate, wraps inside the loop region when it loops,
                    // and stops when the buffer runs out or the requested duration expires.
                    let source = node.source;

                    if !source.is_attached() || source.finished || !source.started {
                        continue;
                    }

                    let channels = node.outputs[0].channels();
                    let out_plane = node.outputs[0].plane as usize;
                    let context_rate = sample_rate;
                    let quantum_start = start;
                    let quantum_end = quantum_start + (FRAMES_PER_QUANTUM as f64 / context_rate);

                    if quantum_end <= source.start_time {
                        continue;
                    }

                    // One rate for the whole quantum, which is what k-rate means - and from the
                    // *intrinsic*, not from the scheduled value: the managed node reads
                    // `ConstantValue`, so automation on either parameter is ignored there too.
                    let rate = (node.params[0].intrinsic().max(0.0) as f64)
                        * 2f64.powf(node.params[1].intrinsic() as f64 / 1200.0)
                        * (source.rate / context_rate);

                    let mut first = 0;

                    if quantum_start < source.start_time {
                        first = ((source.start_time - quantum_start) * context_rate).ceil() as i64;
                        first = first.clamp(0, FRAMES_PER_QUANTUM as i64);
                    }

                    let mut position = source.position;
                    let mut ended_naturally = false;
                    let mut stopped = false;

                    for frame in (first as usize)..FRAMES_PER_QUANTUM {
                        let time = quantum_start + (frame as f64 / context_rate);

                        if time >= source.stop_time {
                            stopped = true;
                            break;
                        }

                        if source.duration > 0.0 && time - source.start_time >= source.duration {
                            ended_naturally = true;
                            break;
                        }

                        let read = if source.loop_on {
                            wrap_loop(&source, position)
                        } else {
                            if position >= source.frames as f64 {
                                ended_naturally = true;
                                break;
                            }

                            position
                        };

                        // SAFETY: the buffer is the control half's, allocated before this registration
                        // and never written again, and it holds `channels * frames` samples.
                        let buffer = unsafe { &*source.buffer };

                        for channel in 0..channels {
                            let source_channel = channel.min(source.channels - 1);

                            node.arena[(out_plane + channel) * FRAMES_PER_QUANTUM + frame] =
                                read_sample(buffer, source_channel, read);
                        }

                        position += rate;
                    }

                    node.source.position = position;

                    if ended_naturally || stopped {
                        node.source.finished = true;

                        if ended_naturally {
                            // Marked rather than raised: a handler is application code and the walk
                            // is the one place it must not run. The note is left on the node, and the
                            // graph counts them, for a caller at the next boundary to take.
                            node.ended = true;
                            self.ended += 1;
                        }
                    }
                }

                NodeKind::StreamSource => {
                    // A stream is a ring its caller fills from a decoder, read one output frame at a
                    // time with the buffer source's own interpolation - the two sources differ in where
                    // their samples come from, not in what they do with them.
                    //
                    // The render thread never decodes, waits or allocates: when there are fewer frames
                    // than the quantum needs it plays what there is, leaves the rest silent and counts
                    // the shortfall, because a 40-frame gap is 0.9 ms where a render thread that waited
                    // for a decode is a dropout in everything else on the device too.
                    let stream = node.stream;
                    let Some(data) = stream.data() else {
                        continue;
                    };

                    if data.finished() || !data.started() {
                        continue;
                    }

                    let channels = node.outputs[0].channels();
                    let out_plane = node.outputs[0].plane as usize;
                    let context_rate = sample_rate;
                    let quantum_start = start;
                    let start_time = data.start_time();

                    if quantum_start + (FRAMES_PER_QUANTUM as f64 / context_rate) <= start_time {
                        continue;
                    }

                    // A paused voice is silence that advances nothing: the caller fills the ring and
                    // waits for room, which is how a resume picks up exactly where it stopped.
                    if data.parked() {
                        continue;
                    }

                    if data.faulted() {
                        data.set_finished(true);
                        node.ended = true;
                        self.ended += 1;
                        continue;
                    }

                    // Adopt a seek the caller has finished, once, before reading anything.
                    if let Some(target) = data.take_seek() {
                        node.stream.position = target as f64;
                        data.set_played(target);
                    }

                    // Still refilling after a seek: the gap a seek is, played as silence.
                    if data.seek_requested() {
                        continue;
                    }

                    let mut first = 0;

                    if quantum_start < start_time {
                        first = ((start_time - quantum_start) * context_rate).ceil() as i64;
                        first = first.clamp(0, FRAMES_PER_QUANTUM as i64);
                    }

                    let ring = data.ring();
                    let write = ring.written_frames();
                    let read = ring.read_frames();
                    let input_ended = data.input_ended();
                    let stop_time = data.stop_time();
                    let source_channels = ring.channels();
                    let rate_per_frame = (data.source_rate() as f64) / context_rate;

                    let mut position = node.stream.position;
                    let mut starved = false;
                    let mut ended_naturally = false;
                    let mut stopped = false;

                    for frame in (first as usize)..FRAMES_PER_QUANTUM {
                        let time = quantum_start + (frame as f64 / context_rate);

                        if time >= stop_time {
                            stopped = true;
                            break;
                        }

                        let index = position as i64;

                        if index < read {
                            // The ring was renumbered under this quantum, which only a seek can do.
                            starved = true;
                            break;
                        }

                        if index >= write {
                            if input_ended {
                                ended_naturally = true;
                            } else {
                                starved = true;
                            }

                            break;
                        }

                        let fraction = position - (index as f64);

                        for channel in 0..channels {
                            let source_channel = channel.min(source_channels - 1);

                            // SAFETY: `index` is below the write count, which is what publishes those
                            // samples, and `index + 1` is checked before it is read.
                            let sample = unsafe { ring.sample(index, source_channel) };
                            let next = if index + 1 < write {
                                unsafe { ring.sample(index + 1, source_channel) }
                            } else {
                                sample
                            };

                            // The difference is a subtraction of two `f32`s and stays one until it
                            // meets the fraction, which is what the managed expression's types say.
                            let difference = next - sample;

                            node.arena[(out_plane + channel) * FRAMES_PER_QUANTUM + frame] =
                                (sample as f64 + ((difference as f64) * fraction)) as f32;
                        }

                        position += rate_per_frame;
                    }

                    node.stream.position = position;
                    ring.advance_to(position as i64);
                    data.set_played(position as i64);
                    data.set_buffering(starved);

                    if starved {
                        data.note_underrun();
                    }

                    if ended_naturally || stopped {
                        data.set_finished(true);

                        if ended_naturally {
                            // Marked rather than raised: a handler is application code and the walk is
                            // the one place it must not run. The note is left on the node, and the graph
                            // counts them, for a caller at the next boundary to take.
                            node.ended = true;
                            self.ended += 1;
                        }
                    }
                }

                NodeKind::Oscillator => {
                    // A tone is a phase accumulator: it reads its table at the phase it has reached,
                    // advances by the frequency the specification's own arithmetic says, and holds its
                    // phase but its mouth when the frequency is zero or negative - because a frequency
                    // with no table is silence, and a tone that stopped sounding has not restarted its
                    // cycle.
                    let oscill = node.oscill;

                    if !oscill.is_attached() || oscill.finished || !oscill.started {
                        continue;
                    }

                    let out_plane = node.outputs[0].plane as usize;
                    let quantum_start = start;
                    let quantum_end = quantum_start + (FRAMES_PER_QUANTUM as f64 / sample_rate);

                    if quantum_end <= oscill.start_time {
                        continue;
                    }

                    // SAFETY: the bank is the control half's, built before the command that named it
                    // was enqueued and never written again - a table is immutable once built, which is
                    // what lets a waveform change hand over a different bank instead of editing one.
                    let bank = unsafe { &*oscill.bank };

                    let mut phase = oscill.phase;
                    let mut stopped = false;

                    for frame in 0..FRAMES_PER_QUANTUM {
                        let time = quantum_start + (frame as f64 / sample_rate);

                        if time >= oscill.stop_time {
                            stopped = true;
                            break;
                        }

                        if time < oscill.start_time {
                            continue;
                        }

                        // Both parameters are a-rate, and they are read from the values the walk
                        // resolved for this frame - which is a constant when nothing is scheduled on
                        // them and a glissando when something is.
                        let frequency = node.values[frame] as f64;
                        let cents = node.values[FRAMES_PER_QUANTUM + frame] as f64;
                        let value = if cents == 0.0 {
                            frequency
                        } else {
                            frequency * 2f64.powf(cents / 1200.0)
                        };

                        if !(value > 0.0) {
                            // Silence, and the phase holds: skipping the advance is what keeps a
                            // muted tone in tune when it comes back.
                            continue;
                        }

                        let sample = match bank.band_for(value) {
                            Some(band) => bank.read(band, phase),
                            // A frequency whose own fundamental would alias is not one a table can
                            // rescue, so it reads as silence - and still advances.
                            None => 0.0,
                        };

                        node.arena[(out_plane * FRAMES_PER_QUANTUM) + frame] = sample;

                        phase += value / sample_rate;

                        if phase >= 1.0 {
                            phase -= phase.floor();
                        }
                    }

                    node.oscill.phase = phase;

                    if stopped {
                        // Unlike a buffer source, an oscillator says it has ended when it is told to
                        // stop: it has no end of its own to run into.
                        node.oscill.finished = true;
                        node.ended = true;
                        self.ended += 1;
                    }
                }

                NodeKind::Analyser => {
                    // A meter that coloured the sound would be a bug in the meter, so the output is the
                    // input sample for sample. What the node does is keep a mono copy of the most recent
                    // frames for whoever asks - summed and divided here, because a meter shows one
                    // waveform and not one per speaker.
                    let channels = node.inputs[0].channels();
                    let in_plane = node.inputs[0].plane as usize;
                    let out_plane = node.outputs[0].plane as usize;
                    let analyser = node.analyser;

                    let data = if analyser.is_null() {
                        None
                    } else {
                        // SAFETY: the analyser is the control half's and lives as long as the graph;
                        // the walk writes the ring through it and the write index is atomic.
                        Some(unsafe { &*analyser })
                    };

                    let Some(data) = data else {
                        // A registration without a ring is refused and counted, so this is only the
                        // state of a slot that was never registered as an analyser.
                        continue;
                    };

                    let ring = data.ring();
                    let mut write = data.write();

                    for frame in 0..FRAMES_PER_QUANTUM {
                        let mut sum = 0.0f32;

                        for channel in 0..channels {
                            sum += node.arena[((in_plane + channel) * FRAMES_PER_QUANTUM) + frame];
                        }

                        // SAFETY: the ring is this walk's to write; a reader may be looking at another
                        // index while it does, which is what the specification permits a read to do.
                        unsafe { *ring.add(write) = sum / channels as f32 };

                        write = if write + 1 == ANALYSER_CAPACITY {
                            0
                        } else {
                            write + 1
                        };

                        for channel in 0..channels {
                            node.arena[((out_plane + channel) * FRAMES_PER_QUANTUM) + frame] =
                                node.arena[((in_plane + channel) * FRAMES_PER_QUANTUM) + frame];
                        }
                    }

                    // Published once, at the end: a reader sees a whole quantum or none of it, never
                    // half of one. The managed node advances the index per frame, so a reader there
                    // could see a quantum half-written; this is the same window narrowed.
                    data.set_write(write);
                }

                NodeKind::Worklet => {
                    // The one place the walk calls somebody else's code. Everything the callback is
                    // given is the node's own memory - the arena it writes is the arena downstream
                    // reads, and the parameter planes are the ones resolved a few lines ago - so a
                    // worklet that copies its input to its output costs one call and nothing else.
                    let Some(process) = node.worklet.process else {
                        // A registration with nothing to call is refused and counted, so this is only
                        // the state of a slot that was never registered as a worklet.
                        continue;
                    };

                    let mut input_channels = [0u32; MAX_PORTS];
                    let mut output_channels = [0u32; MAX_PORTS];
                    let mut param_values = [std::ptr::null(); MAX_PARAMS_PER_NODE];

                    // The plane pointers, port-major and channel-minor, which is the layout a managed
                    // `AudioQuantum` indexes. The planes themselves are the node's arena; only the
                    // pointers are gathered here, because the arena's planes of one port are a stride
                    // apart rather than contiguous with the port that follows.
                    let mut input_planes = [std::ptr::null(); MAX_PORT_PLANES];
                    let mut output_planes = [std::ptr::null_mut(); MAX_PORT_PLANES];

                    for port in 0..node.input_ports {
                        input_channels[port] = node.inputs[port].channels() as u32;

                        for channel in 0..MAX_CHANNELS_PER_PORT {
                            let plane = (node.inputs[port].plane as usize) + channel;

                            input_planes[(port * MAX_CHANNELS_PER_PORT) + channel] =
                                unsafe { node.arena.as_ptr().add(plane * FRAMES_PER_QUANTUM) };
                        }
                    }

                    for port in 0..node.output_ports {
                        output_channels[port] = node.outputs[port].channels() as u32;

                        for channel in 0..MAX_CHANNELS_PER_PORT {
                            let plane = (node.outputs[port].plane as usize) + channel;

                            output_planes[(port * MAX_CHANNELS_PER_PORT) + channel] =
                                unsafe { node.arena.as_ptr().add(plane * FRAMES_PER_QUANTUM) }
                                    as *mut f32;
                        }
                    }

                    for param in 0..node.param_count {
                        param_values[param] =
                            unsafe { node.values.as_ptr().add(param * FRAMES_PER_QUANTUM) };
                    }

                    let call = KolvirGraphWorkletCallV1 {
                        size: std::mem::size_of::<KolvirGraphWorkletCallV1>() as u32,
                        frames: FRAMES_PER_QUANTUM as u32,
                        sample_rate: self.sample_rate,
                        input_count: node.input_ports as u32,
                        output_count: node.output_ports as u32,
                        inputs: input_planes.as_ptr(),
                        outputs: output_planes.as_mut_ptr(),
                        input_channels: input_channels.as_ptr(),
                        output_channels: output_channels.as_ptr(),
                        param_count: node.param_count as u32,
                        param_values: param_values.as_ptr(),
                        user_state: node.worklet.state,
                    };

                    // SAFETY: the callback is the caller's own, and it was registered with this state
                    // and this node. The pointers in `call` name the node's arena and its parameter
                    // planes, and four arrays on this frame, all of which outlive the call. The
                    // registration refused a shape whose ports would not fit in the arena, so every
                    // plane pointer gathered above is inside `arena`.
                    unsafe { process(&call) };
                }

                NodeKind::Convolver => {
                    // Uniform partitioned convolution, partitioned at the quantum. The incoming block
                    // is transformed once, multiplied into each response partition, and each product
                    // is inverted and *added* into the tail line at that partition's own offset - so a
                    // partition contributes where its length says rather than where the transform was
                    // framed. The line is then shifted one block, which is what makes the next
                    // quantum's output already hold the response's tail.
                    let data = node.convolver.as_ref();
                    let channels = node.inputs[0].channels().min(MAX_CONVOLVER_CHANNELS);
                    let in_plane = node.inputs[0].plane as usize;
                    let out_plane = node.outputs[0].plane as usize;

                    let Some(data) = data else {
                        // No response is a passthrough, not silence: it is what the managed node does
                        // until its `Buffer` is given, so a convolver in a graph with no impulse yet is
                        // a dry signal rather than a dead one.
                        for channel in 0..channels {
                            let from = (in_plane + channel) * FRAMES_PER_QUANTUM;
                            let to = (out_plane + channel) * FRAMES_PER_QUANTUM;

                            for frame in 0..FRAMES_PER_QUANTUM {
                                node.arena[to + frame] = node.arena[from + frame];
                            }
                        }

                        continue;
                    };

                    let partitions = data.partitions;
                    let transform = &data.transform;
                    let line = (partitions * FRAMES_PER_QUANTUM) + FRAMES_PER_QUANTUM;
                    let scratch = &mut node.convolver_scratch;
                    let (frame_real, rest) = scratch.split_at_mut(CONVOLVER_SIZE);
                    let (frame_imaginary, rest) = rest.split_at_mut(CONVOLVER_SIZE);
                    let (sum_real, sum_imaginary) = rest.split_at_mut(CONVOLVER_SIZE);

                    for channel in 0..channels {
                        let from = (in_plane + channel) * FRAMES_PER_QUANTUM;
                        let to = (out_plane + channel) * FRAMES_PER_QUANTUM;

                        // The block, zero-padded to the transform's size: only the first half is this
                        // quantum's sound, and the second is what the transform needs to be a
                        // transform of a whole block rather than of a truncated one.
                        frame_real.fill(0.0);
                        frame_imaginary.fill(0.0);

                        for frame in 0..FRAMES_PER_QUANTUM {
                            frame_real[frame] = node.arena[from + frame];
                        }

                        // A span of exactly the transform's size, so neither of these can refuse; the
                        // two returns are here because the transform answers rather than panics.
                        if !transform.forward(frame_real, frame_imaginary) {
                            continue;
                        }

                        // A mono response convolves every input channel with the same shape, which is
                        // the managed node's own reading of a one-channel impulse.
                        let response = channel.min(data.channels - 1);
                        let start = response * partitions * CONVOLVER_SIZE;

                        // SAFETY: the tail lines are the render thread's alone - the control half never
                        // reads them - and the pointer was taken from a response the graph owns for as
                        // long as it lives. `channel` is below the number of lines because a convolver
                        // is at most stereo.
                        let tail = unsafe {
                            std::slice::from_raw_parts_mut(data.tail().add(channel * line), line)
                        };

                        for partition in 0..partitions {
                            let response_start = start + (partition * CONVOLVER_SIZE);

                            // Every index is assigned below, so the managed clear before this loop is
                            // dead work and is not reproduced.
                            for index in 0..CONVOLVER_SIZE {
                                let xr = frame_real[index];
                                let xi = frame_imaginary[index];
                                let hr = data.response_real[response_start + index];
                                let hi = data.response_imaginary[response_start + index];

                                sum_real[index] = (xr * hr) - (xi * hi);
                                sum_imaginary[index] = (xr * hi) + (xi * hr);
                            }

                            if !transform.inverse(sum_real, sum_imaginary) {
                                continue;
                            }

                            let offset = partition * FRAMES_PER_QUANTUM;

                            for frame in 0..FRAMES_PER_QUANTUM {
                                tail[offset + frame] += sum_real[frame];
                                tail[offset + FRAMES_PER_QUANTUM + frame] +=
                                    sum_real[FRAMES_PER_QUANTUM + frame];
                            }
                        }

                        for frame in 0..FRAMES_PER_QUANTUM {
                            node.arena[to + frame] = tail[frame];
                        }

                        // The line moves on by one block: what was two blocks away is one block nearer,
                        // and the room at the end is empty again.
                        tail.copy_within(FRAMES_PER_QUANTUM.., 0);
                        let length = tail.len();

                        tail[length - FRAMES_PER_QUANTUM..].fill(0.0);
                    }
                }
            }
        }

        self.frames_rendered += FRAMES_PER_QUANTUM as u64;
    }

    /// How wide every port of one node is this quantum.
    ///
    /// Read from the node's own rules and, for a port that takes what arrives, from the widths its
    /// sources reported - which are this quantum's, because the walk resolves in order and a source
    /// always comes earlier.
    fn resolve_widths(nodes: &[Node], index: usize) -> ([u8; MAX_PORTS], [u8; MAX_PORTS]) {
        let node = &nodes[index];
        let (mode, channel_count) = node.width_policy();
        let channel_count = channel_count.clamp(1, MAX_CHANNELS_PER_PORT);
        let mut inputs = [1u8; MAX_PORTS];
        let mut outputs = [1u8; MAX_PORTS];

        for port in 0..node.input_ports {
            let fixed = node.fixed_width(port, false);

            inputs[port] = if fixed > 0 {
                fixed.clamp(1, MAX_CHANNELS_PER_PORT) as u8
            } else if mode == ChannelCountMode::Explicit {
                channel_count as u8
            } else {
                let mut width = 0usize;

                for edge in node.incoming.iter().filter(|edge| edge.target_port as usize == port) {
                    width = width.max(nodes[edge.source].outputs[edge.source_port as usize].channels());
                }

                if width == 0 {
                    // Nothing connected is one channel of silence, not zero: a node never branches on
                    // "there is no input".
                    1
                } else if mode == ChannelCountMode::ClampedMax {
                    width.min(channel_count) as u8
                } else {
                    width.min(MAX_CHANNELS_PER_PORT) as u8
                }
            };
        }

        for port in 0..node.output_ports {
            let fixed = node.fixed_width(port, true);

            outputs[port] = if fixed > 0 {
                fixed.clamp(1, MAX_CHANNELS_PER_PORT) as u8
            } else if node.input_ports == 0 {
                // A source has no input to take its width from, so it produces mono until something
                // asks for more, which the connection's up-mix then does.
                1
            } else {
                inputs[0]
            };
        }

        (inputs, outputs)
    }

    /// Sums every edge into one node's input ports, through the channel mixer.
    fn mix_inputs(&mut self, index: usize) {
        for port in 0..self.nodes[index].input_ports {
            let channels = self.nodes[index].input_channels(port);

            mixer::clear(self.nodes[index].input_port_arena(port), channels);
        }

        for position in 0..self.nodes[index].incoming.len() {
            let edge = self.nodes[index].incoming[position];
            let source = edge.source;
            let source_port = edge.source_port as usize;
            let target_port = edge.target_port as usize;

            let source_channels = self.nodes[source].output_channels(source_port);
            let target_channels = self.nodes[index].input_channels(target_port);

            if source_channels == 0 || target_channels == 0 {
                continue;
            }

            let interpretation = self.nodes[index].interpretation;
            let count = source_channels * FRAMES_PER_QUANTUM;

            // Through a scratch plane, because the source and the destination are both nodes and one
            // of them is borrowed mutably: this is one copy of at most sixteen planes, against an
            // edge that would otherwise need the nodes' arenas split by index.
            self.scratch[..count]
                .copy_from_slice(&self.nodes[source].output_port_arena(source_port)[..count]);

            mixer::add(
                &self.scratch[..count],
                source_channels,
                self.nodes[index].input_port_arena(target_port),
                target_channels,
                interpretation,
            );
        }
    }

    /// Zeroes a node's output ports, which a processor then writes over.
    fn clear_outputs(&mut self, index: usize) {
        for port in 0..self.nodes[index].output_ports {
            let channels = self.nodes[index].output_channels(port);

            if channels > 0 {
                mixer::clear(self.nodes[index].output_port_arena_mut(port), channels);
            }
        }
    }

    /// Renders `frames` frames into `out`, interleaved.
    pub fn render(&mut self, out: &mut [f32], frames: usize) -> Result<(), &'static str> {
        if frames % FRAMES_PER_QUANTUM != 0 {
            return Err("frames must be a whole number of 128-frame quanta");
        }

        if out.len() < frames * self.channels {
            return Err("the output buffer is too small");
        }

        let mut written = 0;

        while written < frames {
            self.render_quantum();

            let count = FRAMES_PER_QUANTUM * self.channels;
            out[written * self.channels..(written * self.channels) + count]
                .copy_from_slice(&self.block);
            written += FRAMES_PER_QUANTUM;
        }

        Ok(())
    }

    /// Whether connecting one node to another would close a cycle that nothing in it can render.
    ///
    /// A cycle is legal only through a `DelayNode`, which supplies a quantum of latency: the walk
    /// emits whichever node of the loop it reaches first, so that node reads the other's output from
    /// the quantum before. Without a delay there is no such reading - the loop would be a node feeding
    /// itself out of nowhere - which is why the managed graph refuses the edge rather than rendering
    /// something arbitrary.
    ///
    /// The managed check runs on the connection's own thread, because it keeps a copy of the topology.
    /// This one runs where the topology lives, at the boundary that applies the edge, and counts the
    /// refusal: the app-facing layer keeps its own edges and can still throw before it gets here.
    fn closes_an_unrenderable_cycle(&mut self, source: usize, destination: usize) -> bool {
        for mark in self.cycle_marks.iter_mut() {
            *mark = false;
        }

        self.cycle_stack.clear();
        self.cycle_stack.push((destination, false));

        while let Some((node, breaker_seen)) = self.cycle_stack.pop() {
            let breaks = breaker_seen || self.nodes[node].kind == Some(NodeKind::Delay);

            if node == source {
                return !breaks;
            }

            if self.cycle_marks[node] {
                continue;
            }

            self.cycle_marks[node] = true;

            // Every node this one feeds, which is a scan of the incoming lists: a connect is rare and
            // a graph is small, and an adjacency index would be a second topology to keep in step.
            for other in 0..self.slots {
                for edge in self.nodes[other].incoming.iter() {
                    if edge.source == node {
                        self.cycle_stack.push((other, breaks));
                    }
                }
            }
        }

        false
    }

    /// Recomputes the walk: each node after everything that feeds it, starting from the destination.
    fn rebuild_order(&mut self) {
        self.order.clear();

        for visited in self.visited.iter_mut() {
            *visited = false;
        }

        self.stack.clear();
        self.stack.push((DESTINATION, 0));
        self.visited[DESTINATION] = true;

        while let Some(&(node, position)) = self.stack.last() {
            if position < self.nodes[node].incoming.len() {
                // Consume one edge of this node and descend into the source it names.
                if let Some(top) = self.stack.last_mut() {
                    top.1 += 1;
                }

                let source = self.nodes[node].incoming[position].source;

                if !self.visited[source] {
                    self.visited[source] = true;
                    self.stack.push((source, 0));
                }
            } else {
                // Post-order: a node is emitted after everything feeding it, so a node that never
                // reaches the destination is never emitted - and so never rendered.
                self.order.push(node);
                self.stack.pop();
            }
        }

        self.order_dirty = false;
    }
}

/// Recomputes a biquad's coefficients from its parameters' values at the start of the quantum.
///
/// Transcribed from `BiquadFilterNode.BiquadProcessor.Update`: the Audio EQ Cookbook's formulas, with
/// `Q` in decibels for the low-pass and high-pass and linear for the rest, and a peaking filter
/// normalising by `alpha / A` rather than by `alpha`. Every intermediate is `f64` and every expression
/// keeps the C#'s operation order, because a filter's feedback amplifies a last-bit difference instead
/// of hiding it - which is the opposite of the gain node, where the order could not have mattered.
fn update_biquad(node: &mut Node, sample_rate: f64) {
    let frequency = node.values[0] as f64;
    let detune = node.values[FRAMES_PER_QUANTUM] as f64;
    let q = node.values[2 * FRAMES_PER_QUANTUM] as f64;
    let gain = node.values[3 * FRAMES_PER_QUANTUM] as f64;

    let f0 = (frequency * 2f64.powf(detune / 1200.0)).clamp(0.0, sample_rate / 2.0);
    let w0 = 2.0 * std::f64::consts::PI * f0 / sample_rate;
    let cosw = w0.cos();
    let sinw = w0.sin();

    let (b0, b1, b2, a0, a1, a2) = match node.filter_type {
        FilterType::Lowpass => {
            let alpha = sinw / (2.0 * 10f64.powf(q / 20.0));
            let a0 = 1.0 + alpha;
            (
                (1.0 - cosw) / 2.0,
                1.0 - cosw,
                (1.0 - cosw) / 2.0,
                a0,
                -2.0 * cosw / a0,
                (1.0 - alpha) / a0,
            )
        }

        FilterType::Highpass => {
            let alpha = sinw / (2.0 * 10f64.powf(q / 20.0));
            let a0 = 1.0 + alpha;
            (
                (1.0 + cosw) / 2.0,
                -(1.0 + cosw),
                (1.0 + cosw) / 2.0,
                a0,
                -2.0 * cosw / a0,
                (1.0 - alpha) / a0,
            )
        }

        FilterType::Bandpass => {
            let alpha = sinw / (2.0 * q.max(1e-6));
            let a0 = 1.0 + alpha;
            (
                alpha,
                0.0,
                -alpha,
                a0,
                -2.0 * cosw / a0,
                (1.0 - alpha) / a0,
            )
        }

        FilterType::Notch => {
            let alpha = sinw / (2.0 * q.max(1e-6));
            let a0 = 1.0 + alpha;
            (
                1.0,
                -2.0 * cosw,
                1.0,
                a0,
                -2.0 * cosw / a0,
                (1.0 - alpha) / a0,
            )
        }

        FilterType::Allpass => {
            let alpha = sinw / (2.0 * q.max(1e-6));
            let a0 = 1.0 + alpha;
            (
                1.0 - alpha,
                -2.0 * cosw,
                1.0 + alpha,
                a0,
                -2.0 * cosw / a0,
                (1.0 - alpha) / a0,
            )
        }

        FilterType::Peaking => {
            let a = 10f64.powf(gain / 40.0);
            let alpha = sinw / (2.0 * q.max(1e-6));
            let a0 = 1.0 + (alpha / a);
            (
                1.0 + (alpha * a),
                -2.0 * cosw,
                1.0 - (alpha * a),
                a0,
                -2.0 * cosw / a0,
                (1.0 - (alpha / a)) / a0,
            )
        }

        FilterType::Lowshelf => {
            let a = 10f64.powf(gain / 40.0);
            let alpha = sinw / 2.0 * 2f64.sqrt();
            let root = 2.0 * a.sqrt() * alpha;
            let a0 = (a + 1.0) + ((a - 1.0) * cosw) + root;
            (
                a * ((a + 1.0) - ((a - 1.0) * cosw) + root),
                2.0 * a * ((a - 1.0) - ((a + 1.0) * cosw)),
                a * ((a + 1.0) - ((a - 1.0) * cosw) - root),
                a0,
                -2.0 * ((a - 1.0) + ((a + 1.0) * cosw)) / a0,
                ((a + 1.0) + ((a - 1.0) * cosw) - root) / a0,
            )
        }

        FilterType::Highshelf => {
            let a = 10f64.powf(gain / 40.0);
            let alpha = sinw / 2.0 * 2f64.sqrt();
            let root = 2.0 * a.sqrt() * alpha;
            let a0 = (a + 1.0) - ((a - 1.0) * cosw) + root;
            (
                a * ((a + 1.0) + ((a - 1.0) * cosw) + root),
                -2.0 * a * ((a - 1.0) + ((a + 1.0) * cosw)),
                a * ((a + 1.0) + ((a - 1.0) * cosw) - root),
                a0,
                2.0 * ((a - 1.0) - ((a + 1.0) * cosw)) / a0,
                ((a + 1.0) - ((a - 1.0) * cosw) - root) / a0,
            )
        }
    };

    node.coefficients = [b0 / a0, b1 / a0, b2 / a0, a1, a2];
}

#[cfg(test)]
mod tests {
    use super::*;

    const RATE: u32 = 48_000;

    fn graph_with_gain(gain: f32) -> Graph {
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        let gain_node = graph.add_node(NodeKind::Gain);

        graph.connect(source, gain_node).expect("connects");
        graph.connect(gain_node, DESTINATION).expect("connects");

        graph.node_mut(source).unwrap().param_mut(0).unwrap().set_intrinsic(1.0);
        graph.node_mut(gain_node).unwrap().param_mut(0).unwrap().set_intrinsic(gain);

        graph
    }

    #[test]
    fn a_constant_through_a_gain_is_the_product() {
        let mut graph = graph_with_gain(0.25);

        graph.render_quantum();

        for sample in graph.block() {
            assert_eq!(*sample, 0.25);
        }
    }

    #[test]
    fn a_node_reserved_from_the_control_side_arrives_at_the_next_quantum() {
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);

        // The application thread's path: the slot is claimed now and the node exists at the boundary.
        let gain = graph.reserve_node(NodeKind::Gain).expect("a slot was reserved");

        assert_eq!(2, graph.node_count(), "nothing has been materialized yet");
        assert_eq!(1, graph.pending_commands(), "the registration is queued");

        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        assert!(graph.enqueue_connect(source, gain));
        assert!(graph.enqueue_connect(gain, DESTINATION));
        assert!(graph.enqueue_set_value(source, 0, 1.0));
        assert!(graph.enqueue_set_value(gain, 0, 0.25));

        graph.render_quantum();

        assert_eq!(3, graph.node_count(), "and now it exists");
        assert_eq!(0, graph.pending_commands());
        assert_eq!(0, graph.refused_commands());

        for sample in graph.block() {
            assert_eq!(*sample, 0.25);
        }
    }

    #[test]
    fn a_retired_node_gives_its_slot_back() {
        // A voice makes one stream source per playback, so a graph that never reused a slot would run
        // out of capacity after as many playbacks as it had slots - which is minutes of a song.
        let mut graph = Graph::new(RATE, 1);

        let source = graph.reserve_node(NodeKind::Constant).expect("a slot");
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        assert!(graph.enqueue_connect(source, DESTINATION));
        assert!(graph.enqueue_set_value(source, 0, 0.5));
        graph.render_quantum();

        assert_eq!(0.5, graph.block()[0]);
        assert_eq!(2, graph.node_count(), "the destination and the constant");

        assert!(graph.retire_node(source));
        graph.render_quantum();

        assert_eq!(0.0, graph.block()[0], "a retired node is not in the walk");

        let replacement = graph.reserve_node(NodeKind::Gain).expect("a slot");
        graph.render_quantum();

        assert_eq!(source, replacement, "the retired slot is the one handed out next");
        assert_eq!(2, graph.node_count(), "and the graph did not grow to hold it");
    }

    #[test]
    fn a_retired_nodes_edges_go_with_it() {
        // The edges into a node live on the node, so retiring one is the only way to be sure a chain
        // that is half gone stops rendering: a gain left in the walk with its input cut is silence, and
        // a gain whose input is still patched in is a node nobody asked to keep.
        let mut graph = Graph::new(RATE, 1);

        let source = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        let gain = graph.add_node(NodeKind::Gain);
        graph.connect(source, gain).expect("connects");
        graph.connect(gain, DESTINATION).expect("connects");
        assert!(graph.enqueue_set_value(source, 0, 1.0));
        assert!(graph.enqueue_set_value(gain, 0, 0.5));
        graph.render_quantum();

        assert_eq!(0.5, graph.block()[0]);

        assert!(graph.retire_node(gain));
        graph.render_quantum();

        assert_eq!(0.0, graph.block()[0], "the edge to the destination went with it");
        assert_eq!(0, graph.refused_commands(), "and nothing about it was a refusal");

        // A second retirement is the same request twice rather than a fault, which matters because a
        // dispose that runs twice is not something a caller can be asked not to do.
        assert!(graph.retire_node(gain));
        graph.render_quantum();
        assert_eq!(0, graph.refused_commands());
    }

    #[test]
    fn a_quantum_applies_at_most_its_share_of_the_queue() {
        // A control thread that never stops adding cannot starve the walk: whatever is left waits for
        // the next quantum rather than being applied over this one.
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);

        for _ in 0..100 {
            assert!(graph.enqueue_set_value(source, 0, 0.5));
        }

        graph.render_quantum();
        assert_eq!(100 - DRAIN_LIMIT, graph.pending_commands());

        graph.render_quantum();
        assert_eq!(0, graph.pending_commands(), "the rest fit in the second quantum");
    }

    #[test]
    fn a_command_for_a_node_that_does_not_exist_is_refused_and_counted() {
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));

        assert!(graph.enqueue_connect(source, 99));
        assert!(graph.enqueue_set_value(99, 0, 1.0));

        graph.render_quantum();

        assert_eq!(2, graph.refused_commands(), "both were refused rather than guessed at");
        assert_eq!(0, graph.pending_commands());
    }

    #[test]
    fn a_full_queue_drops_and_counts_rather_than_growing() {
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);

        for _ in 0..(RING_CAPACITY + 44) {
            graph.enqueue_set_value(source, 0, 1.0);
        }

        assert_eq!(45, graph.dropped_commands(), "the queue held 255 of the 300");
    }

    #[test]
    fn assigning_a_parameter_over_and_over_keeps_its_timeline_short() {
        // The case that would otherwise break a slider: an assignment schedules a step now, so without
        // compaction a UI thread would fill a parameter's timeline in seconds and it would stop
        // responding. The managed implementation does exactly that until it throws at 4096 events.
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        graph.connect(source, DESTINATION).expect("connects");

        // The start is a command like any other, so it is drained here: the rounds below count only
        // the assignments they make.
        graph.render_quantum();

        for round in 0..20 {
            for step in 0..DRAIN_LIMIT {
                assert!(graph.enqueue_set_value(source, 0, (step as f32 + 1.0) / 100.0));
            }

            graph.render_quantum();

            let events = graph.node(source).unwrap().param(0).unwrap().len();
            assert!(events <= 2, "round {round} left {events} events behind");
        }

        // The last assignment is the one in force, which is what a slider being dragged means.
        let last = DRAIN_LIMIT as f32 / 100.0;
        assert!((graph.block()[0] - last).abs() < 1e-6, "got {}", graph.block()[0]);
    }

    #[test]
    fn applying_commands_does_not_allocate() {
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));

        crate::alloc_probe::begin();

        for round in 0..4 {
            let gain = graph.reserve_node(NodeKind::Gain).expect("a slot");
            assert!(graph.enqueue_connect(source, gain));
            assert!(graph.enqueue_connect(gain, DESTINATION));
            assert!(graph.enqueue_set_value(gain, 0, 0.5 + (round as f32 * 0.1)));

            // Growing the walk order is the other half of applying a command, and it allocates just
            // as badly if the order had to grow on this thread.
            graph.render_quantum();
        }

        let allocated = crate::alloc_probe::end();

        assert_eq!(allocated, 0, "a quantum allocated while applying commands");
        assert_eq!(6, graph.node_count(), "the destination, the constant and four gains");
    }

    #[test]
    fn a_splitter_gives_one_mono_output_per_channel() {
        // A stereo source - a merger of two constants - split, with only one half scaled and both
        // halves merged back. If the splitter's ports were swapped or shared, one channel would be
        // the other's value.
        let mut graph = Graph::new(RATE, 2);

        let left_source = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(left_source, 0.0, 0.0, 0.0));
        let right_source = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(right_source, 0.0, 0.0, 0.0));
        let source = graph.add_node_of_width(NodeKind::Merger, 2);
        let splitter = graph.add_node_of_width(NodeKind::Splitter, 2);
        let gain = graph.add_node(NodeKind::Gain);
        let output = graph.add_node_of_width(NodeKind::Merger, 2);

        graph.enqueue_set_value(left_source, 0, 0.8);
        graph.enqueue_set_value(right_source, 0, -0.4);
        graph.enqueue_set_value(gain, 0, 0.5);

        assert!(graph.enqueue_connect_ports(left_source, 0, source, 0));
        assert!(graph.enqueue_connect_ports(right_source, 0, source, 1));
        assert!(graph.enqueue_connect(source, splitter));
        assert!(graph.enqueue_connect_ports(splitter, 0, gain, 0));
        assert!(graph.enqueue_connect_ports(gain, 0, output, 0));
        assert!(graph.enqueue_connect_ports(splitter, 1, output, 1));
        assert!(graph.enqueue_connect(output, DESTINATION));

        graph.render_quantum();

        assert_eq!(0.4, graph.block()[0], "the scaled left half");
        assert_eq!(-0.4, graph.block()[1], "and the untouched right half");
        assert_eq!(1, graph.node(splitter).unwrap().output_channels(0), "each output is mono");
        assert_eq!(2, graph.node(splitter).unwrap().output_ports());
        assert_eq!(0, graph.refused_commands());
    }

    #[test]
    fn a_merger_puts_each_mono_input_in_its_own_channel() {
        let mut graph = Graph::new(RATE, 2);
        let left = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(left, 0.0, 0.0, 0.0));
        let right = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(right, 0.0, 0.0, 0.0));
        let merger = graph.add_node_of_width(NodeKind::Merger, 2);

        graph.enqueue_set_value(left, 0, 0.25);
        graph.enqueue_set_value(right, 0, -0.5);
        assert!(graph.enqueue_connect_ports(left, 0, merger, 0));
        assert!(graph.enqueue_connect_ports(right, 0, merger, 1));
        assert!(graph.enqueue_connect(merger, DESTINATION));

        graph.render_quantum();

        assert_eq!(0.25, graph.block()[0], "left channel");
        assert_eq!(-0.5, graph.block()[1], "right channel");
    }

    #[test]
    fn a_merger_input_nobody_connected_is_silence_rather_than_skipped() {
        let mut graph = Graph::new(RATE, 2);
        let left = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(left, 0.0, 0.0, 0.0));
        let merger = graph.add_node_of_width(NodeKind::Merger, 2);

        graph.enqueue_set_value(left, 0, 0.25);
        assert!(graph.enqueue_connect_ports(left, 0, merger, 0));
        assert!(graph.enqueue_connect(merger, DESTINATION));

        graph.render_quantum();

        assert_eq!(0.25, graph.block()[0], "the connected channel");
        assert_eq!(0.0, graph.block()[1], "and the one that is not");
        assert_eq!(3, graph.node_count(), "the constant, the merger and the destination");
    }

    #[test]
    fn a_stereo_source_folded_into_a_mono_destination_is_the_half_sum() {
        // The down-mix the mixer exists for: two channels into one is the average, not the left one.
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node_of_width(NodeKind::Merger, 2);

        let left = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(left, 0.0, 0.0, 0.0));
        let right = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(right, 0.0, 0.0, 0.0));

        graph.enqueue_set_value(left, 0, 0.5);
        graph.enqueue_set_value(right, 0, 0.25);
        assert!(graph.enqueue_connect_ports(left, 0, source, 0));
        assert!(graph.enqueue_connect_ports(right, 0, source, 1));
        assert!(graph.enqueue_connect(source, DESTINATION));

        graph.render_quantum();

        assert!((graph.block()[0] - 0.375).abs() < 1e-7, "got {}", graph.block()[0]);
    }

    #[test]
    fn a_mono_source_into_a_splitter_fills_what_the_mix_says_it_should() {
        // A splitter's input is as wide as its output count, so a mono source arriving at it is up-mixed
        // first - and how that is done decides whether the second output is live. Under the speaker
        // table (the default) mono goes to both channels, which is what a stereo listener hears; under
        // discrete it stays in the first, which is what the splitter's own note describes.
        for (interpretation, expected) in [(Interpretation::Speakers, 1.0), (Interpretation::Discrete, 0.0)] {
            let mut graph = Graph::new(RATE, 2);
            let mono = graph.add_node(NodeKind::Constant);
            assert!(graph.start_source(mono, 0.0, 0.0, 0.0));
            let splitter = graph.add_node_of_width(NodeKind::Splitter, 2);
            let merger = graph.add_node_of_width(NodeKind::Merger, 2);

            graph.enqueue_set_value(mono, 0, 1.0);
            assert!(graph.enqueue_connect(mono, splitter));
            assert!(graph.enqueue_connect_ports(splitter, 0, merger, 0));
            assert!(graph.enqueue_connect_ports(splitter, 1, merger, 1));
            assert!(graph.enqueue_connect(merger, DESTINATION));

            if interpretation == Interpretation::Discrete {
                assert!(graph.control().set_interpretation(splitter, interpretation));
            }

            graph.render_quantum();

            assert_eq!(1.0, graph.block()[0], "{interpretation:?}: the first output");
            assert_eq!(expected, graph.block()[1], "{interpretation:?}: the second output");
        }
    }

    #[test]
    fn an_edge_to_a_port_a_node_does_not_have_is_refused() {
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));

        assert!(graph.enqueue_connect_ports(source, 3, DESTINATION, 0));

        graph.render_quantum();

        assert_eq!(1, graph.refused_commands(), "a constant has one output port");
    }

    fn src_splitter(graph: &Graph) -> usize {
        // The splitter is the node after the source in the tests above.
        graph
            .nodes
            .iter()
            .position(|node| node.kind() == Some(NodeKind::Splitter))
            .expect("a splitter")
    }

    fn graph_with_panner(channels: usize, pan: f32) -> Graph {
        let mut graph = Graph::new(RATE, channels);
        let panner = graph.add_node(NodeKind::Panner);

        // A stereo source with distinguishable halves, so a panner that kept them the right way round
        // is visible: 0.8 on the left and -0.4 on the right.
        let left = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(left, 0.0, 0.0, 0.0));
        let right = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(right, 0.0, 0.0, 0.0));
        let source = graph.add_node_of_width(NodeKind::Merger, 2);

        graph.enqueue_set_value(left, 0, 0.8);
        graph.enqueue_set_value(right, 0, -0.4);
        graph.enqueue_set_value(panner, 0, pan);
        assert!(graph.enqueue_connect_ports(left, 0, source, 0));
        assert!(graph.enqueue_connect_ports(right, 0, source, 1));
        assert!(graph.enqueue_connect(source, panner));
        assert!(graph.enqueue_connect(panner, DESTINATION));

        graph
    }

    fn mono_graph_with_panner(channels: usize, pan: f32) -> Graph {
        let mut graph = Graph::new(RATE, channels);
        let panner = graph.add_node(NodeKind::Panner);
        let mono = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(mono, 0.0, 0.0, 0.0));

        graph.enqueue_set_value(mono, 0, 1.0);
        graph.enqueue_set_value(panner, 0, pan);
        assert!(graph.enqueue_connect(mono, panner));
        assert!(graph.enqueue_connect(panner, DESTINATION));

        graph
    }

    #[test]
    fn a_mono_input_is_split_by_equal_power() {
        // cos and sin of a quarter turn: the centre is 0.707 of each rather than 0.5 of each, which is
        // the whole point of equal power - a sound panned through the middle does not dip 3 dB.
        let mut graph = mono_graph_with_panner(2, 0.0);
        graph.render_quantum();

        let expected = std::f64::consts::FRAC_PI_4.cos() as f32;

        assert!((graph.block()[0] - expected).abs() < 1e-7, "left was {}", graph.block()[0]);
        assert!((graph.block()[1] - expected).abs() < 1e-7, "right was {}", graph.block()[1]);
    }

    #[test]
    fn a_mono_input_panned_hard_left_is_all_left() {
        let mut graph = mono_graph_with_panner(2, -1.0);
        graph.render_quantum();

        assert_eq!(1.0, graph.block()[0], "the whole signal");
        assert!(graph.block()[1].abs() < 1e-7, "and nothing on the right");
    }

    #[test]
    fn a_stereo_input_panned_hard_left_folds_the_right_into_the_left() {
        // The other law, and the one that gets written as if it were the mono law: at -1 the right
        // channel is gone into the left rather than attenuated into it.
        let mut graph = graph_with_panner(2, -1.0);
        graph.render_quantum();

        assert!((graph.block()[0] - 0.4).abs() < 1e-6, "left was {}", graph.block()[0]);
        assert!(graph.block()[1].abs() < 1e-7, "right was {}", graph.block()[1]);
    }

    #[test]
    fn a_stereo_input_panned_hard_right_is_the_mirror_image() {
        let mut graph = graph_with_panner(2, 1.0);
        graph.render_quantum();

        assert!(graph.block()[0].abs() < 1e-7, "left was {}", graph.block()[0]);
        assert!((graph.block()[1] - 0.4).abs() < 1e-6, "right was {}", graph.block()[1]);
    }

    #[test]
    fn a_centred_stereo_input_passes_its_own_channels_through() {
        let mut graph = graph_with_panner(2, 0.0);
        graph.render_quantum();

        assert!((graph.block()[0] - 0.8).abs() < 1e-6, "left was {}", graph.block()[0]);
        assert!((graph.block()[1] + 0.4).abs() < 1e-6, "right was {}", graph.block()[1]);
    }

    #[test]
    fn a_pan_beyond_hard_right_is_clamped_to_hard_right() {
        // The managed AudioParam clamps, so a slider that is dragged past the end stops rather than
        // panning somewhere behind the listener.
        let mut graph = graph_with_panner(2, 7.0);
        graph.render_quantum();

        assert!(graph.block()[0].abs() < 1e-7, "left was {}", graph.block()[0]);
        assert!((graph.block()[1] - 0.4).abs() < 1e-6, "right was {}", graph.block()[1]);
    }

    #[test]
    fn a_panner_in_a_mono_graph_is_down_mixed_by_the_mixer() {
        // Its output is a stereo pair whatever the graph is, so a mono context hears the average of
        // the two - which is the mixer's 2-to-1 rule, not the panner's business.
        let mut graph = mono_graph_with_panner(1, -1.0);
        graph.render_quantum();

        assert!((graph.block()[0] - 0.5).abs() < 1e-7, "got {}", graph.block()[0]);
    }

    #[test]
    fn a_delay_of_zero_passes_its_input_through() {
        let mut graph = graph_with_delay(0.01, 0.0);

        graph.render_quantum();

        assert_eq!(1.0, graph.block()[0], "written and read back at the same slot");
    }

    #[test]
    fn a_delay_of_half_a_sample_is_the_average_of_two_neighbours() {
        // The first frame reads half of the sample just written and half of the one before it, which
        // the line has never written - so a constant arrives at half amplitude for exactly one frame.
        let mut graph = graph_with_delay(0.01, 0.5 / RATE as f32);

        graph.render_quantum();

        assert_eq!(0.5, graph.block()[0], "half a sample back");
        assert_eq!(1.0, graph.block()[1], "and the rest of the quantum");
    }

    #[test]
    fn a_quantum_of_delay_lands_in_the_next_one() {
        let mut graph = graph_with_delay(0.01, FRAMES_PER_QUANTUM as f32 / RATE as f32);

        graph.render_quantum();
        assert_eq!(0.0, graph.block()[0], "a line starts empty");

        graph.render_quantum();
        assert_eq!(1.0, graph.block()[0], "and has the quantum before it now");
    }

    #[test]
    fn the_head_advances_while_the_input_is_silent() {
        // Two quanta of delay, so what comes out now was written two quanta ago whatever the input has
        // done since. A line that stopped running while its input was silent would lose the tail.
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        let delay = graph.add_node_of_config(
            NodeKind::Delay,
            Config::delay(2.0 * FRAMES_PER_QUANTUM as f32 / RATE as f32),
        );

        graph.connect(source, delay).expect("connects");
        graph.connect(delay, DESTINATION).expect("connects");
        graph.enqueue_set_value(delay, 0, 2.0 * FRAMES_PER_QUANTUM as f32 / RATE as f32);

        graph.render_quantum();
        graph.render_quantum();
        assert_eq!(0.0, graph.block()[0], "a line two quanta long is still empty");

        // From here on the input is silence, and what comes out is what was written before it.
        graph.enqueue_set_value(source, 0, 0.0);

        graph.render_quantum();
        assert_eq!(1.0, graph.block()[0], "the first quantum, out of a silent input");

        graph.render_quantum();
        assert_eq!(1.0, graph.block()[0], "and the second, still out of silence");

        graph.render_quantum();
        assert_eq!(0.0, graph.block()[0], "and then nothing");
    }

    #[test]
    fn a_stereo_delay_keeps_its_two_channels_apart() {
        let mut graph = Graph::new(RATE, 2);
        let left = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(left, 0.0, 0.0, 0.0));
        let right = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(right, 0.0, 0.0, 0.0));
        let source = graph.add_node_of_width(NodeKind::Merger, 2);
        let delay = graph.add_node_of_config(
            NodeKind::Delay,
            Config::delay(FRAMES_PER_QUANTUM as f32 / RATE as f32),
        );

        graph.enqueue_set_value(left, 0, 0.5);
        graph.enqueue_set_value(right, 0, -0.25);
        graph.enqueue_set_value(delay, 0, FRAMES_PER_QUANTUM as f32 / RATE as f32);

        graph.enqueue_connect_ports(left, 0, source, 0);
        graph.enqueue_connect_ports(right, 0, source, 1);
        graph.connect(source, delay).expect("connects");
        graph.connect(delay, DESTINATION).expect("connects");

        graph.render_quantum();
        graph.render_quantum();

        assert_eq!(0.5, graph.block()[0], "the left");
        assert_eq!(-0.25, graph.block()[1], "and the right");
    }

    #[test]
    fn a_delay_whose_line_is_allocated_before_the_registration_renders_without_allocating() {
        // The registration arrives during the walk, which is the one place that may not allocate: the
        // line is the control half's, made here, and the walk only attaches it.
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        let delay = graph
            .reserve_node_of_config(NodeKind::Delay, Config::delay(0.05))
            .expect("a slot");

        graph.enqueue_connect(source, delay);
        graph.enqueue_connect(delay, DESTINATION);

        crate::alloc_probe::begin();
        graph.render_quantum();
        let allocations = crate::alloc_probe::end();

        assert_eq!(0, allocations, "the render thread allocated");
        assert_eq!(3, graph.node_count(), "the destination, the source and the delay");
    }

    fn graph_with_delay(max_delay: f32, delay_time: f32) -> Graph {
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        let delay = graph.add_node_of_config(NodeKind::Delay, Config::delay(max_delay));

        graph.connect(source, delay).expect("connects");
        graph.connect(delay, DESTINATION).expect("connects");

        graph.enqueue_set_value(delay, 0, delay_time);

        graph
    }

    fn graph_with_iir(feedforward: &[f64], feedback: &[f64]) -> Graph {
        graph_with_iir_at(feedforward, feedback, 1.0)
    }

    fn graph_with_iir_at(feedforward: &[f64], feedback: &[f64], amplitude: f32) -> Graph {
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        let filter = graph.add_node_of_iir(feedforward, feedback).expect("a filter");

        graph.enqueue_set_value(source, 0, amplitude);
        graph.connect(source, filter).expect("connects");
        graph.connect(filter, DESTINATION).expect("connects");

        graph
    }

    #[test]
    fn an_iir_filter_with_one_tap_each_way_is_a_passthrough() {
        let mut graph = graph_with_iir(&[1.0], &[1.0]);

        graph.render_quantum();

        assert_eq!(1.0, graph.block()[0], "b0 of 1 and a0 of 1 is no filter at all");
        assert_eq!(0, graph.iir_faults());
    }

    #[test]
    fn an_iir_filter_divides_its_coefficients_by_a0() {
        // y = x / 2: the first feedback coefficient is the length everything else is measured in, and
        // a port that skipped the division would be twice as loud.
        let mut graph = graph_with_iir(&[1.0], &[2.0]);

        graph.render_quantum();

        assert_eq!(0.5, graph.block()[0], "a half, not the whole");
    }

    #[test]
    fn an_iir_filter_reads_the_taps_behind_it() {
        // Two taps of a half each: the newest sample and the one before it. The first frame has only
        // half a filter's history, which is exactly what the managed layout gives it.
        let mut graph = graph_with_iir(&[0.5, 0.5], &[1.0]);

        graph.render_quantum();

        assert_eq!(0.5, graph.block()[0], "half the newest sample and half of nothing");
        assert_eq!(1.0, graph.block()[1], "and a whole one after it");
        assert_eq!(1.0, graph.block()[FRAMES_PER_QUANTUM - 1], "for the rest of the quantum");
    }

    #[test]
    fn an_iir_filter_feeds_its_output_back() {
        // y = x + 0.5 y[n-1], the step response of a one-pole: a quarter, then 0.375, then 0.4375, and
        // then towards a half. A quarter rather than a whole because the destination limits at full
        // scale, and a step that climbed past one would be clamped into looking like a constant.
        let mut graph = graph_with_iir_at(&[1.0], &[1.0, -0.5], 0.25);

        graph.render_quantum();

        assert_eq!(0.25, graph.block()[0], "the first sample is the input");
        assert_eq!(0.375, graph.block()[1], "plus half of the one before");
        assert_eq!(0.4375, graph.block()[2], "and half of that");
    }

    #[test]
    fn a_runaway_iir_filter_is_silenced_and_reported_once() {
        // y = x + 2 y[n-1] doubles every sample until a double cannot hold it. A filter that let that
        // through would fill everything downstream with an infinity and never say so.
        let mut graph = graph_with_iir(&[1.0], &[1.0, -2.0]);

        let mut quanta = 0;

        assert!(!graph.node(2).unwrap().iir_faulted(), "nothing has broken yet");

        while graph.iir_faults() == 0 {
            graph.render_quantum();
            quanta += 1;

            assert!(quanta < 64, "the filter never ran away");
        }

        assert_eq!(1, graph.iir_faults(), "reported once, not once per frame");

        // The tally says how many; this says which, which is what an application's message needs.
        assert!(graph.node(2).unwrap().iir_faulted(), "the filter is the one that broke");
        assert!(!graph.node(1).unwrap().iir_faulted(), "and the source it read is not");
        assert_eq!(0.0, graph.block()[FRAMES_PER_QUANTUM - 1], "the rest of the block is silence");

        // It keeps running from a cleared history rather than staying dead, which is what the managed
        // node does - and it does not report again.
        graph.render_quantum();
        assert_eq!(1, graph.iir_faults(), "still once");
    }

    #[test]
    fn impossible_iir_coefficients_are_refused() {
        let mut graph = Graph::new(RATE, 1);
        let before = graph.node_count();

        assert!(graph.add_node_of_iir(&[], &[1.0]).is_none(), "no feed-forward at all");
        assert!(graph.add_node_of_iir(&[1.0], &[]).is_none(), "no feedback at all");
        assert!(graph.add_node_of_iir(&[1.0], &[0.0]).is_none(), "a0 divides everything");
        assert!(
            graph.add_node_of_iir(&[0.0; MAX_IIR_TAPS + 1], &[1.0]).is_none(),
            "twenty-one taps is one too many"
        );
        assert_eq!(before, graph.node_count(), "and none of them claimed a slot");
    }

    #[test]
    fn a_stereo_iir_filter_keeps_its_two_histories_apart() {
        let mut graph = Graph::new(RATE, 2);
        let left = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(left, 0.0, 0.0, 0.0));
        let right = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(right, 0.0, 0.0, 0.0));
        let source = graph.add_node_of_width(NodeKind::Merger, 2);
        let filter = graph.add_node_of_iir(&[1.0], &[1.0, -0.5]).expect("a filter");

        graph.enqueue_set_value(left, 0, 0.5);
        graph.enqueue_set_value(right, 0, -0.25);
        graph.enqueue_connect_ports(left, 0, source, 0);
        graph.enqueue_connect_ports(right, 0, source, 1);
        graph.connect(source, filter).expect("connects");
        graph.connect(filter, DESTINATION).expect("connects");

        graph.render_quantum();

        // Each channel converges towards twice its own input, so a shared history would show up as
        // one channel being fed by the other.
        assert_eq!(0.5, graph.block()[0], "the left starts at its input");
        assert_eq!(-0.25, graph.block()[1], "and the right at its own");
        assert_eq!(0.75, graph.block()[2], "then the left is 0.5 + 0.25");
        assert_eq!(-0.375, graph.block()[3], "and the right is -0.25 - 0.125");
    }

    #[test]
    fn an_iir_filter_whose_coefficients_are_copied_renders_without_allocating() {
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        let filter = graph.reserve_node_of_iir(&[1.0], &[1.0, -0.5]).expect("a slot");

        graph.enqueue_connect(source, filter);
        graph.enqueue_connect(filter, DESTINATION);

        crate::alloc_probe::begin();
        graph.render_quantum();
        let allocations = crate::alloc_probe::end();

        assert_eq!(0, allocations, "the render thread allocated");
        assert_eq!(1.0, graph.block()[0], "and the filter ran");
    }

    fn graph_with_curve(curve: Option<&[f32]>, amplitude: f32) -> Graph {
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        let shaper = graph.add_node(NodeKind::WaveShaper);

        graph.enqueue_set_value(source, 0, amplitude);
        graph.connect(source, shaper).expect("connects");
        graph.connect(shaper, DESTINATION).expect("connects");

        if let Some(curve) = curve {
            assert!(graph.set_curve(shaper, curve));
        }

        graph
    }

    #[test]
    fn a_wave_shaper_without_a_curve_passes_its_input_through() {
        let mut graph = graph_with_curve(None, 0.5);

        graph.render_quantum();

        assert_eq!(0.5, graph.block()[0], "no curve is no shaping");
    }

    #[test]
    fn a_curve_from_minus_one_to_one_is_the_identity() {
        // Two entries is a straight line from -1 to +1, so every input maps to itself.
        let mut graph = graph_with_curve(Some(&[-1.0, 1.0]), 0.5);

        graph.render_quantum();

        assert_eq!(0.5, graph.block()[0], "the linear curve");
        assert_eq!(0.5, graph.block()[FRAMES_PER_QUANTUM - 1], "for the whole quantum");
    }

    #[test]
    fn a_curve_is_read_from_minus_one_at_its_first_entry_to_one_at_its_last() {
        // Inverting the curve inverts the signal, which only holds if the first entry is the value for
        // -1 and the last the value for +1.
        let mut graph = graph_with_curve(Some(&[1.0, -1.0]), 0.5);

        graph.render_quantum();

        assert_eq!(-0.5, graph.block()[0], "mirrored");
    }

    #[test]
    fn a_curve_of_four_entries_clips_what_lies_between_them() {
        // -1, -1, 1, 1 is a hard clip at a quarter of full scale either way: everything inside the
        // first and last quarter is -1, everything outside is +1, and the middle is the ramp.
        let mut graph = graph_with_curve(Some(&[-1.0, -1.0, 1.0, 1.0]), 0.0);

        graph.render_quantum();

        assert_eq!(0.0, graph.block()[0], "the middle of the ramp");

        let mut quiet = graph_with_curve(Some(&[-1.0, -1.0, 1.0, 1.0]), -0.9);
        quiet.render_quantum();
        assert_eq!(-1.0, quiet.block()[0], "driven into the bottom of the curve");
    }

    #[test]
    fn an_input_beyond_full_scale_uses_the_nearest_end_of_the_curve() {
        // The input is clamped before it is read, so a curve is a mapping and not a periodic function:
        // a signal that overshoots reads the last entry rather than wrapping to the first.
        let mut graph = graph_with_curve(Some(&[0.0, 1.0]), 4.0);

        graph.render_quantum();

        assert_eq!(1.0, graph.block()[0], "the last entry, and nothing wrapped");
    }

    #[test]
    fn a_new_curve_takes_effect_at_the_next_quantum_boundary() {
        let mut graph = graph_with_curve(Some(&[-1.0, 1.0]), 0.5);
        let shaper = 2;

        graph.render_quantum();
        assert_eq!(0.5, graph.block()[0], "the first curve");

        assert!(graph.set_curve(shaper, &[1.0, -1.0]));
        graph.render_quantum();

        assert_eq!(-0.5, graph.block()[0], "and then the second");
    }

    #[test]
    fn a_curve_that_changes_every_quantum_does_not_make_the_render_thread_allocate() {
        // Two boxes are in flight at any moment - the node is shaping with one while the control thread
        // fills the other - so the first change allocates the second. After that a curve set every
        // quantum costs nothing at all: the boxes trade places.
        let mut graph = graph_with_curve(Some(&[-1.0, 1.0]), 0.5);

        graph.render_quantum();

        assert!(graph.set_curve(2, &[-0.5, 0.5]));
        graph.render_quantum();

        assert!(graph.set_curve(2, &[-0.25, 0.25]));
        graph.render_quantum();

        crate::alloc_probe::begin();

        for index in 0..4 {
            let level = 0.1 * (index as f32);
            assert!(graph.set_curve(2, &[-level, level]));
            graph.render_quantum();
        }

        let allocations = crate::alloc_probe::end();

        assert_eq!(0, allocations, "the render thread allocated");
    }

    #[test]
    fn a_curve_with_fewer_than_two_entries_is_refused() {
        let graph = graph_with_curve(None, 0.5);

        assert!(!graph.set_curve(2, &[]), "no entries at all");
        assert!(!graph.set_curve(2, &[0.5]), "one entry is not a curve");
    }

    fn graph_with_compressor(amplitude: f32, configure: impl FnOnce(&Graph, usize)) -> Graph {
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        let compressor = graph.add_node(NodeKind::Compressor);

        graph.enqueue_set_value(source, 0, amplitude);
        graph.connect(source, compressor).expect("connects");
        graph.connect(compressor, DESTINATION).expect("connects");

        configure(&graph, compressor);

        graph
    }

    fn compressor_param(index: usize) -> usize {
        index
    }

    #[test]
    fn a_signal_below_the_threshold_passes_through_a_compressor_untouched() {
        // 0.01 is -40 dB, and the default threshold is -24 dB with a 30 dB knee whose lower edge is
        // -39 dB: below it, so nothing is reduced and the reading stays at zero. Half of full scale is
        // -6 dB, which is *above* the threshold - the opposite of what "half" sounds like.
        //
        // The output is not quite the input, though: the managed compressor starts its gain at one
        // decibel rather than at unity, so the first frames carry a slight boost that decays towards
        // nothing. That quirk is part of the node and is reproduced here rather than tidied away.
        let mut graph = graph_with_compressor(0.01, |_, _| {});

        graph.render_quantum();

        let first = graph.block()[0];
        let last = graph.block()[FRAMES_PER_QUANTUM - 1];

        assert!(first > 0.01, "the one decibel it starts with is a boost: {first}");
        assert!(first < 0.01 * 1.13, "but only about a decibel's worth: {first}");
        assert!(last < first, "and already on its way back to unity: {last} from {first}");
        assert_eq!(0.0, graph.node(2).unwrap().reduction(), "and nothing to show");
    }

    #[test]
    fn a_signal_above_the_threshold_is_reduced_by_the_ratio() {
        // 0.5 over a -24 dB threshold with a 30 dB knee is inside the knee, so the reduction is a
        // fraction of what a hard ratio would give - and either way it must be negative, and audible
        // by the end of the quantum once the attack has had 128 frames to move.
        let mut graph = graph_with_compressor(1.0, |_, _| {});

        graph.render_quantum();

        assert!(
            graph.block()[FRAMES_PER_QUANTUM - 1] < 1.0,
            "the peak came down: {}",
            graph.block()[FRAMES_PER_QUANTUM - 1]
        );
        assert!((graph.node(2).unwrap().reduction() as f64) < -1.0, "and the meter says so");
    }

    #[test]
    fn a_knee_of_zero_is_a_hard_corner() {
        // With no knee, anything over the threshold is compressed by the full ratio, with nothing
        // between the compressed and the untouched - while under the threshold the two settings are
        // the same filter, which is what makes the corner a corner and not a curve.
        let mut hard = graph_with_compressor(0.01, |graph, node| {
            assert!(graph.enqueue_set_value(node, 1, 0.0));
            assert!(graph.enqueue_set_value(node, 2, 20.0));
        });

        let mut soft = graph_with_compressor(0.01, |graph, node| {
            assert!(graph.enqueue_set_value(node, 2, 20.0));
        });

        hard.render_quantum();
        soft.render_quantum();

        assert_eq!(hard.block()[0], soft.block()[0], "below the threshold either way");

        let mut above = graph_with_compressor(1.0, |graph, node| {
            assert!(graph.enqueue_set_value(node, 1, 0.0));
            assert!(graph.enqueue_set_value(node, 2, 20.0));
        });

        above.render_quantum();
        assert!(
            above.block()[FRAMES_PER_QUANTUM - 1] < 0.5,
            "above it and well down by the end of the quantum: {}",
            above.block()[FRAMES_PER_QUANTUM - 1]
        );
        assert!(above.block()[0] > 0.9, "and still nearly open on the first frame");
    }

    #[test]
    fn an_instant_attack_reaches_its_target_within_one_frame() {
        // Zero seconds of attack is a coefficient of one, which is not a division by zero and not a
        // jump to a wrong place: the gain is the target from the first frame.
        let mut graph = graph_with_compressor(1.0, |graph, node| {
            assert!(graph.enqueue_set_value(node, 1, 0.0));
            assert!(graph.enqueue_set_value(node, 3, 0.0));
        });

        graph.render_quantum();

        let first = graph.block()[0];
        let second = graph.block()[1];

        assert_eq!(first, second, "settled on the first frame");
    }

    #[test]
    fn a_slow_attack_has_not_arrived_by_the_end_of_the_first_quantum() {
        // Three seconds of attack at 128 frames is a coefficient of about 7e-6, so the gain has barely
        // moved: the whole point of a time constant is that the first quantum is not the answer.
        let mut graph = graph_with_compressor(1.0, |graph, node| {
            assert!(graph.enqueue_set_value(node, 1, 0.0));
            assert!(graph.enqueue_set_value(node, 3, 1.0));
        });

        graph.render_quantum();

        assert!(graph.block()[0] > 0.99, "still nearly open: {}", graph.block()[0]);
    }

    #[test]
    fn a_compressor_that_loses_its_input_lets_go_again() {
        // The release is what makes a compressor usable: the gain has to come back up when the signal
        // drops, and it comes back over the release time rather than at once.
        let mut graph = graph_with_compressor(1.0, |graph, node| {
            assert!(graph.enqueue_set_value(node, 1, 0.0));
            assert!(graph.enqueue_set_value(node, 3, 0.0));
            assert!(graph.enqueue_set_value(node, 4, 0.05));
        });

        graph.render_quantum();
        let squashed = graph.node(2).unwrap().reduction();
        assert!(squashed < -1.0, "compressing: {squashed}");

        graph.enqueue_set_value(1, 0, 0.001);

        for _ in 0..8 {
            graph.render_quantum();
        }

        let recovered = graph.node(2).unwrap().reduction();
        assert!(recovered > squashed, "letting go: {recovered} from {squashed}");
    }

    #[test]
    fn a_compressor_uses_one_detector_for_every_channel() {
        // A loud left channel compresses the right one too, which is what keeps a stereo image from
        // collapsing towards whichever side was loudest.
        let mut graph = Graph::new(RATE, 2);
        let left = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(left, 0.0, 0.0, 0.0));
        let right = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(right, 0.0, 0.0, 0.0));
        let source = graph.add_node_of_width(NodeKind::Merger, 2);
        let compressor = graph.add_node(NodeKind::Compressor);

        graph.enqueue_set_value(left, 0, 1.0);
        graph.enqueue_set_value(right, 0, 0.05);
        graph.enqueue_connect_ports(left, 0, source, 0);
        graph.enqueue_connect_ports(right, 0, source, 1);
        graph.connect(source, compressor).expect("connects");
        graph.connect(compressor, DESTINATION).expect("connects");

        graph.render_quantum();

        assert!(
            graph.block()[FRAMES_PER_QUANTUM - 1] < 1.0,
            "the loud channel came down"
        );
        assert!(
            graph.block()[(FRAMES_PER_QUANTUM - 1) * 2 + 1] < 0.05,
            "and so did the quiet one: {}",
            graph.block()[(FRAMES_PER_QUANTUM - 1) * 2 + 1]
        );
    }

    /// A mono buffer of `frames` samples counting up from zero, at the context rate.
    fn counting_buffer(frames: usize) -> Vec<f32> {
        (0..frames).map(|frame| frame as f32 / frames as f32).collect()
    }

    fn graph_with_source(frames: usize, channels: usize) -> (Graph, usize) {
        let samples = counting_buffer(frames * channels);
        let mut graph = Graph::new(RATE, channels);
        let source = graph
            .add_node_of_buffer(frames, channels, RATE, &samples)
            .expect("a source");

        graph.connect(source, DESTINATION).expect("connects");

        (graph, source)
    }

    #[test]
    fn a_buffer_source_is_silent_until_it_is_started() {
        let (mut graph, _) = graph_with_source(256, 1);

        graph.render_quantum();

        assert_eq!(0.0, graph.block()[0], "nothing has started it");
    }

    #[test]
    fn a_buffer_source_reads_its_buffer_from_the_beginning() {
        let (mut graph, source) = graph_with_source(256, 1);

        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        graph.render_quantum();

        assert_eq!(0.0, graph.block()[0], "the buffer's first sample");
        assert_eq!(1.0 / 256.0, graph.block()[1], "and the one after it");
        assert_eq!(127.0 / 256.0, graph.block()[FRAMES_PER_QUANTUM - 1], "the last of the quantum");
    }

    #[test]
    fn an_end_is_a_note_a_caller_takes_once() {
        // The note is what an application's `Ended` event is raised from, so it has to say which node
        // and it has to be consumed: a handler that ran twice would free a voice twice.
        let (mut graph, source) = graph_with_source(64, 1);

        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        assert!(!graph.take_ended(source), "nothing has ended yet");

        graph.render_quantum();

        assert_eq!(1, graph.ended(), "the buffer ran out inside the quantum");
        assert!(graph.take_ended(source), "and the note says which node");
        assert!(!graph.take_ended(source), "which is a note, not a flag");
    }

    #[test]
    fn a_buffer_source_starts_at_the_frame_its_time_names() {
        // Half a quantum in, which is where "scheduled" stops being the same thing as "now".
        let (mut graph, source) = graph_with_source(256, 1);
        let when = 64.0 / RATE as f64;

        assert!(graph.start_source(source, when, 0.0, 0.0));
        graph.render_quantum();

        assert_eq!(0.0, graph.block()[63], "still silent before its time");
        assert_eq!(0.0, graph.block()[64], "and the buffer's first sample at it");
        assert_eq!(1.0 / 256.0, graph.block()[65], "moving on");
    }

    #[test]
    fn a_buffer_source_reads_from_its_offset() {
        let (mut graph, source) = graph_with_source(256, 1);

        assert!(graph.start_source(source, 0.0, 64.0 / RATE as f64, 0.0));
        graph.render_quantum();

        assert_eq!(64.0 / 256.0, graph.block()[0], "a quarter of the way in");
    }

    #[test]
    fn a_buffer_source_stops_when_its_buffer_runs_out_and_says_so() {
        // Sixty-four frames of buffer, so it is over inside the first quantum and the rest of that
        // quantum is silence - and the end is counted, because nothing else would notice.
        let (mut graph, source) = graph_with_source(64, 1);

        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        graph.render_quantum();

        assert_eq!(63.0 / 64.0, graph.block()[63], "the buffer's last sample");
        assert_eq!(0.0, graph.block()[64], "and then nothing");
        assert_eq!(1, graph.ended(), "counted once");

        graph.render_quantum();
        assert_eq!(0.0, graph.block()[0], "a finished source stays finished");
        assert_eq!(1, graph.ended(), "and is not counted again");
    }

    #[test]
    fn a_buffer_source_stopped_by_the_caller_is_not_an_end() {
        let (mut graph, source) = graph_with_source(256, 1);

        assert!(graph.start_source(source, 0.0, 0.0, 0.0));

        assert!(graph.stop_source(source, 64.0 / RATE as f64));
        graph.render_quantum();

        assert_eq!(0.0, graph.block()[64], "stopped at its time");
        assert_eq!(0, graph.ended(), "a stop is not an end");
    }

    #[test]
    fn a_buffer_source_honours_a_duration() {
        let (mut graph, source) = graph_with_source(1024, 1);
        let duration = 32.0 / RATE as f64;

        assert!(graph.start_source(source, 0.0, 0.0, duration));
        graph.render_quantum();

        assert_eq!(31.0 / 1024.0, graph.block()[31], "the last frame of the duration");
        assert_eq!(0.0, graph.block()[32], "and then silence");
        assert_eq!(1, graph.ended(), "a duration running out is an end");
    }

    #[test]
    fn a_looping_buffer_source_wraps_round_its_region() {
        // Sixteen frames of buffer, looping with no loss: a hundred frames of output are the buffer's
        // sixteen samples read round and round.
        let (mut graph, source) = graph_with_source(16, 1);

        assert!(graph.set_loop(source, true));
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        graph.render_quantum();

        assert_eq!(0.0, graph.block()[0], "the beginning");
        assert_eq!(15.0 / 16.0, graph.block()[15], "the end of the region");

        // The next sample wraps to the beginning, exactly: 16 * (1/16) == 1.0 in f64, so the modulo
        // lands on zero and not on a rounding artefact.
        assert_eq!(0.0, graph.block()[16], "and round to the beginning");
        assert_eq!(0, graph.ended(), "a loop does not end");
    }

    #[test]
    fn a_looping_buffer_source_honours_its_two_points() {
        let (mut graph, source) = graph_with_source(64, 1);

        assert!(graph.set_loop(source, true));
        assert!(graph.set_loop_points(source, 16.0 / RATE as f64, 32.0 / RATE as f64));
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        graph.render_quantum();

        // A position before the region is clamped into it rather than played up to it, so every frame
        // of the first pass reads the region's start - which is the managed node's own reading of a
        // loop that begins after where the source begins, and it is worth pinning rather than tidying.
        assert_eq!(16.0 / 64.0, graph.block()[0], "clamped to the region's start");
        assert_eq!(16.0 / 64.0, graph.block()[15], "and still there a whole region later");
        assert_eq!(31.0 / 64.0, graph.block()[31], "then the region plays out");
        assert_eq!(16.0 / 64.0, graph.block()[32], "and wraps back to its beginning");
    }

    #[test]
    fn a_buffer_source_reading_at_a_fractional_rate_interpolates() {
        // Half speed reads the buffer a sample at a time but writes each output frame half a buffer
        // frame further on, so the second output frame is halfway between the first two samples.
        let (mut graph, source) = graph_with_source(256, 1);

        assert!(graph.enqueue_set_value(source, 0, 0.5));
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        graph.render_quantum();

        assert_eq!(0.0, graph.block()[0], "the first sample");
        assert_eq!(0.5 / 256.0, graph.block()[1], "half a sample on");
        assert_eq!(1.0 / 256.0, graph.block()[2], "and a whole one by the third");
    }

    #[test]
    fn a_stereo_buffer_source_writes_both_of_its_channels() {
        // Planar: the first plane counts up and the second counts down, so a source that read one
        // plane for both channels would be loudly symmetrical.
        let samples: Vec<f32> = (0..8).map(|frame| frame as f32 / 8.0).chain((0..8).map(|frame| -frame as f32 / 8.0)).collect();

        let mut graph = Graph::new(RATE, 2);
        let source = graph.add_node_of_buffer(8, 2, RATE, &samples).expect("a source");

        graph.connect(source, DESTINATION).expect("connects");
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));

        graph.render_quantum();

        assert_eq!(0.0, graph.block()[0], "the left plane");
        assert_eq!(0.0, graph.block()[1], "and the right, which is its own zero");
        assert_eq!(1.0 / 8.0, graph.block()[2], "then the left again");
        assert_eq!(-1.0 / 8.0, graph.block()[3], "and the right, going the other way");
    }

    #[test]
    fn a_source_whose_buffer_is_empty_is_refused() {
        let mut graph = Graph::new(RATE, 1);

        assert!(graph.add_node_of_buffer(0, 1, RATE, &[]).is_none(), "no frames");
        assert!(graph.add_node_of_buffer(4, 1, RATE, &[0.0; 2]).is_none(), "too few samples");
        assert!(graph.add_node_of_buffer(4, 0, RATE, &[0.0; 4]).is_none(), "no channels");
        assert_eq!(1, graph.node_count(), "and none of them claimed a slot");
    }

    #[test]
    fn a_buffer_source_registered_from_the_control_side_renders_without_allocating() {
        let samples = counting_buffer(256);
        let mut graph = Graph::new(RATE, 1);
        let source = graph
            .reserve_node_of_buffer(256, 1, RATE, &samples)
            .expect("a slot");

        graph.enqueue_connect(source, DESTINATION);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));

        crate::alloc_probe::begin();
        graph.render_quantum();
        let allocations = crate::alloc_probe::end();

        assert_eq!(0, allocations, "the render thread allocated");
    }

    /// A bank built the way the graph builds one, so a test can say what a sample has to be without
    /// asking the graph what it read.
    fn tables(waveform: Waveform) -> WaveTableBank {
        WaveTableBank::for_builtin(RATE, waveform)
    }

    /// What a table holds for a frequency at a phase, which is the whole of what one frame of an
    /// oscillator is.
    fn sample_at(bank: &WaveTableBank, frequency: f64, phase: f64) -> f32 {
        match bank.band_for(frequency) {
            Some(band) => bank.read(band, phase),
            None => 0.0,
        }
    }

    fn graph_with_oscillator(waveform: Waveform) -> (Graph, usize) {
        let mut graph = Graph::new(RATE, 1);
        let oscillator = graph.add_node_of_oscillator(waveform).expect("an oscillator");

        graph.connect(oscillator, DESTINATION).expect("connects");

        (graph, oscillator)
    }

    #[test]
    fn an_oscillator_is_silent_until_it_is_started() {
        let (mut graph, _) = graph_with_oscillator(Waveform::Sine);

        graph.render_quantum();

        assert_eq!(0.0, graph.block()[0], "nothing has started it");
        assert_eq!(0, graph.ended(), "and silence is not an end");
    }

    #[test]
    fn an_oscillator_reads_the_samples_its_frequency_names() {
        // The whole node in one assertion per frame: the table its frequency selects, read at the phase
        // the frequency has accumulated - which is what a tone is, and what a wrong accumulator, a
        // wrong band or a wrong sign turns into a different sample of.
        let (mut graph, oscillator) = graph_with_oscillator(Waveform::Sine);

        assert!(graph.start_source(oscillator, 0.0, 0.0, 0.0));
        graph.render_quantum();

        let bank = tables(Waveform::Sine);
        let step = 440.0 / RATE as f64;

        for frame in 0..FRAMES_PER_QUANTUM {
            assert_eq!(
                sample_at(&bank, 440.0, step * frame as f64),
                graph.block()[frame],
                "frame {frame} of a 440 Hz sine"
            );
        }
    }

    #[test]
    fn an_oscillator_starts_at_the_frame_its_time_names() {
        let (mut graph, oscillator) = graph_with_oscillator(Waveform::Sine);
        let when = 64.0 / RATE as f64;

        assert!(graph.start_source(oscillator, when, 0.0, 0.0));
        graph.render_quantum();

        let bank = tables(Waveform::Sine);
        let step = 440.0 / RATE as f64;

        assert_eq!(0.0, graph.block()[63], "still silent before its time");
        assert_eq!(sample_at(&bank, 440.0, step), graph.block()[65], "and one cycle's worth after it");
        assert_ne!(0.0, graph.block()[65], "which is not silence by accident");
    }

    #[test]
    fn an_oscillator_at_no_frequency_holds_its_phase() {
        // A frequency of zero is silence, and the phase it would have advanced through is not spent:
        // a tone that stops sounding and comes back is in the same place in its cycle, not a quantum
        // further on.
        let (mut graph, oscillator) = graph_with_oscillator(Waveform::Sine);

        assert!(graph.enqueue_set_value(oscillator, 0, 0.0));
        assert!(graph.start_source(oscillator, 0.0, 0.0, 0.0));
        graph.render_quantum();
        graph.render_quantum();

        assert_eq!(0.0, graph.block()[0], "silent at rest");

        assert!(graph.enqueue_set_value(oscillator, 0, 480.0));
        graph.render_quantum();

        let bank = tables(Waveform::Sine);

        assert_eq!(sample_at(&bank, 480.0, 0.0), graph.block()[0], "the phase it never left");
        assert_ne!(0.0, graph.block()[1], "and then it moves");
    }

    #[test]
    fn a_frequency_with_no_table_is_silence_and_still_advances() {
        // At Nyquist there is no table at all: a tone whose own fundamental would alias is not one a
        // table can rescue, so the node reads nothing rather than reading the wrong octave.
        let (mut graph, oscillator) = graph_with_oscillator(Waveform::Sine);

        assert!(graph.enqueue_set_value(oscillator, 0, RATE as f32 / 2.0));
        assert!(graph.start_source(oscillator, 0.0, 0.0, 0.0));
        graph.render_quantum();

        for frame in 0..FRAMES_PER_QUANTUM {
            assert_eq!(0.0, graph.block()[frame], "frame {frame} at Nyquist");
        }

        assert_eq!(0, graph.ended(), "silence is not an end");
    }

    #[test]
    fn a_negative_frequency_is_silence_rather_than_a_backwards_tone() {
        let (mut graph, oscillator) = graph_with_oscillator(Waveform::Sine);

        assert!(graph.enqueue_set_value(oscillator, 0, -440.0));
        assert!(graph.start_source(oscillator, 0.0, 0.0, 0.0));
        graph.render_quantum();

        assert_eq!(0.0, graph.block()[0], "below zero there is nothing to read");
    }

    #[test]
    fn a_detune_of_1200_cents_doubles_the_frequency() {
        let (mut graph, oscillator) = graph_with_oscillator(Waveform::Sine);

        assert!(graph.enqueue_set_value(oscillator, 1, 1200.0));
        assert!(graph.start_source(oscillator, 0.0, 0.0, 0.0));
        graph.render_quantum();

        let bank = tables(Waveform::Sine);
        let step = 880.0 / RATE as f64;

        for frame in 0..FRAMES_PER_QUANTUM {
            assert_eq!(
                sample_at(&bank, 880.0, step * frame as f64),
                graph.block()[frame],
                "440 Hz an octave up, frame {frame}"
            );
        }
    }

    #[test]
    fn a_stop_is_an_end_for_an_oscillator() {
        // Unlike a buffer source, an oscillator has no end of its own to run into, so the stop is the
        // only end there is - and it is the one that is counted.
        let (mut graph, oscillator) = graph_with_oscillator(Waveform::Sine);

        assert!(graph.start_source(oscillator, 0.0, 0.0, 0.0));
        assert!(graph.stop_source(oscillator, 64.0 / RATE as f64));
        graph.render_quantum();

        assert_eq!(1, graph.ended(), "counted once");

        graph.render_quantum();

        assert_eq!(0.0, graph.block()[0], "a finished oscillator stays finished");
        assert_eq!(1, graph.ended(), "and is not counted again");
    }

    #[test]
    fn the_earlier_of_two_stops_is_the_one_that_takes_effect() {
        let (mut graph, oscillator) = graph_with_oscillator(Waveform::Sine);

        assert!(graph.start_source(oscillator, 0.0, 0.0, 0.0));
        assert!(graph.stop_source(oscillator, 96.0 / RATE as f64));
        assert!(graph.stop_source(oscillator, 32.0 / RATE as f64));
        graph.render_quantum();

        let bank = tables(Waveform::Sine);
        let step = 440.0 / RATE as f64;

        assert_eq!(sample_at(&bank, 440.0, step * 31.0), graph.block()[31], "sounding until then");
        assert_eq!(0.0, graph.block()[32], "and then not");
        assert_eq!(1, graph.ended(), "the earlier stop is the end");
    }

    #[test]
    fn a_waveform_change_keeps_the_phase_it_had_reached() {
        // A type change is a change of shape, not a restart: the square reads from where the sine
        // left off, so the tone does not click back to the beginning of its cycle.
        let (mut graph, oscillator) = graph_with_oscillator(Waveform::Sine);

        assert!(graph.start_source(oscillator, 0.0, 0.0, 0.0));
        graph.render_quantum();

        let square = tables(Waveform::Square);
        let step = 440.0 / RATE as f64;
        let reached = (FRAMES_PER_QUANTUM as f64 * step).fract();

        assert!(graph.set_oscillator_wave(oscillator, Waveform::Square));
        graph.render_quantum();

        for frame in 0..FRAMES_PER_QUANTUM {
            assert_eq!(
                sample_at(&square, 440.0, reached + (step * frame as f64)),
                graph.block()[frame],
                "frame {frame} of the square, from the phase the sine reached"
            );
        }
    }

    #[test]
    fn a_periodic_wave_of_one_partial_is_a_sine() {
        // The built-in sine is not a special case: it is the same table built from the same
        // coefficients, which is what makes a custom waveform worth having.
        let mut graph = Graph::new(RATE, 1);
        let oscillator = graph
            .reserve_node_of_wave(&[0.0, 0.0], &[0.0, 1.0])
            .expect("a slot");

        assert!(graph.enqueue_connect(oscillator, DESTINATION));
        assert!(graph.start_source(oscillator, 0.0, 0.0, 0.0));
        graph.render_quantum();

        let bank = tables(Waveform::Sine);
        let step = 440.0 / RATE as f64;

        for frame in 0..FRAMES_PER_QUANTUM {
            assert_eq!(
                sample_at(&bank, 440.0, step * frame as f64),
                graph.block()[frame],
                "frame {frame}"
            );
        }
    }

    #[test]
    fn a_periodic_wave_needs_one_coefficient_per_harmonic() {
        let graph = Graph::new(RATE, 1);

        assert!(!graph.set_periodic_wave(0, &[0.0, 0.0], &[0.0, 1.0, 2.0], true), "two and three");
        assert!(!graph.set_periodic_wave(0, &[0.0], &[1.0], true), "no harmonic at all");
    }

    #[test]
    fn an_oscillator_registered_without_a_wave_is_refused() {
        // A slot with tables missing would be a node that renders silence for ever, which is a
        // caller's bug rather than a quiet tone.
        let mut graph = Graph::new(RATE, 1);
        let oscillator = graph.reserve_node(NodeKind::Oscillator).expect("a slot");

        assert!(graph.enqueue_connect(oscillator, DESTINATION));
        graph.render_quantum();

        assert_eq!(1, graph.refused_commands());
        assert_eq!(0.0, graph.block()[0]);
    }

    #[test]
    fn an_oscillator_registered_from_the_control_side_renders_without_allocating() {
        let mut graph = Graph::new(RATE, 1);
        let oscillator = graph
            .reserve_node_of_oscillator(Waveform::Sawtooth)
            .expect("a slot");

        graph.enqueue_connect(oscillator, DESTINATION);
        assert!(graph.start_source(oscillator, 0.0, 0.0, 0.0));

        crate::alloc_probe::begin();
        graph.render_quantum();
        let allocations = crate::alloc_probe::end();

        assert_eq!(0, allocations, "the render thread allocated");
    }

    #[test]
    fn two_oscillators_of_one_waveform_share_its_tables() {
        // A bank depends only on the rate and the waveform, so the second oscillator costs nothing -
        // which matters because a bank is ninety kilobytes.
        let mut graph = Graph::new(RATE, 1);
        let first = graph.add_node_of_oscillator(Waveform::Square).expect("an oscillator");
        let second = graph.add_node_of_oscillator(Waveform::Square).expect("another");

        assert_eq!(
            graph.control().wave_of(first).map(|bank| bank as usize),
            graph.control().wave_of(second).map(|bank| bank as usize),
            "one bank, two nodes"
        );
    }

    /// A deterministic input, so what comes out of a convolution can be predicted rather than merely
    /// bounded: a ramp-modulated square-ish signal with no period a partition could accidentally match.
    fn convolver_input(frames: usize) -> Vec<f32> {
        (0..frames)
            .map(|frame| {
                let value = if (frame / 5) % 2 == 0 { 0.5 } else { -0.5 };

                value * (((frame % 97) as f32 / 97.0) - 0.5)
            })
            .collect()
    }

    /// Runs `input` through a convolver with `response` and answers with what came out, one frame at a
    /// time in one channel. Every value stays inside full scale, so the destination's limiter is not
    /// what the comparison is testing.
    fn convolve(input: &[f32], response: &[f32], normalize: bool) -> Vec<f32> {
        let mut graph = Graph::new(RATE, 1);
        let source = graph
            .add_node_of_buffer(input.len(), 1, RATE, input)
            .expect("a source");
        let convolver = graph
            .add_node_of_convolver(response.len(), 1, RATE, response, normalize)
            .expect("a convolver");

        graph.connect(source, convolver).expect("connects");
        graph.connect(convolver, DESTINATION).expect("connects");
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));

        let quanta = input.len() / FRAMES_PER_QUANTUM;
        let mut out = Vec::with_capacity(input.len());

        for _ in 0..quanta {
            graph.render_quantum();
            out.extend_from_slice(graph.block());
        }

        out
    }

    /// How far a convolution may be from the arithmetic it performs.
    ///
    /// Not zero, and it is the one place in the crate's graph tests where that is true: a transform's
    /// inverse is not the identity in `f32`, so "convolve with a delta" reproduces its input to about a
    /// hundredth of a decibel rather than bit for bit. Where two implementations are compared the
    /// harness still demands equality; this is for asserting a mathematical property of one.
    const CONVOLUTION: f32 = 1e-5;

    fn assert_close(expected: &[f32], actual: &[f32], message: &str) {
        assert_eq!(expected.len(), actual.len(), "{message}: length");

        for (index, (expect, got)) in expected.iter().zip(actual).enumerate() {
            assert!(
                (expect - got).abs() <= CONVOLUTION,
                "{message}, frame {index}: {got} for {expect}"
            );
        }
    }

    #[test]
    fn a_convolver_with_no_response_passes_its_input_through() {
        // A convolver whose response has not been given is dry rather than silent, which is what the
        // managed node does: a graph that suddenly went quiet for want of an impulse would be a bug in
        // the graph rather than a mixing decision.
        let input = convolver_input(FRAMES_PER_QUANTUM * 2);
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node_of_buffer(input.len(), 1, RATE, &input).expect("a source");
        let convolver = graph.add_node(NodeKind::Convolver);

        graph.connect(source, convolver).expect("connects");
        graph.connect(convolver, DESTINATION).expect("connects");
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));

        let mut out = Vec::new();

        for _ in 0..2 {
            graph.render_quantum();
            out.extend_from_slice(graph.block());
        }

        assert_eq!(input, out, "the input itself, sample for sample");
    }

    #[test]
    fn a_unit_impulse_is_the_identity() {
        // The whole partitioned machinery, reduced to a passthrough: one partition, a single tap, and
        // nothing else. A wrong tail offset, a wrong partition multiply or a misplaced shift all move
        // the signal, so an identity over four quanta is a strong statement about all three.
        let input = convolver_input(FRAMES_PER_QUANTUM * 4);
        let mut response = vec![0.0f32; FRAMES_PER_QUANTUM];
        response[0] = 1.0;

        let out = convolve(&input, &response, false);

        assert_close(&input, &out, "an impulse of one");
    }

    #[test]
    fn a_tap_inside_the_first_partition_delays_by_its_own_position() {
        for tap in [1usize, 37, 127] {
            let input = convolver_input(FRAMES_PER_QUANTUM * 4);
            let mut response = vec![0.0f32; FRAMES_PER_QUANTUM];
            response[tap] = 1.0;

            let out = convolve(&input, &response, false);
            let mut expected = vec![0.0f32; input.len()];

            expected[tap..].copy_from_slice(&input[..input.len() - tap]);

            assert_close(&expected, &out, &format!("a tap at {tap}"));
        }
    }

    #[test]
    fn a_tap_in_a_later_partition_delays_across_the_quanta_around_it() {
        // 200 frames is partition one, sample 72: the contribution starts at `partition * 128` and not
        // at a block boundary, which is the arithmetic that makes partitioning at the quantum exact.
        let input = convolver_input(FRAMES_PER_QUANTUM * 6);
        let mut response = vec![0.0f32; 256];
        response[200] = 1.0;

        let out = convolve(&input, &response, false);
        let mut expected = vec![0.0f32; input.len()];

        expected[200..].copy_from_slice(&input[..input.len() - 200]);

        assert_close(&expected, &out, "a tap 200 frames in");
    }

    #[test]
    fn a_response_can_be_normalized_to_unit_energy_or_left_alone() {
        // One tap of two, so the response's energy is four: normalizing divides it by its own length in
        // the signal sense, which turns the tap into one and the convolution into the identity. Left
        // alone, the same response doubles the signal. The difference between the two runs is the whole
        // difference between a shape and a level - and the first version of this test expected half the
        // signal from the normalised one, which is what a tap of two *times* the energy would give.
        let input = convolver_input(FRAMES_PER_QUANTUM * 2);
        let mut response = vec![0.0f32; FRAMES_PER_QUANTUM];
        response[0] = 2.0;

        let normalized = convolve(&input, &response, true);
        let plain = convolve(&input, &response, false);

        let doubled: Vec<f32> = input.iter().map(|sample| sample * 2.0).collect();

        assert_close(&doubled, &plain, "unscaled");
        assert_close(&input, &normalized, "a tap of two normalized to unit energy is a tap of one");
    }

    #[test]
    fn a_two_tap_response_is_a_filter_with_memory() {
        // The first case with no closed form to hide behind: out[n] = in[n] + 0.5 * in[n - 1], computed
        // here the way anyone would and compared with what the partitions produce.
        let input = convolver_input(FRAMES_PER_QUANTUM * 4);
        let mut response = vec![0.0f32; FRAMES_PER_QUANTUM];
        response[0] = 1.0;
        response[1] = 0.5;

        let out = convolve(&input, &response, false);
        let expected: Vec<f32> = (0..input.len())
            .map(|frame| {
                if frame == 0 {
                    input[0]
                } else {
                    input[frame] + (0.5 * input[frame - 1])
                }
            })
            .collect();

        assert_close(&expected, &out, "one tap and half of the one before it");
    }

    #[test]
    fn a_response_that_runs_out_leaves_only_rounding_behind() {
        // The tail line is shifted and cleared every quantum, so a response that has finished contributes
        // nothing new - but "nothing" here is the inverse transform's own residue, which is not zero: a
        // block that should invert to a delayed copy inverts to that copy plus about a hundredth of a
        // part per million of rounding. That residue is transient rather than permanent, and the test
        // says both halves of that: small while it passes, and gone once the line has emptied.
        let mut input = convolver_input(FRAMES_PER_QUANTUM * 6);
        let mut response = vec![0.0f32; 8];
        response[3] = 1.0;

        for sample in input[FRAMES_PER_QUANTUM * 2..].iter_mut() {
            *sample = 0.0;
        }

        let out = convolve(&input, &response, false);
        let sounding = (FRAMES_PER_QUANTUM * 2) + 3;
        let emptied = FRAMES_PER_QUANTUM * 3;

        // The tap is three frames in, so the sound outlives the sound in by three frames: the input
        // stops at frame 256 and the output at 259.
        for (frame, sample) in out.iter().enumerate().skip(sounding).take(emptied - sounding) {
            assert!(
                sample.abs() < 1e-6,
                "frame {frame} holds {sample}, which is more than rounding"
            );
        }

        for (frame, sample) in out.iter().enumerate().skip(emptied) {
            assert_eq!(0.0, *sample, "frame {frame} is exact silence, the line having emptied");
        }
    }

    #[test]
    fn a_stereo_response_convolves_each_channel_with_its_own_shape() {
        // Two planes, one tap each at a different place: the left comes out three frames late and the
        // right nine, which no mono response could produce.
        let frames = FRAMES_PER_QUANTUM * 2;
        let left = convolver_input(frames);
        let right: Vec<f32> = left.iter().map(|sample| -sample).collect();
        let mut samples = Vec::with_capacity(frames * 2);

        samples.extend_from_slice(&left);
        samples.extend_from_slice(&right);

        // Two planes of `frames` each, so the left response delays by nothing and the right by nine.
        let mut response = vec![0.0f32; frames * 2];
        response[0] = 1.0;
        response[frames + 9] = 1.0;

        let mut graph = Graph::new(RATE, 2);
        let source = graph.add_node_of_buffer(frames, 2, RATE, &samples).expect("a source");
        let convolver = graph
            .add_node_of_convolver(frames, 2, RATE, &response, false)
            .expect("a convolver");

        graph.connect(source, convolver).expect("connects");
        graph.connect(convolver, DESTINATION).expect("connects");
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));

        let mut out = Vec::with_capacity(frames * 2);

        for _ in 0..2 {
            graph.render_quantum();
            out.extend_from_slice(graph.block());
        }

        for frame in 0..frames {
            let expected_left = left[frame];
            let expected_right = if frame >= 9 { right[frame - 9] } else { 0.0 };

            assert!(
                (out[frame * 2] - expected_left).abs() <= CONVOLUTION,
                "left, frame {frame}: {} for {expected_left}",
                out[frame * 2]
            );
            assert!(
                (out[(frame * 2) + 1] - expected_right).abs() <= CONVOLUTION,
                "right, frame {frame}: {} for {expected_right}",
                out[(frame * 2) + 1]
            );
        }
    }

    #[test]
    fn a_mono_response_convolves_every_channel_of_a_stereo_input() {
        // The managed node's own reading of a one-channel impulse: the same shape against both
        // channels, which is not the specification's four-way matrixing and is what a caller expects
        // from a mono response.
        let frames = FRAMES_PER_QUANTUM * 2;
        let left = convolver_input(frames);
        let right: Vec<f32> = left.iter().map(|sample| sample * 3.0).collect();
        let mut samples = Vec::with_capacity(frames * 2);

        samples.extend_from_slice(&left);
        samples.extend_from_slice(&right);

        let mut response = vec![0.0f32; FRAMES_PER_QUANTUM];
        response[4] = 1.0;

        let mut graph = Graph::new(RATE, 2);
        let source = graph.add_node_of_buffer(frames, 2, RATE, &samples).expect("a source");
        let convolver = graph
            .add_node_of_convolver(response.len(), 1, RATE, &response, false)
            .expect("a convolver");

        graph.connect(source, convolver).expect("connects");
        graph.connect(convolver, DESTINATION).expect("connects");
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));

        let mut out = Vec::with_capacity(frames * 2);

        for _ in 0..2 {
            graph.render_quantum();
            out.extend_from_slice(graph.block());
        }

        for frame in 4..frames {
            assert!(
                (out[frame * 2] - left[frame - 4]).abs() <= CONVOLUTION,
                "left, frame {frame}"
            );
            assert!(
                (out[(frame * 2) + 1] - right[frame - 4]).abs() <= CONVOLUTION * 3.0,
                "right, frame {frame}: {} for {}",
                out[(frame * 2) + 1],
                right[frame - 4]
            );
        }
    }

    #[test]
    fn an_impossible_response_is_refused() {
        let mut graph = Graph::new(RATE, 1);

        assert!(
            graph.add_node_of_convolver(0, 1, RATE, &[], true).is_none(),
            "no frames is not a response"
        );

        assert!(
            graph.add_node_of_convolver(4, 0, RATE, &[], true).is_none(),
            "and no channels is not one either"
        );

        let long = 1 + (MAX_IMPULSE_SECONDS as usize * RATE as usize);
        let samples = vec![0.0f32; long];

        assert!(
            graph.add_node_of_convolver(long, 1, RATE, &samples, true).is_none(),
            "a response past the ten seconds the node accepts is refused rather than allocated"
        );

        assert!(
            graph
                .add_node_of_convolver(4, 1, RATE, &[1.0, 0.0], true)
                .is_none(),
            "a plane shorter than the frames it claims is refused"
        );

        assert_eq!(1, graph.node_count(), "and none of them claimed a slot");
    }

    #[test]
    fn a_convolver_registered_from_the_control_side_renders_without_allocating() {
        let input = convolver_input(FRAMES_PER_QUANTUM);
        let mut response = vec![0.0f32; FRAMES_PER_QUANTUM * 2];
        response[0] = 1.0;
        response[5] = 0.5;

        let mut graph = Graph::new(RATE, 1);
        let source = graph
            .add_node_of_buffer(input.len(), 1, RATE, &input)
            .expect("a source");
        let convolver = graph
            .reserve_node_of_convolver(response.len(), 1, RATE, &response, false)
            .expect("a slot");

        graph.enqueue_connect(source, convolver);
        graph.enqueue_connect(convolver, DESTINATION);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));

        crate::alloc_probe::begin();
        graph.render_quantum();
        let allocations = crate::alloc_probe::end();

        assert_eq!(0, allocations, "the render thread allocated");
    }

    #[test]
    fn a_response_can_be_replaced_at_a_quantum_boundary() {
        // The response a convolver is given at construction is not the only one it will ever have. The
        // new one arrives as a box through the mailbox, and it starts with an empty tail rather than
        // carrying the old response's - so the second quantum is the new shape from its first sample.
        let input = convolver_input(FRAMES_PER_QUANTUM * 4);
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node_of_buffer(input.len(), 1, RATE, &input).expect("a source");
        let mut first = vec![0.0f32; FRAMES_PER_QUANTUM];
        let mut second = vec![0.0f32; FRAMES_PER_QUANTUM];

        first[0] = 1.0;
        second[7] = 1.0;

        let convolver = graph
            .add_node_of_convolver(first.len(), 1, RATE, &first, false)
            .expect("a convolver");

        graph.connect(source, convolver).expect("connects");
        graph.connect(convolver, DESTINATION).expect("connects");
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));

        graph.render_quantum();
        assert_close(&input[..FRAMES_PER_QUANTUM], graph.block(), "the first response");

        assert!(graph.set_impulse(convolver, second.len(), 1, RATE, &second, false));
        graph.render_quantum();

        let mut expected = vec![0.0f32; FRAMES_PER_QUANTUM];

        for frame in 7..FRAMES_PER_QUANTUM {
            expected[frame] = input[FRAMES_PER_QUANTUM + frame - 7];
        }

        assert_close(&expected, graph.block(), "the second response, from a fresh tail");
    }

    #[test]
    fn a_response_can_be_given_up_and_the_node_goes_dry() {
        // Removing a response is a real thing to do - the managed node's `Buffer` accepts null - and it
        // is a passthrough from the next sample, not silence and not the old response's tail.
        let input = convolver_input(FRAMES_PER_QUANTUM * 4);
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node_of_buffer(input.len(), 1, RATE, &input).expect("a source");
        let mut response = vec![0.0f32; FRAMES_PER_QUANTUM];
        response[5] = 1.0;

        let convolver = graph
            .add_node_of_convolver(response.len(), 1, RATE, &response, false)
            .expect("a convolver");

        graph.connect(source, convolver).expect("connects");
        graph.connect(convolver, DESTINATION).expect("connects");
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));

        graph.render_quantum();
        assert!(graph.clear_impulse(convolver));
        graph.render_quantum();

        assert_eq!(
            &input[FRAMES_PER_QUANTUM..FRAMES_PER_QUANTUM * 2],
            graph.block(),
            "the input itself, from the quantum the response was removed"
        );
    }

    #[test]
    fn a_response_a_node_gives_up_is_not_freed_on_the_render_thread() {
        // The one thing worse than allocating a response on the render thread is freeing one there, and
        // it is the failure this design exists to avoid: the box goes back through the mailbox and the
        // control half drops it. The allocation probe counts frees as well as allocations for exactly
        // this assertion.
        let input = convolver_input(FRAMES_PER_QUANTUM * 4);
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node_of_buffer(input.len(), 1, RATE, &input).expect("a source");
        let mut response = vec![0.0f32; FRAMES_PER_QUANTUM * 2];
        response[0] = 1.0;

        let convolver = graph
            .add_node_of_convolver(response.len(), 1, RATE, &response, false)
            .expect("a convolver");

        graph.connect(source, convolver).expect("connects");
        graph.connect(convolver, DESTINATION).expect("connects");
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        graph.render_quantum();

        assert!(graph.set_impulse(convolver, response.len(), 1, RATE, &response, false));

        crate::alloc_probe::begin();
        graph.render_quantum();
        let allocations = crate::alloc_probe::end();
        let frees = crate::alloc_probe::frees();

        assert_eq!(0, allocations, "the render thread allocated");
        assert_eq!(0, frees, "and it freed the response it put down");
    }

    #[test]
    fn an_impossible_replacement_response_is_refused() {
        let mut graph = Graph::new(RATE, 1);
        let mut response = vec![0.0f32; FRAMES_PER_QUANTUM];
        response[0] = 1.0;

        let convolver = graph
            .add_node_of_convolver(response.len(), 1, RATE, &response, false)
            .expect("a convolver");

        assert!(!graph.set_impulse(convolver, 0, 1, RATE, &[], false), "no frames");
        assert!(
            !graph.set_impulse(convolver, 128, 1, RATE, &[1.0], false),
            "a plane shorter than the frames it claims"
        );
    }

    /// A mono buffer of `frames` samples counting up from zero, at the context rate - the shape a read
    /// can be checked against because every frame is distinguishable from every other.
    fn ramp(frames: usize) -> Vec<f32> {
        (0..frames).map(|frame| frame as f32 / frames as f32).collect()
    }

    /// Runs `input` through an analyser and answers with the graph and the analyser's slot, so a test
    /// can read a meter after rendering.
    fn graph_with_analyser(input: &[f32], channels: usize, size: usize) -> (Graph, usize) {
        let mut graph = Graph::new(RATE, channels);
        let source = graph
            .add_node_of_buffer(input.len() / channels, channels, RATE, input)
            .expect("a source");
        let analyser = graph.add_node_of_analyser(size).expect("an analyser");

        graph.connect(source, analyser).expect("connects");
        graph.connect(analyser, DESTINATION).expect("connects");
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));

        (graph, analyser)
    }

    #[test]
    fn an_analyser_passes_its_input_through() {
        // The output is the input sample for sample: a meter that coloured the sound would be a bug in
        // the meter rather than a mixing decision.
        let input = ramp(FRAMES_PER_QUANTUM);
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node_of_buffer(input.len(), 1, RATE, &input).expect("a source");
        let analyser = graph.add_node_of_analyser(32).expect("an analyser");

        graph.connect(source, analyser).expect("connects");
        graph.connect(analyser, DESTINATION).expect("connects");
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        graph.render_quantum();

        assert_eq!(input, graph.block(), "the input itself");
    }

    #[test]
    fn an_analyser_keeps_the_most_recent_frames_in_order() {
        // The ring's own layout, read the way the managed `GetFloatTimeDomainData` reads it: the oldest
        // frame of the window first and the newest last, which is the order a waveform is drawn in.
        let input = ramp(FRAMES_PER_QUANTUM);
        let (mut graph, analyser) = graph_with_analyser(&input, 1, 32);

        graph.render_quantum();

        let mut read = [0.0f32; 32];

        assert!(graph.analyser_time_domain(analyser, &mut read));

        for (index, value) in read.iter().enumerate() {
            assert_eq!(
                input[FRAMES_PER_QUANTUM - 32 + index],
                *value,
                "read {index}"
            );
        }
    }

    #[test]
    fn an_analyser_records_the_average_of_its_channels() {
        // A meter shows one waveform rather than one per speaker, so the ring holds the sum divided by
        // the count - which is what a stereo signal read as mono has to be. The two channels run in
        // opposite directions so that a wrong channel, or a wrong index, cannot pass by symmetry.
        let frames = FRAMES_PER_QUANTUM;
        let left = ramp(frames);
        let right: Vec<f32> = left.iter().rev().copied().collect();
        let mut input = Vec::with_capacity(frames * 2);

        input.extend_from_slice(&left);
        input.extend_from_slice(&right);

        let (mut graph, analyser) = graph_with_analyser(&input, 2, 32);

        graph.render_quantum();

        let mut read = [0.0f32; 32];

        assert!(graph.analyser_time_domain(analyser, &mut read));

        for (index, value) in read.iter().enumerate() {
            let frame = FRAMES_PER_QUANTUM - 32 + index;
            let average = (left[frame] + right[frame]) / 2.0;

            assert!(average > 0.0, "and the average itself is not a constant");
            assert!(
                (average - value).abs() < 1e-7,
                "read {index}: {value} for {average}"
            );
        }
    }

    #[test]
    fn an_analyser_sizes_its_reads_by_its_transform() {
        let input = ramp(FRAMES_PER_QUANTUM);
        let (mut graph, analyser) = graph_with_analyser(&input, 1, 32);

        graph.render_quantum();

        let mut small = [0.0f32; 32];

        assert!(graph.analyser_time_domain(analyser, &mut small));
        assert_eq!(input[FRAMES_PER_QUANTUM - 32], small[0], "the window's oldest frame");

        assert!(graph.control().set_analyser_size(analyser, 64));

        let mut large = [0.0f32; 64];

        assert!(graph.analyser_time_domain(analyser, &mut large), "the new size reads");
        assert_eq!(input[FRAMES_PER_QUANTUM - 64], large[0], "a window twice as long");
        assert_eq!(
            input[FRAMES_PER_QUANTUM - 1],
            large[63],
            "out of the same ring, ending where the short one did"
        );

        assert!(
            !graph.control().set_analyser_size(analyser, 48),
            "which is not a power of two"
        );
        assert!(
            graph.control().set_analyser_size(analyser, 32),
            "and the old size still works"
        );
    }

    #[test]
    fn a_byte_time_read_is_centred_on_128() {
        // Silence is 128, full scale is 255, and full negative is 0 - the managed scaling, including
        // the clamp that makes an overdriven input read as full rather than wrap. The samples go at the
        // end of the quantum because the window is the most recent frames, and the quantum is silence
        // before them.
        let samples = [0.0f32, 0.5, -0.5, 1.0, -1.0, 2.0, -2.0, 0.25];
        let mut input = vec![0.0f32; FRAMES_PER_QUANTUM];

        input[FRAMES_PER_QUANTUM - samples.len()..].copy_from_slice(&samples);

        let (mut graph, analyser) = graph_with_analyser(&input, 1, 32);

        graph.render_quantum();

        let mut read = [0u8; 32];

        assert!(graph.analyser_byte_time_domain(analyser, &mut read));

        let expected: Vec<u8> = input[FRAMES_PER_QUANTUM - 32..]
            .iter()
            .map(|sample| ((128.0f32 + (127.0 * sample)) as i32).clamp(0, 255) as u8)
            .collect();

        assert_eq!(expected, read.to_vec(), "the scaling and the clamp");
    }

    #[test]
    fn an_analyser_finds_a_tone_in_its_own_bin() {
        // A sine of four cycles across a thirty-two-point window belongs in bin four, and that is the
        // one thing a spectrum has to get right before anything else about it matters.
        let size = 32;
        let frames = FRAMES_PER_QUANTUM;
        let mut input = vec![0.0f32; frames];

        for frame in 0..frames {
            let phase = 2.0 * std::f64::consts::PI * 4.0 * frame as f64 / size as f64;

            input[frame] = (phase.sin() * 0.5) as f32;
        }

        let (mut graph, analyser) = graph_with_analyser(&input, 1, size);

        graph.render_quantum();

        let mut bins = vec![0.0f32; size / 2];

        assert!(graph.analyser_frequency_data(analyser, &mut bins));

        let loudest = bins
            .iter()
            .enumerate()
            .max_by(|left, right| left.1.partial_cmp(right.1).unwrap())
            .map(|(bin, _)| bin)
            .expect("a bin");

        assert_eq!(4, loudest, "the tone's own bin, in {:?}", bins);
    }

    #[test]
    fn an_analyser_smooths_against_its_previous_read() {
        // Every read computes a fresh spectrum and then leans on the one before it, so a constant of
        // zero answers with the new reading and a constant of a half answers with the mean of the two.
        // Two different quanta make that a claim a stale spectrum cannot satisfy.
        let frames = FRAMES_PER_QUANTUM * 2;
        let mut input = ramp(frames);

        for (frame, sample) in input[FRAMES_PER_QUANTUM..].iter_mut().enumerate() {
            *sample = ((frame * 7) % 32) as f32 / 32.0;
        }

        let (mut graph, analyser) = graph_with_analyser(&input, 1, 32);

        let mut first = vec![0.0f32; 16];
        let mut second = vec![0.0f32; 16];
        let mut third = vec![0.0f32; 16];

        assert!(graph.control().set_analyser_smoothing(analyser, 0.0));
        graph.render_quantum();
        assert!(graph.analyser_frequency_data(analyser, &mut first));

        graph.render_quantum();

        assert!(graph.control().set_analyser_smoothing(analyser, 0.5));
        assert!(graph.analyser_frequency_data(analyser, &mut second));

        assert!(graph.control().set_analyser_smoothing(analyser, 0.0));
        assert!(graph.analyser_frequency_data(analyser, &mut third));

        for bin in 0..first.len() {
            // The mean is `f64` arithmetic in the node and `f32` in the reading, so the sum is taken in
            // the wider one and rounded once.
            let mean = ((0.5 * first[bin] as f64) + (0.5 * third[bin] as f64)) as f32;

            assert!(
                (mean - second[bin]).abs() < 1e-5,
                "bin {bin}: {} for a mean of {} and {}",
                second[bin],
                first[bin],
                third[bin]
            );
        }

        assert_ne!(first, third, "and the two quanta were not the same reading");
    }

    #[test]
    fn a_byte_frequency_read_scales_between_its_bounds() {
        // A byte read maps the two decibel bounds onto zero and 255, clamping outside them. The
        // smoothing is set to zero first so that the decibels compared against are the ones the byte
        // read itself computed rather than a reading that leaned on an earlier one.
        let (mut graph, analyser) = graph_with_analyser(&ramp(FRAMES_PER_QUANTUM), 1, 32);

        graph.render_quantum();

        let mut decibels = vec![0.0f32; 16];
        let mut bytes = vec![0u8; 16];

        assert!(graph.control().set_analyser_smoothing(analyser, 0.0));
        assert!(graph.control().set_analyser_decibels(analyser, -100.0, -30.0));
        assert!(graph.analyser_frequency_data(analyser, &mut decibels));
        assert!(graph.analyser_byte_frequency_data(analyser, &mut bytes));

        for (bin, value) in bytes.iter().enumerate() {
            let scaled = 255.0 * (decibels[bin] as f64 + 100.0) / 70.0;

            assert_eq!(
                (scaled as i32).clamp(0, 255) as u8,
                *value,
                "bin {bin}: {value} for {} dB",
                decibels[bin]
            );
        }
    }

    #[test]
    fn an_analyser_registered_without_a_ring_is_refused() {
        let mut graph = Graph::new(RATE, 1);
        let analyser = graph.reserve_node(NodeKind::Analyser).expect("a slot");

        assert!(graph.enqueue_connect(analyser, DESTINATION));
        graph.render_quantum();

        assert_eq!(1, graph.refused_commands(), "no ring to write into");
    }

    #[test]
    fn an_impossible_transform_size_is_refused() {
        let mut graph = Graph::new(RATE, 1);

        assert!(graph.add_node_of_analyser(0).is_none());
        assert!(graph.add_node_of_analyser(31).is_none(), "not a power of two");
        assert!(graph.add_node_of_analyser(65_536).is_none(), "past the ring");
        assert!(graph.add_node_of_analyser(32).is_some());
    }

    #[test]
    fn an_analyser_registered_from_the_control_side_renders_without_allocating() {
        let input = ramp(FRAMES_PER_QUANTUM);
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node_of_buffer(input.len(), 1, RATE, &input).expect("a source");
        let analyser = graph.reserve_node_of_analyser(2_048).expect("a slot");

        graph.enqueue_connect(source, analyser);
        graph.enqueue_connect(analyser, DESTINATION);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));

        crate::alloc_probe::begin();
        graph.render_quantum();
        let allocations = crate::alloc_probe::end();

        assert_eq!(0, allocations, "the render thread allocated");
    }

    /// What a test worklet saw when it was called, written through the state it was registered with.
    #[derive(Default)]
    struct WorkletRecorder {
        calls: usize,
        frames: usize,
        input_channels: usize,
        output_channels: usize,
        input_count: usize,
        output_count: usize,
        /// The first frame of each parameter, as it arrived.
        params_first: [f32; MAX_PARAMS_PER_NODE],
        /// The last frame of each parameter.
        params_last: [f32; MAX_PARAMS_PER_NODE],
    }

    /// A worklet that records what it was handed and writes nothing.
    unsafe extern "C" fn record_worklet(call: *const KolvirGraphWorkletCallV1) {
        // SAFETY: the test registered this callback with a recorder as its state, and nothing else
        // touches that recorder while the graph renders.
        let call = unsafe { &*call };
        let recorder = unsafe { &mut *(call.user_state as *mut WorkletRecorder) };

        recorder.calls += 1;
        recorder.frames = call.frames as usize;
        recorder.input_count = call.input_count as usize;
        recorder.output_count = call.output_count as usize;
        recorder.input_channels = unsafe { *call.input_channels } as usize;
        recorder.output_channels = unsafe { *call.output_channels } as usize;

        for param in 0..call.param_count as usize {
            // SAFETY: `param_values` is `param_count` pointers, each to `frames` values.
            let values = unsafe { *call.param_values.add(param) };

            // SAFETY: the same, for the two frames this reads out of each.
            unsafe {
                recorder.params_first[param] = *values;
                recorder.params_last[param] = *values.add(call.frames as usize - 1);
            }
        }
    }

    /// A worklet that copies every input plane to the matching output plane.
    unsafe extern "C" fn copy_worklet(call: *const KolvirGraphWorkletCallV1) {
        // SAFETY: the pointers are the node's own planes, as wide as the call says.
        let call = unsafe { &*call };

        for port in 0..call.output_count as usize {
            let channels = unsafe { *call.output_channels.add(port) } as usize;

            for channel in 0..channels {
                let from = unsafe { *call.inputs.add((port * MAX_CHANNELS_PER_PORT) + channel) };
                let to = unsafe { *call.outputs.add((port * MAX_CHANNELS_PER_PORT) + channel) };

                // SAFETY: two planes of `frames` floats, one readable and one writable, and the
                // worklet owns neither.
                unsafe {
                    std::ptr::copy_nonoverlapping(from, to, call.frames as usize);
                }
            }
        }
    }

    /// A ramp through a worklet that copies it, which is the node's pass-through claim.
    #[test]
    fn a_worklet_reads_its_input_planes_and_writes_its_output_planes() {
        let input = ramp(FRAMES_PER_QUANTUM);
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node_of_buffer(input.len(), 1, RATE, &input).expect("a source");
        let worklet = graph
            .add_node_of_worklet(copy_worklet, std::ptr::null_mut(), 1, 1, &[])
            .expect("a worklet");

        graph.connect(source, worklet).expect("connects");
        graph.connect(worklet, DESTINATION).expect("connects");
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        graph.render_quantum();

        assert_eq!(input, graph.block(), "the input, plane for plane");
    }

    /// The call's own shape: how many ports, how wide, and how many frames.
    #[test]
    fn a_worklet_is_told_its_own_shape() {
        let mut recorder = WorkletRecorder::default();
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        let worklet = graph
            .add_node_of_worklet(
                record_worklet,
                &mut recorder as *mut WorkletRecorder as *mut c_void,
                1,
                2,
                &[],
            )
            .expect("a worklet");

        graph.connect(source, worklet).expect("connects");
        graph.connect(worklet, DESTINATION).expect("connects");
        graph.render_quantum();

        assert_eq!(1, recorder.calls, "called once per quantum");
        assert_eq!(FRAMES_PER_QUANTUM, recorder.frames, "and told how many frames");
        assert_eq!(1, recorder.input_count, "one input port");
        assert_eq!(2, recorder.output_count, "two output ports");
        assert_eq!(1, recorder.input_channels, "a constant is mono");
        assert_eq!(1, recorder.output_channels, "and so is what it feeds");
        assert_eq!(0, graph.node_mut(worklet).unwrap().param_count(), "no parameters");
    }

    /// A worklet's parameters arrive as descriptor defaults, bounded by their declared ranges.
    #[test]
    fn a_worklets_parameter_is_bounded_by_its_descriptor() {
        let mut recorder = WorkletRecorder::default();
        let params = [
            KolvirWorkletParamV1 {
                default_value: 0.25,
                min_value: 0.0,
                max_value: 1.0,
                automation_rate: 0,
            },
            KolvirWorkletParamV1 {
                // A default outside its own range, which is the descriptor's bug rather than ours:
                // the managed constructor clamps it and so does this one.
                default_value: 40.0,
                min_value: -10.0,
                max_value: 10.0,
                automation_rate: 0,
            },
        ];

        let mut graph = Graph::new(RATE, 1);
        let worklet = graph
            .add_node_of_worklet(
                record_worklet,
                &mut recorder as *mut WorkletRecorder as *mut c_void,
                0,
                1,
                &params,
            )
            .expect("a worklet");

        graph.connect(worklet, DESTINATION).expect("connects");
        assert_eq!(2, graph.node_mut(worklet).unwrap().param_count(), "two parameters");
        assert!(graph.enqueue_set_value(worklet, 0, 0.75));
        assert!(graph.enqueue_set_value(worklet, 1, 1_000.0));

        graph.render_quantum();

        assert_eq!(0.75, recorder.params_first[0], "the value the caller set");
        assert_eq!(10.0, recorder.params_first[1], "and the one its range allows");
    }

    /// A k-rate parameter is one value for the whole quantum; an a-rate one moves inside it.
    #[test]
    fn a_k_rate_parameter_holds_its_value_for_the_whole_quantum() {
        let params = [
            KolvirWorkletParamV1 {
                default_value: 0.0,
                min_value: 0.0,
                max_value: 1.0,
                automation_rate: 1,
            },
            KolvirWorkletParamV1 {
                default_value: 0.0,
                min_value: 0.0,
                max_value: 1.0,
                automation_rate: 0,
            },
        ];
        let mut recorder = WorkletRecorder::default();
        let mut graph = Graph::new(RATE, 1);
        let worklet = graph
            .add_node_of_worklet(
                record_worklet,
                &mut recorder as *mut WorkletRecorder as *mut c_void,
                0,
                1,
                &params,
            )
            .expect("a worklet");

        graph.connect(worklet, DESTINATION).expect("connects");

        let end = FRAMES_PER_QUANTUM as f64 / RATE as f64;

        assert!(graph.enqueue_linear_ramp(worklet, 0, 1.0, end));
        assert!(graph.enqueue_linear_ramp(worklet, 1, 1.0, end));

        graph.render_quantum();

        assert_eq!(
            recorder.params_first[0], recorder.params_last[0],
            "a k-rate parameter is the same value all quantum"
        );
        assert_ne!(
            recorder.params_first[1], recorder.params_last[1],
            "and an a-rate one is not"
        );
    }

    /// The arena is the bound on how many ports a worklet can have, and it is checked at the call.
    #[test]
    fn a_worklet_whose_ports_do_not_fit_the_arena_is_refused() {
        let mut graph = Graph::new(RATE, 1);

        assert!(
            graph
                .add_node_of_worklet(copy_worklet, std::ptr::null_mut(), 2, 2, &[])
                .is_some(),
            "two inputs and two outputs is the arena exactly"
        );
        assert!(
            graph
                .add_node_of_worklet(copy_worklet, std::ptr::null_mut(), 3, 2, &[])
                .is_none(),
            "one more port than the arena has planes for"
        );
        assert!(
            graph
                .add_node_of_worklet(copy_worklet, std::ptr::null_mut(), 17, 0, &[])
                .is_none(),
            "and more ports than a node has, which is sixteen"
        );
    }

    /// A worklet that declares more parameters than the node's table holds is refused.
    #[test]
    fn a_worklet_with_more_parameters_than_the_table_is_refused() {
        let mut graph = Graph::new(RATE, 1);
        let params = vec![KolvirWorkletParamV1::NONE; MAX_PARAMS_PER_NODE + 1];

        assert!(
            graph
                .add_node_of_worklet(record_worklet, std::ptr::null_mut(), 0, 1, &params)
                .is_none()
        );
    }

    /// A worklet that writes nothing is silence, which is what a faulted processor renders.
    #[test]
    fn a_worklet_that_writes_nothing_renders_silence() {
        let mut recorder = WorkletRecorder::default();
        let mut graph = Graph::new(RATE, 1);
        let worklet = graph
            .add_node_of_worklet(
                record_worklet,
                &mut recorder as *mut WorkletRecorder as *mut c_void,
                0,
                1,
                &[],
            )
            .expect("a worklet");

        graph.connect(worklet, DESTINATION).expect("connects");
        graph.render_quantum();

        assert_eq!(1, recorder.calls);
        assert!(graph.block().iter().all(|sample| *sample == 0.0));
    }

    /// The call itself allocates nothing: the planes and the parameter pointers are the node's, and
    /// the three small arrays are on this frame.
    #[test]
    fn the_walk_calls_a_worklet_without_allocating() {
        let mut recorder = WorkletRecorder::default();
        let mut graph = Graph::new(RATE, 1);
        let worklet = graph
            .add_node_of_worklet(
                copy_worklet,
                &mut recorder as *mut WorkletRecorder as *mut c_void,
                1,
                1,
                &[KolvirWorkletParamV1::NONE],
            )
            .expect("a worklet");

        graph.connect(worklet, DESTINATION).expect("connects");
        graph.render_quantum();

        crate::alloc_probe::begin();
        graph.render_quantum();
        let allocated = crate::alloc_probe::end();
        let freed = crate::alloc_probe::frees();

        assert_eq!(0, allocated, "a worklet call allocated");
        assert_eq!(0, freed, "and freed");
    }

    /// A mono stream source in a mono graph, started, with `frames` of a ramp written into its ring.
    fn stream_with(frames: usize, channels: usize, source_rate: u32, rate: u32) -> (Graph, usize) {
        let mut graph = Graph::new(rate, channels);
        let stream = graph
            .add_node_of_stream(channels, source_rate, 0, false)
            .expect("a stream");

        graph.connect(stream, DESTINATION).expect("connects");
        assert!(graph.start_stream(stream, 0.0));

        if frames > 0 {
            let samples = ramp(frames * channels);

            assert_eq!(frames * channels, graph.write_stream(stream, &samples));
        }

        (graph, stream)
    }

    #[test]
    fn a_stream_plays_the_frames_its_caller_wrote() {
        let input = ramp(FRAMES_PER_QUANTUM);
        let (mut graph, _) = stream_with(FRAMES_PER_QUANTUM, 1, RATE, RATE);

        graph.render_quantum();

        assert_eq!(input, graph.block(), "the frames, in order");
    }

    #[test]
    fn a_stream_that_runs_dry_plays_what_it_has_and_counts_it() {
        // The stated trade: when the decoder is behind, the walk plays what it has, leaves the rest
        // silent and counts it - and it does not wait, which is the whole reason the ring exists.
        let input = ramp(200);
        let (mut graph, stream) = stream_with(200, 1, RATE, RATE);

        graph.render_quantum();
        assert_eq!(
            &input[..FRAMES_PER_QUANTUM],
            graph.block(),
            "the first quantum, full"
        );

        graph.render_quantum();

        let block = graph.block();
        let data = graph.stream(stream).expect("a stream");

        assert_eq!(
            input[FRAMES_PER_QUANTUM..],
            block[..72],
            "the seventy-two frames that were left"
        );
        assert!(
            block[72..].iter().all(|sample| *sample == 0.0),
            "and silence after"
        );
        assert_eq!(1, data.underruns(), "one quantum ran dry");
        assert!(data.buffering(), "and the source says so");
    }

    #[test]
    fn a_stream_at_another_rate_is_interpolated_like_a_buffer() {
        // The plan's rule: a 48 kHz stream in a 44.1 kHz context must land on the same samples a 48 kHz
        // buffer does. The two nodes differ in where their samples come from, not in what they do with
        // them - so this compares them rather than a hand-written expectation.
        let source_rate = 48_000;
        let frames = 4096;
        let input = ramp(frames);

        let mut streamed = Graph::new(RATE, 1);
        let stream = streamed
            .add_node_of_stream(1, source_rate, 0, false)
            .expect("a stream");

        streamed.connect(stream, DESTINATION).expect("connects");
        assert!(streamed.start_stream(stream, 0.0));
        assert_eq!(frames, streamed.write_stream(stream, &input));

        let mut buffered = Graph::new(RATE, 1);
        let buffer = buffered
            .add_node_of_buffer(frames, 1, source_rate, &input)
            .expect("a buffer");

        buffered.connect(buffer, DESTINATION).expect("connects");
        assert!(buffered.start_source(buffer, 0.0, 0.0, 0.0));

        for quantum in 0..4 {
            streamed.render_quantum();
            buffered.render_quantum();

            assert_eq!(
                buffered.block(),
                streamed.block(),
                "quantum {quantum} of a resampled stream"
            );
        }
    }

    #[test]
    fn a_stream_ends_at_its_last_frame_and_is_counted_once() {
        // The end is the caller's to declare, because the end of a stream is a read that returned
        // nothing: until then a source with an empty ring is starved rather than finished.
        let (mut graph, stream) = stream_with(FRAMES_PER_QUANTUM, 1, RATE, RATE);

        assert!(graph.mark_stream_input_ended(stream));

        graph.render_quantum();
        graph.render_quantum();
        graph.render_quantum();

        assert_eq!(1, graph.ended(), "an end, reported once");

        let data = graph.stream(stream).expect("a stream");
        let block = graph.block();

        assert!(data.finished(), "and the source knows it");
        assert!(
            block.iter().all(|sample| *sample == 0.0),
            "a finished source is silence"
        );
    }

    #[test]
    fn a_seek_plays_silence_until_the_caller_has_refilled() {
        // A seek is a command the caller performs: the walk plays silence while it is in flight, and
        // adopts the frame the caller finished on.
        let mut graph = Graph::new(RATE, 1);
        let stream = graph
            .add_node_of_stream(1, RATE, 0, false)
            .expect("a stream");

        graph.connect(stream, DESTINATION).expect("connects");
        assert!(graph.start_stream(stream, 0.0));
        assert_eq!(
            FRAMES_PER_QUANTUM,
            graph.write_stream(stream, &ramp(FRAMES_PER_QUANTUM))
        );

        graph.render_quantum();
        assert_eq!(ramp(FRAMES_PER_QUANTUM), graph.block(), "the first quantum");

        assert!(graph.seek_stream(stream, 100));

        graph.render_quantum();
        assert!(
            graph.block().iter().all(|sample| *sample == 0.0),
            "the refill is silence"
        );

        // The caller seeks its decoder and renumbers the ring, then writes what it read.
        assert!(graph.finish_stream_seek(stream, 100));

        let after = ramp(FRAMES_PER_QUANTUM);

        assert_eq!(FRAMES_PER_QUANTUM, graph.write_stream(stream, &after));

        graph.render_quantum();

        assert_eq!(after, graph.block(), "and then the frame it asked for");
        assert_eq!(
            100 + FRAMES_PER_QUANTUM as i64,
            graph.stream(stream).expect("a stream").played(),
            "a quantum on from where the seek landed"
        );
    }

    #[test]
    fn a_paused_stream_advances_nothing() {
        let input = ramp(FRAMES_PER_QUANTUM * 2);
        let mut graph = Graph::new(RATE, 1);
        let stream = graph
            .add_node_of_stream(1, RATE, 0, false)
            .expect("a stream");

        graph.connect(stream, DESTINATION).expect("connects");
        assert!(graph.start_stream(stream, 0.0));
        assert_eq!(input.len(), graph.write_stream(stream, &input));

        graph.render_quantum();
        assert!(graph.pause_stream(stream, true));

        let played = graph.stream(stream).expect("a stream").played();

        graph.render_quantum();
        assert!(
            graph.block().iter().all(|sample| *sample == 0.0),
            "a paused source is silence"
        );
        assert_eq!(
            played,
            graph.stream(stream).expect("a stream").played(),
            "and it did not advance"
        );

        assert!(graph.resume_stream(stream));
        graph.render_quantum();

        assert_eq!(
            &input[FRAMES_PER_QUANTUM..],
            graph.block(),
            "it carries on where it stopped"
        );
    }

    #[test]
    fn a_looping_stream_asks_to_wrap_when_its_pass_is_fed() {
        // The wrap is the caller's to perform, because the seek is: the crate says when and counts it.
        let mut graph = Graph::new(RATE, 1);
        let stream = graph
            .add_node_of_stream(1, RATE, FRAMES_PER_QUANTUM as i64, true)
            .expect("a stream");

        graph.connect(stream, DESTINATION).expect("connects");
        assert!(graph.start_stream(stream, 0.0));
        assert_eq!(
            FRAMES_PER_QUANTUM,
            graph.write_stream(stream, &ramp(FRAMES_PER_QUANTUM))
        );

        assert!(
            graph.wants_stream_wrap(stream),
            "the whole pass has been fed"
        );

        assert!(graph.wrapped_stream(stream));

        let data = graph.stream(stream).expect("a stream");

        assert_eq!(1, data.wraps(), "counted");
        assert_eq!(0, data.decoded_this_pass(), "and the pass starts again");
        assert!(!graph.wants_stream_wrap(stream));
    }

    #[test]
    fn a_stereo_stream_keeps_its_channels_apart() {
        // A rate that resamples, and two planes that differ: a reader that took interleaved frames for
        // contiguous per-channel samples would mix left into right here.
        let source_rate = 48_000;
        let frames = 256;
        let mut interleaved = vec![0.0f32; frames * 2];

        for frame in 0..frames {
            interleaved[frame * 2] = 1.0;
            interleaved[(frame * 2) + 1] = -1.0;
        }

        let mut graph = Graph::new(RATE, 2);
        let stream = graph
            .add_node_of_stream(2, source_rate, 0, false)
            .expect("a stream");

        graph.connect(stream, DESTINATION).expect("connects");
        assert!(graph.start_stream(stream, 0.0));
        assert_eq!(
            frames,
            graph.write_stream(stream, &interleaved),
            "frames, not samples"
        );

        graph.render_quantum();

        let block = graph.block();

        for frame in 0..FRAMES_PER_QUANTUM {
            assert_eq!(1.0, block[frame * 2], "left, frame {frame}");
            assert_eq!(-1.0, block[(frame * 2) + 1], "right, frame {frame}");
        }
    }

    #[test]
    fn a_stream_registered_without_a_ring_is_refused() {
        let mut graph = Graph::new(RATE, 1);
        let stream = graph.reserve_node(NodeKind::StreamSource).expect("a slot");

        assert!(graph.enqueue_connect(stream, DESTINATION));
        graph.render_quantum();

        assert_eq!(1, graph.refused_commands(), "no ring to read from");
    }

    #[test]
    fn the_walk_reads_a_stream_without_allocating() {
        let mut graph = Graph::new(RATE, 1);
        let stream = graph
            .add_node_of_stream(1, RATE, 0, false)
            .expect("a stream");

        graph.connect(stream, DESTINATION).expect("connects");
        assert!(graph.start_stream(stream, 0.0));
        assert_eq!(
            FRAMES_PER_QUANTUM * 4,
            graph.write_stream(stream, &ramp(FRAMES_PER_QUANTUM * 4))
        );

        graph.render_quantum();

        crate::alloc_probe::begin();
        graph.render_quantum();
        let allocated = crate::alloc_probe::end();
        let freed = crate::alloc_probe::frees();

        assert_eq!(0, allocated, "the walk allocated reading a stream");
        assert_eq!(0, freed, "and freed");
    }

    #[test]
    fn a_cycle_through_a_delay_is_accepted_and_fed_back_a_quantum_late() {
        // The delay is what makes a loop legal: gain -> delay -> gain, with the delay's own output
        // going into the delay again. The walk emits the gain first, so the gain reads what the delay
        // produced a quantum ago - which is why the first quantum is silent and the second is not.
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        let gain = graph.add_node(NodeKind::Gain);
        let delay = graph.add_node_of_config(
            NodeKind::Delay,
            Config::delay(FRAMES_PER_QUANTUM as f32 / RATE as f32),
        );

        graph.enqueue_set_value(gain, 0, 0.5);
        graph.enqueue_set_value(delay, 0, FRAMES_PER_QUANTUM as f32 / RATE as f32);

        assert!(graph.enqueue_connect(source, gain));
        assert!(graph.enqueue_connect(gain, delay));
        assert!(graph.enqueue_connect(delay, gain), "the edge that closes the loop");
        assert!(graph.enqueue_connect(delay, DESTINATION));

        graph.render_quantum();
        assert_eq!(0.0, graph.block()[0], "an empty line feeds back nothing");
        assert_eq!(0, graph.refused_commands());

        graph.render_quantum();
        assert_eq!(0.5, graph.block()[0], "then the gain's own half");

        graph.render_quantum();
        assert_eq!(0.5, graph.block()[0], "and the same again, one quantum behind");

        graph.render_quantum();
        assert_eq!(0.75, graph.block()[0], "then the loop starts to build");
    }

    #[test]
    fn a_cycle_with_nothing_to_break_it_is_refused() {
        let mut graph = Graph::new(RATE, 1);
        let first = graph.add_node(NodeKind::Gain);
        let second = graph.add_node(NodeKind::Gain);
        let source = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));

        assert!(graph.enqueue_connect(source, first));
        assert!(graph.enqueue_connect(first, second));
        assert!(graph.enqueue_connect(second, first), "which would close the loop");

        graph.render_quantum();

        assert_eq!(1, graph.refused_commands(), "refused at the boundary");
    }

    #[test]
    fn a_cycle_whose_only_latency_is_two_hops_away_is_still_refused() {
        // The delay has to be *on* the loop. A delay feeding a node that feeds back into it is fine;
        // the same delay on a different branch is not, because the loop still has nowhere to read from.
        let mut graph = Graph::new(RATE, 1);
        let first = graph.add_node(NodeKind::Gain);
        let second = graph.add_node(NodeKind::Gain);
        let delay = graph.add_node_of_config(
            NodeKind::Delay,
            Config::delay(FRAMES_PER_QUANTUM as f32 / RATE as f32),
        );

        assert!(graph.enqueue_connect(first, delay), "the delay, but off the loop");
        assert!(graph.enqueue_connect(first, second));
        assert!(graph.enqueue_connect(second, first));

        graph.render_quantum();

        assert_eq!(1, graph.refused_commands(), "the loop between the two gains has no delay in it");
    }

    #[test]
    fn the_destination_limits_at_full_scale() {
        let mut loud = graph_with_gain(4.0);
        loud.render_quantum();

        assert!(
            loud.block().iter().all(|sample| *sample == 1.0),
            "a destination is a limiter, as the managed one is"
        );

        let mut inverted = Graph::new(RATE, 1);
        let source = inverted.add_node(NodeKind::Constant);
        assert!(inverted.start_source(source, 0.0, 0.0, 0.0));
        inverted.connect(source, DESTINATION).expect("connects");
        inverted.node_mut(source).unwrap().param_mut(0).unwrap().set_intrinsic(-3.0);
        inverted.render_quantum();

        assert!(
            inverted.block().iter().all(|sample| *sample == -1.0),
            "and it limits in both directions"
        );
    }

    fn graph_with_filter(filter_type: FilterType) -> Graph {
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));
        let filter = graph.add_node(NodeKind::Biquad);

        graph.connect(source, filter).expect("connects");
        graph.connect(filter, DESTINATION).expect("connects");

        graph.node_mut(source).unwrap().param_mut(0).unwrap().set_intrinsic(1.0);
        graph.set_filter_type(filter, filter_type);

        graph
    }

    #[test]
    fn a_lowpass_reaches_its_inputs_dc_value_once_settled() {
        // A constant source is DC; a low-pass passes DC at unity once its state has settled, and it
        // cannot have settled inside a single 128-frame quantum at 350 Hz - so this only holds if
        // the filter's history survives between quanta.
        let mut graph = graph_with_filter(FilterType::Lowpass);

        crate::alloc_probe::begin();

        for _ in 0..4 {
            graph.render_quantum();
        }

        let allocated = crate::alloc_probe::end();

        let settled = *graph.block().last().unwrap();
        assert!(
            (settled - 1.0).abs() < 1e-3,
            "a settled low-pass passes DC at unity, got {settled}"
        );
        assert_eq!(allocated, 0, "the filter allocated while rendering");
    }

    #[test]
    fn a_highpass_removes_the_dc_it_is_given() {
        let mut graph = graph_with_filter(FilterType::Highpass);

        // 32 quanta is 85 ms, ~94 decay time constants at 350 Hz with Q = 1 - long enough for the
        // step transient to be gone. A third of a second of decay would not fit in four quanta
        // (that measurement is what corrected this test's first tolerance).
        for _ in 0..32 {
            graph.render_quantum();
        }

        let settled = *graph.block().last().unwrap();
        assert!(
            settled.abs() < 1e-6,
            "a settled high-pass rejects DC, got {settled}"
        );
    }

    #[test]
    fn the_silent_start_of_every_filter_is_silence() {
        for filter_type in [
            FilterType::Lowpass,
            FilterType::Highpass,
            FilterType::Bandpass,
            FilterType::Lowshelf,
            FilterType::Highshelf,
            FilterType::Peaking,
            FilterType::Notch,
            FilterType::Allpass,
        ] {
            let mut graph = graph_with_filter(filter_type);

            graph.render_quantum();

            // Fresh state means the first output is the first input times b0 alone, and every
            // response has a finite coefficient set - so nothing may be NaN or infinite.
            for sample in graph.block() {
                assert!(sample.is_finite(), "{filter_type:?} produced {sample}");
            }
        }
    }

    #[test]
    fn the_walk_mixes_a_fan_in() {
        let mut graph = Graph::new(RATE, 1);

        let first = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(first, 0.0, 0.0, 0.0));
        let second = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(second, 0.0, 0.0, 0.0));
        let gain_node = graph.add_node(NodeKind::Gain);

        for source in [first, second] {
            graph.node_mut(source).unwrap().param_mut(0).unwrap().set_intrinsic(0.25);
            graph.connect(source, gain_node).expect("connects");
        }

        graph.connect(gain_node, DESTINATION).expect("connects");
        graph.node_mut(gain_node).unwrap().param_mut(0).unwrap().set_intrinsic(0.5);

        graph.render_quantum();

        for sample in graph.block() {
            assert_eq!(*sample, 0.25, "two 0.25 sources summed, then halved");
        }
    }

    #[test]
    fn a_ramp_is_resolved_per_frame_by_the_graph() {
        let mut graph = graph_with_gain(1.0);
        let gain_node = 2;

        {
            let gain = graph.node_mut(gain_node).unwrap().param_mut(0).unwrap();
            gain.set_value_at_time(0.0, 0.0);
            gain.linear_ramp_to_value_at_time(1.0, 128.0 / RATE as f64);
        }

        graph.render_quantum();

        for frame in 0..FRAMES_PER_QUANTUM {
            assert_eq!(graph.block()[frame], frame as f32 / 128.0, "frame {frame}");
        }

        graph.render_quantum();

        for sample in graph.block() {
            assert_eq!(*sample, 1.0, "the second quantum is past the ramp");
        }
    }

    #[test]
    fn a_mono_source_reaches_every_channel_of_a_stereo_destination() {
        let mut graph = Graph::new(RATE, 2);
        let source = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));

        graph.node_mut(source).unwrap().param_mut(0).unwrap().set_intrinsic(0.75);
        graph.connect(source, DESTINATION).expect("connects");

        graph.render_quantum();

        for frame in 0..FRAMES_PER_QUANTUM {
            assert_eq!(graph.block()[frame * 2], 0.75, "left at frame {frame}");
            assert_eq!(graph.block()[(frame * 2) + 1], 0.75, "right at frame {frame}");
        }
    }

    #[test]
    fn a_node_that_never_reaches_the_destination_is_not_rendered() {
        let mut graph = graph_with_gain(0.5);
        let orphan = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(orphan, 0.0, 0.0, 0.0));

        graph.node_mut(orphan).unwrap().param_mut(0).unwrap().set_intrinsic(1000.0);
        graph.render_quantum();

        assert_eq!(graph.block()[0], 0.5, "the orphan contributes nothing");
    }

    #[test]
    fn connecting_after_a_render_rewalks_the_graph() {
        let mut graph = Graph::new(RATE, 1);
        let source = graph.add_node(NodeKind::Constant);
        assert!(graph.start_source(source, 0.0, 0.0, 0.0));

        graph.node_mut(source).unwrap().param_mut(0).unwrap().set_intrinsic(0.5);
        graph.render_quantum();
        assert_eq!(graph.block()[0], 0.0, "nothing is connected yet");

        graph.connect(source, DESTINATION).expect("connects");
        graph.render_quantum();
        assert_eq!(graph.block()[0], 0.5, "the new edge is walked");
    }

    #[test]
    fn rendering_and_rewalking_do_not_allocate() {
        let mut graph = graph_with_gain(0.5);

        // Render once so the walk has happened, then connect and render again: the second render
        // rebuilds the order, which is the place a `Vec` would grow if it were going to.
        graph.render_quantum();

        let extra = graph.add_node(NodeKind::Gain);
        graph.connect(extra, DESTINATION).expect("connects");

        crate::alloc_probe::begin();
        graph.render_quantum();
        let allocations = crate::alloc_probe::end();

        assert_eq!(allocations, 0, "the render thread allocated");
    }

    #[test]
    fn a_self_edge_is_refused() {
        let mut graph = Graph::new(RATE, 1);
        let gain_node = graph.add_node(NodeKind::Gain);

        assert!(graph.connect(gain_node, gain_node).is_err());
        assert!(graph.connect(0, 2).is_err(), "an index that does not exist");
    }

    #[test]
    fn rendering_a_buffer_is_frame_exact() {
        let mut graph = graph_with_gain(0.5);
        let mut out = vec![0.0f32; 512];

        graph.render(&mut out, 512).expect("renders");

        assert_eq!(out.len(), 512 * graph.channels());

        for sample in out {
            assert_eq!(sample, 0.5);
        }

        assert_eq!(graph.frames_rendered(), 512);
    }

    #[test]
    fn a_partial_quantum_is_refused() {
        let mut graph = graph_with_gain(0.5);
        let mut out = vec![0.0f32; 100];

        assert!(graph.render(&mut out, 100).is_err());
    }
}
