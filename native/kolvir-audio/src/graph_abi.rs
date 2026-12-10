//! The C ABI for the native graph, in the shape the engine's already has: a `size`-versioned options
//! struct on the way in, an opaque handle, nodes named by index rather than by pointer, and a return
//! code that says which argument was wrong.
//!
//! Indices rather than pointers is a deliberate difference from the engine's `*mut Engine`: a graph's
//! node list grows, and a pointer into a `Vec` that later reallocates is a use-after-free waiting for
//! a caller to keep a stale copy. An index is also what an edge is, so the two spellings agree.

use std::os::raw::c_void;
use std::slice;

use crate::graph::stream::StreamData;
use crate::graph::{
    Config, Control, FilterType, Graph, KolvirGraphWorkletCallV1, KolvirWorkletParamV1, NodeKind,
    MAX_CHANNELS_PER_PORT, MAX_IIR_TAPS,
};
use crate::wavetable::Waveform;

/// The graph's construction arguments.
#[repr(C)]
pub struct KolvirGraphOptionsV1 {
    /// `size_of::<KolvirGraphOptionsV1>()`. A caller smaller than this is refused.
    pub size: u32,
    pub sample_rate: u32,
    pub channels: u32,
    /// How many nodes the graph may ever hold, the destination included. Zero asks for the default.
    pub node_capacity: u32,
}

/// `GainNode`: one parameter, `gain`.
pub const KOLVIR_NODE_GAIN: u32 = 0;

/// `ConstantSourceNode`: one parameter, `offset`.
pub const KOLVIR_NODE_CONSTANT: u32 = 1;

/// `BiquadFilterNode`: four parameters - frequency, detune, Q, gain - and a response.
pub const KOLVIR_NODE_BIQUAD: u32 = 2;

/// `ChannelSplitterNode`: one N-channel input, N mono outputs.
pub const KOLVIR_NODE_SPLITTER: u32 = 3;

/// `ChannelMergerNode`: N mono inputs, one N-channel output.
pub const KOLVIR_NODE_MERGER: u32 = 4;

/// `StereoPannerNode`: one parameter - pan - and a stereo pair whatever arrives.
pub const KOLVIR_NODE_PANNER: u32 = 5;

/// `DelayNode`: one parameter - a delay time in seconds - and a line whose length is a construction
/// argument rather than a constant.
pub const KOLVIR_NODE_DELAY: u32 = 6;

/// `IIRFilterNode`: no parameters, and coefficients that arrive with the node rather than in a command.
pub const KOLVIR_NODE_IIR: u32 = 7;

/// `WaveShaperNode`: a transfer curve the caller may replace while the graph runs.
pub const KOLVIR_NODE_WAVE_SHAPER: u32 = 8;

/// `DynamicsCompressorNode`: five k-rate parameters and an algorithm that is ours rather than the
/// specification's.
pub const KOLVIR_NODE_COMPRESSOR: u32 = 9;

/// `AudioBufferSourceNode`: no input, a buffer that arrives with the node, and a clock.
///
/// No entry point takes it: a source is added by `kolvir_graph_add_buffer_source`, which has the buffer
/// that `kolvir_graph_add_node` has no way to carry. It is here so the constants are one list rather
/// than one list with a hole in it.
#[allow(dead_code)]
pub const KOLVIR_NODE_BUFFER_SOURCE: u32 = 10;

/// `OscillatorNode`: no input, a band-limited table the caller chooses, and the same clock a source
/// has.
///
/// As with a buffer source, no entry point takes the bare kind: a wave is a table the graph builds,
/// which `kolvir_graph_add_oscillator` is the entry point that has.
#[allow(dead_code)]
pub const KOLVIR_NODE_OSCILLATOR: u32 = 11;

/// `ConvolverNode`: one input, one output, and an impulse response that arrives with the node.
///
/// `kolvir_graph_add_node` accepts it, because a convolver with no response is a dry passthrough
/// rather than a broken node - which is what the managed one is before its `Buffer` is given.
/// `kolvir_graph_add_convolver` is the entry point that also carries a response.
pub const KOLVIR_NODE_CONVOLVER: u32 = 12;

/// `AnalyserNode`: one input, one output, and a ring the caller reads between quanta.
///
/// `kolvir_graph_add_node` accepts it, because an analyser with no ring still passes its input
/// through - `kolvir_graph_add_analyser` is the entry point that also gives it a transform.
pub const KOLVIR_NODE_ANALYSER: u32 = 13;

/// A worklet: the application's own processing, called back with its own ports and parameters.
///
/// No entry point takes the bare kind. A worklet without a callback is a node that renders silence for
/// ever, and the shape of its ports is the caller's - so `kolvir_graph_add_worklet` is the only entry
/// point that can build one, and it carries all of it.
#[allow(dead_code)]
pub const KOLVIR_NODE_WORKLET: u32 = 14;

/// A stream source: a ring its caller fills from a decoder.
///
/// No entry point takes the bare kind, for the same reason a buffer source's is not: a stream without a
/// ring has nowhere to read from, and the ring's shape is the decoder's. `kolvir_graph_add_stream_source`
/// is the entry point that has both.
#[allow(dead_code)]
pub const KOLVIR_NODE_STREAM_SOURCE: u32 = 15;

/// The return codes every entry point uses.
const OK: i32 = 0;
const INVALID_ARGUMENT: i32 = -1;
const REFUSED: i32 = -2;

