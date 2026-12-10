namespace Kolvir.Feature.Audio;

/// <summary>
/// A value a node reads while it renders, which can change over time: a gain, an oscillator's
/// frequency, an offset.
/// </summary>
/// <remarks>
/// <para>
/// A parameter is a timeline rather than a field. What an application writes with
/// <see cref="Value"/> or with one of the scheduling methods is evaluated by the renderer when the
/// render position reaches it, in the middle of a quantum if it lands there, so a ramp is a ramp in
/// the audio rather than a series of steps at quantum boundaries.
/// </para>
/// <para>
/// <b>Reading <see cref="Value"/> and hearing the parameter cannot disagree</b>, because both are
/// the same function of the same list. Assigning it schedules an event at the context's current
/// time rather than writing a field, which is what stops an assignment from silently cancelling a
/// ramp that was scheduled for the future.
/// </para>
/// </remarks>
public sealed class AudioParam
{
    /// <summary>
    /// The context whose clock the timeline is measured against, or null for a parameter on the native
    /// graph - where the value in force is resolved by the render thread rather than here.
    /// </summary>
    private readonly AudioContext? _context;
    private readonly AudioParamTimeline _timeline = new();
    private readonly float _minValue;
    private readonly float _maxValue;
    private volatile float _intrinsicValue;
    private unsafe float* _values;
    private bool _constant;
    private float _constantValue;
    private IAudioParamSink? _sink;

    /// <summary>Creates one parameter of one node.</summary>
    /// <param name="context">
    /// The context whose clock the timeline is measured against, or null for a parameter on the native
    /// graph, where the value in force is the render thread's to resolve.
    /// </param>
    /// <param name="defaultValue">The value before anything is scheduled.</param>
    /// <param name="minValue">The lowest value the parameter accepts.</param>
    /// <param name="maxValue">The highest value the parameter accepts.</param>
    /// <param name="automationRate">How often the value is recomputed within a quantum.</param>
    internal AudioParam(
        AudioContext? context,
        float defaultValue,
        float minValue,
        float maxValue,
        AudioParamAutomationRate automationRate)
    {
        _context = context;
        _intrinsicValue = defaultValue;
        DefaultValue = defaultValue;
        _minValue = minValue;
        _maxValue = maxValue;
        AutomationRate = automationRate;
    }

    /// <summary>
    /// The parameter's value now: the timeline evaluated at <see cref="AudioContext.CurrentTime"/>.
    /// </summary>
    /// <remarks>
    /// Setting it schedules an event at the current time, which takes effect at the next quantum. On the
    /// native graph neither is available: there is no clock on this side to schedule against, and the
    /// value in force is the one the render thread resolved, which a processor reads from
    /// <see cref="QuantumValues"/> inside its own <c>Process</c>.
    /// </remarks>
    public float Value
    {
        get => _context is null ? throw NoClock(nameof(Value)) : EvaluateAt(_context.CurrentTime);
        set => AssignValue(value);
    }

    /// <summary>The value the parameter has before anything is scheduled.</summary>
    public float DefaultValue { get; }

    /// <summary>The lowest value the parameter accepts.</summary>
    public float MinValue => _minValue;

    /// <summary>The highest value the parameter accepts.</summary>
    public float MaxValue => _maxValue;

    /// <summary>How often the value is recomputed within a quantum.</summary>
    public AudioParamAutomationRate AutomationRate { get; }

    /// <summary>
    /// The parameter's value at one time, which is the function the renderer evaluates.
    /// </summary>
    /// <param name="time">Context seconds.</param>
    /// <remarks>
    /// Exposed internally because it is how a test asserts what a timeline does at a time without
    /// rendering to that time, and the two have to be the same answer.
    /// </remarks>
    internal float EvaluateAt(double time) => _timeline.EvaluateAt(_intrinsicValue, time);

    /// <summary>True when the whole quantum has one value, which a node may read once.</summary>
    internal bool IsConstant => _constant;

    /// <summary>The value of a quantum whose <see cref="IsConstant"/> is true.</summary>
    internal float ConstantValue => _constantValue;

    /// <summary>The per-frame values of a quantum that is not constant.</summary>
    internal unsafe float* Values => _values;

    /// <summary>The values this parameter had for each frame of the quantum being rendered.</summary>
    /// <remarks>
    /// What a processor of the application's own reads to follow an automation curve: the values are
    /// filled before every node's <c>Process</c> is called, so the span is valid inside one. It is over
    /// memory the graph owns and is not a copy.
    /// </remarks>
    public unsafe ReadOnlySpan<float> QuantumValues => new(_values, AudioGraphConstants.FramesPerQuantum);

