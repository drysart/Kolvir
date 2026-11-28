using SkiaSharp;
using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// The backdrop filter description, its per-control realization and the property that owns one.
/// </summary>
/// <remarks>
/// <para>
/// The type is a value: it compares by concrete kind and by everything it describes, so a render pass
/// that rebuilds it every time assigns what the control already has and does no work. That is most of
/// what these tests are about, because it is the property the VDOM layer will lean on.
/// </para>
/// <para>
/// Ownership is the other half. A description is shareable and a realization is not, so the tests
/// below count realizations and disposals through a recording subclass and dispose one of two
/// controls sharing a filter, which is the use-after-dispose the split exists to prevent.
/// </para>
/// </remarks>
[TestClass]
public sealed class BackdropFilterTests : HeadlessTestBase
{
    /// <summary>One description shared by every test that needs a real blur, as an application would.</summary>
    private static readonly BackdropBlur SharedBlur = new(4f);

    [TestMethod]
    public void TwoBlursOfOneRadiusAreEqual()
    {
        var left = new BackdropBlur(8f);
        var right = new BackdropBlur(8f);

        Assert.IsTrue(left == right, "a description is a value");
        Assert.IsTrue(left.Equals(right), "and so is its Equals");
        Assert.IsTrue(right.Equals((BackdropFilter)left), "in both directions");
        Assert.AreEqual(left.GetHashCode(), right.GetHashCode(), "equal values hash the same");
    }

    [TestMethod]
    public void BlursOfDifferentRadiiAreNotEqual()
    {
        var soft = new BackdropBlur(4f);
        var wide = new BackdropBlur(8f);

        Assert.IsTrue(soft != wide, "the radius is part of what a blur is");
        Assert.IsFalse(soft.Equals(wide));
        Assert.IsFalse(Equals(soft, null), "and a filter is not null");
        Assert.IsTrue((BackdropFilter?)null == null, "two nulls are equal");
    }

    [TestMethod]
    public void ABlurIsNeverEqualToOneOfAnotherKind()
    {
        // A subclass with the same members as a blur and the same numbers: only the concrete kind
        // tells them apart, which is the rule RowOrColumnStyle uses for row and column styles.
        BackdropFilter lookalike = new LookalikeBlur(8f);
        var blur = new BackdropBlur(8f);

        Assert.IsFalse(blur.Equals(lookalike), "a different kind is never equal, however its numbers read");
        Assert.IsFalse(lookalike.Equals(blur));
        Assert.IsTrue(blur != lookalike);
    }

    [TestMethod]
    public void ABlurRemembersItsRadius()
    {
        Assert.AreEqual(6f, new BackdropBlur(6f).Sigma, "the description carries the radius and nothing else");
    }

    [TestMethod]
    public void ABlurReachesThreeSigma()
    {
        using var realization = new BackdropBlur(4f).Realize();

        Assert.IsNotNull(realization.ImageFilter, "a real blur is a filter");
        Assert.AreEqual(12f, realization.Reach, "3 x 4, rounded up");
    }

    [TestMethod]
    public void ABlurOfZeroRealizesNothing()
    {
        var realization = new BackdropBlur(0f).Realize();

        Assert.AreSame(BackdropFilterRealization.None, realization, "a no-op has one stateless realization");
        Assert.IsNull(realization.ImageFilter, "which is no layer at all");
        Assert.AreEqual(0f, realization.Reach, "and reads nothing from the surface");

        realization.Dispose();
    }