fn node_kind(kind: u32) -> Option<NodeKind> {
    match kind {
        KOLVIR_NODE_GAIN => Some(NodeKind::Gain),
        KOLVIR_NODE_CONSTANT => Some(NodeKind::Constant),
        KOLVIR_NODE_BIQUAD => Some(NodeKind::Biquad),
        KOLVIR_NODE_SPLITTER => Some(NodeKind::Splitter),
        KOLVIR_NODE_MERGER => Some(NodeKind::Merger),
        KOLVIR_NODE_PANNER => Some(NodeKind::Panner),
        KOLVIR_NODE_DELAY => Some(NodeKind::Delay),
        KOLVIR_NODE_IIR => Some(NodeKind::Iir),
        KOLVIR_NODE_WAVE_SHAPER => Some(NodeKind::WaveShaper),
        KOLVIR_NODE_COMPRESSOR => Some(NodeKind::Compressor),
        // A convolver without a response passes its input through, which is a legal node rather than a
        // broken one - so this one is nameable here, and the impulse is what
        // `kolvir_graph_add_convolver` adds.
        KOLVIR_NODE_CONVOLVER => Some(NodeKind::Convolver),
        // An analyser without a ring still passes its input through, so this one is nameable too, and
        // `kolvir_graph_add_analyser` is what gives it something to read.
        KOLVIR_NODE_ANALYSER => Some(NodeKind::Analyser),
        // A source needs its buffer, which `kolvir_graph_add_buffer_source` is the only entry point
        // that has, so naming it here would be a node with nothing to play.
        _ => None,
    }
}

/// The control half a pointer names, or None when it names nothing.
///
/// # Safety
/// `control` must be null or a pointer [`kolvir_graph_control`] returned from a live graph.
unsafe fn demand<'a>(control: *mut Control) -> Option<&'a Control> {
    if control.is_null() {
        return None;
    }

    // SAFETY: the caller promises this is a control pointer from a live graph. A shared reference is
    // right rather than a unique one: every method behind it takes `&self`, and the render thread
    // holds one at the same time.
    Some(unsafe { &*control })
}

/// Creates an empty graph: one destination node at index 0, and nothing else.
///
/// # Safety
/// `options` must point to a readable `KolvirGraphOptionsV1`, or be null.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_create(options: *const KolvirGraphOptionsV1) -> *mut Graph {
    if options.is_null() {
        return std::ptr::null_mut();
    }

    let options = unsafe { &*options };

    if (options.size as usize) < std::mem::size_of::<KolvirGraphOptionsV1>() {
        return std::ptr::null_mut();
    }

    let channels = options.channels as usize;

    if channels == 0 || channels > MAX_CHANNELS_PER_PORT || options.sample_rate == 0 {
        return std::ptr::null_mut();
    }

    let capacity = if options.node_capacity == 0 {
        crate::graph::DEFAULT_NODE_CAPACITY
    } else {
        options.node_capacity as usize
    };

    Box::into_raw(Box::new(Graph::with_capacity(options.sample_rate, channels, capacity)))
}

/// The application thread's half of a graph.
///
/// Every entry point that changes a graph takes this rather than the graph, because the two halves are
/// touched by two threads: the render thread owns the nodes, the planes, the walk and the block, and
/// this owns the queue and the slot counter. Taking a reference to one while the other thread uses the
/// other is a reference to disjoint memory, which is what makes mutating a rendering graph sound
/// rather than lucky.
///
/// The lifetime rule is the graph's: a control pointer is valid until `kolvir_graph_destroy`, and no
/// thread may be inside either half when that happens. Stopping the render thread first is the
/// caller's job, and is what the engine's `kolvir_stop` does.
///
/// # Safety
/// `graph` must be a live graph pointer, or null.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_control(graph: *mut Graph) -> *mut Control {
    if graph.is_null() {
        return std::ptr::null_mut();
    }

    // The field is a pointer to the control half's own allocation, so reading it is all this does.
    unsafe { (*graph).control_pointer() }
}

/// Destroys a graph. Null is a no-op, so a failed create needs no branch.
///
/// # Safety
/// `graph` must be a pointer this module returned and not already destroyed.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_destroy(graph: *mut Graph) {
    if !graph.is_null() {
        drop(unsafe { Box::from_raw(graph) });
    }
}

/// The destination's index, which is always 0 and is here so a caller need not know that.
///
/// # Safety
/// `graph` must be a live graph pointer, or null.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_destination(graph: *mut Graph) -> i32 {
    if graph.is_null() {
        INVALID_ARGUMENT
    } else {
        0
    }
}

/// Adds a node and returns its slot, which becomes valid at the next quantum boundary.
///
/// `width` is how many ports a splitter or a merger is built with, and `max_delay` is how long a delay
/// line is in seconds - the upper bound of its one parameter. Both are ignored by every other kind, and
/// a caller that passes neither gets a node built one port wide with no delay at all.
///
/// A delay's memory is allocated here, on the calling thread, and not at the boundary: the render
/// thread may not allocate, and a line is far too large to reserve for every slot in the graph.
///
/// # Safety
/// `control` must be a pointer [`kolvir_graph_control`] returned, and the graph it belongs to must be
/// live.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_add_node(
    control: *mut Control,
    kind: u32,
    width: u32,
    max_delay: f32,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    let Some(kind) = node_kind(kind) else {
        return INVALID_ARGUMENT;
    };

    if !max_delay.is_finite() || max_delay < 0.0 {
        return INVALID_ARGUMENT;
    }

    let config = Config {
        width: width as usize,
        max_delay,
        ..Config::plain()
    };

    match control.reserve(kind, config) {
        Some(slot) => slot as i32,
        None => REFUSED,
    }
}

/// Gives up a node and returns the slot it held for the next registration.
///
/// The node stops rendering at the next quantum boundary, every edge to or from it goes with it, and
/// the slot comes back to the next `add` - which is what a voice needs, because it makes one stream
/// source per playback. Retiring a slot twice is not an error; retiring one the graph never had is.
///
/// # Safety
/// `control` must be a pointer [`kolvir_graph_control`] returned, and the graph it belongs to must be
/// live.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_retire_node(control: *mut Control, node: u32) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if node as usize >= control.node_capacity() {
        return INVALID_ARGUMENT;
    }

    if control.retire_node(node as usize) {
        OK
    } else {
        REFUSED
    }
}

