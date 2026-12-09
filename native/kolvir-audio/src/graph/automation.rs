//! A parameter's scheduled changes, ported from `AudioParamTimeline.cs` expression for expression.
//!
//! This is the part of the port where "written the way the C# is written" is not a style note but the
//! requirement: the suite pins sample values, so `evaluate` has to reproduce the same rounding, which
//! means the same order of operations. Where that reads worse than it could, the comment says why.

/// What one scheduled change does when its time arrives.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum EventKind {
    /// Steps to a value and holds it.
    SetValue,
    /// Interpolates from the previous event's time and value to its own.
    LinearRamp,
    /// Approaches a value and never arrives.
    SetTarget,
}

/// One scheduled change.
#[derive(Clone, Copy, Debug)]
pub struct Event {
    pub kind: EventKind,
    pub time: f64,
    pub value: f32,
    pub time_constant: f64,
}

/// The most events one parameter carries.
///
/// The managed timeline grows an array and throws past 4096; a render thread that may not allocate
/// needs a number at construction. Sixty-four is far beyond scheduled automation and far below the
/// managed limit, so what keeps an assignment from running off the end is not the size but
/// [`Timeline::compact_for_step_at`] - an event beyond the capacity is refused and counted rather than
/// thrown, which is the only part of this a caller has to know.
pub const EVENT_CAPACITY: usize = 64;

/// A parameter's events plus the value in force before the first of them.
#[derive(Clone, Copy, Debug)]
pub struct Timeline {
    events: [Event; EVENT_CAPACITY],
    len: usize,
    intrinsic: f32,
    refused: u32,
}

impl Default for Timeline {
    fn default() -> Self {
        Self::new(0.0)
    }
}

impl Timeline {
    /// A parameter with no events, whose value is `intrinsic` until something is scheduled.
    pub fn new(intrinsic: f32) -> Self {
        Self {
            events: [Event {
                kind: EventKind::SetValue,
                time: 0.0,
                value: 0.0,
                time_constant: 0.0,
            }; EVENT_CAPACITY],
            len: 0,
            intrinsic,
            refused: 0,
        }
    }

    /// How many events were refused for want of room.
    pub fn refused(&self) -> u32 {
        self.refused
    }

    /// Forgets every event, which is what a node slot does when it is reused.
    pub fn clear(&mut self) {
        self.len = 0;
        self.intrinsic = 0.0;
        self.refused = 0;
    }

    /// The value in force before the first event.
    pub fn intrinsic(&self) -> f32 {
        self.intrinsic
    }

    /// Replaces the value in force before the first event.
    pub fn set_intrinsic(&mut self, value: f32) {
        self.intrinsic = value;
    }

    /// How many events this parameter carries.
    pub fn len(&self) -> usize {
        self.len
    }

    /// True when nothing is scheduled.
    pub fn is_empty(&self) -> bool {
        self.len == 0
    }

    /// The events, in time order.
    pub fn events(&self) -> &[Event] {
        &self.events[..self.len]
    }

    /// Steps to a value at a time and holds it.
    pub fn set_value_at_time(&mut self, value: f32, time: f64) {
        self.insert(Event {
            kind: EventKind::SetValue,
            time,
            value,
            time_constant: 0.0,
        });
    }

    /// Ramps from where the value would otherwise be to `value` at `time`.
    pub fn linear_ramp_to_value_at_time(&mut self, value: f32, time: f64) {
        self.insert(Event {
            kind: EventKind::LinearRamp,
            time,
            value,
            time_constant: 0.0,
        });
    }

    /// Approaches a value exponentially from where the value would otherwise be.
    pub fn set_target_at_time(&mut self, target: f32, start: f64, time_constant: f64) {
        self.insert(Event {
            kind: EventKind::SetTarget,
            time: start,
            value: target,
            time_constant,
        });
    }

    /// The value this parameter has at one time.
    pub fn evaluate(&self, time: f64) -> f32 {
        evaluate(self.events(), self.intrinsic, time)
    }

    /// Inserts an event, keeping the list ordered by time; equal times keep insertion order.
    ///
    /// # Returns
    /// False when the timeline already holds [`EVENT_CAPACITY`] events, in which case the event is
    /// refused and counted. A scheduling caller that runs off the end of a parameter is a bug worth
    /// seeing rather than a command that quietly did not happen.
    pub fn insert(&mut self, event: Event) -> bool {
        if self.len == EVENT_CAPACITY {
            self.refused += 1;
            return false;
        }

        let mut position = self.len;

        while position > 0 && self.events[position - 1].time > event.time {
            position -= 1;
        }

        // A move within a fixed array: the render thread may do this, which a `Vec` insert is not.
        self.events.copy_within(position..self.len, position + 1);
        self.events[position] = event;
        self.len += 1;

        true
    }

    /// Forgets every event a step at `time` supersedes.
    ///
    /// The render thread applies commands at a quantum boundary and evaluates from `time` forward, so
    /// an event strictly before `time` can no longer be observed - except the last of them, which is
    /// the base a later ramp starts from and the value in force until the next event. An event *at*
    /// `time` is superseded outright by the step being inserted, because equal times keep insertion
    /// order and the new one is last.
    ///
    /// This is what keeps an assignment bounded. Assigning `AudioParam.Value` schedules a step now;
    /// without compaction a UI thread doing that every frame - or a burst of them arriving in the same
    /// quantum - would fill a parameter's timeline in seconds and it would stop responding. The
    /// managed implementation does exactly that until it reaches its 4096th event and throws.
    pub fn compact_for_step_at(&mut self, time: f64) {
        let len = self.len;

        let mut before = 0;
        while before < len && self.events[before].time < time {
            before += 1;
        }

        let mut after = before;
        while after < len && self.events[after].time <= time {
            after += 1;
        }

        let keep = if before > 0 { 1 } else { 0 };

        // The last event before `time` is the one worth keeping, and it may not be at index 0.
        if before > 1 {
            self.events[0] = self.events[before - 1];
        }

        let tail = len - after;

        if tail > 0 {
            self.events.copy_within(after..len, keep);
        }

        self.len = keep + tail;
    }
}

