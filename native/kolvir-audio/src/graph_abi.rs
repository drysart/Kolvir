//! The C ABI for the native graph, in the shape the engine's already has: a `size`-versioned options
//! struct on the way in, an opaque handle, nodes named by index rather than by pointer, and a return
//! code that says which argument was wrong.
//!
//! Indices rather than pointers is a deliberate difference from the engine's `*mut Engine`: a graph's
//! node list grows, and a pointer into a `Vec` that later reallocates is a use-after-free waiting for
//! a caller to keep a stale copy. An index is also what an edge is, so the two spellings agree.

use std::os::raw::c_void;
use std::slice;

use crate::graph::{FilterType, Graph, NodeKind, MAX_CHANNELS_PER_PORT};

/// The graph's construction arguments.
#[repr(C)]
pub struct KolvirGraphOptionsV1 {
    /// `size_of::<KolvirGraphOptionsV1>()`. A caller smaller than this is refused.
    pub size: u32,
    pub sample_rate: u32,
    pub channels: u32,
}

/// `GainNode`: one parameter, `gain`.
pub const KOLVIR_NODE_GAIN: u32 = 0;

/// `ConstantSourceNode`: one parameter, `offset`.
pub const KOLVIR_NODE_CONSTANT: u32 = 1;

/// `BiquadFilterNode`: four parameters - frequency, detune, Q, gain - and a response.
pub const KOLVIR_NODE_BIQUAD: u32 = 2;

/// The return codes every entry point uses.
const OK: i32 = 0;
const INVALID_ARGUMENT: i32 = -1;
const REFUSED: i32 = -2;

fn node_kind(kind: u32) -> Option<NodeKind> {
    match kind {
        KOLVIR_NODE_GAIN => Some(NodeKind::Gain),
        KOLVIR_NODE_CONSTANT => Some(NodeKind::Constant),
        KOLVIR_NODE_BIQUAD => Some(NodeKind::Biquad),
        _ => None,
    }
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

    Box::into_raw(Box::new(Graph::new(options.sample_rate, channels)))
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

/// Adds a node and returns its index, or a negative code.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_add_node(graph: *mut Graph, kind: u32) -> i32 {
    if graph.is_null() {
        return INVALID_ARGUMENT;
    }

    let Some(kind) = node_kind(kind) else {
        return INVALID_ARGUMENT;
    };

    let graph = unsafe { &mut *graph };

    graph.add_node(kind) as i32
}

/// Connects one node's output to another's input.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_graph_connect(graph: *mut Graph, source: i32, destination: i32) -> i32 {
    if graph.is_null() || source < 0 || destination < 0 {
        return INVALID_ARGUMENT;
    }

    let graph = unsafe { &mut *graph };

    match graph.connect(source as usize, destination as usize) {
        Ok(()) => OK,
        Err(_) => REFUSED,
    }
}

/// Sets a parameter's value in force before anything is scheduled on it, which is what an assignment
/// to `AudioParam.Value` does when no automation is pending.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_set_value(
    graph: *mut Graph,
    node: i32,
    param: u32,
    value: f32,
) -> i32 {
    if graph.is_null() || node < 0 {
        return INVALID_ARGUMENT;
    }

    let graph = unsafe { &mut *graph };

    match graph.node_mut(node as usize).and_then(|node| node.param_mut(param as usize)) {
        Some(timeline) => {
            timeline.set_intrinsic(value);
            OK
        }
        None => INVALID_ARGUMENT,
    }
}

/// Steps a parameter to a value at a time and holds it.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_set_value_at_time(
    graph: *mut Graph,
    node: i32,
    param: u32,
    value: f32,
    time: f64,
) -> i32 {
    if graph.is_null() || node < 0 {
        return INVALID_ARGUMENT;
    }

    let graph = unsafe { &mut *graph };

    match graph.node_mut(node as usize).and_then(|node| node.param_mut(param as usize)) {
        Some(timeline) => {
            timeline.set_value_at_time(value, time);
            OK
        }
        None => INVALID_ARGUMENT,
    }
}

/// Ramps a parameter to a value at a time, from where the value would otherwise be.
///
/// # Safety
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_linear_ramp_to_value_at_time(
    graph: *mut Graph,
    node: i32,
    param: u32,
    value: f32,
    time: f64,
) -> i32 {
    if graph.is_null() || node < 0 {
        return INVALID_ARGUMENT;
    }

    let graph = unsafe { &mut *graph };

    match graph.node_mut(node as usize).and_then(|node| node.param_mut(param as usize)) {
        Some(timeline) => {
            timeline.linear_ramp_to_value_at_time(value, time);
            OK
        }
        None => INVALID_ARGUMENT,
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
/// `graph` must be a live graph pointer.
#[no_mangle]
pub unsafe extern "C" fn kolvir_node_set_filter_type(
    graph: *mut Graph,
    node: i32,
    filter_type: u32,
) -> i32 {
    if graph.is_null() || node < 0 {
        return INVALID_ARGUMENT;
    }

    let Some(filter_type) = FilterType::from_u32(filter_type) else {
        return INVALID_ARGUMENT;
    };

    let graph = unsafe { &mut *graph };

    if graph.set_filter_type(node as usize, filter_type) {
        OK
    } else {
        REFUSED
    }
}

/// Unused, and kept out of the header: the ABI carries no `void*` yet, and this is what keeps the
/// import list honest if that changes.
#[allow(dead_code)]
type Unused = *mut c_void;