/// Adds an `IIRFilterNode` whose coefficients arrive with it, and returns its slot.
///
/// The coefficients are copied here, on the calling thread, and normalized by `a0` - the managed
/// constructor's own division, done once rather than per sample. Between one and twenty of each are
/// accepted, and `a0` may not be zero.
///
/// # Safety
/// `control` must be a pointer [`kolvir_graph_control`] returned, and each pointer must name at least
/// as many readable `f64`s as its count says - or be null, which is only allowed when the count is zero
/// and is then refused.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_add_iir(
    control: *mut Control,
    feedforward: *const f64,
    feedforward_count: u32,
    feedback: *const f64,
    feedback_count: u32,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    let feeds = feedforward_count as usize;
    let backs = feedback_count as usize;

    if feeds == 0
        || backs == 0
        || feeds > MAX_IIR_TAPS
        || backs > MAX_IIR_TAPS
        || feedforward.is_null()
        || feedback.is_null()
    {
        return INVALID_ARGUMENT;
    }

    // SAFETY: the caller promises each pointer names at least its count of readable doubles, and the
    // counts are inside the maximum above.
    let feedforward = unsafe { std::slice::from_raw_parts(feedforward, feeds) };
    let feedback = unsafe { std::slice::from_raw_parts(feedback, backs) };

    match control.reserve_iir(feedforward, feedback) {
        Some(slot) => slot as i32,
        None => REFUSED,
    }
}

/// Gives a wave shaper a new curve, which takes effect at the next quantum boundary.
///
/// A curve has at least two entries - the value for -1 and the value for +1 - and the input is clamped
/// into that range before it is read, so a curve is a mapping rather than a periodic function. The
/// curve is copied; the caller may free its own array before this returns.
///
/// # Safety
/// `control` must be a pointer [`kolvir_graph_control`] returned, and `curve` must name at least
/// `length` readable `f32`s, or be null when the length is zero.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_set_curve(
    control: *mut Control,
    node: i32,
    curve: *const f32,
    length: u32,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    let length = length as usize;

    if node < 0 || curve.is_null() || length < 2 {
        return INVALID_ARGUMENT;
    }

    // SAFETY: the caller promises `length` readable floats behind the pointer, and the length is
    // positive - the upper bound is the caller's memory, which is what the promise covers.
    let curve = unsafe { std::slice::from_raw_parts(curve, length) };

    if control.set_curve(node as usize, curve) {
        OK
    } else {
        REFUSED
    }
}

/// Adds a buffer source playing `samples`, and returns its slot.
///
/// The samples are planar - `channels` planes of `frames` samples each, one plane after another - and
/// the buffer's own sample rate travels with them, because a clip from a 44.1 kHz file is resampled to
/// the context here rather than by the caller. The graph copies them and owns the copy for its whole
/// life, so the caller may free its own array as soon as this returns.
///
/// The buffer decides the node's output width: a two-channel buffer is a stereo source, which is what
/// stops a stereo clip from playing into one plane and then out of both speakers.
///
/// # Safety
/// `control` must be a pointer [`kolvir_graph_control`] returned, and `samples` must name at least
/// `frames * channels` readable `f32`s.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_add_buffer_source(
    control: *mut Control,
    channels: u32,
    frames: u32,
    sample_rate: u32,
    samples: *const f32,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    let (channels, frames) = (channels as usize, frames as usize);

    if samples.is_null()
        || channels == 0
        || frames == 0
        || channels > MAX_CHANNELS_PER_PORT
        || sample_rate == 0
    {
        return INVALID_ARGUMENT;
    }

    let Some(count) = channels.checked_mul(frames) else {
        return INVALID_ARGUMENT;
    };

    // SAFETY: the caller promises `count` readable floats behind the pointer, and the counts are the
    // ones it gave.
    let samples = unsafe { std::slice::from_raw_parts(samples, count) };

    match control.reserve_source(frames, channels, sample_rate, samples) {
        Some(slot) => slot as i32,
        None => REFUSED,
    }
}

/// Starts a buffer source at `when`, from `offset` seconds into its buffer, for `duration` seconds.
///
/// A duration of zero plays to the end, and a start that arrives after one has already happened is
/// ignored: a source is started once.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_start_source(
    control: *mut Control,
    node: i32,
    when: f64,
    offset: f64,
    duration: f64,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if node < 0 {
        return INVALID_ARGUMENT;
    }

    if control.start_source(node as usize, when, offset, duration) {
        OK
    } else {
        REFUSED
    }
}

/// Stops a buffer source at `when`. A stop is not an end and raises nothing.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_stop_source(control: *mut Control, node: i32, when: f64) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if node < 0 {
        return INVALID_ARGUMENT;
    }

    if control.stop_source(node as usize, when) {
        OK
    } else {
        REFUSED
    }
}

/// Makes a buffer source repeat, or stop repeating.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_set_loop(control: *mut Control, node: i32, enabled: u32) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if node < 0 {
        return INVALID_ARGUMENT;
    }

    if control.set_loop(node as usize, enabled != 0) {
        OK
    } else {
        REFUSED
    }
}

/// Sets a buffer source's loop region, both points in seconds into the buffer.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_set_loop_points(
    control: *mut Control,
    node: i32,
    start: f64,
    end: f64,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if node < 0 {
        return INVALID_ARGUMENT;
    }

    if control.set_loop_points(node as usize, start, end) {
        OK
    } else {
        REFUSED
    }
}

/// How many buffer sources have played to the end of their buffer by themselves.
///
/// The managed node raises an `Ended` event after the walk. A native graph has no application callback
/// inside the render region, so it counts instead and this is how a caller finds out.
///
/// # Safety
/// `graph` must be a live graph pointer, or null.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_ended(graph: *mut Graph) -> u64 {
    if graph.is_null() {
        0
    } else {
        unsafe { (*graph).ended() }
    }
}

/// The gain reduction one node's compressor is applying, in decibels - zero or negative.
///
/// A reading rather than a parameter, and the one thing about a compressor an application shows: the
/// number under a meter. It is zero for a node that does not compress, which is the same answer a
/// compressor that is not reducing gives.
///
/// # Safety
/// `graph` must be a live graph pointer, or null.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_reduction(graph: *mut Graph, node: u32) -> f32 {
    if graph.is_null() {
        return 0.0;
    }

    match unsafe { (*graph).node(node as usize) } {
        Some(found) => found.reduction(),
        None => 0.0,
    }
}

