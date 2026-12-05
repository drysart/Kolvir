using SkiaSharp;
using Kolvir;
using Kolvir.Multiline;

namespace Kolvir.Tests;

/// <summary>
/// <see cref="ScrollbarTheme"/>: the one resolver behind every part's colour, the per-state
/// overrides, the arrow-button switch, and the passthrough the scrolling containers give their
/// bars.
/// </summary>
/// <remarks>
/// The colour assertions call the resolver rather than sampling paint, so they describe the rule
/// instead of a position on a bitmap. The two render tests cover what only a frame can: the default
/// appearance is unchanged and a theme really changes pixels.
/// </remarks>
[TestClass]
[TestCategory("Headless")]
public sealed class ScrollbarThemeTests : HeadlessTestBase
{
    private static readonly SKColor TrackOn = new(0xFF101010);
    private static readonly SKColor TrackHover = new(0xFF202020);
    private static readonly SKColor TrackPressed = new(0xFF303030);
    private static readonly SKColor TrackOff = new(0xFF404040);
    private static readonly SKColor ButtonOn = new(0xFF505050);
    private static readonly SKColor ButtonHover = new(0xFF606060);
    private static readonly SKColor ButtonPressed = new(0xFF707070);
    private static readonly SKColor ButtonOff = new(0xFF808080);
    private static readonly SKColor ArrowOn = new(0xFF909090);
    private static readonly SKColor ArrowHover = new(0xFFA0A0A0);
    private static readonly SKColor ArrowPressed = new(0xFFB0B0B0);
    private static readonly SKColor ArrowOff = new(0xFFC0C0C0);
    private static readonly SKColor ThumbOn = new(0xFFD0D0D0);
    private static readonly SKColor ThumbHover = new(0xFFE0E0E0);
    private static readonly SKColor ThumbPressed = new(0xFFF0F0F0);
    private static readonly SKColor ThumbOff = new(0xFF0A0A0A);

    private static readonly ScrollbarTheme States = new()
    {
        TrackColor = TrackOn,
        TrackHoverColor = TrackHover,
        TrackPressedColor = TrackPressed,
        TrackDisabledColor = TrackOff,
        ButtonColor = ButtonOn,
        ButtonHoverColor = ButtonHover,
        ButtonPressedColor = ButtonPressed,
        ButtonDisabledColor = ButtonOff,
        ArrowColor = ArrowOn,
        ArrowHoverColor = ArrowHover,
        ArrowPressedColor = ArrowPressed,
        ArrowDisabledColor = ArrowOff,
        ThumbColor = ThumbOn,
        ThumbHoverColor = ThumbHover,
        ThumbPressedColor = ThumbPressed,
        ThumbDisabledColor = ThumbOff,
    };

    [TestMethod]
    public void TheEnabledStateResolvesEveryPartToItsOverride()
    {
        Assert.AreEqual(TrackOn, States.Resolve(ScrollbarPart.Track, ScrollbarState.Enabled));
        Assert.AreEqual(ButtonOn, States.Resolve(ScrollbarPart.Button, ScrollbarState.Enabled));
        Assert.AreEqual(ArrowOn, States.Resolve(ScrollbarPart.Arrow, ScrollbarState.Enabled));
        Assert.AreEqual(ThumbOn, States.Resolve(ScrollbarPart.Thumb, ScrollbarState.Enabled));
    }

    [TestMethod]
    public void HoveringResolvesEveryPartToItsHoverOverride()
    {
        Assert.AreEqual(TrackHover, States.Resolve(ScrollbarPart.Track, ScrollbarState.Hover));
        Assert.AreEqual(ButtonHover, States.Resolve(ScrollbarPart.Button, ScrollbarState.Hover));
        Assert.AreEqual(ArrowHover, States.Resolve(ScrollbarPart.Arrow, ScrollbarState.Hover));
        Assert.AreEqual(ThumbHover, States.Resolve(ScrollbarPart.Thumb, ScrollbarState.Hover));
    }

