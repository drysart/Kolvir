using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Kolvir.Backend.Headless;

namespace Kolvir.Feature.Animations.Tests;

/// <summary>
/// The gauge's fill as the feature animates it: one timeline moving
/// <see cref="Gauge.Percent"/>, which is what the arc and its colour come from.
/// </summary>
/// <remarks>
/// <para>
/// The scheduler the tests drive is the one the application was given, so what is being proved is
/// the production path - the control asks the application for its clock - and not a stand-in beside
/// it. The clock only moves when a test moves it.
/// </para>
/// <para>
/// Only the arc moves. The readout keeps showing <see cref="Gauge.Value"/> on every frame, so a test
/// that drives a transition and pins the text is pinning the target rather than the fill.
/// </para>
/// <para>
/// The four edges worth pinning are the ones a transition can be interrupted in the middle of: a
/// duration set on a gauge that is already where it belongs, a value turned round mid-flight, a
/// duration removed mid-flight, and an application that never called <c>AddAnimations()</c>. Each of
/// them ends with the fill exactly on its target rather than somewhere in between.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("Animations")]
public sealed class GaugeAnimationTests : AnimationsTestBase
{
    private static readonly TimeSpan TwoHundred = TimeSpan.FromMilliseconds(200);

    [TestMethod]
    public void OnlyTheFillAnimatesAndTheReadoutStaysOnTheValue()
    {
        using var scene = AnimatedGauge.Create(TwoHundred);

        var gauge = scene.Gauge;

        gauge.Value = 100f;

        Assert.AreEqual(0f, gauge.Percent, 0.001f, "the fill starts where the gauge is, not at the target");
        Assert.AreEqual(
            "100%",
            gauge.ValueText,
            "the readout shows the value the moment it is assigned, before the fill has moved");

        float previous = gauge.Percent;

        foreach (float expected in new[] { 0.4375f, 0.75f, 0.9375f })
        {
            scene.Harness.Frame(50);

            Assert.IsTrue(
                gauge.Percent > previous,
                $"the arc keeps travelling: {gauge.Percent} should be past {previous}");
            Assert.AreEqual(expected, gauge.Percent, 0.005f, "EaseOutQuad, frame by frame");

            Assert.AreEqual(
                "100%",
                gauge.ValueText,
                "and the readout never follows the fill - it is the value that was assigned");

            previous = gauge.Percent;
        }

        scene.Harness.Frame(50);

        Assert.AreEqual(1f, gauge.Percent, 0.000001f, "the animation ends on the target");
        Assert.AreEqual("100%", gauge.ValueText, "with the readout unchanged throughout");
        Assert.IsFalse(scene.Harness.Scheduler.IsRunning, "and the application's clock stopped with it");
    }

    [TestMethod]
    public void TheEasingIsTheOneTheGaugeWasGiven()
    {
        using var scene = AnimatedGauge.Create(TwoHundred);

        var gauge = scene.Gauge;
        gauge.ValueEasing = Easing.Linear;
        gauge.Value = 100f;

        scene.Harness.Frame(100);

        Assert.AreEqual(0.5f, gauge.Percent, 0.002f, "linear is linear");
    }

    [TestMethod]
    public void ChangingTheEasingMidFlightAffectsTheNextTransitionOnly()
    {
        using var scene = AnimatedGauge.Create(TwoHundred);

        var gauge = scene.Gauge;
        gauge.Value = 100f;

        scene.Harness.Frame(50);

        float inFlight = gauge.Percent;
        Assert.AreEqual(0.4375f, inFlight, 0.005f, "a quarter of the way through EaseOutQuad");

        gauge.ValueEasing = Easing.Linear;

        Assert.AreEqual(inFlight, gauge.Percent, 0.000001f, "the transition in flight is not restarted");

        scene.Harness.Frame(50);

        Assert.AreEqual(0.75f, gauge.Percent, 0.005f, "and still follows the curve it began with");

        gauge.Value = 0f;
        scene.Harness.Frame(100);

        Assert.AreEqual(0.375f, gauge.Percent, 0.005f, "the next transition starts from here on the new curve");
    }

    [TestMethod]
    public void ARetargetMidFlightTurnsRoundFromWhereTheFillIs()
    {
        using var scene = AnimatedGauge.Create(TwoHundred);

        var gauge = scene.Gauge;

        gauge.Value = 100f;
        scene.Harness.Frame(50);

        float filling = gauge.Percent;
        Assert.IsTrue(filling is > 0.1f and < 0.9f, "the fill is in the air");

        gauge.Value = 0f;

        Assert.AreEqual(filling, gauge.Percent, 0.000001f, "turning round starts from where it had got to");

        scene.Harness.Frame(40);

        Assert.IsTrue(gauge.Percent < filling, "and it is on its way back down");

        scene.Harness.Frame(200);

        Assert.AreEqual(0f, gauge.Percent, 0.000001f, "reaching the target it turned towards");
    }

