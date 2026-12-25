using SkiaSharp;
using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// A tab strip whose tabs are wider than the control has to scroll. The strip's scrolling is
/// internal, so what is asserted here is the behaviour a user sees of it: every tab is still
/// reachable, exactly one page is laid out at a time, and stepping through a strip that does not fit
/// still reaches every page in order.
/// </summary>
[TestClass]
[TestCategory("Headless")]
public sealed class TabOverflowTests : HeadlessTestBase
{
    private static TabControl CreateOverflowingTabs(int count, out TabPage[] pages)
    {
        var tabs = new TabControl { Location = new SKPoint(0f, 0f), Size = new SKSize(180f, 160f) };
        pages = new TabPage[count];

        for (int i = 0; i < count; i++)
        {
            var page = new TabPage { Text = $"Page number {i}" };
            pages[i] = page;
            tabs.TabPages.Add(page);
        }

        return tabs;
    }

    [TestMethod]
    public void ATabStripThatDoesNotFitStillHasEveryPage()
    {
        using var tabs = CreateOverflowingTabs(12, out var pages);
        using var scene = HeadlessScene.Create(tabs, 180f, 160f);

        Assert.AreEqual(12, tabs.TabPages.Count);
        Assert.AreEqual(0, tabs.SelectedIndex, "the first page is selected when the pages are added");
        Assert.IsNotNull(tabs.SelectedTab);
        Assert.AreSame(pages[0], tabs.SelectedTab);
    }

    [TestMethod]
    public void OnlyTheSelectedPageIsLaidOutWhenTheStripOverflows()
    {
        using var tabs = CreateOverflowingTabs(12, out var pages);
        using var scene = HeadlessScene.Create(tabs, 180f, 160f);

        pages[0].Controls.Add(new Label { Text = "body", Location = new SKPoint(0f, 0f) });
        pages[1].Controls.Add(new Label { Text = "other", Location = new SKPoint(0f, 0f) });
        scene.Render();

        Assert.IsTrue(pages[0].Visible, "the selected page is visible");
        Assert.IsFalse(pages[1].Visible, "and every other page is hidden, however far down the strip it is");
    }

    [TestMethod]
    public void SteppingThroughAnOverflowingStripReachesEveryPageInOrder()
    {
        using var tabs = CreateOverflowingTabs(12, out var pages);
        using var scene = HeadlessScene.Create(tabs, 180f, 160f);

        var seen = new List<int>();
        tabs.AddSelectedIndexChangedHandler(_ => seen.Add(tabs.SelectedIndex));

        for (int i = 1; i < pages.Length; i++)
        {
            tabs.SelectedIndex = i;
        }

        CollectionAssert.AreEqual(
            Enumerable.Range(1, 11).ToArray(),
            seen.ToArray(),
            "each step selects the next page, however far the strip has to scroll");

        Assert.AreSame(pages[^1], tabs.SelectedTab);

        tabs.SelectedIndex = 0;
        Assert.AreSame(pages[0], tabs.SelectedTab, "and the strip comes back to the start");
    }

    [TestMethod]
    public void SelectingTheSamePageAgainDoesNotRaiseTheEvent()
    {
        using var tabs = CreateOverflowingTabs(12, out _);
        using var scene = HeadlessScene.Create(tabs, 180f, 160f);

        int changes = 0;
        tabs.AddSelectedIndexChangedHandler(_ => changes++);

        tabs.SelectedIndex = 0;
        Assert.AreEqual(0, changes, "the first page was already selected");

        tabs.SelectedIndex = 7;
        tabs.SelectedIndex = 7;
        Assert.AreEqual(1, changes);
    }

    [TestMethod]
    public void SelectingPastTheEndClampsToTheLastPage()
    {
        using var tabs = CreateOverflowingTabs(12, out var pages);
        using var scene = HeadlessScene.Create(tabs, 180f, 160f);

        tabs.SelectedIndex = 99;
        Assert.AreSame(pages[^1], tabs.SelectedTab);

        tabs.SelectedIndex = -5;
        Assert.AreSame(pages[0], tabs.SelectedTab);
    }

    private static TabControl CreateFixedWidthTabs(
        int count,
        SKSize size,
        float tabContentWidth,
        TabOverflowMode mode,
        out TabPage[] pages,
        out Panel[] titles)
    {
        var tabs = new TabControl { Location = new SKPoint(0f, 0f), Size = size, OverflowMode = mode };
        pages = new TabPage[count];
        titles = new Panel[count];

        for (int i = 0; i < count; i++)
        {
            var title = new Panel { Width = tabContentWidth, Height = 20f, AutoSize = false };
            var page = new TabPage($"Page {i}") { TitleControl = title };
            pages[i] = page;
            titles[i] = title;
            tabs.TabPages.Add(page);
        }

        return tabs;
    }

    [TestMethod]
    public void MultilineOverflowIsTheDefaultAndWrapsOntoFurtherRows()
    {
        using var defaultTabs = new TabControl();
        Assert.AreEqual(TabOverflowMode.Multiline, defaultTabs.OverflowMode, "the default overflow mode is multiline");

        using var tabs = CreateFixedWidthTabs(
            6,
            new SKSize(320f, 260f),
            100f,
            TabOverflowMode.Multiline,
            out var pages,
            out var titles);
        using var scene = HeadlessScene.Create(tabs, 320f, 260f);
        scene.Paint();

        var first = titles[0].GetPositionInHost();
        var sameRow = titles[1].GetPositionInHost();
        var secondRow = titles[2].GetPositionInHost();
        var thirdRow = titles[4].GetPositionInHost();

        Assert.IsTrue(MathF.Abs(first.Y - sameRow.Y) < 0.5f, "the first two tabs share a row");
        Assert.IsTrue(first.X < sameRow.X, "and sit side by side");
        Assert.IsTrue(secondRow.Y >= 34f, "the third tab wraps onto a second row");
        Assert.IsTrue(secondRow.Y < 68f);
        Assert.IsTrue(thirdRow.Y >= 68f, "and the third row grows the strip further");
        Assert.IsTrue(pages[0].Top >= 102f, "the page area starts below all three strip rows");
    }

