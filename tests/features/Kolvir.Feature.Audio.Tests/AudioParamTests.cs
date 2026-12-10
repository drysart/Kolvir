using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The parameter timeline: the eight things a scheduled automation event can do, and the two
/// cancellations that are easy to get wrong.
/// </summary>
/// <remarks>
/// Every case is asserted as a value at a time rather than by rendering, because the timeline is one
/// pure function of one list - the same function the renderer calls - so a test that renders would be
/// measuring the arithmetic twice. The one place where the rendered audio matters is
/// <see cref="GraphTests"/>, which asserts a ramp frame by frame.
/// </remarks>
[TestClass]
public sealed class AudioParamTests
{
    private AudioContext _context = null!;
    private GainNode _node = null!;

    [TestInitialize]
    public void Setup()
    {
        _context = new AudioContext();
        _node = new GainNode(_context);
    }

    [TestCleanup]
    public void Cleanup() => _context.Dispose();

    private AudioParam Param => _node.Gain;

    [TestMethod]
    public void WithNoEventsTheValueIsTheDefaultEverywhere()
    {
        Assert.AreEqual(1f, Param.EvaluateAt(0));
        Assert.AreEqual(1f, Param.EvaluateAt(4.25));
    }

    [TestMethod]
    public void SetValueAtTimeStepsAtItsTimeAndHolds()
    {
        Param.SetValueAtTime(0f, 1.0);

        Assert.AreEqual(1f, Param.EvaluateAt(0.999), 1e-6f, "before the event the previous value is in force");
        Assert.AreEqual(0f, Param.EvaluateAt(1.0), 1e-6f, "at the event the new value applies");
        Assert.AreEqual(0f, Param.EvaluateAt(9.0), 1e-6f, "and it holds until the next event");
    }

    [TestMethod]
    public void LinearRampInterpolatesFromThePreviousEventToItsOwnTime()
    {
        Param.SetValueAtTime(0f, 0.0);
        Param.LinearRampToValueAtTime(1f, 1.0);

        Assert.AreEqual(0.25f, Param.EvaluateAt(0.25), 1e-6f);
        Assert.AreEqual(0.5f, Param.EvaluateAt(0.5), 1e-6f);
        Assert.AreEqual(1f, Param.EvaluateAt(1.0), 1e-6f);
        Assert.AreEqual(1f, Param.EvaluateAt(2.0), 1e-6f, "a finished ramp holds");
    }

    [TestMethod]
    public void ExponentialRampIsGeometric()
    {
        Param.SetValueAtTime(1f, 0.0);
        Param.ExponentialRampToValueAtTime(4f, 1.0);

        Assert.AreEqual(2f, Param.EvaluateAt(0.5), 1e-5f, "half way through a 1 to 4 ramp is 2");
        Assert.AreEqual(4f, Param.EvaluateAt(1.0), 1e-5f);
    }