    [TestMethod]
    public void PressingResolvesEveryPartToItsPressedOverride()
    {
        Assert.AreEqual(TrackPressed, States.Resolve(ScrollbarPart.Track, ScrollbarState.Pressed));
        Assert.AreEqual(ButtonPressed, States.Resolve(ScrollbarPart.Button, ScrollbarState.Pressed));
        Assert.AreEqual(ArrowPressed, States.Resolve(ScrollbarPart.Arrow, ScrollbarState.Pressed));
        Assert.AreEqual(ThumbPressed, States.Resolve(ScrollbarPart.Thumb, ScrollbarState.Pressed));
    }

    [TestMethod]
    public void DisablingResolvesEveryPartToItsDisabledOverride()
    {
        Assert.AreEqual(TrackOff, States.Resolve(ScrollbarPart.Track, ScrollbarState.Disabled));
        Assert.AreEqual(ButtonOff, States.Resolve(ScrollbarPart.Button, ScrollbarState.Disabled));
        Assert.AreEqual(ArrowOff, States.Resolve(ScrollbarPart.Arrow, ScrollbarState.Disabled));
        Assert.AreEqual(ThumbOff, States.Resolve(ScrollbarPart.Thumb, ScrollbarState.Disabled));
    }

    [TestMethod]
    public void AnUnsetColourKeepsTheBuiltInColourForThatPartAndState()
    {
        var theme = ScrollbarTheme.Default with { ThumbColor = SKColors.HotPink };

        Assert.AreEqual(SKColors.HotPink, theme.Resolve(ScrollbarPart.Thumb, ScrollbarState.Enabled));
        Assert.AreEqual(
            Theme.MutedForeground.WithAlpha(0x99),
            theme.Resolve(ScrollbarPart.Thumb, ScrollbarState.Hover),
            "the hover colour was not overridden, so it stays built-in");
        Assert.AreEqual(
            Theme.DisabledForeground.WithAlpha(0x30),
            theme.Resolve(ScrollbarPart.Thumb, ScrollbarState.Disabled),
            "and so does the disabled colour");
        Assert.AreEqual(
            Theme.Secondary,
            theme.Resolve(ScrollbarPart.Button, ScrollbarState.Enabled),
            "a thumb override does not leak into another part");
    }

    [TestMethod]
    public void TheBuiltInStateTableIsTheShippedAppearance()
    {
        var theme = ScrollbarTheme.Default;

        Assert.AreEqual(Theme.Secondary, theme.Resolve(ScrollbarPart.Button, ScrollbarState.Enabled));
        Assert.AreEqual(Theme.SecondaryHover, theme.Resolve(ScrollbarPart.Button, ScrollbarState.Hover));
        Assert.AreEqual(Theme.SecondaryPressed, theme.Resolve(ScrollbarPart.Button, ScrollbarState.Pressed));
        Assert.AreEqual(Theme.DisabledBackground, theme.Resolve(ScrollbarPart.Button, ScrollbarState.Disabled));

        Assert.AreEqual(Theme.Secondary, theme.Resolve(ScrollbarPart.Track, ScrollbarState.Enabled));
        Assert.AreEqual(Theme.Secondary, theme.Resolve(ScrollbarPart.Track, ScrollbarState.Hover));
        Assert.AreEqual(Theme.Secondary, theme.Resolve(ScrollbarPart.Track, ScrollbarState.Pressed));
        Assert.AreEqual(Theme.DisabledBackground, theme.Resolve(ScrollbarPart.Track, ScrollbarState.Disabled));

        Assert.AreEqual(Theme.MutedForeground, theme.Resolve(ScrollbarPart.Arrow, ScrollbarState.Enabled));
        Assert.AreEqual(Theme.MutedForeground, theme.Resolve(ScrollbarPart.Arrow, ScrollbarState.Hover));
        Assert.AreEqual(Theme.MutedForeground, theme.Resolve(ScrollbarPart.Arrow, ScrollbarState.Pressed));
        Assert.AreEqual(Theme.DisabledForeground, theme.Resolve(ScrollbarPart.Arrow, ScrollbarState.Disabled));

        Assert.AreEqual(
            Theme.MutedForeground.WithAlpha(0x66),
            theme.Resolve(ScrollbarPart.Thumb, ScrollbarState.Enabled));
        Assert.AreEqual(
            Theme.MutedForeground.WithAlpha(0x99),
            theme.Resolve(ScrollbarPart.Thumb, ScrollbarState.Hover));
        Assert.AreEqual(Theme.Accent, theme.Resolve(ScrollbarPart.Thumb, ScrollbarState.Pressed));
        Assert.AreEqual(
            Theme.DisabledForeground.WithAlpha(0x30),
            theme.Resolve(ScrollbarPart.Thumb, ScrollbarState.Disabled));

        Assert.AreEqual(Theme.Border, theme.Resolve(ScrollbarPart.Separator, ScrollbarState.Enabled));
    }