/// Whether one node's recursive filter has diverged and been silenced.
///
/// The note is sticky: it is set the first time the filter produces a non-finite sample, and it stays
/// set, so an application that polls this reads one fault rather than one per quantum. A filter that
/// is reconfigured does not clear it - the node it was is the node that broke.
///
/// # Safety
/// `graph` must be a live graph pointer, or null.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_iir_faulted(graph: *mut Graph, node: u32) -> u32 {
    if graph.is_null() {
        return 0;
    }

    match unsafe { (*graph).node(node as usize) } {
        Some(found) if found.iir_faulted() => 1,
        _ => 0,
    }
}

/// Takes the note that one node ended, and returns whether it had one.
///
/// [`kolvir_graph_ended`] is the tally; this is which node, which is what an application needs,
/// because the note is what its `Ended` event is raised from. The note is taken rather than read, so a
/// second call for the same end returns zero unless the node ended again.
///
/// # Safety
/// `graph` must be a live graph pointer, or null.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_take_ended(graph: *mut Graph, node: u32) -> i32 {
    if graph.is_null() {
        return 0;
    }

    if unsafe { (*graph).take_ended(node as usize) } {
        1
    } else {
        0
    }
}

/// Adds an oscillator playing one of the standard waveforms, and returns its slot.
///
/// The waveform is the managed `OscillatorType`'s own value for it, and `Custom` is not one of them:
/// a custom waveform is Fourier coefficients, which travel through
/// [`kolvir_node_set_periodic_wave`].
///
/// The bank is built here, on the calling thread, and kept by the graph for its whole life: the
/// render thread may not allocate, and a bank is ninety kilobytes rather than a number. The four
/// standard waveforms are built once each and shared, so a second oscillator of one costs nothing.
///
/// # Safety
/// `control` must be a pointer [`kolvir_graph_control`] returned, and the graph it belongs to must be
/// live.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_add_oscillator(control: *mut Control, waveform: u32) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    let Some(waveform) = Waveform::from_u32(waveform) else {
        return INVALID_ARGUMENT;
    };

    match control.reserve_oscillator(waveform) {
        Some(slot) => slot as i32,
        None => REFUSED,
    }
}

/// Asks an oscillator to play one of the standard waveforms, at the next quantum boundary.
///
/// The phase it has reached is kept, so a change of type is a change of shape rather than a restart.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_set_oscillator_wave(
    control: *mut Control,
    node: i32,
    waveform: u32,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if node < 0 {
        return INVALID_ARGUMENT;
    }

    let Some(waveform) = Waveform::from_u32(waveform) else {
        return INVALID_ARGUMENT;
    };

    if control.set_oscillator_wave(node as usize, waveform) {
        OK
    } else {
        REFUSED
    }
}

/// Asks an oscillator to play a waveform given as Fourier coefficients, at the next quantum boundary.
///
/// The coefficients are the specification's: one cosine and one sine amplitude per harmonic, index
/// zero the DC term, which is ignored. Between two and `MAX_PARTIALS + 1` of each are accepted - the
/// first harmonic at least, because a wave with none has no shape at all. They are copied, and the
/// tables are built here rather than on the render thread.
///
/// `normalize` is the flag the wave was built with. A wave scaled to unit energy sounds at the level its
/// peak allows; one that is not sounds at the level its coefficients named, which is what a caller summing
/// oscillators asked for.
///
/// # Safety
/// `control` must be a live control pointer, and each pointer must name at least `length` readable
/// `f32`s.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_set_periodic_wave(
    control: *mut Control,
    node: i32,
    real: *const f32,
    imag: *const f32,
    length: u32,
    normalize: u32,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    let length = length as usize;

    if node < 0 || real.is_null() || imag.is_null() || length < 2 {
        return INVALID_ARGUMENT;
    }

    // SAFETY: the caller promises `length` readable floats behind each pointer, and the length is
    // positive - the upper bound is the caller's memory, which is what the promise covers.
    let real = unsafe { slice::from_raw_parts(real, length) };
    let imag = unsafe { slice::from_raw_parts(imag, length) };

    if control.set_periodic_wave(node as usize, real, imag, normalize != 0) {
        OK
    } else {
        REFUSED
    }
}

/// Adds a convolver playing `samples` as its impulse response, and returns its slot.
///
/// The response is planar - `channels` planes of `frames` samples each - and its own rate travels with
/// it only to bound its length: a response is refused past ten seconds, which is the managed node's
/// own limit, because its partitions are megabytes and the specification's unlimited length is a way to
/// run out of memory. More than two channels is accepted and only the first two are used, which is what
/// the managed node does with a third-channel buffer.
///
/// The partitions are transformed here, on the calling thread: the render thread may not allocate, and
/// the transform of a response is the one piece of a convolver that is not realtime.
///
/// # Safety
/// `control` must be a pointer [`kolvir_graph_control`] returned, and `samples` must name at least
/// `frames * channels` readable `f32`s.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_add_convolver(
    control: *mut Control,
    channels: u32,
    frames: u32,
    sample_rate: u32,
    samples: *const f32,
    normalize: u32,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    let (channels, frames) = (channels as usize, frames as usize);

    if samples.is_null() || channels == 0 || frames == 0 || sample_rate == 0 {
        return INVALID_ARGUMENT;
    }

    let Some(count) = channels.checked_mul(frames) else {
        return INVALID_ARGUMENT;
    };

    // SAFETY: the caller promises `count` readable floats behind the pointer, and the counts are the
    // ones it gave.
    let samples = unsafe { slice::from_raw_parts(samples, count) };

    match control.reserve_convolver(frames, channels, sample_rate, samples, normalize != 0) {
        Some(slot) => slot as i32,
        None => REFUSED,
    }
}