/// The value a list of events produces at one time.
///
/// The rules that matter, and that hand-rolled automation gets wrong: a ramp's start is the
/// *previous* event's time and value rather than its own; a target decays from the value in force
/// when it starts and never arrives; a completed step or ramp is both the held value and where the
/// next ramp starts.
pub fn evaluate(events: &[Event], intrinsic: f32, time: f64) -> f32 {
    if events.is_empty() {
        return intrinsic;
    }

    let mut cursor = 0.0f64;
    let mut base_value = intrinsic;
    let mut current = intrinsic;
    let mut index = 0;

    while index < events.len() {
        let event = events[index];

        if event.time > time {
            break;
        }

        match event.kind {
            // A completed step or ramp holds from its time onward, and is where the next ramp starts.
            EventKind::SetValue | EventKind::LinearRamp => {
                base_value = event.value;
                current = event.value;
                cursor = event.time;
            }

            // Decays from the value in force at its own start.
            EventKind::SetTarget => {
                current = target_value(base_value, event.value, time - event.time, event.time_constant);
                cursor = event.time;
            }
        }

        index += 1;
    }

    if index < events.len() {
        let next = events[index];

        if next.kind == EventKind::LinearRamp {
            // A ramp interpolates from the segment in force to its own time.
            let span = next.time - cursor;

            current = if span > 0.0 {
                ramp(base_value, next.value, ((time - cursor) / span).clamp(0.0, 1.0))
            } else {
                next.value
            };
        }
    }

    current
}

/// A target's value at one time: an approach that never arrives.
///
/// `target + ((from - target) * exp(-elapsed / timeConstant))`, with the subtraction in `f32` and the
/// rest in `f64`, in that order, because that is the order the C# evaluates it in.
fn target_value(from: f32, target: f32, elapsed: f64, time_constant: f64) -> f32 {
    if time_constant <= 0.0 {
        return target;
    }

    (target as f64 + (((from - target) as f64) * (-elapsed / time_constant).exp())) as f32
}

/// A linear ramp's value at one fractional position through it.
///
/// Only the linear case exists here: the exponential ramp is a separate slice, and folding the two
/// together would make the linear path depend on the exponential one's guard conditions.
fn ramp(from: f32, to: f32, fraction: f64) -> f32 {
    (from as f64 + (((to - from) as f64) * fraction)) as f32
}

#[cfg(test)]
mod tests {
    use super::*;

    const RATE: f64 = 48_000.0;

    #[test]
    fn no_events_is_the_intrinsic_value() {
        let timeline = Timeline::new(0.25);

        assert_eq!(timeline.evaluate(0.0), 0.25);
        assert_eq!(timeline.evaluate(10.0), 0.25);
    }

    #[test]
    fn a_step_holds_from_its_own_time() {
        let mut timeline = Timeline::new(1.0);

        timeline.set_value_at_time(0.5, 1.0);

        assert_eq!(timeline.evaluate(0.5), 1.0, "before the step");
        assert_eq!(timeline.evaluate(1.0), 0.5, "at the step");
        assert_eq!(timeline.evaluate(2.0), 0.5, "after it");
    }

    #[test]
    fn a_ramp_starts_where_the_previous_event_left_the_value() {
        let mut timeline = Timeline::new(1.0);

        timeline.set_value_at_time(0.0, 0.0);
        timeline.linear_ramp_to_value_at_time(1.0, 128.0 / RATE);

        // Frame f of the ramp is f/128 of the way, which is the value the managed side computes.
        for frame in 0..128 {
            let expected = frame as f32 / 128.0;
            let actual = timeline.evaluate(frame as f64 / RATE);

            assert!(
                (actual - expected).abs() < 1e-7,
                "frame {frame}: expected {expected}, got {actual}"
            );
        }

        assert_eq!(timeline.evaluate(128.0 / RATE), 1.0, "the ramp arrives");
        assert_eq!(timeline.evaluate(256.0 / RATE), 1.0, "and holds");
    }

    #[test]
    fn a_ramp_whose_start_is_the_intrinsic_value_begins_at_time_zero() {
        let mut timeline = Timeline::new(0.0);

        timeline.linear_ramp_to_value_at_time(1.0, 0.5);

        assert_eq!(timeline.evaluate(0.0), 0.0);
        assert_eq!(timeline.evaluate(0.25), 0.5);
        assert_eq!(timeline.evaluate(0.5), 1.0);
    }

    #[test]
    fn events_are_kept_in_time_order() {
        let mut timeline = Timeline::new(0.0);

        timeline.linear_ramp_to_value_at_time(1.0, 2.0);
        timeline.set_value_at_time(0.5, 1.0);

        let times: Vec<f64> = timeline.events().iter().map(|event| event.time).collect();

        assert_eq!(times, vec![1.0, 2.0]);
    }
}