    [TestMethod]
    public void AThemeColourIsResolvedWhenItIsPainted()
    {
        var theme = ScrollbarTheme.Default with { ThumbColor = ThemeColor.Accent };
        var original = Theme.Accent;
        var swapped = new SKColor(0xFF123456);

        Theme.Accent = swapped;

        try
        {
            Assert.AreEqual(
                swapped,
                theme.Resolve(ScrollbarPart.Thumb, ScrollbarState.Enabled),
                "a palette role follows a palette swap instead of freezing the colour");
        }
        finally
        {
            Theme.Accent = original;
        }
    }

    [TestMethod]
    public void RemovingTheArrowsGivesTheirSpaceToTheTrackAndLeavesNoDeadArea()
    {
        var bar = HorizontalBar(value: 50f);
        using var scene = HeadlessScene.Create(bar, 220f, 20f);

        Assert.AreEqual(16f, bar.TrackRect.Left, 0.01f, "the built-in bar reserves an arrow at each end");

        bar.ScrollbarTheme = new ScrollbarTheme { ShowArrows = false };

        Assert.AreEqual(0f, bar.TrackRect.Left, 0.01f, "the track starts at the edge");
        Assert.AreEqual(bar.Width, bar.TrackRect.Width, 0.01f, "and runs the whole length");

        // The click lands where the start arrow used to be. A dead button would leave the value
        // alone; a track click pages backwards by LargeChange (10), not by SmallChange (1).
        scene.ClickAt(PointIn(bar, 6f, bar.Height / 2f));
        Assert.AreEqual(40f, bar.Value, "the old arrow area is track now");
    }

    [TestMethod]
    public void AnUnthemedBarAndAnExplicitDefaultThemePaintTheSamePixels()
    {
        using var plain = RenderOf(HorizontalBar(value: 50f));

        var explicitlyDefault = HorizontalBar(value: 50f);
        explicitlyDefault.ScrollbarTheme = ScrollbarTheme.Default;
        using var withDefaultTheme = RenderOf(explicitlyDefault);

        AssertSamePixels(plain, withDefaultTheme);
    }

    [TestMethod]
    public void ADisabledBarPaintsTheBuiltInDisabledColours()
    {
        var bar = HorizontalBar(value: 50f);
        using var scene = HeadlessScene.Create(bar, 220f, 20f);

        bar.Enabled = false;

        using var bitmap = scene.Render();

        Assert.AreEqual(
            Theme.DisabledBackground,
            bitmap.GetPixel(3, 3),
            "the disabled button is the disabled background");
        Assert.AreEqual(
            Theme.DisabledBackground,
            bitmap.GetPixel(20, 2),
            "and so is the track it sits on");
    }

