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
    /// Interpolates geometrically, so the change is a constant number of decibels per second.
    ExponentialRamp,
    /// Approaches a value and never arrives.
    SetTarget,
    /// Follows a curve over a window, then holds its last sample.
    SetCurve,
}

/// One scheduled change.
///
/// `curve` is null for every kind but [`EventKind::SetCurve`], whose samples live in a [`Curve`] the
/// control thread keeps. It is the one thing here that does not fit the record: an event is a fixed
/// size and a curve is as long as the application made it, so the record carries a pointer to memory
/// the other side owns rather than the samples themselves.
#[derive(Clone, Copy, Debug)]
pub struct Event {
    pub kind: EventKind,
    pub time: f64,
    pub value: f32,
    pub time_constant: f64,
    pub curve: *const Curve,
}

/// A value curve: the samples, and how long they span.
///
/// Boxed and owned by the control thread, which keeps every one it has ever handed to the render
/// thread: an event's curve is read for as long as the event is in force, and after the window the
/// *last sample* is still the value in force, so there is no point at which the render thread can be
/// told a curve is done with. That is why they live as long as the graph.
#[derive(Debug)]
pub struct Curve {
    /// How long the samples span, in seconds - always positive.
    pub duration: f64,
    /// The samples, at least two of them.
    pub samples: Box<[f32]>,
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
                curve: std::ptr::null(),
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
            curve: std::ptr::null(),
        });
    }

    /// Ramps from where the value would otherwise be to `value` at `time`.
    pub fn linear_ramp_to_value_at_time(&mut self, value: f32, time: f64) {
        self.insert(Event {
            kind: EventKind::LinearRamp,
            time,
            value,
            time_constant: 0.0,
            curve: std::ptr::null(),
        });
    }

    /// Approaches a value exponentially from where the value would otherwise be.
    pub fn set_target_at_time(&mut self, target: f32, start: f64, time_constant: f64) {
        self.insert(Event {
            kind: EventKind::SetTarget,
            time: start,
            value: target,
            time_constant,
            curve: std::ptr::null(),
        });
    }

    /// Follows a curve from `time` for the curve's own duration, then holds its last sample.
    ///
    /// # Returns
    /// False when the change is one the specification leaves undefined, in which case nothing is
    /// scheduled and the refusal is counted: no curve, fewer than two samples, a duration that is not
    /// positive, or a window that would contain another event. A curve owns its window, so an
    /// application may not schedule one over something it has already scheduled.
    ///
    /// The managed side throws at the call for every one of those; this is the backstop underneath a
    /// caller that already checked.
    pub fn set_value_curve_at_time(&mut self, curve: *const Curve, time: f64) -> bool {
        if curve.is_null() {
            self.refused += 1;
            return false;
        }

        // SAFETY: the pointer names a box the control half made and keeps for as long as the graph
        // lives, so it is readable here and everywhere the event is later evaluated.
        let duration = unsafe { (*curve).duration };
        let samples = unsafe { (&(*curve).samples).len() };

        if samples < 2 || !(duration > 0.0) {
            self.refused += 1;
            return false;
        }

        let end = time + duration;

        // A curve owns its window, whichever of the two events arrives second.
        for existing in self.events() {
            let inside_existing = existing.kind == EventKind::SetCurve
                && !existing.curve.is_null()
                && time >= existing.time
                && time < existing.time + unsafe { (*existing.curve).duration };

            if inside_existing || (existing.time >= time && existing.time < end) {
                self.refused += 1;
                return false;
            }
        }

        self.insert(Event {
            kind: EventKind::SetCurve,
            time,
            value: 0.0,
            time_constant: 0.0,
            curve,
        })
    }

    /// Ramps geometrically from where the value would otherwise be to `value` at `time`.
    ///
    /// # Returns
    /// False when the change is undefined - the value in force at `time` is zero, or of the opposite
    /// sign to `value` - in which case nothing is scheduled and the refusal is counted. The managed
    /// side throws at the call instead; a render thread has nobody to throw at, so this is the
    /// backstop underneath a caller that already checked.
    pub fn exponential_ramp_to_value_at_time(&mut self, value: f32, time: f64) -> bool {
        let before = self.evaluate(time);

        if before == 0.0 || value == 0.0 || before.signum() != value.signum() {
            self.refused += 1;
            return false;
        }

        self.insert(Event {
            kind: EventKind::ExponentialRamp,
            time,
            value,
            time_constant: 0.0,
            curve: std::ptr::null(),
        })
    }

    /// Forgets every event at or after `time`, leaving whatever segment was in force before it.
    ///
    /// # Returns
    /// The value the timeline produced at `time` before the cancellation, which is what a hold
    /// freezes.
    ///
    /// A ramp cancelled half way does not stay where it was: with the ramp event gone the value falls
    /// back to the ramp's start, which is the specification's behaviour rather than a mistake, and is
    /// why [`Timeline::cancel_and_hold_from`] exists.
    pub fn cancel_from(&mut self, time: f64) -> f32 {
        let value = self.evaluate(time);
        let mut keep = 0;

        while keep < self.len && self.events[keep].time < time {
            keep += 1;
        }

        self.len = keep;

        value
    }

    /// Forgets every event at or after `time` and freezes the value the timeline had reached there.
    ///
    /// A frozen value is a step at `time`, which is what makes a cancelled ramp stay where it was
    /// instead of falling back to its start.
    pub fn cancel_and_hold_from(&mut self, time: f64) {
        let value = self.evaluate(time);
        let mut keep = 0;

        while keep < self.len && self.events[keep].time < time {
            keep += 1;
        }

        if keep == self.len {
            return;
        }

        self.len = keep;

        // The hold is the event the cancellation leaves behind, so it goes in after the truncation
        // rather than being queued like a scheduled change.
        self.insert(Event {
            kind: EventKind::SetValue,
            time,
            value,
            time_constant: 0.0,
            curve: std::ptr::null(),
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
            EventKind::SetValue | EventKind::LinearRamp | EventKind::ExponentialRamp => {
                base_value = event.value;
                current = event.value;
                cursor = event.time;
            }

            // Decays from the value in force at its own start.
            EventKind::SetTarget => {
                current = target_value(
                    base_value,
                    event.value,
                    time - event.time,
                    event.time_constant,
                );
                cursor = event.time;
            }

            // Follows its samples, then holds the last of them. The next ramp starts at the end of
            // the window rather than at the curve's own time, which is what the managed side does.
            EventKind::SetCurve if !event.curve.is_null() => {
                // SAFETY: see `set_value_curve_at_time`: the curve is a box the control half keeps
                // for as long as the graph lives.
                let curve = unsafe { &*event.curve };

                current = curve_value(curve, event.time, time);
                base_value = curve.samples[curve.samples.len() - 1];
                cursor = event.time + curve.duration;
            }

            // A curve event whose control-side box was never set cannot happen through the API; the
            // arm exists so the match is total, and holding the value in force is the least wrong
            // answer.
            EventKind::SetCurve => {}
        }

        index += 1;
    }

    if index < events.len() {
        let next = events[index];

        if matches!(
            next.kind,
            EventKind::LinearRamp | EventKind::ExponentialRamp
        ) {
            // A ramp interpolates from the segment in force to its own time.
            let span = next.time - cursor;

            current = if span > 0.0 {
                ramp(
                    base_value,
                    next.value,
                    ((time - cursor) / span).clamp(0.0, 1.0),
                    next.kind,
                )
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

/// A curve's value at one time: linear between its samples, held at both ends.
///
/// The same expression the managed `CurveValue` is: the position through the window scaled to the
/// gaps between samples, the whole part picking the pair and the fraction blending them.
fn curve_value(curve: &Curve, start: f64, time: f64) -> f32 {
    let position = (time - start) / curve.duration;
    let samples = &curve.samples;

    if position <= 0.0 {
        return samples[0];
    }

    if position >= 1.0 {
        return samples[samples.len() - 1];
    }

    let scaled = position * ((samples.len() - 1) as f64);
    let lower = scaled as usize;
    let upper = if lower + 1 < samples.len() {
        lower + 1
    } else {
        lower
    };
    let fraction = scaled - (lower as f64);

    (samples[lower] as f64 + (((samples[upper] - samples[lower]) as f64) * fraction)) as f32
}

/// A ramp's value at one fractional position through it.
///
/// A linear ramp is the difference times the fraction; an exponential one is a constant ratio per
/// second, which is `from * (to / from) ^ fraction`. The two are one function here rather than two
/// because the C# is one function: the exponential case falls back to linear when either end is zero
/// or the signs differ, and folding them apart would let the linear path and the fallback disagree.
fn ramp(from: f32, to: f32, fraction: f64, kind: EventKind) -> f32 {
    if kind == EventKind::LinearRamp || from == 0.0 || to == 0.0 || (from < 0.0) != (to < 0.0) {
        return (from as f64 + (((to - from) as f64) * fraction)) as f32;
    }

    // `from * pow(to / from, fraction)`, with the ratio and the power in `f64` and the multiply
    // widening to `f64` before the cast, because that is the order the C# evaluates it in.
    (from as f64 * ((to as f64) / (from as f64)).powf(fraction)) as f32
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

    #[test]
    fn an_exponential_ramp_is_geometric() {
        // A constant ratio per second rather than a constant difference: half way through a ramp
        // from one to four is two, which is the one number that tells the two ramps apart.
        let mut timeline = Timeline::new(1.0);

        timeline.set_value_at_time(1.0, 0.0);
        assert!(timeline.exponential_ramp_to_value_at_time(4.0, 1.0));

        assert!((timeline.evaluate(0.5) - 2.0).abs() < 1e-6, "half way is 2");
        assert!(
            (timeline.evaluate(1.0) - 4.0).abs() < 1e-6,
            "and it arrives"
        );
        assert!((timeline.evaluate(2.0) - 4.0).abs() < 1e-6, "then holds");
    }

    #[test]
    fn an_exponential_ramp_through_zero_is_refused() {
        // Undefined rather than wrong: `from * (to / from) ^ fraction` has no value when an end is
        // zero or the signs differ. The managed side throws at the call; here it is counted, because
        // the render thread has nobody to throw at.
        let mut timeline = Timeline::new(0.0);

        timeline.set_value_at_time(0.0, 0.0);

        assert!(
            !timeline.exponential_ramp_to_value_at_time(1.0, 1.0),
            "no ramp from zero"
        );
        assert_eq!(1, timeline.refused(), "and it was counted");
        assert_eq!(1, timeline.len(), "with nothing scheduled");

        assert!(
            !timeline.exponential_ramp_to_value_at_time(-1.0, 1.0),
            "nor across a sign"
        );
    }

    #[test]
    fn cancelling_a_ramp_leaves_the_value_at_the_ramps_start() {
        // The specification's behaviour, and the reason a hold exists: with the ramp event gone
        // there is no segment to interpolate, so the value in force is the one the ramp started at.
        let mut timeline = Timeline::new(0.0);

        timeline.set_value_at_time(0.0, 0.0);
        timeline.linear_ramp_to_value_at_time(1.0, 1.0);

        let reached = timeline.cancel_from(0.5);

        assert!(
            (reached - 0.5).abs() < 1e-6,
            "the value it had reached is reported"
        );
        assert_eq!(1, timeline.len(), "the ramp is gone");
        assert!(
            (timeline.evaluate(0.5) - 0.0).abs() < 1e-6,
            "and the value falls back"
        );
        assert!((timeline.evaluate(0.75) - 0.0).abs() < 1e-6);
    }

    #[test]
    fn cancelling_and_holding_keeps_the_value_the_ramp_had_reached() {
        let mut timeline = Timeline::new(0.0);

        timeline.set_value_at_time(0.0, 0.0);
        timeline.linear_ramp_to_value_at_time(1.0, 1.0);

        timeline.cancel_and_hold_from(0.5);

        assert!(timeline.len() >= 2, "the hold is an event of its own");
        assert!(
            (timeline.evaluate(0.5) - 0.5).abs() < 1e-6,
            "frozen where it was"
        );
        assert!((timeline.evaluate(0.9) - 0.5).abs() < 1e-6, "and held");
    }

    #[test]
    fn cancelling_a_time_after_the_last_event_changes_nothing() {
        let mut timeline = Timeline::new(0.0);

        timeline.set_value_at_time(1.0, 0.0);

        timeline.cancel_from(5.0);

        assert_eq!(1, timeline.len(), "nothing was at or after five seconds");
        assert_eq!(1.0, timeline.evaluate(5.0));

        timeline.cancel_and_hold_from(6.0);

        assert_eq!(
            1,
            timeline.len(),
            "and a hold with nothing to cancel adds nothing"
        );
    }

    /// A curve boxed the way the control half boxes one, which is what an event names.
    fn curve(duration: f64, samples: &[f32]) -> Box<Curve> {
        Box::new(Curve {
            duration,
            samples: samples.into(),
        })
    }

    #[test]
    fn a_value_curve_interpolates_across_its_window_and_holds_its_last_sample() {
        let mut timeline = Timeline::new(0.0);
        let curve = curve(1.0, &[0.0, 1.0]);

        timeline.set_value_at_time(0.0, 0.0);

        assert!(timeline.set_value_curve_at_time(&*curve as *const Curve, 1.0));

        assert_eq!(0.0, timeline.evaluate(1.0), "the curve starts at its first sample");
        assert!((timeline.evaluate(1.5) - 0.5).abs() < 1e-6, "half way across");
        assert_eq!(1.0, timeline.evaluate(2.0), "and arrives at its last");
        assert_eq!(1.0, timeline.evaluate(9.0), "then holds it");
    }

    #[test]
    fn a_curve_with_more_samples_interpolates_between_the_pair_it_is_between() {
        // Three entries, so the middle one lands exactly half way and the segments either side of it
        // are each worth a quarter of the window.
        let mut timeline = Timeline::new(0.0);
        let curve = curve(1.0, &[-1.0, 0.0, 1.0]);

        assert!(timeline.set_value_curve_at_time(&*curve as *const Curve, 0.0));

        assert_eq!(-1.0, timeline.evaluate(0.0));
        assert!((timeline.evaluate(0.25) + 0.5).abs() < 1e-6, "between the first pair");
        assert_eq!(0.0, timeline.evaluate(0.5), "the middle sample");
        assert!((timeline.evaluate(0.75) - 0.5).abs() < 1e-6, "between the second pair");
        assert_eq!(1.0, timeline.evaluate(1.0));
    }

    #[test]
    fn a_curve_owns_its_window() {
        // An event inside a curve's window is the one thing the specification leaves undefined, so it
        // is refused and counted rather than quietly changing what the curve means.
        let mut timeline = Timeline::new(0.0);
        let curve = curve(1.0, &[0.0, 1.0]);

        assert!(timeline.set_value_curve_at_time(&*curve as *const Curve, 1.0));

        assert!(
            !timeline.set_value_curve_at_time(&*curve as *const Curve, 1.5),
            "a second curve starting inside the first is refused"
        );

        assert_eq!(1, timeline.refused(), "and counted");

        // The other order: an event already inside where the curve would go.
        let mut inside = Timeline::new(0.0);
        inside.set_value_at_time(0.5, 1.5);

        assert!(
            !inside.set_value_curve_at_time(&*curve as *const Curve, 1.0),
            "a curve over an existing event is refused"
        );
        assert_eq!(1, inside.refused());
    }

    #[test]
    fn a_curve_needs_samples_and_a_window() {
        let mut timeline = Timeline::new(0.0);
        let one = curve(1.0, &[0.5]);
        let no_window = curve(0.0, &[0.0, 1.0]);

        assert!(
            !timeline.set_value_curve_at_time(&*one as *const Curve, 0.0),
            "one sample is not a curve"
        );
        assert!(
            !timeline.set_value_curve_at_time(&*no_window as *const Curve, 0.0),
            "a window of nothing is not a window"
        );
        assert!(
            !timeline.set_value_curve_at_time(std::ptr::null(), 0.0),
            "and no curve at all is not one either"
        );

        assert_eq!(3, timeline.refused(), "all three were counted");
        assert!(timeline.is_empty(), "and none of them was scheduled");
    }
}
