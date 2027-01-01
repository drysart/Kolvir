using System.Globalization;
using SkiaSharp;
using XDock = Kolvir.DockStyle;

namespace Kolvir.Demo;

/// <summary>
/// The HDR present path page: what the renderer is presenting through right now, and a sample whose
/// whole point is to be looked at rather than read.
/// </summary>
/// <remarks>
/// <para>
/// <b>Every figure comes from the present path's own state.</b> The page reads
/// <see cref="IWindowBackend.PresentState"/>, which is the snapshot the surface refreshed when it
/// negotiated, settled or changed, and it never runs a capability query of its own. A page that
/// derived its own answers could disagree with what is on screen, and it would then be misleading the
/// one person it exists for — someone checking the renderer against the display.
/// </para>
/// <para>
/// <b>Reading it is free, and updating it is event-shaped rather than per-frame.</b> The snapshot is a
/// cached value and compares by value, so a 200 ms tick that re-reads it costs a field load and a
/// comparison unless something actually changed. Nothing here touches the swap chain, so the page
/// cannot add a frame of cost to the path it is describing.
/// </para>
/// </remarks>
internal sealed class HdrPresentPage : DemoPage
{
    /// <summary>How often the snapshot is re-read. Cheap: it is a cached value, not a query.</summary>
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(200);

    private const float CaptionWidth = 132f;
    private const float RowHeight = 20f;

    /// <summary>How many rows of figures the page shows, which is how tall the block is.</summary>
    private const int Rows = 12;

    private readonly Timer _timer;
    private Button _preference = null!;
    private readonly List<Label> _values = [];

    /// <summary>What the last preference change did, in the window's own words.</summary>
    private readonly Label _note = Note(string.Empty);
    private readonly Panel _rows;
    private readonly PresentLadderSample _sample;

    /// <summary>The snapshot the rows were last written from, or null before the first write.</summary>
    /// <remarks>
    /// Null rather than <see cref="PresentState.Unknown"/>: a tier that reports nothing reports
    /// <c>Unknown</c>, so seeding the cache with it made the first refresh look like "nothing changed" and
    /// the rows were never written at all - including the preference row, which is known whatever the tier
    /// says. That is the same defect as sourcing the row from the backend, one level down.
    /// </remarks>
    private PresentState? _shown;

    /// <summary>Builds the page, once, for the life of the window.</summary>
    /// <param name="shell">The window the page is shown in.</param>
    public HdrPresentPage(DemoUi shell) : base(shell)
    {
        var card = Card();
        _rows = new Panel
        {
            Dock = XDock.Top,
            Height = RowHeight * Rows,
        };

        _sample = new PresentLadderSample
        {
            Dock = XDock.Fill,
            Margin = new Thickness(0f, 8f, 0f, 0f),
        };

        card.Controls.Add(Heading("HDR present path"));
        card.Controls.Add(Note(
            "Read from the present path's own state, never re-asked of the display: the rung in force, "
            + "the chain it is presenting through, the figures it was negotiated from and what is queued. "
            + "The patches below are linear multiples of SDR white, so 1x should look like paper white "
            + "and the ones above it should not."));

        AddRow("Preference");
        AddRow("Working surface");
        AddRow("Rung");
        AddRow("Chain");
        AddRow("Colour space");
        AddRow("Display");
        AddRow("Tone map");
        AddRow("scRGB scale");
        AddRow("Settle");
        AddRow("Last change");
        AddRow("Upgrade");
        AddRow("Memory");

        _preference = new Button("Present path: automatic - click for SDR only")
        {
            Dock = XDock.Top,
            AutoSize = true,
            Style = ButtonStyle.Secondary,
            Margin = new Thickness(0f, 6f, 0f, 6f),
        };
        _preference.AddClickHandler((_, _) => TogglePreference());

        card.Controls.Add(_preference);
        card.Controls.Add(_note);
        card.Controls.Add(_rows);
        card.Controls.Add(_sample);

        // The timer runs only while the page is on screen, like every other page's.
        _timer = new Timer(RefreshInterval);
        _timer.AddTickHandler(_ => Refresh());

        card.AddDisplayedChangedHandler(_ =>
        {
            if (card.IsDisplayed)
            {
                Refresh();
                _timer.Start();
            }
            else
            {
                _timer.Stop();
            }
        });

        Initialize(card);
    }