    [TestMethod]
    public void AThemedBarPaintsTheThemeInsteadOfTheBuiltInColours()
    {
        var plain = HorizontalBar(value: 50f);
        using var plainBitmap = RenderOf(plain);

        var themed = HorizontalBar(value: 50f);
        themed.ScrollbarTheme = new ScrollbarTheme
        {
            ShowArrows = false,
            TrackColor = SKColors.HotPink,
            ThumbColor = SKColors.Lime,
        };
        using var themedBitmap = RenderOf(themed);

        var plainPoint = new SKPoint(plain.TrackRect.Left + 3f, plain.TrackRect.Top + 3f);
        var themedPoint = new SKPoint(themed.TrackRect.Left + 3f, themed.TrackRect.Top + 3f);

        Assert.AreEqual(
            Theme.Secondary,
            plainBitmap.GetPixel((int)plainPoint.X, (int)plainPoint.Y),
            "the default track is still the palette's secondary fill");
        Assert.AreEqual(
            SKColors.HotPink,
            themedBitmap.GetPixel((int)themedPoint.X, (int)themedPoint.Y),
            "the themed track paints the colour the theme asked for");
    }

    [TestMethod]
    public void APanelThemeReachesBarsItCreatesLaterAndBarsItAlreadyHas()
    {
        var first = new ScrollbarTheme { TrackColor = SKColors.HotPink };
        var second = first with { TrackColor = SKColors.Lime };

        var panel = new Panel
        {
            Dock = DockStyle.Fill,
            VerticalScroll = ScrollStyle.Automatic,
            ScrollbarTheme = first,
        };

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        Assert.IsNull(panel.VerticalScrollBar, "no overflow yet, so no bar exists to theme");

        for (int i = 0; i < 20; i++)
        {
            panel.Controls.Add(new Button($"Row {i}")
            {
                AutoSize = false,
                Bounds = new SKRect(0f, i * 30f, 120f, (i * 30f) + 24f),
            });
        }

        scene.Paint();

        Assert.IsNotNull(panel.VerticalScrollBar, "the rows overflow, so the bar appears");
        var bar = panel.VerticalScrollBar!;
        Assert.AreSame(first, bar.EffectiveScrollbarTheme, "a later bar paints with the panel's theme");

        panel.ScrollbarTheme = second;

        Assert.AreSame(second, bar.EffectiveScrollbarTheme, "and an existing bar follows a reassignment");
    }

    [TestMethod]
    public void AVirtualListThemeReachesBarsItCreatesLater()
    {
        var first = new ScrollbarTheme { TrackColor = SKColors.HotPink };
        var list = new ListBox
        {
            Dock = DockStyle.Fill,
            ItemHeight = 20f,
            ScrollbarTheme = first,
        };

        using var scene = HeadlessScene.Create(list, 200f, 100f);

        Assert.IsNull(list.VerticalScrollBar, "an empty list needs no bar");

        for (int i = 0; i < 100; i++)
        {
            list.Items.Add($"Row {i}");
        }

        scene.Paint();

        Assert.IsNotNull(list.VerticalScrollBar, "a long list raises its bar");
        var bar = list.VerticalScrollBar!;
        Assert.AreSame(first, bar.EffectiveScrollbarTheme);

        var second = first with { TrackColor = SKColors.Lime };
        list.ScrollbarTheme = second;

        Assert.AreSame(second, bar.EffectiveScrollbarTheme);
    }

    [TestMethod]
    public void AMultilineTextBoxThemeReachesBarsItCreatesLater()
    {
        var first = new ScrollbarTheme { TrackColor = SKColors.HotPink };
        var box = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ScrollbarTheme = first,
        };

        using var scene = HeadlessScene.Create(box, 200f, 100f);

        box.Text = string.Join('\n', Enumerable.Range(0, 40).Select(i => $"Line {i}"));

        scene.Paint();

        Assert.IsNotNull(box.VerticalScrollBar, "a tall value raises the bar");
        var bar = box.VerticalScrollBar!;
        Assert.AreSame(first, bar.EffectiveScrollbarTheme);

        var second = first with { TrackColor = SKColors.Lime };
        box.ScrollbarTheme = second;