/// Asks a convolver to convolve with a new impulse response, which takes effect at the next quantum
/// boundary.
///
/// The partitions are transformed here, on the calling thread; the box they travel in goes to the
/// render thread and the response the node was using comes back to be freed here - freeing one on the
/// render thread is the one thing worse than allocating one.
///
/// # Safety
/// `control` must be a live control pointer, and `samples` must name at least `frames * channels`
/// readable `f32`s.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_set_impulse(
    control: *mut Control,
    node: i32,
    channels: u32,
    frames: u32,
    sample_rate: u32,
    samples: *const f32,
    normalize: u32,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    let (channels, frames) = (channels as usize, frames as usize);

    if node < 0 || samples.is_null() || channels == 0 || frames == 0 || sample_rate == 0 {
        return INVALID_ARGUMENT;
    }

    let Some(count) = channels.checked_mul(frames) else {
        return INVALID_ARGUMENT;
    };

    // SAFETY: the caller promises `count` readable floats behind the pointer, and the counts are the
    // ones it gave.
    let samples = unsafe { slice::from_raw_parts(samples, count) };

    if control.set_impulse(
        node as usize,
        frames,
        channels,
        sample_rate,
        samples,
        normalize != 0,
    ) {
        OK
    } else {
        REFUSED
    }
}

/// Asks a convolver to give up its impulse response and pass its input through again.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_clear_impulse(control: *mut Control, node: i32) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if node < 0 {
        return INVALID_ARGUMENT;
    }

    if control.clear_impulse(node as usize) {
        OK
    } else {
        REFUSED
    }
}

/// Claims a node slot for an analyser whose transform takes `size` points.
///
/// The ring and the transform are allocated here; a read computes the spectrum on the calling thread,
/// which is what keeps a transform off the render thread. `size` must be a power of two between
/// `ANALYSER_MIN_SIZE` and `ANALYSER_CAPACITY`.
///
/// # Safety
/// `control` must be a pointer [`kolvir_graph_control`] returned from a live graph.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_add_analyser(control: *mut Control, size: u32) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    match control.reserve_analyser(size as usize) {
        Some(slot) => slot as i32,
        None => REFUSED,
    }
}

/// Changes how many points an analyser's transform takes, keeping the ring it has.
///
/// The frames the ring already holds are reused, so a window grown this way reads the frames before the
/// change - which is what makes a size change a change of the meter rather than of the sound.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_set_analyser_size(
    control: *mut Control,
    node: i32,
    size: u32,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if node < 0 {
        return INVALID_ARGUMENT;
    }

    if control.set_analyser_size(node as usize, size as usize) {
        OK
    } else {
        REFUSED
    }
}

/// Sets how much of an analyser's previous reading carries into the next, between zero and one.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_set_analyser_smoothing(
    control: *mut Control,
    node: i32,
    smoothing: f64,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if node < 0 {
        return INVALID_ARGUMENT;
    }

    if control.set_analyser_smoothing(node as usize, smoothing) {
        OK
    } else {
        REFUSED
    }
}

/// Sets the two decibels a byte frequency read maps onto zero and onto 255.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_set_analyser_decibels(
    control: *mut Control,
    node: i32,
    min_decibels: f64,
    max_decibels: f64,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if node < 0 {
        return INVALID_ARGUMENT;
    }

    if control.set_analyser_decibels(node as usize, min_decibels, max_decibels) {
        OK
    } else {
        REFUSED
    }
}

/// Copies an analyser's most recent frames, oldest first, and answers with how many.
///
/// This is a read and not a command: a meter that waited for a quantum boundary would be showing the
/// sound of a millisecond ago, and the ring is written in a way a concurrent read is allowed to see.
///
/// # Safety
/// `destination` must name at least `length` writable floats.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_analyser_time_domain(
    graph: *mut Graph,
    node: i32,
    destination: *mut f32,
    length: u32,
) -> i32 {
    if graph.is_null() || node < 0 {
        return INVALID_ARGUMENT;
    }

    let graph = unsafe { &*graph };
    let index = node as usize;
    let Some(size) = graph.analyser_size(index) else {
        return INVALID_ARGUMENT;
    };

    if destination.is_null() || (length as usize) < size {
        return INVALID_ARGUMENT;
    }

    let destination = unsafe { slice::from_raw_parts_mut(destination, size) };

    if graph.analyser_time_domain(index, destination) {
        size as i32
    } else {
        REFUSED
    }
}

/// Copies an analyser's most recent frames as bytes centred on 128, and answers with how many.
///
/// # Safety
/// `destination` must name at least `length` writable bytes.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_analyser_byte_time_domain(
    graph: *mut Graph,
    node: i32,
    destination: *mut u8,
    length: u32,
) -> i32 {
    if graph.is_null() || node < 0 {
        return INVALID_ARGUMENT;
    }

    let graph = unsafe { &*graph };
    let index = node as usize;
    let Some(size) = graph.analyser_size(index) else {
        return INVALID_ARGUMENT;
    };

    if destination.is_null() || (length as usize) < size {
        return INVALID_ARGUMENT;
    }

    let destination = unsafe { slice::from_raw_parts_mut(destination, size) };

    if graph.analyser_byte_time_domain(index, destination) {
        size as i32
    } else {
        REFUSED
    }
}

/// Copies an analyser's spectrum in decibels, computing it first, and answers with how many bins.
///
/// # Safety
/// `destination` must name at least `length` writable floats.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_analyser_frequency_data(
    graph: *mut Graph,
    node: i32,
    destination: *mut f32,
    length: u32,
) -> i32 {
    if graph.is_null() || node < 0 {
        return INVALID_ARGUMENT;
    }

    let graph = unsafe { &*graph };
    let index = node as usize;
    let Some(size) = graph.analyser_size(index) else {
        return INVALID_ARGUMENT;
    };

    let bins = size / 2;

    if destination.is_null() || (length as usize) < bins {
        return INVALID_ARGUMENT;
    }

    let destination = unsafe { slice::from_raw_parts_mut(destination, bins) };

    if graph.analyser_frequency_data(index, destination) {
        bins as i32
    } else {
        REFUSED
    }
}