    /// <summary>
    /// Steps the parameter to a value at a time and holds it until the next event.
    /// </summary>
    /// <param name="value">The value to step to, clamped to the parameter's range.</param>
    /// <param name="when">When, in context seconds.</param>
    /// <returns>This parameter, so that scheduling can be chained.</returns>
    public AudioParam SetValueAtTime(float value, double when)
    {
        float clamped = Clamp(value);
        double time = CheckTime(when);

        _sink?.SetValueAtTime(clamped, time);

        return Schedule(new ParamEvent(ParamEventType.SetValue, time, clamped));
    }

    /// <summary>
    /// Assigns the value: an event at the current time that is allowed to land before one already
    /// scheduled, because a ramp for the future has to survive an assignment made now.
    /// </summary>
    /// <param name="value">The new value.</param>
    internal AudioParam AssignValue(float value)
    {
        if (_context is null)
        {
            throw NoClock(nameof(AssignValue));
        }

        float clamped = Clamp(value);

        // The intrinsic value is what the timeline falls back to before its first event, so an
        // assignment moves it as well as adding an event at the current time. Scheduling an event
        // does not, which is why setValueAtTime for the future leaves the value now alone.
        _intrinsicValue = clamped;

        _sink?.Assign(clamped);

        return Schedule(
            new ParamEvent(ParamEventType.SetValue, _context.CurrentTime, clamped),
            mayBeEarlier: true);
    }

    /// <summary>
    /// Ramps linearly from the previous event's value to <paramref name="value"/>, arriving at
    /// <paramref name="when"/>.
    /// </summary>
    /// <param name="value">The value the ramp arrives at.</param>
    /// <param name="when">When, in context seconds.</param>
    /// <returns>This parameter, so that scheduling can be chained.</returns>
    public AudioParam LinearRampToValueAtTime(float value, double when)
    {
        float clamped = Clamp(value);
        double time = CheckTime(when);

        _sink?.LinearRampToValueAtTime(clamped, time);

        return Schedule(new ParamEvent(ParamEventType.LinearRamp, time, clamped));
    }

    /// <summary>
    /// Ramps geometrically from the previous event's value to <paramref name="value"/>, which is a
    /// constant number of decibels per second.
    /// </summary>
    /// <param name="value">The value the ramp arrives at. Both ends must be non-zero and of one sign.</param>
    /// <param name="when">When, in context seconds.</param>
    /// <returns>This parameter, so that scheduling can be chained.</returns>
    public AudioParam ExponentialRampToValueAtTime(float value, double when)
    {
        float clamped = Clamp(value);
        double time = CheckTime(when);

        _sink?.ExponentialRampToValueAtTime(clamped, time);

        return Schedule(new ParamEvent(ParamEventType.ExponentialRamp, time, clamped));
    }

    /// <summary>
    /// Approaches <paramref name="target"/> exponentially from the value in force, never arriving.
    /// </summary>
    /// <param name="target">The value being approached.</param>
    /// <param name="startTime">When the approach begins, in context seconds.</param>
    /// <param name="timeConstant">
    /// How long the approach takes to cover about 63 % of the remaining distance. It must be
    /// positive.
    /// </param>
    /// <returns>This parameter, so that scheduling can be chained.</returns>
    public AudioParam SetTargetAtTime(float target, double startTime, double timeConstant)
    {
        float clamped = Clamp(target);
        double start = CheckTime(startTime);
        double constant = CheckTimeConstant(timeConstant);

        _sink?.SetTargetAtTime(clamped, start, constant);

        return Schedule(new ParamEvent(ParamEventType.SetTarget, start, clamped, timeConstant: constant));
    }

    /// <summary>
    /// Follows a curve over a window, then holds its last sample.
    /// </summary>
    /// <param name="values">The curve, at least two samples, copied when it is scheduled.</param>
    /// <param name="startTime">When the curve begins, in context seconds.</param>
    /// <param name="duration">How long the curve lasts, in seconds.</param>
    /// <returns>This parameter, so that scheduling can be chained.</returns>
    public AudioParam SetValueCurveAtTime(ReadOnlySpan<float> values, double startTime, double duration)
    {
        if (values.Length < 2)
        {
            throw new ArgumentException("A value curve needs at least two samples.", nameof(values));
        }

        var curve = new float[values.Length];

        for (int i = 0; i < values.Length; i++)
        {
            curve[i] = Clamp(values[i]);
        }

        double start = CheckTime(startTime);
        double length = CheckTime(duration);

        _sink?.SetValueCurveAtTime(curve, start, length);

        return Schedule(new ParamEvent(
            ParamEventType.SetCurve,
            start,
            curve[0],
            duration: length,
            curve: curve));
    }