        Assert.AreSame(second, bar.EffectiveScrollbarTheme);
    }

    [TestMethod]
    public void AnUnthemedWindowResolvesEveryBarToTheBuiltInAppearance()
    {
        var list = LongList();
        using var scene = HeadlessScene.Create(list, 200f, 100f);
        scene.Paint();

        Assert.IsNotNull(list.VerticalScrollBar, "the rows overflow, so the bar appears");
        Assert.AreSame(
            ScrollbarTheme.Default,
            scene.Window.EffectiveScrollbarTheme,
            "a window that assigns no theme resolves to the built-in appearance");
        Assert.AreSame(
            ScrollbarTheme.Default,
            list.EffectiveScrollbarTheme,
            "and so does a control in it");
        Assert.AreSame(
            ScrollbarTheme.Default,
            list.VerticalScrollBar!.EffectiveScrollbarTheme,
            "a tree nobody themed paints exactly as it did before a theme could be inherited");
    }

    [TestMethod]
    public void AWindowThemeReachesBarsBelowControlsThatDoNotImplementTheInterface()
    {
        var windowTheme = new ScrollbarTheme { TrackColor = SKColors.HotPink };
        var list = LongList();

        // A SplitContainer is a container that does not implement IHasScrollbarTheme, so the walk
        // has to skip it rather than stop at it.
        var split = new SplitContainer { Dock = DockStyle.Fill };
        split.Panel1.Controls.Add(list);

        using var scene = HeadlessScene.Create(split, 300f, 200f);
        scene.Window.ScrollbarTheme = windowTheme;
        scene.Paint();

        Assert.IsNotNull(list.VerticalScrollBar, "the rows overflow, so the bar appears");
        Assert.AreSame(
            windowTheme,
            list.VerticalScrollBar!.EffectiveScrollbarTheme,
            "the assignment on the window reaches a bar several levels down");
    }

    [TestMethod]
    public void ANearerImplementingAncestorWinsOverTheWindow()
    {
        var windowTheme = new ScrollbarTheme { TrackColor = SKColors.HotPink };
        var panelTheme = new ScrollbarTheme { TrackColor = SKColors.Lime };
        var list = LongList();
        var panel = new Panel { Dock = DockStyle.Fill, ScrollbarTheme = panelTheme };
        panel.Controls.Add(list);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);
        scene.Window.ScrollbarTheme = windowTheme;
        scene.Paint();

        Assert.IsNotNull(list.VerticalScrollBar, "the rows overflow, so the bar appears");
        Assert.AreSame(panelTheme, list.EffectiveScrollbarTheme, "the nearer assignment answers");
        Assert.AreSame(panelTheme, list.VerticalScrollBar!.EffectiveScrollbarTheme);
    }

    [TestMethod]
    public void AControlsOwnThemeWinsOverTheWindowAndTheContainer()
    {
        var windowTheme = new ScrollbarTheme { TrackColor = SKColors.HotPink };
        var panelTheme = new ScrollbarTheme { TrackColor = SKColors.Lime };
        var ownTheme = new ScrollbarTheme { TrackColor = SKColors.Gold };
        var list = LongList();
        list.ScrollbarTheme = ownTheme;

        var panel = new Panel { Dock = DockStyle.Fill, ScrollbarTheme = panelTheme };
        panel.Controls.Add(list);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);
        scene.Window.ScrollbarTheme = windowTheme;
        scene.Paint();

        Assert.IsNotNull(list.VerticalScrollBar, "the rows overflow, so the bar appears");
        Assert.AreSame(ownTheme, list.EffectiveScrollbarTheme);
        Assert.AreSame(ownTheme, list.VerticalScrollBar!.EffectiveScrollbarTheme);
    }

    [TestMethod]
    public void AssigningInheritedAgainRestoresTheInheritedTheme()
    {
        var windowTheme = new ScrollbarTheme { TrackColor = SKColors.HotPink };
        var panelTheme = new ScrollbarTheme { TrackColor = SKColors.Lime };
        var list = LongList();
        var panel = new Panel { Dock = DockStyle.Fill, ScrollbarTheme = panelTheme };
        panel.Controls.Add(list);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);
        scene.Window.ScrollbarTheme = windowTheme;
        scene.Paint();

        var bar = list.VerticalScrollBar!;
        Assert.AreSame(panelTheme, bar.EffectiveScrollbarTheme);

        panel.ScrollbarTheme = PropertyValue.Inherited;

        Assert.AreSame(windowTheme, bar.EffectiveScrollbarTheme, "the panel follows the window again");
    }

    [TestMethod]
    public void AnAssignmentOnAnAncestorAfterADescendantWasReadInvalidatesTheDescendant()
    {
        var theme = new ScrollbarTheme { TrackColor = SKColors.HotPink };
        var list = LongList();
        var panel = new Panel { Dock = DockStyle.Fill };
        panel.Controls.Add(list);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);
        scene.Paint();

        // The read is what fills the descendant's cache; the assignment below has to drop it.
        Assert.AreSame(ScrollbarTheme.Default, list.EffectiveScrollbarTheme);

        panel.ScrollbarTheme = theme;

        Assert.AreSame(
            theme,
            list.EffectiveScrollbarTheme,
            "the descendant's cached answer was dropped when the ancestor was assigned");
        Assert.AreSame(theme, list.VerticalScrollBar!.EffectiveScrollbarTheme);
    }

    [TestMethod]
    public void ABarThatAppearsLaterInheritsAWindowThemeAssignedBeforeItExisted()
    {
        var theme = new ScrollbarTheme { TrackColor = SKColors.HotPink };
        var panel = new Panel { Dock = DockStyle.Fill, VerticalScroll = ScrollStyle.Automatic };

        using var scene = HeadlessScene.Create(panel, 200f, 100f);
        scene.Window.ScrollbarTheme = theme;

        Assert.IsNull(panel.VerticalScrollBar, "no overflow yet, so no bar exists to theme");

        for (int i = 0; i < 20; i++)
        {
            panel.Controls.Add(new Button($"Row {i}")
            {
                AutoSize = false,
                Bounds = new SKRect(0f, i * 30f, 120f, (i * 30f) + 24f),
            });
        }

        scene.Paint();

        Assert.IsNotNull(panel.VerticalScrollBar, "the rows overflow, so the bar appears");
        Assert.AreSame(
            theme,
            panel.VerticalScrollBar!.EffectiveScrollbarTheme,
            "a bar created after the assignment inherits it");
    }

    private static ListBox LongList()
    {
        var list = new ListBox { Dock = DockStyle.Fill, ItemHeight = 20f };

        for (int i = 0; i < 100; i++)
        {
            list.Items.Add($"Row {i}");
        }

        return list;
    }

    private static ScrollBar HorizontalBar(float value) => new()
    {
        Dock = DockStyle.Fill,
        Orientation = Orientation.Horizontal,
        Minimum = 0f,
        Maximum = 100f,
        Value = value,
        SmallChange = 1f,
        LargeChange = 10f,
    };

    private static SKBitmap RenderOf(ScrollBar bar)
    {
        using var scene = HeadlessScene.Create(bar, 220f, 20f);
        return scene.Render();
    }

    private static SkiaSharp.SKPoint PointIn(Control control, float x, float y)
    {
        var origin = control.GetPositionInHost();
        return new SkiaSharp.SKPoint(origin.X + x, origin.Y + y);
    }

    private static void AssertSamePixels(SKBitmap expected, SKBitmap actual)
    {
        Assert.AreEqual(expected.Width, actual.Width);
        Assert.AreEqual(expected.Height, actual.Height);

        for (int y = 0; y < expected.Height; y++)
        {
            for (int x = 0; x < expected.Width; x++)
            {
                Assert.AreEqual(
                    expected.GetPixel(x, y),
                    actual.GetPixel(x, y),
                    $"pixel ({x}, {y}) differs from the built-in appearance");
            }
        }
    }
}