    [TestMethod]
    public void ExponentialRampThroughZeroIsRefusedAtTheCall()
    {
        Param.SetValueAtTime(0f, 0.0);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Param.ExponentialRampToValueAtTime(1f, 1.0));
    }

    [TestMethod]
    public void SetTargetApproachesAndNeverArrives()
    {
        Param.SetValueAtTime(1f, 0.0);
        Param.SetTargetAtTime(0f, 0.0, 0.1);

        Assert.AreEqual(Math.Exp(-1), Param.EvaluateAt(0.1), 1e-5f, "one time constant covers about 63 %");
        Assert.AreEqual(Math.Exp(-5), Param.EvaluateAt(0.5), 1e-5f);
        Assert.IsTrue(Param.EvaluateAt(10.0) > 0f, "it approaches the target and never reaches it");
    }

    [TestMethod]
    public void SetTargetWithNoTimeConstantIsRefused()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Param.SetTargetAtTime(0f, 0.0, 0.0));
    }

    [TestMethod]
    public void SetValueCurveInterpolatesAcrossItsWindowAndHoldsItsLastSample()
    {
        Param.SetValueAtTime(0f, 0.0);
        Param.SetValueCurveAtTime([0f, 1f], 1.0, 1.0);

        Assert.AreEqual(0f, Param.EvaluateAt(1.0), 1e-6f, "the curve starts at its first sample");
        Assert.AreEqual(0.5f, Param.EvaluateAt(1.5), 1e-6f);
        Assert.AreEqual(1f, Param.EvaluateAt(2.0), 1e-6f);
        Assert.AreEqual(1f, Param.EvaluateAt(3.0), 1e-6f, "and holds its last sample afterwards");
    }

    [TestMethod]
    public void AnEventInsideACurveWindowIsRefused()
    {
        Param.SetValueCurveAtTime([0f, 1f], 1.0, 1.0);

        Assert.ThrowsExactly<InvalidOperationException>(() => Param.SetValueAtTime(0.5f, 1.5));
    }

    [TestMethod]
    public void CancelScheduledValuesDropsTheEventsAfterItAndFallsBackToTheSegmentInForce()
    {
        Param.SetValueAtTime(0f, 0.0);
        Param.LinearRampToValueAtTime(1f, 1.0);
        Param.CancelScheduledValues(0.5);

        Assert.AreEqual(0f, Param.EvaluateAt(0.75), 1e-6f, "with the ramp cancelled the value is the ramp's start");
    }

    [TestMethod]
    public void CancelAndHoldFreezesTheValueTheRampHadReached()
    {
        Param.SetValueAtTime(0f, 0.0);
        Param.LinearRampToValueAtTime(1f, 1.0);
        Param.CancelAndHoldAtTime(0.5);

        Assert.AreEqual(0.5f, Param.EvaluateAt(0.5), 1e-6f);
        Assert.AreEqual(0.5f, Param.EvaluateAt(0.75), 1e-6f, "a hold is a hold: the value stays where it was caught");
        Assert.AreEqual(0.5f, Param.EvaluateAt(2.0), 1e-6f);
    }

    [TestMethod]
    public void AssigningTheValueDoesNotCancelARampScheduledForTheFuture()
    {
        Param.SetValueAtTime(0f, 0.0);
        Param.LinearRampToValueAtTime(1f, 1.0);
        Param.Value = 0.5f;

        Assert.AreEqual(0.75f, Param.EvaluateAt(0.5), 1e-6f, "the ramp survives, from its new start");
        Assert.AreEqual(1f, Param.EvaluateAt(1.0), 1e-6f);
    }

    [TestMethod]
    public void AnExplicitEventEarlierThanTheLastOneIsRefused()
    {
        Param.SetValueAtTime(0f, 1.0);

        Assert.ThrowsExactly<InvalidOperationException>(() => Param.SetValueAtTime(1f, 0.5));
    }

    [TestMethod]
    public void EverySchedulingVerbIsPostedToTheSink()
    {
        // A parameter's verbs are public API; where they land is the port's business. A sink attached
        // to a parameter has to see every one of them, in the shape the render thread can act on, or
        // the two implementations would drift one verb at a time and nothing would say so.
        var sink = new RecordingParamSink();

        Param.AttachSink(sink);

        Param.Value = 0.5f;
        Param.SetValueAtTime(0.25f, 1.0);
        Param.LinearRampToValueAtTime(0.75f, 2.0);
        Param.ExponentialRampToValueAtTime(0.5f, 3.0);
        Param.SetTargetAtTime(0.125f, 4.0, 0.5);
        Param.SetValueCurveAtTime([0f, 1f], 5.0, 1.0);
        Param.CancelScheduledValues(6.0);
        Param.CancelAndHoldAtTime(7.0);

        CollectionAssert.AreEqual(
            new[]
            {
                "assign 0.5",
                "set 0.25 at 1",
                "linear 0.75 at 2",
                "exponential 0.5 at 3",
                "target 0.125 from 4 over 0.5",
                "curve 2 samples from 5 over 1",
                "cancel from 6",
                "cancel and hold from 7",
            },
            sink.Seen);
    }

    [TestMethod]
    public void AClampedValueReachesTheSinkAlreadyClamped()
    {
        // The range is the parameter's, and it is applied once: a renderer that had to clamp again
        // would be a second opinion about the API's own contract.
        var sink = new RecordingParamSink();
        var panner = new StereoPannerNode(_context);

        panner.Pan.AttachSink(sink);
        panner.Pan.SetValueAtTime(5f, 1.0);

        CollectionAssert.AreEqual(new[] { "set 1 at 1" }, sink.Seen);
    }

    [TestMethod]
    public void TheTimelineStillAnswersWhileASinkIsAttached()
    {
        // Value is public and has to answer with the value the audio is using, so the managed copy
        // stays complete while both implementations exist. This is the assertion that keeps the
        // duplication honest rather than accidental.
        Param.AttachSink(new RecordingParamSink());

        Param.SetValueAtTime(0f, 0.0);
        Param.LinearRampToValueAtTime(1f, 1.0);

        Assert.AreEqual(0.5f, Param.EvaluateAt(0.5), 1e-6f, "the timeline is still the timeline");
    }

    /// <summary>A sink that writes down what it was told, in words a test can compare.</summary>
    private sealed class RecordingParamSink : IAudioParamSink
    {
        public List<string> Seen { get; } = [];

        public void Assign(float value) => Seen.Add($"assign {value}");

        public void SetValueAtTime(float value, double when) => Seen.Add($"set {value} at {when}");

        public void LinearRampToValueAtTime(float value, double when) =>
            Seen.Add($"linear {value} at {when}");

        public void ExponentialRampToValueAtTime(float value, double when) =>
            Seen.Add($"exponential {value} at {when}");

        public void SetTargetAtTime(float target, double startTime, double timeConstant) =>
            Seen.Add($"target {target} from {startTime} over {timeConstant}");

        public void SetValueCurveAtTime(ReadOnlySpan<float> values, double startTime, double duration) =>
            Seen.Add($"curve {values.Length} samples from {startTime} over {duration}");

        public void CancelScheduledValues(double cancelTime) => Seen.Add($"cancel from {cancelTime}");

        public void CancelAndHoldAtTime(double cancelTime) =>
            Seen.Add($"cancel and hold from {cancelTime}");
    }
}