    /// <summary>
    /// Removes every event at or after a time, leaving whatever segment was in force before it.
    /// </summary>
    /// <param name="cancelTime">The time to cancel from, in context seconds.</param>
    /// <returns>This parameter, so that scheduling can be chained.</returns>
    /// <remarks>
    /// A ramp cancelled half way does not stay where it was: with the ramp event gone, the value
    /// falls back to the ramp's start. That is the specification's behaviour, and it is why
    /// <see cref="CancelAndHoldAtTime"/> exists.
    /// </remarks>
    public AudioParam CancelScheduledValues(double cancelTime)
    {
        double time = CheckTime(cancelTime);

        _sink?.CancelScheduledValues(time);

        _timeline.CancelFrom(time, _intrinsicValue);
        return this;
    }

    /// <summary>
    /// Removes every event at or after a time and freezes the value the timeline had reached there.
    /// </summary>
    /// <param name="cancelTime">The time to cancel from, in context seconds.</param>
    /// <returns>This parameter, so that scheduling can be chained.</returns>
    public AudioParam CancelAndHoldAtTime(double cancelTime)
    {
        double time = CheckTime(cancelTime);

        _sink?.CancelAndHoldAtTime(time);

        _timeline.CancelAndHoldFrom(time, _intrinsicValue);
        return this;
    }

    /// <summary>
    /// Fills this parameter's values for one quantum, which the renderer does before it calls the
    /// node.
    /// </summary>
    /// <param name="startTime">The quantum's first frame, in context seconds.</param>
    /// <param name="frames">Frames in the quantum.</param>
    /// <param name="sampleRate">The context's rate, in Hz.</param>
    internal unsafe void FillQuantum(double startTime, int frames, int sampleRate)
    {
        var events = _timeline.Snapshot;
        float first = AudioParamTimeline.Evaluate(events, events.Length, _intrinsicValue, startTime);

        if (AutomationRate == AudioParamAutomationRate.KRate)
        {
            _constant = true;
            _constantValue = first;
            _values[0] = first;
            return;
        }

        double endTime = startTime + ((double)frames / sampleRate);
        float last = AudioParamTimeline.Evaluate(events, events.Length, _intrinsicValue, endTime);

        if (first == last && !AudioParamTimeline.HasEventBetween(events, startTime, endTime))
        {
            // A constant parameter is computed once and read once: an unautomated gain costs one
            // multiply rather than a timeline evaluation per sample.
            _constant = true;
            _constantValue = first;
            _values[0] = first;
            return;
        }

        _constant = false;

        for (int i = 0; i < frames; i++)
        {
            _values[i] = AudioParamTimeline.Evaluate(
                events,
                events.Length,
                _intrinsicValue,
                startTime + ((double)i / sampleRate));
        }
    }

    /// <summary>Points this parameter at the plane its node owns.</summary>
    /// <param name="values">A plane of at least <see cref="AudioGraphConstants.FramesPerQuantum"/> floats.</param>
    internal unsafe void AttachValues(float* values) => _values = values;

    /// <summary>Points this parameter's automation at whatever renders its node.</summary>
    /// <param name="sink">Where every scheduling verb is also posted, from now on.</param>
    /// <remarks>
    /// The timeline keeps every event as well, which is what lets <see cref="Value"/> answer with the
    /// value the audio is using while both implementations exist. See
    /// <see cref="IAudioParamSink"/> for why that duplication is temporary rather than convenient.
    /// </remarks>
    internal void AttachSink(IAudioParamSink sink) => _sink = sink;

    private AudioParam Schedule(in ParamEvent @event, bool mayBeEarlier = false)
    {
        _timeline.Insert(@event, _intrinsicValue, mayBeEarlier);
        return this;
    }

    private float Clamp(float value) => Math.Clamp(value, _minValue, _maxValue);

    /// <summary>The refusal for a parameter that has no clock to evaluate or schedule against.</summary>
    private static InvalidOperationException NoClock(string member) =>
        new($"AudioParam.{member} needs the context this parameter was built with, and a parameter on the " +
            "native graph has none: the render thread resolves the value, so a processor reads " +
            "QuantumValues inside its own Process. Schedule a native node's parameters through the graph that " +
            "owns it.");

    private static double CheckTime(double time) =>
        double.IsFinite(time) && time >= 0
            ? time
            : throw new ArgumentOutOfRangeException(
                nameof(time),
                time,
                "A time is a non-negative number of seconds.");

    private static double CheckTimeConstant(double timeConstant) =>
        double.IsFinite(timeConstant) && timeConstant > 0
            ? timeConstant
            : throw new ArgumentOutOfRangeException(
                nameof(timeConstant),
                timeConstant,
                "A time constant is a positive number of seconds. Zero is not a fast decay, it is an " +
                "undefined one.");
}