/// Copies an analyser's spectrum as bytes between its decibel bounds, and answers with how many bins.
///
/// # Safety
/// `destination` must name at least `length` writable bytes.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_analyser_byte_frequency_data(
    graph: *mut Graph,
    node: i32,
    destination: *mut u8,
    length: u32,
) -> i32 {
    if graph.is_null() || node < 0 {
        return INVALID_ARGUMENT;
    }

    let graph = unsafe { &*graph };
    let index = node as usize;
    let Some(size) = graph.analyser_size(index) else {
        return INVALID_ARGUMENT;
    };

    let bins = size / 2;

    if destination.is_null() || (length as usize) < bins {
        return INVALID_ARGUMENT;
    }

    let destination = unsafe { slice::from_raw_parts_mut(destination, bins) };

    if graph.analyser_byte_frequency_data(index, destination) {
        bins as i32
    } else {
        REFUSED
    }
}

/// Claims a node slot for the application's own processing: a function the walk calls once per quantum.
///
/// This is the port's one callback. `process` is the caller's code, `state` is handed back to it
/// untouched on every call, and the parameters are the descriptors it declared - copied here, because
/// the array is the caller's memory and may be freed the moment this returns.
///
/// A worklet's ports are laid out as wide as a port can be, so `input_ports + output_ports` may be at
/// most `MAX_PORT_PLANES / MAX_CHANNELS_PER_PORT` - two inputs and two outputs. That is the graph's
/// arena rather than a decision about worklets: every slot's planes exist from construction, because the
/// render thread may not allocate one.
///
/// # Safety
/// `control` must be a pointer [`kolvir_graph_control`] returned from a live graph; `process` must be a
/// function that is safe to call on the render thread with the state it is given; and `params` must name
/// at least `param_count` readable descriptors.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_add_worklet(
    control: *mut Control,
    process: Option<unsafe extern "C" fn(*const KolvirGraphWorkletCallV1)>,
    state: *mut c_void,
    input_ports: u32,
    output_ports: u32,
    param_count: u32,
    params: *const KolvirWorkletParamV1,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    let Some(process) = process else {
        return INVALID_ARGUMENT;
    };

    let count = param_count as usize;

    if count > 0 && params.is_null() {
        return INVALID_ARGUMENT;
    }

    // SAFETY: the caller promises `count` readable descriptors behind the pointer.
    let params = unsafe { slice::from_raw_parts(params, count) };

    match control.reserve_worklet(
        process,
        state,
        input_ports as usize,
        output_ports as usize,
        params,
    ) {
        Some(slot) => slot as i32,
        None => REFUSED,
    }
}

/// Connects one node's output port to another's input port.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_add_stream_source(
    control: *mut Control,
    channels: u32,
    source_rate: u32,
    loop_frames: i64,
    looping: u32,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    match control.reserve_stream_source(channels as usize, source_rate, loop_frames, looping != 0) {
        Some(slot) => slot as i32,
        None => REFUSED,
    }
}

/// Appends interleaved frames to a stream source's ring, and answers with how many it took.
///
/// Fewer than offered means the ring is full, which is a caller that read ahead further than half a
/// second. This is the only entry point in the ABI that a thread other than the control half's is
/// meant to call: a decoder's own thread, at whatever moment its read returns.
///
/// # Safety
/// `graph` must be a live graph pointer, and `samples` must name at least `frames * channels` readable
/// `f32`s.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_stream_write(
    graph: *mut Graph,
    node: i32,
    samples: *const f32,
    frames: u32,
) -> i32 {
    if graph.is_null() || node < 0 || samples.is_null() || frames == 0 {
        return INVALID_ARGUMENT;
    }

    let graph = unsafe { &*graph };
    let Some(data) = graph.stream(node as usize) else {
        return INVALID_ARGUMENT;
    };

    let count = frames as usize * data.ring().channels();

    // SAFETY: the caller promises `count` readable floats behind the pointer.
    let samples = unsafe { slice::from_raw_parts(samples, count) };

    graph.write_stream(node as usize, samples) as i32
}

/// How many frames a stream source's ring would take, which is the bound on reading ahead.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_stream_free_frames(graph: *mut Graph, node: i32) -> i64 {
    if graph.is_null() || node < 0 {
        return 0;
    }

    match unsafe { &*graph }.stream(node as usize) {
        Some(data) => data.ring().free_frames(),
        None => 0,
    }
}

/// How many frames a stream source's ring holds waiting to be read.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_stream_available_frames(graph: *mut Graph, node: i32) -> i64 {
    if graph.is_null() || node < 0 {
        return 0;
    }

    match unsafe { &*graph }.stream(node as usize) {
        Some(data) => data.ring().available_frames(),
        None => 0,
    }
}

/// How many frames a stream source's ring holds, which is the most it can ever read ahead by.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_stream_capacity_frames(graph: *mut Graph, node: i32) -> i64 {
    if graph.is_null() || node < 0 {
        return 0;
    }

    match unsafe { &*graph }.stream(node as usize) {
        Some(data) => data.ring().capacity_frames() as i64,
        None => 0,
    }
}

/// Starts a stream source at `when`, in context seconds.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_stream_start(graph: *mut Graph, node: i32, when: f64) -> i32 {
    transition(graph, node, |graph, node| graph.start_stream(node, when))
}

/// Stops a stream source at `when`, which is not an end and raises nothing.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_stream_stop(graph: *mut Graph, node: i32, when: f64) -> i32 {
    transition(graph, node, |graph, node| graph.stop_stream(node, when))
}

/// Continues a stream source that was stopped, from where it stopped.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_stream_resume(graph: *mut Graph, node: i32) -> i32 {
    transition(graph, node, |graph, node| graph.resume_stream(node))
}

/// Pauses a stream source, or resumes it without a stop.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_stream_set_paused(
    graph: *mut Graph,
    node: i32,
    paused: u32,
) -> i32 {
    transition(graph, node, |graph, node| {
        graph.pause_stream(node, paused != 0)
    })
}

