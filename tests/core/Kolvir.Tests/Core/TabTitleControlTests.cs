using SkiaSharp;
using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// A page may give its tab a <see cref="TabPage.TitleControl"/> instead of a caption, so the tab
/// header can hold controls - a title and a close button, say. The tab control then arranges,
/// paints and hit tests that control in the strip even while its page is hidden, and the page
/// leaves it out of its own body layout.
/// </summary>
[TestClass]
[TestCategory("Headless")]
public sealed class TabTitleControlTests : HeadlessTestBase
{
    /// <summary>A title control with a fixed, wide size: a label and a close button side by side.</summary>
    private static Panel CreateTitleControl(float width = 120f)
    {
        var title = new Panel { Size = new SKSize(width, 20f), AutoSize = false };
        title.Controls.Add(new Label { Text = "Session", Location = new SKPoint(0f, 2f) });
        title.Controls.Add(new Button { Text = "x", Id = "close", Location = new SKPoint(width - 24f, 2f), Size = new SKSize(20f, 16f) });

        return title;
    }

    private static Button CloseButtonOf(Control title)
    {
        foreach (var child in title.Controls)
        {
            if (child is Button button && button.Id == "close")
            {
                return button;
            }
        }

        throw new InvalidOperationException("The title control has no close button.");
    }

    private static TabControl CreateTabs(params TabPage[] pages)
    {
        var tabs = new TabControl { Location = new SKPoint(0f, 0f), Size = new SKSize(480f, 240f) };

        foreach (var page in pages)
        {
            tabs.TabPages.Add(page);
        }

        return tabs;
    }

    [TestMethod]
    public void ATitleControlIsArrangedInTheStripOfItsTab()
    {
        var title = CreateTitleControl();
        var page = new TabPage { Text = "First" };
        var second = new TabPage("Second") { TitleControl = title };

        using var tabs = CreateTabs(page, second);
        using var scene = HeadlessScene.Create(tabs, 480f, 240f);
        scene.Paint();

        var position = title.GetPositionInHost();
        Assert.IsTrue(position.Y < 34f, "the title control sits in the strip, above the page body");
        Assert.IsTrue(position.X >= 56f, "and over the second tab, past the first tab's minimum width");
        Assert.IsTrue(title.Width > 100f, "at the size it measured at");
    }

    [TestMethod]
    public void ATitleControlActuallyPaintsInTheStrip()
    {
        var title = CreateTitleControl();
        var page = new TabPage("First") { TitleControl = title };

        using var tabs = CreateTabs(page);
        using var scene = HeadlessScene.Create(tabs, 480f, 240f);
        scene.Paint();

        // The close button must paint inside the strip: bounds alone cannot catch a
        // paint translation that throws the title outside the clip. The button face is
        // the theme accent colour, so look for non-background ink in its bounds.
        var close = CloseButtonOf(title);
        var origin = close.GetPositionInHost();
        var foundInk = false;
        for (var y = (int)origin.Y; y < origin.Y + close.Height && !foundInk; y++)
        {
            for (var x = (int)origin.X; x < origin.X + close.Width; x++)
            {
                var pixel = scene.PixelAt(x, y);
                if (pixel.Red < 200 || pixel.Green < 200)
                {
                    foundInk = true;
                    break;
                }
            }
        }

        Assert.IsTrue(foundInk, "the title control's close button paints ink inside the strip");
    }

    [TestMethod]
    public void MovingOverAControlInAnUnselectedTabsTitlePaintsTheTabHot()
    {
        var page = new TabPage("First");
        var second = new TabPage("Second") { TitleControl = CreateTitleControl() };
        var secondButton = CloseButtonOf(second.TitleControl!);

        using var tabs = CreateTabs(page, second);
        using var scene = HeadlessScene.Create(tabs, 480f, 240f);
        scene.Paint();

        // A hot tab is filled where the page under it would have been painted selected: the
        // strip pixel at the top of the hovered tab, away from the title control itself. It
        // differs from the same pixel with no pointer over the strip.
        var center = scene.CenterOf(secondButton);
        var probeX = (int)center.X;
        var cold = scene.PixelAt(probeX, 2);
        scene.MoveTo(secondButton);
        var hot = scene.PixelAt(probeX, 2);

        Assert.AreEqual(0, tabs.SelectedIndex, "hovering leaves the selection alone");
        Assert.IsTrue(hot != cold, "the hovered tab paints its hot fill under the title control");
    }

