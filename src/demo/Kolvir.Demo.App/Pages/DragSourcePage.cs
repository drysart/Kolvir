using Kolvir.Feature.DragDrop;
using SkiaSharp;
using XDock = Kolvir.DockStyle;

namespace Kolvir.Demo;

/// <summary>
/// The outbound drag-source page: drag the card to another application or onto the drop zone to see
/// the final effect and the live in-process payload.
/// </summary>
internal sealed class DragSourcePage : DemoPage
{
    private static readonly DataFormat LiveFormat = DataFormats.Custom("application/x-kolvir-demo-live");

    private readonly Guid _liveIdentity = Guid.NewGuid();
    private readonly LivePayload _livePayload;

    private bool _pressed;
    private bool _dragging;
    private SKPoint _pressPoint;

    private Label? _dragStatus;
    private Label? _dropReadout;

    public DragSourcePage(DemoUi shell) : base(shell)
    {
        _livePayload = new LivePayload(_liveIdentity.ToString("N"));
        Initialize(Build());
    }

    private Panel Build()
    {
        var card = Card();
        card.Controls.Add(Heading("Drag source"));
        card.Controls.Add(Note(
            "Press the card and drag with the left button. External applications receive the text and " +
            "HTML representations; dropping on the zone below also resolves the live in-process object."));

        var draggable = new SurfacePanel
        {
            Dock = XDock.Top,
            Height = 88f,
            Margin = new Thickness(0f, 0f, 0f, 12f),
            Padding = new Thickness(12f),
        };
        draggable.Controls.Add(new Label("Drag this card (text + HTML + live custom object)")
        {
            Dock = XDock.Fill,
            AutoSize = false,
            Inert = true,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = ThemeColor.MutedForeground,
        });

        draggable.AddMouseDownHandler((_, e) =>
        {
            if (e.Button != MouseButtons.Left)
            {
                return;
            }

            _pressed = true;
            _dragging = false;
            _pressPoint = e.Location;
            draggable.CaptureMouse();
        });

        draggable.AddMouseMoveHandler((_, e) =>
        {
            if (!_pressed || _dragging)
            {
                return;
            }

            var dx = e.Location.X - _pressPoint.X;
            var dy = e.Location.Y - _pressPoint.Y;
            if (dx * dx + dy * dy < 16f * 16f)
            {
                return;
            }

            _dragging = true;
            _ = BeginDragAsync(draggable);
        });

        draggable.AddMouseUpHandler((_, _) =>
        {
            _pressed = false;
            _dragging = false;
            draggable.ReleaseMouseCapture();
        });

        card.Controls.Add(draggable);

        _dragStatus = Readout("Drag status: none yet.");
        card.Controls.Add(_dragStatus);

        _dropReadout = Readout("Drop: none yet.");
        card.Controls.Add(_dropReadout);

        var zone = new SurfacePanel
        {
            Dock = XDock.Top,
            Height = 92f,
            Border = Framed(8f),
            Padding = new Thickness(8f),
            Margin = new Thickness(0f, 0f, 0f, 8f),
        };
        zone.Controls.Add(new Label("Drop here to inspect the live payload")
        {
            Dock = XDock.Fill,
            AutoSize = false,
            Inert = true,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = ThemeColor.MutedForeground,
        });

        zone.AllowDrop = true;
        zone.AddDragEnterHandler((_, e) => e.Effect = CopyEffectFor(e.Data));
        zone.AddDragOverHandler((_, e) => e.Effect = CopyEffectFor(e.Data));
        zone.AddDragDropHandler((_, e) =>
        {
            var effect = CopyEffectFor(e.Data);
            e.Effect = effect;
            if (effect == DragDropEffects.None)
            {
                return;
            }

            var formats = string.Join(", ", e.Data.Formats.Select(format => format.Name));
            var payload = e.Data.GetData(LiveFormat);
            var liveText = payload is LivePayload live
                ? $"live object {live.Id} (same instance: {ReferenceEquals(live, _livePayload)})"
                : "no live object";

            _dropReadout!.Text = $"Drop: {formats}; {liveText}";
            SetStatus($"Dropped on the drag source page: {liveText}.");
        });
        card.Controls.Add(zone);

        return card;
    }

    private static DragDropEffects CopyEffectFor(DataObject data) =>
        data.Contains(DataFormats.Text) || data.Contains(LiveFormat)
            ? DragDropEffects.Copy
            : DragDropEffects.None;

    private async Task BeginDragAsync(Control source)
    {
        var data = DataObject.FromHtml(
            "Kolvir outbound drag source sample",
            "<strong>Kolvir</strong> outbound drag source <em>sample</em>");
        data.SetData(LiveFormat, _livePayload);

        _dragStatus!.Text = "Drag status: dragging...";

        using var dragImage = new SKBitmap(96, 48);
        using (var canvas = new SKCanvas(dragImage))
        {
            canvas.Clear(new SKColor(0x2F, 0x6F, 0xED));
        }

        try
        {
            var effect = await source.DoDragDropAsync(
                data,
                DragDropEffects.Copy | DragDropEffects.Move,
                new DragDropSourceOptions
                {
                    DragImage = dragImage,
                    DragImageHotspot = new SKPoint(dragImage.Width / 2f, dragImage.Height / 2f),
                    DragEnded = e =>
                    {
                        _dragging = false;
                        _pressed = false;
                        source.ReleaseMouseCapture();
                        _dragStatus!.Text = e.Error is not null
                            ? $"Drag status: failed - {e.Error.Message}"
                            : e.Canceled
                                ? "Drag status: canceled."
                                : $"Drag status: {e.Effect}.";
                    },
                });

            SetStatus($"Drag finished with {effect}.");
        }
        catch (Exception ex)
        {
            _dragging = false;
            _pressed = false;
            source.ReleaseMouseCapture();
            _dragStatus!.Text = $"Drag status: failed - {ex.Message}";
            SetStatus($"Drag could not start: {ex.Message}");
        }
    }

    private static Label Readout(string text) => new(text)
    {
        Dock = XDock.Top,
        AutoSize = false,
        Height = 22f,
        WrapText = true,
        Font = Theme.CaptionFont,
        ForeColor = ThemeColor.MutedForeground,
        Margin = new Thickness(0f, 0f, 0f, 4f),
    };

    private sealed record LivePayload(string Id);
}
