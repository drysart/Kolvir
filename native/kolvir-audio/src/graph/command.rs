//! What a control thread asks the render thread to do, as a value the queue can copy.
//!
//! `GraphCommand` in the C# carries references to node objects and, for a work command, a delegate.
//! That is a pointer into the managed heap crossing a thread boundary, and it is why the managed ring
//! has to be disposed with the nodes rather than before them. A native command carries numbers, so a
//! command in flight holds nothing alive and a graph can be torn down without draining first.

use crate::graph::{FilterType, NodeKind};

/// What a command does when its turn comes.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum CommandKind {
    /// A slot exists and holds a node of the given kind: nothing may render it yet.
    Register,

    /// Make one edge between two node slots.
    Connect,

    /// Remove one edge between two node slots.
    Disconnect,

    /// A parameter steps to a value as soon as the render thread sees it, which is what an assignment
    /// to `AudioParam.Value` means: the intrinsic moves, and the step is scheduled where the graph is.
    SetIntrinsic,

    /// A parameter steps to a value at a time and holds it.
    SetValue,

    /// A parameter ramps from where it would otherwise be to a value at a time.
    LinearRamp,

    /// A parameter approaches a value from where it would otherwise be.
    SetTarget,

    /// A node's response changes, which only a filter responds to.
    SetFilterType,
}

/// One thing the render thread must do at the next quantum boundary.
#[derive(Clone, Copy, Debug)]
pub struct Command {
    pub kind: CommandKind,

    /// The node the command is about, or the slot a `Register` claims.
    pub node: u32,

    /// A parameter index, a node kind, or a filter type, depending on `kind`.
    pub detail: u32,

    /// The far end of an edge.
    pub other: u32,

    /// The value a parameter takes.
    pub value: f32,

    /// When it takes it, or where a target starts.
    pub time: f64,

    /// How fast a target approaches, in seconds.
    pub time_constant: f64,
}

impl Command {
    /// The value a slot holds before a command is written into it, which the ring needs.
    pub const fn empty() -> Self {
        Self {
            kind: CommandKind::Register,
            node: 0,
            detail: 0,
            other: 0,
            value: 0.0,
            time: 0.0,
            time_constant: 0.0,
        }
    }

    /// Asks for a slot to hold a node of `kind`.
    pub const fn register(slot: usize, kind: NodeKind) -> Self {
        Self {
            node: slot as u32,
            detail: kind as u32,
            ..Self::empty()
        }
    }

    /// Asks for an edge from `source`'s output to `destination`'s input.
    pub const fn connect(source: usize, destination: usize) -> Self {
        Self {
            kind: CommandKind::Connect,
            node: source as u32,
            other: destination as u32,
            ..Self::empty()
        }
    }

    /// Asks for an edge between the same two nodes to be removed.
    pub const fn disconnect(source: usize, destination: usize) -> Self {
        Self {
            kind: CommandKind::Disconnect,
            node: source as u32,
            other: destination as u32,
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

    /// Approaches `value` from `time`, with a time constant in seconds.
    pub const fn set_target(node: usize, param: usize, value: f32, time: f64, time_constant: f64) -> Self {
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

    /// Chooses a filter's response.
    pub const fn set_filter_type(node: usize, filter_type: FilterType) -> Self {
        Self {
            kind: CommandKind::SetFilterType,
            node: node as u32,
            detail: filter_type as u32,
            ..Self::empty()
        }
    }
}