    [TestMethod]
    public void RemovingTheDurationMidFlightSettlesTheGauge()
    {
        using var scene = AnimatedGauge.Create(TwoHundred);

        var gauge = scene.Gauge;
        gauge.Value = 100f;
        scene.Harness.Frame(100);

        Assert.IsTrue(gauge.Percent is > 0.1f and < 0.9f, "the fill is in the air");

        gauge.ValueDuration = null;

        Assert.AreEqual(1f, gauge.Percent, 0.000001f, "removing the duration lands it on its target");
        Assert.IsFalse(scene.Harness.Scheduler.IsRunning, "and gives the application its clock back");
    }

    [TestMethod]
    public void WithoutAClockTheGaugeSnaps()
    {
        using var scene = AnimatedGauge.Create(TwoHundred, registerScheduler: false);

        var gauge = scene.Gauge;

        gauge.Value = 100f;

        Assert.AreEqual(1f, gauge.Percent, 0.000001f, "no AddAnimations() means no animation, not a stuck fill");
        Assert.AreEqual("100%", gauge.ValueText);

        gauge.Value = 40f;

        Assert.AreEqual(0.4f, gauge.Percent, 0.000001f);
    }

    [TestMethod]
    public void ADurationSetOnAGaugeThatIsAlreadyThereMovesNothing()
    {
        using var scene = AnimatedGauge.Create();

        var gauge = scene.Gauge;

        Assert.IsNull(gauge.ValueDuration, "a gauge that never asked for one has none");

        gauge.ValueDuration = TwoHundred;

        Assert.AreEqual(TwoHundred, gauge.ValueDuration);
        Assert.AreEqual(0f, gauge.Percent, 0.000001f, "there is no transition to animate");
        Assert.IsFalse(scene.Harness.Scheduler.IsRunning, "so no clock starts");

        gauge.Value = 100f;
        scene.Harness.Frame(100);

        Assert.IsTrue(gauge.Percent is > 0.1f and < 0.9f, "the next change does use it");
    }

    [TestMethod]
    public void AZeroDurationGoesStraightThere()
    {
        using var scene = AnimatedGauge.Create(TimeSpan.Zero);

        var gauge = scene.Gauge;
        gauge.Value = 75f;

        Assert.AreEqual(0.75f, gauge.Percent, 0.000001f);
        Assert.IsFalse(scene.Harness.Scheduler.IsRunning);
    }

    [TestMethod]
    public void ANegativeDurationIsRejected()
    {
        using var scene = AnimatedGauge.Create();

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => scene.Gauge.ValueDuration = TimeSpan.FromMilliseconds(-1));
    }

    /// <summary>
    /// One gauge in a laid-out window, an application the feature was registered with, and the
    /// harness whose clock and frames the test drives.
    /// </summary>
    private sealed class AnimatedGauge : IDisposable
    {
        private readonly Application _application;

        private AnimatedGauge(AnimationHarness harness, Application application, Gauge gauge)
        {
            Harness = harness;
            _application = application;
            Gauge = gauge;
        }

        public AnimationHarness Harness { get; }

        public Gauge Gauge { get; }

        /// <param name="duration">The transition's duration, or null for a gauge that animates nothing.</param>
        /// <param name="registerScheduler">
        /// False to build an application that never opted into the feature, which is what has to
        /// degrade to a jump.
        /// </param>
        public static AnimatedGauge Create(TimeSpan? duration = null, bool registerScheduler = true)
        {
            var harness = new AnimationHarness();
            var options = new ApplicationOptions();

            if (registerScheduler)
            {
                options.ConfigureServices = services => services.AddSingleton(harness.Scheduler).AddAnimations();
            }

            var application = new Application(new HeadlessApplicationBackend(), options);

            var gauge = new Gauge { Minimum = 0f, Maximum = 100f, Value = 0f };
            var window = new Window("gauge", gauge) { ClientSize = new SKSize(260f, 130f) };
            window.Host.PerformLayout();

            if (duration is { } value)
            {
                gauge.ValueDuration = value;
            }

            return new AnimatedGauge(harness, application, gauge);
        }

        public void Dispose()
        {
            _application.Dispose();
            Harness.Dispose();
        }
    }
}
