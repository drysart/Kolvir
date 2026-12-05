namespace Kolvir.Feature.Audio;

/// <summary>What one scheduled automation event does.</summary>
internal enum ParamEventType
{
    /// <summary>Step to a value at a time and hold it.</summary>
    SetValue,

    /// <summary>Ramp linearly from the previous event's value to this one, arriving at this time.</summary>
    LinearRamp,

    /// <summary>Ramp geometrically, so the change is a constant number of decibels per second.</summary>
    ExponentialRamp,

    /// <summary>Approach a target exponentially from the value in force, never reaching it.</summary>
    SetTarget,

    /// <summary>Follow a curve over a window, and hold its last sample afterwards.</summary>
    SetCurve,
}

/// <summary>One event on a parameter's timeline.</summary>
/// <remarks>
/// <see cref="Type"/> says what it does, <see cref="Time"/> when, <see cref="Value"/> the value it
/// arrives at or the target a <see cref="ParamEventType.SetTarget"/> approaches,
/// <see cref="TimeConstant"/> the decay constant of that approach, <see cref="Duration"/> how long a
/// <see cref="ParamEventType.SetCurve"/> lasts, and <see cref="Curve"/> its samples.
/// </remarks>
internal readonly struct ParamEvent(
    ParamEventType type,
    double time,
    float value,
    double timeConstant = 0,
    double duration = 0,
    float[]? curve = null)
{
    public ParamEventType Type { get; } = type;

    public double Time { get; } = time;

    public float Value { get; } = value;

    public double TimeConstant { get; } = timeConstant;

    public double Duration { get; } = duration;

    public float[]? Curve { get; } = curve;
}

/// <summary>
/// A parameter's scheduled changes: an ordered, immutable list that the render thread evaluates
/// without a lock.
/// </summary>
/// <remarks>
/// <para>
/// Inserting an event rebuilds the array and swaps the reference, so the render thread always reads
/// a complete list - the same value the application reads back through
/// <see cref="AudioParam.Value"/>, because both are one pure function of one list.
/// </para>
/// <para>
/// <b>What the evaluation has to get right</b>, because it is where hand-rolled automation
/// diverges: a ramp's start is the <em>previous event's</em> time and value rather than the ramp's
/// own; a <see cref="ParamEventType.SetTarget"/> decays from the value in force when it starts and
/// never arrives; a curve owns its window; and cancelling a ramp half way leaves the value at the
/// ramp's start unless the cancellation was a hold, which freezes the mid-ramp value instead.
/// </para>
/// </remarks>
internal sealed class AudioParamTimeline
{
    /// <summary>The most events one parameter may carry: the floor the specification requires.</summary>
    public const int MaxEvents = 4096;

    private readonly object _gate = new();
    private ParamEvent[] _events = [];

    /// <summary>The list the render thread reads, which is never mutated once published.</summary>
    public ParamEvent[] Snapshot => Volatile.Read(ref _events);

    /// <summary>The value the timeline produces at one time.</summary>
    /// <param name="intrinsic">The value in force when no event says otherwise.</param>
    /// <param name="time">Context time, in seconds.</param>
    public float EvaluateAt(float intrinsic, double time) =>
        Evaluate(Snapshot, Snapshot.Length, intrinsic, time);

    /// <summary>True when an event falls strictly inside a window, which makes it non-constant.</summary>
    /// <param name="events">The published list.</param>
    /// <param name="from">The window's start, in seconds.</param>
    /// <param name="to">The window's end, in seconds.</param>
    public static bool HasEventBetween(ParamEvent[] events, double from, double to)
    {
        for (int i = 0; i < events.Length; i++)
        {
            double time = events[i].Time;

            if (time <= from)
            {
                continue;
            }

            if (time < to)
            {
                return true;
            }

            break;
        }

        return false;
    }