    /// <inheritdoc />
    internal override void OnWindowAttached(Window window) => Refresh();

    private void AddRow(string caption)
    {
        var label = new Label("not reported")
        {
            Dock = XDock.Fill,
            AutoSize = false,
            Font = Theme.CaptionFont,
            TextAlign = ContentAlignment.MiddleLeft,
        };

        var row = new Panel
        {
            Dock = XDock.Top,
            Height = RowHeight,
        };

        row.Controls.Add(new Label(caption)
        {
            Dock = XDock.Left,
            Width = CaptionWidth,
            AutoSize = false,
            Font = Theme.CaptionFont,
            ForeColor = ThemeColor.MutedForeground,
            TextAlign = ContentAlignment.MiddleLeft,
        });

        row.Controls.Add(label);
        _rows.Controls.Add(row);
        _values.Add(label);
    }

    /// <summary>
    /// Flips the present path preference, which is the one control this page has.
    /// </summary>
    /// <remarks>
    /// The window does not touch the chain here. It records the preference and marks the present path as
    /// wanting a new rung, so frames keep going out on the chain that works; the labels below then show
    /// the three states in order - the preference, the pending change, then the adopted rung - which is
    /// the best demonstration this feature has. What it buys is the chain's memory and not the working
    /// surface's: every window's surfaces stay half-float either way.
    /// </remarks>
    private void TogglePreference()
    {
        if (OwnerWindow?.Backend is not { } backend)
        {
            return;
        }

        HdrPreference before = Shell.HdrPreference;
        HdrPreference after = before == HdrPreference.SdrOnly ? HdrPreference.Auto : HdrPreference.SdrOnly;

        // The application's intent moves first, because it is the truth the page reports; the window is
        // then told, and may decline. A window that declines leaves the note saying so - and the
        // preference the application asked for is still the one the page shows, which is why the two
        // live side by side rather than one standing in for the other.
        Shell.HdrPreference = after;
        backend.HdrPreference = after;

        // Whether anything changed is read from the value, never from whether the window had a sentence
        // to say about it. Asking the note's absence and calling it "no change" is how a real change was
        // reported as none: the note is the window's commentary, the preference is the fact.
        _note.Text = HdrPresentLabels.Note(before, backend.HdrPreference, backend.HdrPreferenceNote);

        Refresh();
        UpdateCaption(Preference);
    }

    /// <summary>The present path the application asks for, which is known whether a window exists or not.</summary>
    private HdrPreference Preference => Shell.HdrPreference;

    /// <summary>Points the button at what the present path is doing, not at what the last click asked for.</summary>
    /// <param name="state">The renderer's own snapshot.</param>
    /// <remarks>
    /// A caption written from the click is a caption that lies whenever the change was refused, and this
    /// button exists so a person can see which path is in force. So it reads the state: automatic when
    /// the renderer says it is on the automatic path, SDR only when it says otherwise, and the plain
    /// preference when the backend does not report one.
    /// </remarks>
    private void UpdateCaption(HdrPreference preference) => _preference.Text = HdrPresentLabels.Caption(preference);

    /// <summary>Re-reads the snapshot and rewrites the labels only when it says something new.</summary>
    private void Refresh()
    {
        var state = OwnerWindow?.Backend.PresentState ?? PresentState.Unknown;
        var preference = Preference;

        UpdateCaption(preference);

        if (state == _shown)
        {
            return;
        }

        _shown = state;

        for (int index = 0; index < _values.Count; index++)
        {
            _values[index].Text = HdrPresentLabels.Describe(preference, state, index);
        }

        _sample.Invalidate();
    }
}