    [TestMethod]
    [DataRow(-1f)]
    [DataRow(float.NaN)]
    public void ARadiusThatIsNotABlurThrows(float sigma)
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new BackdropBlur(sigma));
    }

    [TestMethod]
    public void AssigningAnEqualFilterDoesNothing()
    {
        var (root, card) = Stage(null);
        using var scene = HeadlessScene.Create(root, 200f, 160f);
        scene.Paint();

        var tracked = new RecordingFilter(1);
        card.BackdropFilter = tracked;
        scene.Paint();

        var realization = card.RealizedBackdrop;

        Assert.AreEqual(1, tracked.Realizations, "the first assignment realizes once");
        Assert.IsFalse(scene.Host.IsUpdatePending, "and the frame that drew it settled the repaint");

        card.BackdropFilter = new RecordingFilter(1);

        Assert.AreSame(realization, card.RealizedBackdrop, "an equal value is not realized again");
        Assert.AreEqual(1, tracked.Realizations, "so the description was asked for nothing");
        Assert.IsFalse(scene.Host.IsUpdatePending, "and no frame was asked for");
    }

    [TestMethod]
    public void ReplacingAFilterDisposesTheRealizationItReplaced()
    {
        var (root, card) = Stage(null);
        using var scene = HeadlessScene.Create(root, 200f, 160f);
        scene.Paint();

        var first = new RecordingFilter(1);
        var second = new RecordingFilter(2);

        card.BackdropFilter = first;
        var previous = card.RealizedBackdrop;
        scene.Paint();

        card.BackdropFilter = second;

        Assert.AreEqual(1, first.Disposals, "the realization a control owns is released when it is replaced");
        Assert.AreNotSame(previous, card.RealizedBackdrop, "and the control holds the new one");
        Assert.AreEqual(1, second.Realizations);
        Assert.IsTrue(scene.Host.IsUpdatePending, "a different filter is a different picture");
    }

    [TestMethod]
    public void ClearingAFilterDisposesTheRealizationAndStopsInvalidating()
    {
        var (root, card) = Stage(null);
        using var scene = HeadlessScene.Create(root, 200f, 160f);
        scene.Paint();

        var tracked = new RecordingFilter(1);
        card.BackdropFilter = tracked;
        scene.Paint();

        card.BackdropFilter = null;

        Assert.AreEqual(1, tracked.Disposals, "clearing the property releases what it realized");
        Assert.IsNull(card.RealizedBackdrop);
        Assert.IsTrue(scene.Host.IsUpdatePending, "and the control repaints without its frost");
    }

    [TestMethod]
    public void ARealizationIsDisposedTwiceSafelyAndByItsOwnAct()
    {
        var realization = new BackdropBlur(4f).Realize();

        Assert.IsNotNull(realization.ImageFilter, "a real blur owns a filter");

        realization.Dispose();

        Assert.IsNull(
            realization.ImageFilter,
            "disposing clears the filter itself, so the second call has nothing to release and does not lean on SkiaSharp");
        Assert.AreEqual(12f, realization.Reach, "the reach still describes what the control painted");

        realization.Dispose();
    }

    [TestMethod]
    public void DisposingAControlReleasesItsRealization()
    {
        var (root, card) = Stage(null);
        using var scene = HeadlessScene.Create(root, 200f, 160f);

        var tracked = new RecordingFilter(1);
        card.BackdropFilter = tracked;
        scene.Paint();

        card.Dispose();

        Assert.AreEqual(1, tracked.Disposals, "the control releases what it owns");
        Assert.IsNull(card.RealizedBackdrop);
    }

    [TestMethod]
    public void TheFrostIsPaintedOverTheBackdropAndUnderTheControlsOwnContent()
    {
        var stripes = new Stripes();
        var card = Frosted(new SKRect(40f, 20f, 160f, 100f));

        var content = new Panel
        {
            Bounds = new SKRect(60f, 40f, 100f, 70f),
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = SKColors.Black,
        };

        card.Controls.Add(content);
        stripes.Controls.Add(card);

        using var scene = HeadlessScene.Create(stripes, 200f, 120f);

        var glass = scene.PixelAt(55, 30);

        Assert.AreNotEqual(SKColors.White, glass, "the stripes under the card are blurred, not merely drawn over");
        Assert.AreNotEqual(SKColors.Black, glass, "in both directions");

        Assert.AreEqual(
            SKColors.Black,
            scene.PixelAt(120, 75),
            "the control's own content is painted over the frost and is not blurred");
    }

    [TestMethod]
    public void TwoControlsMayShareOneFilterAndDisposingOneLeavesTheOtherPainting()
    {
        var stripes = new Stripes();
        var first = Frosted(new SKRect(10f, 20f, 70f, 80f));
        var second = Frosted(new SKRect(110f, 20f, 170f, 80f));

        first.Name = "first";
        second.Name = "second";

        stripes.Controls.Add(first);
        stripes.Controls.Add(second);

        using var scene = HeadlessScene.Create(stripes, 200f, 120f);

        var before = scene.PixelAt(140, 50);

        Assert.AreNotEqual(SKColors.Black, before, "the frost has blurred the stripes under it");
        Assert.AreNotEqual(SKColors.White, before, "in both directions");

        first.Dispose();
        scene.Paint();

        Assert.AreEqual(before, scene.PixelAt(140, 50), "the surviving control still paints through its own filter");
    }