    /// <summary>
    /// The value the list produces at one time.
    /// </summary>
    /// <param name="events">The list, ordered by time.</param>
    /// <param name="count">How many of its entries to consider.</param>
    /// <param name="intrinsic">The value in force before the first event.</param>
    /// <param name="time">Context time, in seconds.</param>
    public static float Evaluate(ParamEvent[] events, int count, float intrinsic, double time)
    {
        if (count == 0)
        {
            return intrinsic;
        }

        double cursor = 0;
        float baseValue = intrinsic;
        float current = intrinsic;
        int index = 0;

        for (; index < count; index++)
        {
            var @event = events[index];

            if (@event.Time > time)
            {
                break;
            }

            switch (@event.Type)
            {
                case ParamEventType.SetValue:
                case ParamEventType.LinearRamp:
                case ParamEventType.ExponentialRamp:
                    // A completed step or ramp holds from its time onward, and is where the next
                    // ramp starts.
                    baseValue = @event.Value;
                    current = @event.Value;
                    cursor = @event.Time;
                    break;

                case ParamEventType.SetTarget:
                    // Decays from the value in force at its own start, and is where a later ramp
                    // would have to start.
                    current = TargetValue(baseValue, @event.Value, time - @event.Time, @event.TimeConstant);
                    cursor = @event.Time;
                    break;

                case ParamEventType.SetCurve:
                    current = CurveValue(@event, time);
                    baseValue = @event.Curve![@event.Curve!.Length - 1];
                    cursor = @event.Time + @event.Duration;
                    break;
            }
        }

        if (index < count)
        {
            var next = events[index];

            if (next.Type is ParamEventType.LinearRamp or ParamEventType.ExponentialRamp)
            {
                // A ramp interpolates from the segment in force to its own time, which is why its
                // start is the previous event rather than itself.
                double span = next.Time - cursor;

                current = span > 0
                    ? Ramp(baseValue, next.Value, Math.Clamp((time - cursor) / span, 0, 1), next.Type)
                    : next.Value;
            }
        }

        return current;
    }

    /// <summary>Adds one event, refusing anything the specification leaves undefined.</summary>
    /// <param name="event">The event to add.</param>
    /// <param name="intrinsic">The parameter's value when no event says otherwise.</param>
    /// <param name="mayBeEarlier">
    /// True for an event that is allowed to land before the last one, which is what an assignment to
    /// <see cref="AudioParam.Value"/> needs: setting a value while a ramp is scheduled for the
    /// future must change where that ramp starts, not be refused. Everything an application
    /// schedules explicitly has to be in time order, because an event inserted in the past is
    /// almost always a mistake about which clock it is on.
    /// </param>
    public void Insert(in ParamEvent @event, float intrinsic, bool mayBeEarlier = false)
    {
        Validate(@event, intrinsic);

        lock (_gate)
        {
            var current = _events;

            if (current.Length >= MaxEvents)
            {
                throw new InvalidOperationException(
                    $"A parameter may carry at most {MaxEvents} scheduled events, and this one has {current.Length}. " +
                    "A deleted event is cheaper than an automation timeline nobody can reason about.");
            }

            if (!mayBeEarlier && current.Length > 0 && @event.Time < current[^1].Time)
            {
                throw new InvalidOperationException(
                    $"An event at {@event.Time:0.####} s would be earlier than the last one at {@current[^1].Time:0.####} s. " +
                    "Events are scheduled in time order; a timeline cannot be sorted behind the renderer's back.");
            }

            int index = current.Length;

            if (mayBeEarlier)
            {
                while (index > 0 && current[index - 1].Time > @event.Time)
                {
                    index--;
                }
            }

            var next = new ParamEvent[current.Length + 1];
            Array.Copy(current, 0, next, 0, index);
            next[index] = @event;
            Array.Copy(current, index, next, index + 1, current.Length - index);

            Volatile.Write(ref _events, next);
        }
    }

    /// <summary>
    /// Removes every event at or after a time, which leaves whatever segment was in force before it.
    /// </summary>
    /// <param name="time">The time to cancel from, in seconds.</param>
    /// <param name="intrinsic">The parameter's value when no event says otherwise.</param>
    /// <returns>The value the timeline produced at <paramref name="time"/> before the cancellation.</returns>
    public float CancelFrom(double time, float intrinsic)
    {
        lock (_gate)
        {
            var current = _events;
            float value = Evaluate(current, current.Length, intrinsic, time);
            int keep = 0;

            while (keep < current.Length && current[keep].Time < time)
            {
                keep++;
            }

            if (keep < current.Length)
            {
                var next = new ParamEvent[keep];
                Array.Copy(current, next, keep);
                Volatile.Write(ref _events, next);
            }

            return value;
        }
    }