/// Chooses whether a stream source wraps at the end of its input instead of ending.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_stream_set_loop(
    graph: *mut Graph,
    node: i32,
    looping: u32,
) -> i32 {
    transition(graph, node, |graph, node| {
        graph.set_stream_loop(node, looping != 0)
    })
}

/// Asks a stream source to move to `frame` of its own timeline, which the caller then performs.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_stream_seek(graph: *mut Graph, node: i32, frame: i64) -> i32 {
    transition(graph, node, |graph, node| graph.seek_stream(node, frame))
}

/// Finishes the seek the caller performed, renumbering the ring to the frame it asked for.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_stream_finish_seek(
    graph: *mut Graph,
    node: i32,
    frame: i64,
) -> i32 {
    transition(graph, node, |graph, node| {
        graph.finish_stream_seek(node, frame)
    })
}

/// Marks a stream source's input as spent, which is how a pass that ran dry ends.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_stream_mark_input_ended(graph: *mut Graph, node: i32) -> i32 {
    transition(graph, node, |graph, node| {
        graph.mark_stream_input_ended(node)
    })
}

/// Records that a stream source's decoder failed, which ends the sound with a reason.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_stream_fault(graph: *mut Graph, node: i32) -> i32 {
    transition(graph, node, |graph, node| graph.fail_stream(node))
}

/// Records that the caller has wrapped a looping stream back to its start.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_stream_wrapped(graph: *mut Graph, node: i32) -> i32 {
    transition(graph, node, |graph, node| graph.wrapped_stream(node))
}

/// Whether a looping stream source's whole pass has been fed, so the caller should wrap it.
///
/// The caller checks that there is room for another block first: a wrap refilled behind the tail is a
/// continuous junction, and one that ran out of room first is the gap it exists to remove.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_stream_wants_wrap(graph: *mut Graph, node: i32) -> i32 {
    if graph.is_null() || node < 0 {
        return 0;
    }

    if unsafe { &*graph }.wants_stream_wrap(node as usize) {
        1
    } else {
        0
    }
}

/// The frames a stream source has played, in its own timeline, and what its meters read.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_stream_frames_played(graph: *mut Graph, node: i32) -> i64 {
    read_stream(graph, node, |data| data.played())
}

/// How many quanta a stream source played silence for want of frames.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_stream_underruns(graph: *mut Graph, node: i32) -> i64 {
    read_stream(graph, node, |data| data.underruns())
}

/// How many times a stream source has been wrapped by its caller.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_stream_wraps(graph: *mut Graph, node: i32) -> i64 {
    read_stream(graph, node, |data| data.wraps())
}

/// Whether the last quantum a stream source rendered played silence for want of frames.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_stream_buffering(graph: *mut Graph, node: i32) -> i32 {
    if graph.is_null() || node < 0 {
        return 0;
    }

    match unsafe { &*graph }.stream(node as usize) {
        Some(data) if data.buffering() => 1,
        _ => 0,
    }
}

/// Applies one transport change to one stream source, and answers with the crate's return code.
fn transition<F>(graph: *mut Graph, node: i32, apply: F) -> i32
where
    F: FnOnce(&Graph, usize) -> bool,
{
    if graph.is_null() || node < 0 {
        return INVALID_ARGUMENT;
    }

    // SAFETY: the caller promises a live graph pointer; every one of these changes is an atomic one
    // thread writes, so a shared reference is all it needs.
    let graph = unsafe { &*graph };

    if apply(graph, node as usize) {
        OK
    } else {
        INVALID_ARGUMENT
    }
}

/// Reads one number off a stream source, or zero for a slot that is not one.
fn read_stream<F>(graph: *mut Graph, node: i32, read: F) -> i64
where
    F: FnOnce(&StreamData) -> i64,
{
    if graph.is_null() || node < 0 {
        return 0;
    }

    match unsafe { &*graph }.stream(node as usize) {
        Some(data) => read(data),
        None => 0,
    }
}

/// Connects one node's output port to another's input port.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_connect(
    control: *mut Control,
    source: i32,
    source_port: i32,
    destination: i32,
    destination_port: i32,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if source < 0 || destination < 0 || source_port < 0 || destination_port < 0 {
        return INVALID_ARGUMENT;
    }

    if control.connect(
        source as usize,
        source_port as usize,
        destination as usize,
        destination_port as usize,
    ) {
        OK
    } else {
        REFUSED
    }
}

/// Removes one edge between two node ports.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_disconnect(
    control: *mut Control,
    source: i32,
    source_port: i32,
    destination: i32,
    destination_port: i32,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if source < 0 || destination < 0 || source_port < 0 || destination_port < 0 {
        return INVALID_ARGUMENT;
    }

    if control.disconnect(
        source as usize,
        source_port as usize,
        destination as usize,
        destination_port as usize,
    ) {
        OK
    } else {
        REFUSED
    }
}

/// Chooses how a node decides its own width, as the managed `ChannelCountMode`'s value.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_set_channel_count(
    control: *mut Control,
    node: i32,
    mode: u32,
    count: u32,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if node < 0 {
        return INVALID_ARGUMENT;
    }

    let Some(mode) = crate::graph::ChannelCountMode::from_u32(mode) else {
        return INVALID_ARGUMENT;
    };

    if count == 0 || count as usize > MAX_CHANNELS_PER_PORT {
        return INVALID_ARGUMENT;
    }

    if control.set_channel_count(node as usize, mode, count as usize) {
        OK
    } else {
        REFUSED
    }
}

/// Chooses how a node mixes what arrives: `0` for speakers, `1` for discrete.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_set_interpretation(
    control: *mut Control,
    node: i32,
    interpretation: u32,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if node < 0 {
        return INVALID_ARGUMENT;
    }

    let Some(interpretation) = crate::graph::Interpretation::from_u32(interpretation) else {
        return INVALID_ARGUMENT;
    };

    if control.set_interpretation(node as usize, interpretation) {
        OK
    } else {
        REFUSED
    }
}