    [TestMethod]
    public void ATabOnALaterRowCanBeClickedToSelectItsPage()
    {
        using var tabs = CreateFixedWidthTabs(
            6,
            new SKSize(320f, 260f),
            100f,
            TabOverflowMode.Multiline,
            out var pages,
            out var titles);
        using var scene = HeadlessScene.Create(tabs, 320f, 260f);
        scene.Paint();

        scene.Click(titles[4]);

        Assert.AreEqual(4, tabs.SelectedIndex);
        Assert.AreSame(pages[4], tabs.SelectedTab);
        Assert.IsTrue(pages[4].Visible);
        Assert.IsFalse(pages[0].Visible);
    }

    [TestMethod]
    public void ScrollArrowsModeKeepsOneLineAndItsArrowsMoveTheStrip()
    {
        using var tabs = CreateFixedWidthTabs(
            6,
            new SKSize(180f, 160f),
            70f,
            TabOverflowMode.ScrollArrows,
            out var pages,
            out var titles);
        using var scene = HeadlessScene.Create(tabs, 180f, 160f);
        scene.Paint();

        var startX = titles[0].GetPositionInHost().X;
        Assert.IsTrue(titles[1].GetPositionInHost().Y < 34f, "the tabs stay on one line");

        // The arrow buttons occupy the last 36 pixels of the strip: left 143..161, right 161..179.
        scene.ClickAt(new SKPoint(170f, 15f));

        Assert.AreEqual(0, tabs.SelectedIndex, "pressing a scroll arrow does not select a tab");
        Assert.IsTrue(titles[0].GetPositionInHost().X < startX - 10f, "the right arrow scrolls the strip to show the next tab");

        scene.ClickAt(new SKPoint(152f, 15f));

        Assert.IsTrue(MathF.Abs(titles[0].GetPositionInHost().X - startX) < 0.5f, "the left arrow scrolls back to the first tab");
        Assert.IsTrue(pages[0].Visible);
    }

    [TestMethod]
    public void SelectingALaterTabInScrollArrowsModeScrollsItIntoTheViewport()
    {
        using var tabs = CreateFixedWidthTabs(
            6,
            new SKSize(180f, 160f),
            70f,
            TabOverflowMode.ScrollArrows,
            out var pages,
            out var titles);
        using var scene = HeadlessScene.Create(tabs, 180f, 160f);
        scene.Paint();

        tabs.SelectedIndex = 5;
        scene.Paint();

        var position = titles[5].GetPositionInHost();
        Assert.IsTrue(position.X >= 1f && position.X + titles[5].Width <= 143f, "the last tab is scrolled fully into view left of the arrows");
        Assert.IsTrue(pages[5].Visible);
    }

    [TestMethod]
    public void ScrollArrowsModePaintsItsArrowButtons()
    {
        using var tabs = CreateFixedWidthTabs(
            6,
            new SKSize(180f, 160f),
            70f,
            TabOverflowMode.ScrollArrows,
            out _,
            out _);
        using var scene = HeadlessScene.Create(tabs, 180f, 160f);
        using var bitmap = scene.Render();

        var background = Theme.Surface;
        bool ink = false;

        for (int y = 2; y < 33 && !ink; y++)
        {
            for (int x = 162; x < 179; x++)
            {
                var pixel = bitmap.GetPixel(x, y);

                if (pixel != background)
                {
                    ink = true;
                    break;
                }
            }
        }

        Assert.IsTrue(ink, "the scroll arrow paints a glyph in its button area");
    }

    [TestMethod]
    public void TheWheelScrollsAnOverflowingStripInScrollArrowsMode()
    {
        using var tabs = CreateFixedWidthTabs(
            6,
            new SKSize(180f, 160f),
            70f,
            TabOverflowMode.ScrollArrows,
            out _,
            out var titles);
        using var scene = HeadlessScene.Create(tabs, 180f, 160f);
        scene.Paint();

        var startX = titles[0].GetPositionInHost().X;

        Assert.IsTrue(scene.WindowBackend.SimulateMouseWheel(new SKPoint(50f, 15f), -48f), "the strip takes the wheel turn");
        Assert.IsTrue(titles[0].GetPositionInHost().X < startX, "and scrolls to the right");

        Assert.IsTrue(scene.WindowBackend.SimulateMouseWheel(new SKPoint(50f, 15f), 48f));
        Assert.IsTrue(MathF.Abs(titles[0].GetPositionInHost().X - startX) < 0.5f, "the other way scrolls back");
    }

    [TestMethod]
    public void ChangingTheOverflowModeRelaysOutTheStripAndThePageArea()
    {
        using var tabs = CreateFixedWidthTabs(
            6,
            new SKSize(320f, 260f),
            100f,
            TabOverflowMode.Multiline,
            out var pages,
            out _);
        using var scene = HeadlessScene.Create(tabs, 320f, 260f);
        scene.Paint();
        var multilineTop = pages[0].Top;

        tabs.OverflowMode = TabOverflowMode.ScrollArrows;
        scene.Paint();

        Assert.IsTrue(pages[0].Top < multilineTop, "with the strip back on one line the page starts higher");
        Assert.IsTrue(MathF.Abs(pages[0].Top - 35f) < 0.5f, "just below the single strip row");
    }
}
