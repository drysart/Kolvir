//! What a control thread asks the render thread to do, as a value the queue can copy.
//!
//! `GraphCommand` in the C# carries references to node objects and, for a work command, a delegate.
//! That is a pointer into the managed heap crossing a thread boundary, and it is why the managed ring
//! has to be disposed with the nodes rather than before them. A native command carries numbers, so a
//! command in flight holds nothing alive and a graph can be torn down without draining first.

use crate::graph::{Config, FilterType, Interpretation, NodeKind};

/// What a command does when its turn comes.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum CommandKind {
    /// A slot exists and holds a node of the given kind: nothing may render it yet.
    Register,

    /// A slot's node is gone: its edges go with it and the slot is free for the next registration.
    Retire,

    /// Make one edge between two node ports.
    Connect,

    /// Remove one edge between two node ports.
    Disconnect,

    /// A parameter steps to a value as soon as the render thread sees it, which is what an assignment
    /// to `AudioParam.Value` means: the intrinsic moves, and the step is scheduled where the graph is.
    SetIntrinsic,

    /// A parameter steps to a value at a time and holds it.
    SetValue,

    /// A parameter ramps from where it would otherwise be to a value at a time.
    LinearRamp,

    /// A parameter ramps geometrically, which is a constant number of decibels per second.
    ExponentialRamp,

    /// A parameter forgets every event at or after a time.
    CancelScheduledValues,

    /// A parameter forgets every event at or after a time and freezes the value reached there.
    CancelAndHold,

    /// A parameter approaches a value from where it would otherwise be.
    SetTarget,

    /// A node's response changes, which only a filter responds to.
    SetFilterType,

    /// A node changes how it decides its own width.
    SetChannelCount,

    /// A node changes how it mixes what arrives when the widths differ.
    SetInterpretation,

    /// A wave shaper takes a new curve, which travels in a box rather than in the command.
    SetCurve,

    /// A parameter follows a curve over a window, whose box the control half keeps for the graph's
    /// whole life.
    SetValueCurve,

    /// A buffer source begins playing at a time, from an offset, for a duration.
    StartSource,

    /// A buffer source stops at a time, without that being an end.
    StopSource,

    /// A buffer source starts or stops repeating.
    SetLoop,

    /// A buffer source's loop region changes.
    SetLoopPoints,

    /// An oscillator takes a different waveform, which travels as a bank the control half built.
    SetWave,

    /// A convolver takes a new impulse response, which travels in a mailbox slot.
    SetImpulse,

    /// A convolver gives up its response and passes its input through again.
    ClearImpulse,
}

/// One thing the render thread must do at the next quantum boundary.
///
/// Every field is a number, and each is named for what it means rather than reused: a port is a port
/// and a width is a width. Overloading one field for two jobs is how a command ends up meaning
/// something no reader can see.
#[derive(Clone, Copy, Debug)]
pub struct Command {
    pub kind: CommandKind,

    /// The node the command is about, or the slot a `Register` claims.
    pub node: u32,

    /// A parameter index, a node kind, a filter type or a channel-count mode, depending on `kind`.
    pub detail: u32,

    /// The far end of an edge.
    pub other: u32,

    /// The output port an edge leaves.
    pub port: u32,

    /// The input port an edge arrives at.
    pub target_port: u32,

    /// How many ports a splitter or a merger is built with, or a node's explicit channel count.
    pub width: u32,

    /// How many input ports, output ports and parameters a worklet is built with.
    ///
    /// Three fields rather than one packed number, for the same reason every other field here is
    /// named for exactly one thing.
    pub inputs: u32,
    pub outputs: u32,
    pub params: u32,

    /// How long a delay line is, in seconds: the upper bound of its one parameter.
    pub max_delay: f32,

    /// The value a parameter takes.
    pub value: f32,

    /// When it takes it, or where a target starts.
    pub time: f64,

    /// How fast a target approaches, in seconds.
    pub time_constant: f64,

    /// Where into a buffer a source starts reading, in seconds.
    pub offset: f64,

    /// How long a source plays, in seconds; zero is to the end of the buffer.
    pub duration: f64,

    /// Where a buffer source's loop begins, in seconds into the buffer.
    pub loop_start: f64,

    /// Where it ends; zero is the end of the buffer.
    pub loop_end: f64,