    /// <summary>
    /// Removes every event at or after a time and freezes the value the timeline had reached.
    /// </summary>
    /// <param name="time">The time to cancel from, in seconds.</param>
    /// <param name="intrinsic">The parameter's value when no event says otherwise.</param>
    public void CancelAndHoldFrom(double time, float intrinsic)
    {
        lock (_gate)
        {
            var current = _events;
            float value = Evaluate(current, current.Length, intrinsic, time);
            int keep = 0;

            while (keep < current.Length && current[keep].Time < time)
            {
                keep++;
            }

            if (keep == current.Length)
            {
                return;
            }

            var next = new ParamEvent[keep + 1];
            Array.Copy(current, next, keep);
            next[keep] = new ParamEvent(ParamEventType.SetValue, time, value);

            Volatile.Write(ref _events, next);
        }
    }

    /// <summary>The value of a target approach, which never arrives.</summary>
    private static float TargetValue(float from, float target, double elapsed, double timeConstant) =>
        timeConstant <= 0
            ? target
            : (float)(target + ((from - target) * Math.Exp(-elapsed / timeConstant)));

    /// <summary>A ramp's value at one fractional position through it.</summary>
    private static float Ramp(float from, float to, double fraction, ParamEventType type)
    {
        if (type == ParamEventType.LinearRamp || from == 0 || to == 0 || Math.Sign(from) != Math.Sign(to))
        {
            // An exponential ramp between values that are zero or of different signs is undefined in
            // the specification. Values are checked when an event is scheduled, so the only way here
            // is a ramp whose start is an intrinsic value that was never scheduled, and a linear
            // fallback is less wrong than a NaN.
            return (float)(from + ((to - from) * fraction));
        }

        return (float)(from * Math.Pow(to / (double)from, fraction));
    }

    /// <summary>A curve's value at one time: linear between its samples, held at both ends.</summary>
    private static float CurveValue(in ParamEvent @event, double time)
    {
        var curve = @event.Curve!;
        double position = (time - @event.Time) / @event.Duration;

        if (position <= 0)
        {
            return curve[0];
        }

        if (position >= 1)
        {
            return curve[^1];
        }

        double scaled = position * (curve.Length - 1);
        int lower = (int)scaled;
        int upper = lower + 1 < curve.Length ? lower + 1 : lower;
        double fraction = scaled - lower;

        return (float)(curve[lower] + ((curve[upper] - curve[lower]) * fraction));
    }

    /// <summary>Refuses the events the specification leaves undefined, at the call that scheduled them.</summary>
    private void Validate(in ParamEvent @event, float intrinsic)
    {
        if (!double.IsFinite(@event.Time) || @event.Time < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(@event),
                @event.Time,
                "An automation event's time is a non-negative number of seconds.");
        }

        // A curve owns its window, whichever of the two events arrives second.
        foreach (var existing in _events)
        {
            if (existing.Type == ParamEventType.SetCurve &&
                @event.Time >= existing.Time &&
                @event.Time < existing.Time + existing.Duration)
            {
                throw new InvalidOperationException(
                    $"An event at {@event.Time:0.####} s would fall inside the curve at {existing.Time:0.####} s. " +
                    "A curve owns its window.");
            }
        }

        switch (@event.Type)
        {
            case ParamEventType.ExponentialRamp:
            {
                var current = _events;
                float before = Evaluate(current, current.Length, intrinsic, @event.Time);

                if (before == 0 || @event.Value == 0 || Math.Sign(before) != Math.Sign(@event.Value))
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(@event),
                        @event.Value,
                        "An exponential ramp needs two non-zero values of the same sign; " +
                        $"the value in force is {before}. Use a linear ramp for a change through zero.");
                }

                break;
            }

            case ParamEventType.SetTarget when @event.TimeConstant <= 0:
                throw new ArgumentOutOfRangeException(
                    nameof(@event),
                    @event.TimeConstant,
                    "A set-target event needs a positive time constant.");

            case ParamEventType.SetCurve:
            {
                if (@event.Curve is null || @event.Curve.Length < 2)
                {
                    throw new ArgumentException(
                        "A value curve needs at least two samples.",
                        nameof(@event));
                }

                if (@event.Duration <= 0)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(@event),
                        @event.Duration,
                        "A value curve needs a positive duration.");
                }

                double end = @event.Time + @event.Duration;

                foreach (var existing in _events)
                {
                    if (existing.Time >= @event.Time && existing.Time < end)
                    {
                        throw new InvalidOperationException(
                            $"A value curve at {@event.Time:0.####} s would overlap the event at {existing.Time:0.####} s. " +
                            "A curve owns its window.");
                    }
                }

                break;
            }
        }
    }
}