#if DEBUG
    [TestMethod]
    public void AFrostInsideAFadedAncestorThrowsInDebug()
    {
        var root = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = SKColors.White,
            Opacity = 0.5f,
            Name = "faded",
        };

        var frosted = new Panel
        {
            Bounds = new SKRect(10f, 10f, 60f, 60f),
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = SKColors.Gray,
            BackdropFilter = SharedBlur,
            Name = "frosted",
        };

        root.Controls.Add(frosted);
        using var scene = HeadlessScene.Create(root, 200f, 160f);
        using var bitmap = new SKBitmap(new SKImageInfo(200, 160, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);

        var error = Assert.ThrowsExactly<InvalidOperationException>(() => frosted.Render(canvas));

        StringAssert.Contains(error.Message, "frosted", "the frosted control is named");
        StringAssert.Contains(error.Message, "faded", "and so is the ancestor responsible");
    }

    [TestMethod]
    public void AFrostInsideAFilteredAncestorThrowsInDebug()
    {
        using var outerFilter = ControlFilter.Blur(2f);

        var root = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = SKColors.White,
            Filter = outerFilter,
            Name = "filtered",
        };

        var frosted = new Panel
        {
            Bounds = new SKRect(10f, 10f, 60f, 60f),
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = SKColors.Gray,
            BackdropFilter = SharedBlur,
            Name = "frosted",
        };

        root.Controls.Add(frosted);
        using var scene = HeadlessScene.Create(root, 200f, 160f);
        using var bitmap = new SKBitmap(new SKImageInfo(200, 160, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);

        var error = Assert.ThrowsExactly<InvalidOperationException>(() => frosted.Render(canvas));

        StringAssert.Contains(error.Message, "filtered", "the ancestor that created the layer is named");
    }
#endif

    /// <summary>A filled stage with one card on it, unfrosted to begin with.</summary>
    private static (Panel Root, Panel Card) Stage(BackdropFilter? filter)
    {
        var root = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = SKColors.White,
        };

        var card = new Panel
        {
            Bounds = new SKRect(20f, 20f, 120f, 100f),
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = SKColors.Gray,
            BackdropFilter = filter,
        };

        root.Controls.Add(card);
        return (root, card);
    }

    /// <summary>A frosted card over the shared blur.</summary>
    private static Panel Frosted(SKRect bounds) => new()
    {
        Bounds = bounds,
        Padding = Thickness.Empty,
        Border = Border.None,
        BackColor = SKColors.Transparent,
        BackdropFilter = SharedBlur,
    };

    /// <summary>Vertical black and white stripes, so a blurred sample of them is neither colour.</summary>
    private sealed class Stripes : Control
    {
        public Stripes()
        {
            Padding = Thickness.Empty;
            Border = Border.None;
            Dock = DockStyle.Fill;
        }

        protected override void OnPaint(SKCanvas canvas, SKRect bounds)
        {
            base.OnPaint(canvas, bounds);

            using var dark = new SKPaint { Color = SKColors.Black };
            using var light = new SKPaint { Color = SKColors.White };

            for (float x = bounds.Left; x < bounds.Right; x += 20f)
            {
                canvas.DrawRect(SKRect.Create(x, bounds.Top, 10f, bounds.Height), dark);
                canvas.DrawRect(SKRect.Create(x + 10f, bounds.Top, 10f, bounds.Height), light);
            }
        }
    }

    /// <summary>
    /// A description that reports every realization and every disposal, so a test can see what the
    /// control did rather than inferring it from pixels.
    /// </summary>
    private sealed class RecordingFilter : BackdropFilter
    {
        private readonly int _tag;

        public RecordingFilter(int tag) => _tag = tag;

        /// <summary>How many times a control asked this description to realize itself.</summary>
        public int Realizations { get; private set; }

        /// <summary>How many realizations of this description have been disposed.</summary>
        public int Disposals { get; private set; }

        public override bool Equals(BackdropFilter? other) =>
            other is not null && other.GetType() == GetType() && ((RecordingFilter)other)._tag == _tag;

        public override int GetHashCode() => HashCode.Combine(GetType(), _tag);

        internal override BackdropFilterRealization Realize()
        {
            Realizations++;
            return new RecordingRealization(this);
        }

        private sealed class RecordingRealization : BackdropFilterRealization
        {
            private readonly RecordingFilter _owner;

            public RecordingRealization(RecordingFilter owner)
            {
                _owner = owner;
                ImageFilter = SKImageFilter.CreateBlur(2f, 2f);
                Reach = 6f;
            }

            public override void Dispose()
            {
                _owner.Disposals++;
                ImageFilter?.Dispose();
            }
        }
    }

    /// <summary>A second kind of filter with a blur's members, to prove the type takes part in equality.</summary>
    private sealed class LookalikeBlur : BackdropFilter
    {
        private readonly float _sigma;

        public LookalikeBlur(float sigma) => _sigma = sigma;

        public override bool Equals(BackdropFilter? other) =>
            other is not null && other.GetType() == GetType() && ((LookalikeBlur)other)._sigma == _sigma;

        public override int GetHashCode() => HashCode.Combine(GetType(), _sigma);

        internal override BackdropFilterRealization Realize() => BackdropFilterRealization.None;
    }
}