    /// Where this command sits in the queue, stamped by the control half when it is pushed.
    ///
    /// A curve travels in a box rather than in a command, and this is what pairs the two: the box's
    /// slot is this ordinal modulo the queue's capacity, and a box can be reused once a later command
    /// carrying this ordinal has been consumed.
    pub ordinal: u64,

    /// The curve a `SetValueCurve` names.
    ///
    /// Unlike the wave shaper's, this one is not a mailbox slot: a parameter's curve is read for as
    /// long as the event is in force rather than taken once, so the command carries the address of a
    /// box the control half keeps instead of an index into a ring it can reuse. Null in every other
    /// kind.
    pub curve: *const crate::graph::automation::Curve,
}

impl Command {
    /// The value a slot holds before a command is written into it, which the ring needs.
    pub const fn empty() -> Self {
        Self {
            kind: CommandKind::Register,
            node: 0,
            detail: 0,
            other: 0,
            port: 0,
            target_port: 0,
            width: 0,
            inputs: 0,
            outputs: 0,
            params: 0,
            max_delay: 0.0,
            value: 0.0,
            time: 0.0,
            time_constant: 0.0,
            offset: 0.0,
            duration: 0.0,
            loop_start: 0.0,
            loop_end: 0.0,
            ordinal: 0,
            curve: std::ptr::null(),
        }
    }

    /// Asks for a buffer source to begin at `when`, from `offset` seconds in, for `duration` seconds.
    pub const fn start_source(node: usize, when: f64, offset: f64, duration: f64) -> Self {
        Self {
            kind: CommandKind::StartSource,
            node: node as u32,
            time: when,
            offset,
            duration,
            ..Self::empty()
        }
    }

    /// Asks for a buffer source to stop at `when`, which is not an end.
    pub const fn stop_source(node: usize, when: f64) -> Self {
        Self {
            kind: CommandKind::StopSource,
            node: node as u32,
            time: when,
            ..Self::empty()
        }
    }

    /// Asks for a buffer source to repeat, or to stop repeating.
    pub const fn set_loop(node: usize, enabled: bool) -> Self {
        Self {
            kind: CommandKind::SetLoop,
            node: node as u32,
            detail: enabled as u32,
            ..Self::empty()
        }
    }

    /// Asks for a buffer source's loop region to change, both points in seconds.
    pub const fn set_loop_points(node: usize, start: f64, end: f64) -> Self {
        Self {
            kind: CommandKind::SetLoopPoints,
            node: node as u32,
            loop_start: start,
            loop_end: end,
            ..Self::empty()
        }
    }

    /// Asks for a wave shaper to take the curve in a mailbox slot.
    pub const fn set_curve(node: usize, slot: u32) -> Self {
        Self {
            kind: CommandKind::SetCurve,
            node: node as u32,
            detail: slot,
            ..Self::empty()
        }
    }

    /// Asks for an oscillator to read the bank the control half built at `index`.
    pub const fn set_wave(node: usize, index: usize) -> Self {
        Self {
            kind: CommandKind::SetWave,
            node: node as u32,
            detail: index as u32,
            ..Self::empty()
        }
    }

    /// Asks for a convolver to take the response in a mailbox slot.
    pub const fn set_impulse(node: usize, slot: u32) -> Self {
        Self {
            kind: CommandKind::SetImpulse,
            node: node as u32,
            detail: slot,
            ..Self::empty()
        }
    }

    /// Asks for a convolver to give up its response, returning it through the mailbox slot named.
    pub const fn clear_impulse(node: usize, slot: u32) -> Self {
        Self {
            kind: CommandKind::ClearImpulse,
            node: node as u32,
            detail: slot,
            ..Self::empty()
        }
    }

    /// Asks for a slot to hold a node of `kind`, built with `config`.
    pub const fn register(slot: usize, kind: NodeKind, config: Config) -> Self {
        Self {
            node: slot as u32,
            detail: kind as u32,
            width: config.width as u32,
            inputs: config.inputs as u32,
            outputs: config.outputs as u32,
            params: config.params as u32,
            max_delay: config.max_delay,
            ..Self::empty()
        }
    }

    /// Asks for a slot's node to be given up, edges and all, so the slot can be used again.
    pub const fn retire(node: usize) -> Self {
        Self {
            kind: CommandKind::Retire,
            node: node as u32,
            ..Self::empty()
        }
    }