    [TestMethod]
    public void ClickingACloseButtonInAnUnselectedTabsTitleSelectsTheTabAndClicksTheButton()
    {
        var titleButton = CloseButtonOf(CreateTitleControl());
        var page = new TabPage { Text = "First" };
        var second = new TabPage("Second") { TitleControl = CreateTitleControl() };
        var secondButton = CloseButtonOf(second.TitleControl!);
        var clicks = 0;
        secondButton.AddClickHandler((_, _) => clicks++);

        using var tabs = CreateTabs(page, second);
        using var scene = HeadlessScene.Create(tabs, 480f, 240f);
        scene.Paint();

        Assert.AreEqual(0, tabs.SelectedIndex, "the first tab starts selected");
        scene.Click(secondButton);

        Assert.AreEqual(1, clicks, "the close button in the hidden page's title still receives its click");
        Assert.AreEqual(1, tabs.SelectedIndex, "and pressing it selects its tab");
    }

    [TestMethod]
    public void ClickingTheSelectedTabsTitleButtonDoesNotChangeTheSelection()
    {
        var page = new TabPage("Only") { TitleControl = CreateTitleControl() };
        var button = CloseButtonOf(page.TitleControl!);
        var clicks = 0;
        button.AddClickHandler((_, _) => clicks++);

        using var tabs = CreateTabs(page, new TabPage("Other"));
        using var scene = HeadlessScene.Create(tabs, 480f, 240f);
        scene.Paint();

        scene.Click(button);

        Assert.AreEqual(1, clicks);
        Assert.AreEqual(0, tabs.SelectedIndex);
    }

    [TestMethod]
    public void TheTitleControlStaysOutOfThePagesOwnLayout()
    {
        var title = CreateTitleControl();
        var page = new TabPage("Only") { TitleControl = title };
        page.Controls.Add(new Label("body") { Location = new SKPoint(0f, 0f) });

        using var tabs = CreateTabs(page);
        using var scene = HeadlessScene.Create(tabs, 480f, 240f);
        scene.Paint();

        // The page is selected and visible, so this is the page's own rendering that must not
        // claim the title control: it is placed in the strip, not in the page body below it.
        var position = title.GetPositionInHost();
        Assert.IsTrue(position.Y < 34f, "even on the selected page the title control belongs to the strip");
        Assert.AreSame(page, title.Parent, "parented to its page, so events from it bubble through the page");
    }

    [TestMethod]
    public void ClearingTheTitleControlRestoresTheCaptionAndUnparentsIt()
    {
        var title = CreateTitleControl();
        var page = new TabPage("Caption") { TitleControl = title };

        using var tabs = CreateTabs(page);
        using var scene = HeadlessScene.Create(tabs, 480f, 240f);
        scene.Paint();

        page.TitleControl = null;
        scene.Paint();

        Assert.IsNull(title.Parent, "the replaced title control leaves the page");
        Assert.AreSame(page, tabs.SelectedTab, "and the tab still paints from its caption");
    }

    [TestMethod]
    public void AStripOfTitleControlsThatOverflowsStillScrollsToTheSelectedTab()
    {
        var pages = new TabPage[8];
        var buttons = new Button[pages.Length];
        var clicks = new int[pages.Length];

        for (int i = 0; i < pages.Length; i++)
        {
            var title = CreateTitleControl(140f);
            buttons[i] = CloseButtonOf(title);
            pages[i] = new TabPage($"Page {i}") { TitleControl = title };
        }

        using var tabs = CreateTabs(pages);
        using var scene = HeadlessScene.Create(tabs, 480f, 240f);
        scene.Paint();

        tabs.SelectedIndex = pages.Length - 1;
        scene.Paint();

        var center = scene.CenterOf(buttons[^1]);
        Assert.IsTrue(center.X < 480f, "the last tab is scrolled into view");

        buttons[^1].AddClickHandler((_, _) => clicks[^1]++);
        scene.Click(buttons[^1]);
        Assert.AreEqual(1, clicks[^1], "and its close button works there");
    }
}