/// <summary>
/// The visual half of the HDR page: solid patches at multiples of SDR white, a gradient that crosses
/// white, small text on mid-grey and a plain white reference.
/// </summary>
/// <remarks>
/// <para>
/// The values are <b>linear</b> multiples of SDR white and are painted with <c>SKColorF</c>, which is
/// what reaches the working surface stage 2 introduced. On a correct HDR path the patches above 1× are
/// distinguishable; when the present path clips they merge into the same white; and when a rung scales
/// wrongly they are all too dark. That last row is what the 80-nit scRGB bug would have shown on sight,
/// which is why it exists: the spike measured the backdrop at 119 where it should have been 119, and
/// the scaled-down path showed the whole ladder compressed towards black.
/// </para>
/// <para>
/// Nothing here asks the renderer anything. It is a fixed chart; the page above it says what the path
/// is doing with it.
/// </para>
/// </remarks>
internal sealed class PresentLadderSample : Control
{
    protected override void OnPaint(SKCanvas canvas, SKRect rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }

        using var typeface = SKTypeface.FromFamilyName("Segoe UI") ?? SKTypeface.Default;
        using var font = new SKFont(typeface, 11f);
        using var text = new SKPaint { Color = Theme.Foreground, IsAntialias = true };

        // The patches and the band are drawn by the chart, in the working colour space, because a
        // paint colour with no space of its own is sRGB and Skia would decode it into the linear
        // surface - 2.5x would arrive as 8x white behind a label saying 2.5x.
        PresentLadderChart.DrawPatches(canvas, rect);

        for (int index = 0; index < PresentLadderChart.Multiples.Length; index++)
        {
            SKRect patch = PresentLadderChart.PatchRect(rect, index);
            string caption = PresentLadderChart.Multiples[index].ToString("0.#", CultureInfo.InvariantCulture) + "x SDR white";
            canvas.DrawText(caption, patch.Left, patch.Bottom + 13f, SKTextAlign.Left, font, text);
        }

        PresentLadderChart.DrawBand(canvas, rect);

        SKRect band = PresentLadderChart.BandRect(rect);
        canvas.DrawText(
            "0.5x to 2.5x across, so the knee is a contour rather than a number",
            rect.Left,
            band.Bottom + 13f,
            SKTextAlign.Left,
            font,
            text);

        // Small text on mid-grey: a path that is right in luminance and wrong in colour management
        // shows up here as text that is hard to read before it shows up anywhere else.
        float textTop = band.Bottom + 22f;
        float textHeight = MathF.Max(24f, MathF.Min(72f, rect.Bottom - textTop - 18f));

        if (textHeight <= 0)
        {
            return;
        }

        PresentLadderChart.DrawSwatch(canvas, SKRect.Create(rect.Left, textTop, rect.Width * 0.72f, textHeight), PresentLadderChart.MidGrey);

        using (var readable = new SKPaint { Color = new SKColor(255, 255, 255), IsAntialias = true })
        using (var small = new SKFont(typeface, 10f))
        {
            canvas.DrawText(
                "12 px on mid-grey: unreadable text is a colour-management symptom before it is anything else.",
                rect.Left + 8f,
                textTop + 16f,
                SKTextAlign.Left,
                small,
                readable);
        }

        // And plain white, because "white is white" was the symptom the user spotted first, twice.
        float whiteLeft = rect.Left + (rect.Width * 0.76f);
        float whiteWidth = MathF.Max(1f, rect.Right - whiteLeft);

        PresentLadderChart.DrawSwatch(canvas, SKRect.Create(whiteLeft, textTop, whiteWidth, textHeight), 1f);

        canvas.DrawText("1.0 - reference white", whiteLeft, textTop + textHeight + 13f, SKTextAlign.Left, font, text);
    }
}