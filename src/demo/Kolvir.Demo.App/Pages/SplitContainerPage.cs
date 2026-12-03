using SkiaSharp;
using XDock = Kolvir.DockStyle;

namespace Kolvir.Demo;

/// <summary>
/// The split container page: a divider that moves, and two panes that keep their own chrome.
/// </summary>
internal sealed class SplitContainerPage : DemoPage
{
    /// <summary>Builds the page, once, for the life of the window.</summary>
    /// <param name="shell">The window the page is shown in.</param>
    public SplitContainerPage(DemoUi shell) : base(shell) => Initialize(Build());

    private Panel Build()
    {
        // The split container's own panels paint nothing, so the surface behind them is the page's.
        var section = new SurfacePanel
        {
            Dock = XDock.Fill,
            Border = Border.None,
            Padding = new Thickness(0f),
        };

        var split = new SplitContainer
        {
            Dock = XDock.Fill,
            Orientation = Orientation.Vertical,
            SplitterDistance = 160f,
            Panel1MinSize = 140f,
            Panel1MaxSize = 420f,
            Panel2MinSize = 120f,
        };
        // What the split measures right now, so a window resize can be watched doing what the
        // radios above advertise.
        var readout = ScrollCaption(string.Empty);

        split.AddSplitterMovedHandler(_ => Report());
        split.AddBoundsChangedHandler(_ => Report());
        Report();

        split.Panel1.Controls.Add(Heading("Navigation"));
        split.Panel1.Controls.Add(DemoButton("Dashboard", () => SetStatus("Dashboard selected.")));
        split.Panel1.Controls.Add(DemoButton("Reports", () => SetStatus("Reports selected.")));
        split.Panel1.Controls.Add(DemoButton("Settings", () => SetStatus("Settings selected.")));

        var nested = new SplitContainer
        {
            Dock = XDock.Fill,
            Orientation = Orientation.Horizontal,
            SplitterDistance = 64f,
            Panel1MinSize = 40f,
            Panel2MinSize = 40f,
        };
        nested.Panel1.Controls.Add(Heading("Panel 1 of a horizontal split container"));
        nested.Panel2.Controls.Add(new Label(
            "Drag either splitter - the dashed band - to resize. The panel picked above is the one that " +
            "keeps its width when the window is resized; the other one takes the difference.")
        {
            Dock = XDock.Fill,
            AutoSize = false,
            WrapText = true,
            Font = Theme.CaptionFont,
            ForeColor = ThemeColor.MutedForeground,
            TextAlign = ContentAlignment.TopLeft,
        });

        // A split container's panes are plain panels, and the page has always laid them out with an
        // 8 px inset. A panel no longer brings one of its own, so the page assigns it here.
        foreach (var pane in new[] { split.Panel1, split.Panel2, nested.Panel1, nested.Panel2 })
        {
            pane.Padding = new Thickness(8f);
        }

        split.Panel2.Controls.Add(nested);

        // A second split beside the stock one, whose band is drawn by an override of
        // OnPaintSplitter: the same control, a different appearance.
        var custom = new AccentSplitterContainer
        {
            Dock = XDock.Right,
            Orientation = Orientation.Vertical,
            SplitterDistance = 150f,
            SplitterWidth = 10f,
            Panel1MinSize = 120f,
            Panel2MinSize = 120f,
        };

        custom.Panel1.Controls.Add(Heading("Custom splitter"));
        custom.Panel1.Controls.Add(new Label(
            "This band is painted by an override of OnPaintSplitter. It is wider, filled with the " +
            "accent and carries three bars instead of the stock dots, and it drags the same way.")
        {
            Dock = XDock.Fill,
            AutoSize = false,
            WrapText = true,
            Font = Theme.CaptionFont,
            ForeColor = ThemeColor.MutedForeground,
            TextAlign = ContentAlignment.TopLeft,
        });
        custom.Panel2.Controls.Add(Heading("Panel 2"));
        custom.Panel2.Controls.Add(new Label(
            "The stock splitter - the thin grey band with the dots - is in the column beside this " +
            "one, and keeps its own hover, focus and drag appearance.")
        {
            Dock = XDock.Fill,
            AutoSize = false,
            WrapText = true,
            Font = Theme.CaptionFont,
            ForeColor = ThemeColor.MutedForeground,
            TextAlign = ContentAlignment.TopLeft,
        });

        custom.Panel1.Padding = new Thickness(8f);
        custom.Panel2.Padding = new Thickness(8f);

        // The custom split holds a right-docked column and the stock split fills what is left, so
        // the two are side by side and the stock split gets its final width in a single pass.
        custom.Width = 340f;
        custom.Margin = new Thickness(12f, 0f, 0f, 0f);

        var stage = new Panel
        {
            Dock = XDock.Fill,
            Padding = new Thickness(0f),
        };
        stage.Controls.Add(custom);
        stage.Controls.Add(split);

        section.Controls.Add(FixedPanelRow(split, Report));
        section.Controls.Add(readout);
        section.Controls.Add(stage);

        return section;

        void Report()
        {
            readout.Text = split.FixedPanel switch
            {
                FixedPanel.Panel2 => $"Panel 2 keeps its {split.FixedPanelSize:0} px width when the window resizes.",
                FixedPanel.None => $"Neither panel is fixed: the split keeps {Share(split):0}% of the width.",
                _ => $"Panel 1 keeps its {split.FixedPanelSize:0} px width when the window resizes.",
            };
        }
    }

