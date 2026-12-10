namespace Kolvir.Feature.Audio;

/// <summary>
/// Where a parameter's automation goes when something other than the managed walk renders it.
/// </summary>
/// <remarks>
/// <para>
/// A parameter's shape is public API: assigning <see cref="AudioParam.Value"/>, ramping it, setting a
/// target. What has always been private is <em>where that lands</em> - until now, a timeline the
/// renderer evaluated per frame. This is the seam that lets the same verbs land somewhere else: a
/// parameter with a sink tells the sink what was asked for, and the sink posts it to whichever render
/// thread owns the graph.
/// </para>
/// <para>
/// <b>A parameter keeps its own timeline as well, for now.</b> That is not redundancy for its own
/// sake: <see cref="AudioParam.Value"/> is public and has to answer with the value the audio is
/// using, so while both implementations exist the managed side stays a complete copy of every event
/// and a test can render the same graph through both and compare the sound. When the managed walk is
/// gone the timeline goes with it, and <see cref="AudioParam.Value"/> is answered from the native
/// graph instead.
/// </para>
/// <para>
/// <b>A verb a sink cannot perform must throw.</b> A renderer that quietly ignored an exponential
/// ramp would play a step where the application asked for a fade, which is the one class of bug this
/// port exists to make impossible: unsupported has to sound like unsupported, at the call.
/// </para>
/// </remarks>
internal interface IAudioParamSink
{
    /// <summary>Steps the value as soon as the render thread sees it: an assignment.</summary>
    /// <param name="value">The new value, already clamped to the parameter's range.</param>
    void Assign(float value);

    /// <summary>Steps to a value at a time and holds it.</summary>
    /// <param name="value">The value to step to, clamped.</param>
    /// <param name="when">When, in context seconds.</param>
    void SetValueAtTime(float value, double when);

    /// <summary>Ramps linearly from where the value would otherwise be, arriving at a time.</summary>
    /// <param name="value">The value the ramp arrives at, clamped.</param>
    /// <param name="when">When, in context seconds.</param>
    void LinearRampToValueAtTime(float value, double when);

    /// <summary>Ramps geometrically from where the value would otherwise be, arriving at a time.</summary>
    /// <param name="value">The value the ramp arrives at, clamped.</param>
    /// <param name="when">When, in context seconds.</param>
    void ExponentialRampToValueAtTime(float value, double when);

    /// <summary>Approaches a target exponentially from the value in force, never arriving.</summary>
    /// <param name="target">The value being approached, clamped.</param>
    /// <param name="startTime">When the approach begins, in context seconds.</param>
    /// <param name="timeConstant">How long the approach takes to cover about 63 % of the distance.</param>
    void SetTargetAtTime(float target, double startTime, double timeConstant);

    /// <summary>Follows a curve over a window, then holds its last sample.</summary>
    /// <param name="values">The curve, already clamped.</param>
    /// <param name="startTime">When the curve begins, in context seconds.</param>
    /// <param name="duration">How long the curve lasts, in seconds.</param>
    void SetValueCurveAtTime(ReadOnlySpan<float> values, double startTime, double duration);

    /// <summary>Removes every event at or after a time.</summary>
    /// <param name="cancelTime">The time to cancel from, in context seconds.</param>
    void CancelScheduledValues(double cancelTime);

    /// <summary>Removes every event at or after a time and freezes the value reached there.</summary>
    /// <param name="cancelTime">The time to cancel from, in context seconds.</param>
    void CancelAndHoldAtTime(double cancelTime);
}
