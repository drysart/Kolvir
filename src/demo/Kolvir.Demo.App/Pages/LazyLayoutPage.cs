using Kolvir.Feature.InView;
using SkiaSharp;
using XDock = Kolvir.DockStyle;

namespace Kolvir.Demo;

/// <summary>
/// The lazy layout page: a scrolling vertical stack of 300 lazy layout controls, each wrapping a rich
/// label that stamps its text with the time it was first measured or laid out.
/// </summary>
/// <remarks>
/// Scroll the list slowly and the timestamps follow the moment each row first came into view. Rows
/// still below the viewport have never been measured or laid out, so their labels are empty rather
/// than carrying a time from when the page was built.
/// </remarks>
internal sealed class LazyLayoutPage : DemoPage
{
    /// <summary>The number of lazy rows the page's stack holds.</summary>
    public const int RowCount = 300;

    private const float RowHeight = 24f;

    /// <summary>Builds the page, once, for the life of the window.</summary>
    /// <param name="shell">The window the page is shown in.</param>
    public LazyLayoutPage(DemoUi shell) : base(shell) => Initialize(Build());

    private Panel Build()
    {
        var card = Card();

        card.Controls.Add(Heading("Lazy layout"));
        card.Controls.Add(Note(
            "A scrolling vertical stack of 300 lazy layout controls. Each wrapper holds a first-layout "
            + "rich label whose text is stamped when the label is first measured or laid out. Scroll "
            + "slowly: rows below the viewport stay empty until they first come into view, and then "
            + "keep the time they arrived."));

        var frame = new Panel
        {
            Dock = XDock.Fill,
            Padding = new Thickness(0f),
            Border = Framed(8f),
            Margin = new Thickness(0f, 4f, 0f, 0f),
        };

        var stack = new StackPanel
        {
            Dock = XDock.Fill,
            VerticalScroll = ScrollStyle.Automatic,
            Padding = new Thickness(4f),
            Spacing = 2f,
        };

        for (int index = 0; index < RowCount; index++)
        {
            var label = new FirstLayoutTimestampRichLabel
            {
                Name = $"First layout row {index + 1}",
            };

            stack.Controls.Add(new LazyLayout
            {
                Name = $"Lazy layout row {index + 1}",
                Child = label,
                SpeculativeSize = new SKSize(320f, RowHeight),
            });
        }

        frame.Controls.Add(stack);
        card.Controls.Add(frame);

        return card;
    }
}