    /// <summary>How much of the splitter's track the first panel takes, as a percentage.</summary>
    private static float Share(SplitContainer split) =>
        split.Width > 0f ? split.Panel1.Width / split.Width * 100f : 0f;

    /// <summary>
    /// The three answers to "which panel keeps its width", so the difference can be watched by
    /// resizing the window rather than taken on trust.
    /// </summary>
    private Control FixedPanelRow(SplitContainer split, Action report)
    {
        var row = new Panel
        {
            Dock = XDock.Top,
            Height = 30f,
            Padding = new Thickness(0f),
            Margin = new Thickness(0f, 0f, 0f, 8f),
        };

        row.Controls.Add(new Label("On resize:")
        {
            Dock = XDock.Left,
            Width = 76f,
            AutoSize = false,
            Font = Theme.CaptionFont,
            ForeColor = ThemeColor.MutedForeground,
            TextAlign = ContentAlignment.MiddleLeft,
        });

        foreach (var (panel, caption) in new[]
        {
            (FixedPanel.Panel1, "Panel 1 keeps its width"),
            (FixedPanel.Panel2, "Panel 2 keeps its width"),
            (FixedPanel.None, "Neither (proportional)"),
        })
        {
            var radio = new RadioButton(caption)
            {
                GroupName = "split-fixed-panel",
                Dock = XDock.Left,
                Width = 200f,
                AutoSize = false,
                Checked = panel == split.FixedPanel,
                Margin = new Thickness(0f),
            };

            radio.AddCheckedChangedHandler(_ =>
            {
                if (!radio.Checked)
                {
                    return;
                }

                split.FixedPanel = panel;
                report();
                SetStatus($"Resizing the window now keeps: {caption.ToLowerInvariant()}.");
            });

            row.Controls.Add(radio);
        }

        return row;
    }

    /// <summary>
    /// A split container whose splitter is drawn entirely by an override of
    /// <see cref="SplitContainer.OnPaintSplitter"/>, so the page can show the hook working beside
    /// the stock appearance.
    /// </summary>
    private sealed class AccentSplitterContainer : SplitContainer
    {
        /// <inheritdoc />
        protected override void OnPaintSplitter(SKCanvas canvas, SKRect splitterRect, SplitterState state)
        {
            var fill = state switch
            {
                SplitterState.Disabled => Theme.DisabledBackground,
                SplitterState.Active => Theme.AccentPressed,
                SplitterState.Hovered => Theme.AccentHover,
                _ => Theme.Accent,
            };

            Painter.Fill(canvas, splitterRect, fill);

            if (state == SplitterState.Disabled)
            {
                return;
            }

            // Three bars along the band, in place of the stock dots. The override owns the whole
            // appearance, so it draws its own grip rather than calling DrawGrip.
            const float thickness = 2f;
            const float length = 14f;
            const float gap = 5f;
            var center = Geometry.Center(splitterRect);
            bool vertical = Orientation == Kolvir.Orientation.Vertical;

            for (int i = -1; i <= 1; i++)
            {
                float offset = i * (thickness + gap);
                var bar = vertical
                    ? new SKRect(
                        center.X - (length / 2f), center.Y + offset - (thickness / 2f),
                        center.X + (length / 2f), center.Y + offset + (thickness / 2f))
                    : new SKRect(
                        center.X + offset - (thickness / 2f), center.Y - (length / 2f),
                        center.X + offset + (thickness / 2f), center.Y + (length / 2f));

                Painter.Fill(canvas, bar, Theme.AccentForeground, thickness / 2f);
            }
        }
    }
}
