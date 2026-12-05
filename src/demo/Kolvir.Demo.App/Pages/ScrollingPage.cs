using SkiaSharp;
using XDock = Kolvir.DockStyle;

namespace Kolvir.Demo;

/// <summary>
/// The scrolling page: an automatic bar, an always bar, a list that inherits its scrollbar theme
/// from the container around it, and the same automatic bar with <see cref="ScrollbarTheme"/>
/// applied beside the default one.
/// </summary>
internal sealed class ScrollingPage : DemoPage
{
    /// <summary>
    /// A theme that makes the difference obvious: an accent track, a white thumb and lighter arrow
    /// glyphs. Both an <see cref="SKColor"/> and a <see cref="ThemeColor"/> are used on purpose, so
    /// the page shows that the two kinds of colour are interchangeable.
    /// </summary>
    private static readonly ScrollbarTheme ThemedScrollbar = new()
    {
        TrackColor = ThemeColor.Accent,
        TrackHoverColor = ThemeColor.AccentHover,
        TrackPressedColor = ThemeColor.AccentPressed,
        ButtonColor = new SKColor(0xFF1D4FBB),
        ButtonHoverColor = ThemeColor.AccentPressed,
        ButtonPressedColor = new SKColor(0xFF163A8A),
        ArrowColor = ThemeColor.AccentForeground,
        ArrowHoverColor = SKColors.White,
        ArrowPressedColor = SKColors.White,
        ThumbColor = SKColors.White,
        ThumbHoverColor = new SKColor(0xFFFFE08A),
        ThumbPressedColor = new SKColor(0xFFE0B44C),
        SeparatorColor = new SKColor(0xFF163A8A),
    };

    /// <summary>Builds the page, once, for the life of the window.</summary>
    /// <param name="shell">The window the page is shown in.</param>
    public ScrollingPage(DemoUi shell) : base(shell) => Initialize(Build());

    private Panel Build()
    {
        var card = Card();

        card.Controls.Add(ScrollCaption(
            "VerticalScroll = Automatic: default (left), a theme inherited from its container (middle), and an assigned theme with no arrow buttons (right)"));
        card.Controls.Add(BuildThemeComparison());
        card.Controls.Add(ScrollCaption("HorizontalScroll = Always"));
        card.Controls.Add(BuildAlwaysScrollStrip());
        card.Controls.Add(ScrollCaption(
            "Standalone ScrollBar: PropertyValue.Inherited (top) and ScrollbarTheme applied (bottom)"));
        card.Controls.Add(BuildStandaloneBars());

        return card;
    }

    /// <summary>Two horizontal bars at the same value, so the theme is the only difference.</summary>
    private static Panel BuildStandaloneBars()
    {
        var strip = new Panel
        {
            Dock = XDock.Top,
            Height = 46f,
            Margin = new Thickness(0f, 0f, 0f, 6f),
        };

        for (int i = 0; i < 2; i++)
        {
            strip.Controls.Add(new ScrollBar
            {
                Dock = XDock.Top,
                Height = 20f,
                Orientation = Orientation.Horizontal,
                Minimum = 0f,
                Maximum = 100f,
                Value = 40f,
                SmallChange = 5f,
                LargeChange = 20f,
                Margin = new Thickness(0f, i == 0 ? 0f : 6f, 0f, 0f),
                ScrollbarTheme = i == 0 ? PropertyValue.Inherited : ThemedScrollbar,
            });
        }

        return strip;
    }

    /// <summary>
    /// Three automatic lists side by side. Only children with <see cref="DockStyle.None"/> scroll,
    /// so each row is placed explicitly instead of being docked. The left list is the built-in
    /// appearance; the middle one assigns nothing and inherits the theme from the panel around it,
    /// which is the whole point of the inheritance; the last one assigns its own theme, which wins
    /// over anything above it, and also removes the arrow buttons.
    /// </summary>
    private Panel BuildThemeComparison()
    {
        var table = new TableLayoutPanel
        {
            Dock = XDock.Top,
            Height = 96f,
            Padding = new Thickness(0f),
            CellPadding = new Thickness(4f),
            ColumnStyles =
            {
                ColumnStyle.Percent(100f / 3f),
                ColumnStyle.Percent(100f / 3f),
                ColumnStyle.Percent(100f / 3f),
            },
            RowStyles =
            {
                RowStyle.Percent(100f),
            },
        };

        // The middle cell holds the theme and the list below it inherits it: nothing is assigned to
        // the list itself, and the bars inside it still paint with the theme.
        var inherited = new Panel
        {
            Dock = XDock.Fill,
            ScrollbarTheme = ThemedScrollbar,
        };
        inherited.Controls.Add(BuildAutoScrollList(PropertyValue.Inherited));

        AddCell(table, BuildAutoScrollList(PropertyValue.Inherited), 0);
        AddCell(table, inherited, 1);
        AddCell(table, BuildAutoScrollList(ThemedScrollbar with { ShowArrows = false }), 2);

        return table;
    }

    /// <summary>An <see cref="ScrollStyle.Automatic"/> panel with the rows that overflow it.</summary>
    /// <param name="theme">The scrollbar theme, or <see cref="PropertyValue.Inherited"/> to take the nearest ancestor's.</param>
    private Panel BuildAutoScrollList(Union<ScrollbarTheme, InheritedValue> theme)
    {
        var list = new SurfacePanel
        {
            Dock = XDock.Fill,
            VerticalScroll = ScrollStyle.Automatic,
            Padding = new Thickness(4f),
            ScrollbarTheme = theme,
        };

        for (int i = 0; i < 10; i++)
        {
            var row = new Button($"Row {i + 1}")
            {
                AutoSize = false,
                Style = ButtonStyle.Secondary,
                Bounds = new SKRect(4f, 4f + (i * 24f), 128f, 26f + (i * 24f)),
            };
            row.AddClickHandler(_ => SetStatus($"Row {i + 1} clicked - hit testing follows the scroll offset."));
            list.Controls.Add(row);
        }

        return list;
    }

    private static void AddCell(TableLayoutPanel table, Control control, int column)
    {
        control.TableColumn = column;
        control.TableRow = 0;
        table.Controls.Add(control);
    }

    /// <summary>An <see cref="ScrollStyle.Always"/> panel: the bar is shown even when it fits.</summary>
    private Panel BuildAlwaysScrollStrip()
    {
        var strip = new SurfacePanel
        {
            Dock = XDock.Top,
            Height = 36f,
            HorizontalScroll = ScrollStyle.Always,
            Padding = new Thickness(4f),
            Margin = new Thickness(0f, 0f, 0f, 6f),
        };

        for (int i = 0; i < 10; i++)
        {
            strip.Controls.Add(new Label($"Chip {i + 1}")
            {
                AutoSize = false,
                BackColor = Theme.Secondary,
                ForeColor = ThemeColor.MutedForeground,
                TextAlign = ContentAlignment.MiddleCenter,
                Bounds = new SKRect(4f + (i * 92f), 4f, 88f + (i * 92f), 16f),
            });
        }

        return strip;
    }
}
