using Kolvir.Feature.Animations;
using SkiaSharp;
using XDock = Kolvir.DockStyle;

namespace Kolvir.Demo;

/// <summary>
/// The gauge page: the reference readout, the same ramp at four fills, and a gauge driven by a track
/// bar and animated by the feature package.
/// </summary>
/// <remarks>
/// The hero panel reproduces the design note's reference image - a black 280 by 154 panel with a
/// 183 by 92 arc, an orange fill on a grey track and a 32 pixel readout - so the numbers in that note
/// can be compared against something on screen. The row below it is the one argument the picture
/// cannot make on its own: four fills of the same green-to-red ramp, each painted as one flat colour.
/// </remarks>
internal sealed class GaugePage : DemoPage
{
    /// <summary>The reference image's fill, track and readout inks, which are its own application palette.</summary>
    private static readonly SKColor ArcOrange = new(0xFF, 0x77, 0x04);
    private static readonly SKColor TrackGrey = new(0x53, 0x53, 0x53);
    private static readonly SKColor ReadoutGrey = new(0xE1, 0xE1, 0xE1);

    /// <summary>The ramp the four-fill row samples, the pair the design note measured.</summary>
    private static readonly SKColor RampStart = new(0x22, 0xC5, 0x5E);
    private static readonly SKColor RampEnd = new(0xEF, 0x44, 0x44);

    /// <summary>Builds the page, once, for the life of the window.</summary>
    /// <param name="shell">The window the page is shown in.</param>
    public GaugePage(DemoUi shell) : base(shell) => Initialize(Build());

    private Panel Build()
    {
        var card = Card();
        card.Controls.Add(Heading("Gauge"));

        card.Controls.Add(new Label(
            "One value on one arc. Text is not read - the readout is Value formatted through " +
            "ValueFormat - and every pixel of a fill is one flat colour: the ramp sampled at the " +
            "current fill, never a gradient along the arc. A gauge runs no timer; the duration lives " +
            "in Kolvir.Feature.Animations and its clock stops when nothing is moving. The second arc " +
            "below is a thinner band: ThicknessRatio is a fraction of the outer radius, so one " +
            "setting scales the whole control.")
        {
            Dock = XDock.Top,
            AutoSize = false,
            Height = 58f,
            WrapText = true,
            Font = Theme.CaptionFont,
            ForeColor = ThemeColor.MutedForeground,
            TextAlign = ContentAlignment.TopLeft,
            Margin = new Thickness(0f, 0f, 0f, 4f),
        });

        card.Controls.Add(ScrollCaption("The reference design: a 183 x 92 arc, #FF7704 on #535353, a 32 px readout"));

        var heroRow = Row(162f);
        var hero = new Panel
        {
            Dock = XDock.Left,
            Width = 280f,
            AutoSize = false,
            Padding = Thickness.Empty,
            Border = Kolvir.Border.None,
            BackColor = SKColors.Black,
        };

        hero.Controls.Add(new Label("LOAD")
        {
            Dock = XDock.Top,
            Height = 42f,
            AutoSize = false,
            Font = Theme.EmphasizedFont.WithSize(18f),
            ForeColor = SKColors.White,
            TextAlign = ContentAlignment.BottomLeft,
            Padding = new Thickness(20f, 0f, 0f, 0f),
        });

        hero.Controls.Add(new Gauge
        {
            Dock = XDock.Top,
            AutoSize = false,
            Height = 92f,
            Margin = new Thickness(48.5f, 0f, 48.5f, 0f),
            Font = Theme.EmphasizedFont.WithSize(32f),
            ForeColor = ReadoutGrey,
            Minimum = 0f,
            Maximum = 100f,
            Value = 64f,
            ArcColor = [ArcOrange],
            TrackColor = TrackGrey,
        });

        heroRow.Controls.Add(hero);
        card.Controls.Add(heroRow);

        card.Controls.Add(BuildRampRow());

        card.Controls.Add(ScrollCaption("Driven by a track bar, with a 400 ms duration from Kolvir.Feature.Animations: only the arc moves"));

        var driven = new Gauge
        {
            Dock = XDock.Top,
            AutoSize = false,
            Height = 84f,
            Minimum = 0f,
            Maximum = 100f,
            Value = 30f,
            Margin = new Thickness(0f, 0f, 0f, 6f),
        };

        // The opt-in is the extension member: core never learns that this package exists, and an
        // application that does not reference it gets the snap the control does on its own.
        driven.ValueDuration = TimeSpan.FromMilliseconds(400);

        var track = new TrackBar
        {
            Dock = XDock.Top,
            Height = 28f,
            Minimum = 0f,
            Maximum = 100f,
            Value = 30f,
            TickFrequency = 10f,
        };

        track.AddValueChangedHandler(_ =>
        {
            driven.Value = track.Value;
            SetStatus($"Gauge value {track.Value:0} - the arc fills towards it; the readout already reads it.");
        });

        card.Controls.Add(driven);
        card.Controls.Add(track);

        return card;
    }

    /// <summary>
    /// Four gauges at 25, 50, 75 and 100 percent of the same green-to-red ramp, so the one flat colour
    /// each fill is painted in can be read as a state rather than as a decoration.
    /// </summary>
    private static Panel BuildRampRow()
    {
        var row = Row(80f);
        row.Margin = new Thickness(0f, 0f, 0f, 6f);

        foreach (float value in new[] { 25f, 50f, 75f, 100f })
        {
            row.Controls.Add(new Gauge
            {
                Dock = XDock.Left,
                AutoSize = false,
                Width = 160f,
                Margin = new Thickness(0f, 0f, 8f, 0f),
                Minimum = 0f,
                Maximum = 100f,
                Value = value,
                ArcColor = [RampStart, RampEnd],

                // The one band that is not the default 0.4, so the ratio's effect is beside its
                // reason rather than in a paragraph.
                ThicknessRatio = value == 50f ? 0.22f : 0.4f,
            });
        }

        return row;
    }
}