    /// Asks for an edge from one output port to one input port.
    pub const fn connect(
        source: usize,
        source_port: usize,
        destination: usize,
        destination_port: usize,
    ) -> Self {
        Self {
            kind: CommandKind::Connect,
            node: source as u32,
            port: source_port as u32,
            other: destination as u32,
            target_port: destination_port as u32,
            ..Self::empty()
        }
    }

    /// Asks for one edge between two ports to be removed.
    pub const fn disconnect(
        source: usize,
        source_port: usize,
        destination: usize,
        destination_port: usize,
    ) -> Self {
        Self {
            kind: CommandKind::Disconnect,
            node: source as u32,
            port: source_port as u32,
            other: destination as u32,
            target_port: destination_port as u32,
            ..Self::empty()
        }
    }

    /// Steps a parameter to `value` as soon as it arrives.
    pub const fn set_intrinsic(node: usize, param: usize, value: f32) -> Self {
        Self {
            kind: CommandKind::SetIntrinsic,
            node: node as u32,
            detail: param as u32,
            value,
            ..Self::empty()
        }
    }

    /// Steps a parameter to `value` at `time`.
    pub const fn set_value(node: usize, param: usize, value: f32, time: f64) -> Self {
        Self {
            kind: CommandKind::SetValue,
            node: node as u32,
            detail: param as u32,
            value,
            time,
            ..Self::empty()
        }
    }

    /// Ramps a parameter to `value` arriving at `time`.
    pub const fn linear_ramp(node: usize, param: usize, value: f32, time: f64) -> Self {
        Self {
            kind: CommandKind::LinearRamp,
            node: node as u32,
            detail: param as u32,
            value,
            time,
            ..Self::empty()
        }
    }

    /// Ramps a parameter geometrically to `value`, arriving at `time`.
    pub const fn exponential_ramp(node: usize, param: usize, value: f32, time: f64) -> Self {
        Self {
            kind: CommandKind::ExponentialRamp,
            node: node as u32,
            detail: param as u32,
            value,
            time,
            ..Self::empty()
        }
    }

    /// Forgets a parameter's events at or after `time`, leaving the segment in force before it.
    pub const fn cancel_scheduled_values(node: usize, param: usize, time: f64) -> Self {
        Self {
            kind: CommandKind::CancelScheduledValues,
            node: node as u32,
            detail: param as u32,
            time,
            ..Self::empty()
        }
    }

    /// Forgets a parameter's events at or after `time` and freezes the value reached there.
    pub const fn cancel_and_hold(node: usize, param: usize, time: f64) -> Self {
        Self {
            kind: CommandKind::CancelAndHold,
            node: node as u32,
            detail: param as u32,
            time,
            ..Self::empty()
        }
    }

    /// Approaches `value` from `time`, with a time constant in seconds.
    pub const fn set_target(
        node: usize,
        param: usize,
        value: f32,
        time: f64,
        time_constant: f64,
    ) -> Self {
        Self {
            kind: CommandKind::SetTarget,
            node: node as u32,
            detail: param as u32,
            value,
            time,
            time_constant,
            ..Self::empty()
        }
    }

    /// Asks for a parameter to follow the curve at `curve` from `time` for the curve's own duration.
    ///
    /// # Safety
    /// `curve` must name a box that outlives the graph, which is what the control half guarantees: it
    /// boxes a curve and keeps it rather than handing ownership over.
    pub const fn set_value_curve(
        node: usize,
        param: usize,
        curve: *const crate::graph::automation::Curve,
        time: f64,
    ) -> Self {
        Self {
            kind: CommandKind::SetValueCurve,
            node: node as u32,
            detail: param as u32,
            time,
            curve,
            ..Self::empty()
        }
    }

    /// Chooses a filter's response.
    pub const fn set_filter_type(node: usize, filter_type: FilterType) -> Self {
        Self {
            kind: CommandKind::SetFilterType,
            node: node as u32,
            detail: filter_type as u32,
            ..Self::empty()
        }
    }

    /// Changes how a node mixes what arrives when the widths differ.
    pub const fn set_interpretation(node: usize, interpretation: Interpretation) -> Self {
        Self {
            kind: CommandKind::SetInterpretation,
            node: node as u32,
            detail: interpretation as u32,
            ..Self::empty()
        }
    }

    /// Changes how a node decides its own width.
    pub const fn set_channel_count(node: usize, mode: u32, count: u32) -> Self {
        Self {
            kind: CommandKind::SetChannelCount,
            node: node as u32,
            detail: mode,
            width: count,
            ..Self::empty()
        }
    }
}