/// Sets a parameter's value as soon as the render thread sees it, which is what an assignment to
/// `AudioParam.Value` does.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_set_value(
    control: *mut Control,
    node: i32,
    param: u32,
    value: f32,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if node < 0 {
        return INVALID_ARGUMENT;
    }

    if control.set_value(node as usize, param as usize, value) {
        OK
    } else {
        REFUSED
    }
}

/// Steps a parameter to a value at a time and holds it.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_set_value_at_time(
    control: *mut Control,
    node: i32,
    param: u32,
    value: f32,
    time: f64,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if node < 0 {
        return INVALID_ARGUMENT;
    }

    if control.set_value_at(node as usize, param as usize, value, time) {
        OK
    } else {
        REFUSED
    }
}

/// Ramps a parameter to a value at a time, from where the value would otherwise be.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_linear_ramp_to_value_at_time(
    control: *mut Control,
    node: i32,
    param: u32,
    value: f32,
    time: f64,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if node < 0 {
        return INVALID_ARGUMENT;
    }

    if control.linear_ramp(node as usize, param as usize, value, time) {
        OK
    } else {
        REFUSED
    }
}

/// Approaches a parameter's value exponentially from where it would otherwise be, from a time.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_set_target_at_time(
    control: *mut Control,
    node: i32,
    param: u32,
    value: f32,
    time: f64,
    time_constant: f64,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if node < 0 {
        return INVALID_ARGUMENT;
    }

    if control.set_target(node as usize, param as usize, value, time, time_constant) {
        OK
    } else {
        REFUSED
    }
}

/// Follows a value curve over a window, then holds its last sample.
///
/// The samples are copied into a box the control half keeps for the graph's whole life, because the
/// curve is read for as long as its event is in force and the value after the window is still its last
/// sample. An event is a fixed record; this is how a variable-length one travels.
///
/// # Safety
/// `control` must be a live control pointer, and `samples` must name `count` readable `f32`s.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_set_value_curve(
    control: *mut Control,
    node: i32,
    param: u32,
    samples: *const f32,
    count: u32,
    time: f64,
    duration: f64,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if node < 0 || samples.is_null() {
        return INVALID_ARGUMENT;
    }

    if count < 2 {
        return REFUSED;
    }

    let values = unsafe { slice::from_raw_parts(samples, count as usize) };

    if control.set_value_curve(node as usize, param as usize, values, time, duration) {
        OK
    } else {
        REFUSED
    }
}

/// Ramps a parameter geometrically to a value at a time, from where the value would otherwise be.
///
/// A ramp whose value in force is zero or of the opposite sign is undefined, so it is refused rather
/// than turned into a NaN: the render thread has nobody to throw at.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_exponential_ramp_to_value_at_time(
    control: *mut Control,
    node: i32,
    param: u32,
    value: f32,
    time: f64,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if node < 0 {
        return INVALID_ARGUMENT;
    }

    if control.exponential_ramp(node as usize, param as usize, value, time) {
        OK
    } else {
        REFUSED
    }
}

/// Forgets a parameter's events at or after a time, leaving the segment in force before it.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_cancel_scheduled_values(
    control: *mut Control,
    node: i32,
    param: u32,
    time: f64,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if node < 0 {
        return INVALID_ARGUMENT;
    }

    if control.cancel_scheduled_values(node as usize, param as usize, time) {
        OK
    } else {
        REFUSED
    }
}

/// Forgets a parameter's events at or after a time and freezes the value it had reached there.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_cancel_and_hold(
    control: *mut Control,
    node: i32,
    param: u32,
    time: f64,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if node < 0 {
        return INVALID_ARGUMENT;
    }

    if control.cancel_and_hold(node as usize, param as usize, time) {
        OK
    } else {
        REFUSED
    }
}

/// Renders `frames` frames into `out`, interleaved, advancing the graph's clock by the same amount.
///
/// # Safety
/// `out` must point to `frames * channels` writable floats.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_render(graph: *mut Graph, out: *mut f32, frames: u32) -> i32 {
    if graph.is_null() || out.is_null() || frames == 0 {
        return INVALID_ARGUMENT;
    }

    let graph = unsafe { &mut *graph };
    let channels = graph.channels();
    let out = unsafe { slice::from_raw_parts_mut(out, frames as usize * channels) };

    match graph.render(out, frames as usize) {
        Ok(()) => OK,
        Err(_) => REFUSED,
    }
}

/// How many channels the destination mixes, so a caller can size its buffer.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_channels(graph: *mut Graph) -> u32 {
    if graph.is_null() {
        return 0;
    }

    unsafe { (*graph).channels() as u32 }
}

/// Chooses a biquad's response, by the managed `BiquadFilterType`'s value.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_set_filter_type(
    control: *mut Control,
    node: i32,
    filter_type: u32,
) -> i32 {
    let Some(control) = demand(control) else {
        return INVALID_ARGUMENT;
    };

    if node < 0 {
        return INVALID_ARGUMENT;
    }

    let Some(filter_type) = FilterType::from_u32(filter_type) else {
        return INVALID_ARGUMENT;
    };

    if control.set_filter_type(node as usize, filter_type) {
        OK
    } else {
        REFUSED
    }
}

/// How many commands have been dropped because the queue was full.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_dropped_commands(control: *mut Control) -> u64 {
    match demand(control) {
        Some(control) => control.dropped(),
        None => 0,
    }
}

/// How many commands are waiting for the render thread.
///
/// # Safety
/// `control` must be a live control pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_pending_commands(control: *mut Control) -> u32 {
    match demand(control) {
        Some(control) => control.pending() as u32,
        None => 0,
    }
}

/// Commands the render thread refused because the graph was not in a state to apply them.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_refused_commands(graph: *mut Graph) -> u64 {
    if graph.is_null() {
        return 0;
    }

    unsafe { (*graph).refused_commands() }
}

/// Unused, and kept out of the header: the ABI carries no `void*` yet, and this is what keeps the
/// import list honest if that changes.
#[allow(dead_code)]
type Unused = *mut c_void;
