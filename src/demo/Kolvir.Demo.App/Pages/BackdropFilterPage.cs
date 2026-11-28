using SkiaSharp;
using XDock = Kolvir.DockStyle;

namespace Kolvir.Demo;

/// <summary>
/// The backdrop-filter page: a grid of cells that recolour themselves, with a frosted card floating
/// over it that can be dragged and re-blurred.
/// </summary>
/// <remarks>
/// <para>
/// This is the only manual check the feature has, and each piece of it is there for one question. The
/// grid is damage at a cell's granularity, so a click damages one small rectangle and nothing else.
/// The card is the feature. The line of text inside it is the assertion that the card's own content is
/// painted over the frost rather than through it - a <see cref="ControlFilter"/> on the card would blur
/// it too, and the difference is visible at that line's edge and nowhere else.
/// </para>
/// <para>
/// The readout under that line is the only construction on the page that damages the <i>inside</i> of a
/// frosted control while the backdrop stays still: its text follows the radius, so it changes its own
/// bounds and nothing else, which is the one case where
/// <see cref="Control.Invalidate(SKRect, bool)"/>'s whole-control rule is load-bearing. Without it the
/// card would repaint around the text and blur its own stale output into the repaint, leaving a seam
/// around the words. It is sized to span most of the card's width over two lines so that seam would be
/// obvious rather than a sliver.
/// </para>
/// <para>
/// Everything about the page's initial state is fixed so that two renders of the same build are the
/// same picture: the cells come from a seeded <see cref="Random"/>, the card starts at a constant
/// position, the radius starts at a constant value, and the 500 ms recolour timer is created stopped
/// and only ever started by the button. The page is built once and kept for the life of the window, so
/// the timer must not start merely because the page exists - which is what stops it from animating
/// while some other page is on the stage.
/// </para>
/// </remarks>
internal sealed class BackdropFilterPage : DemoPage
{
    /// <summary>The seed the cells are coloured from, so the first frame is the same in every render.</summary>
    private const int Seed = 0x4B4F4C56;

    /// <summary>The card's starting rectangle, in the stage's coordinates. Returned to by re-showing the page.</summary>
    private static readonly SKRect CardStart = new(300f, 96f, 600f, 276f);

    private Panel _stage = null!;
    private CellGrid _grid = null!;
    private Panel _card = null!;
    private Label _readout = null!;
    private TrackBar _sigma = null!;
    private Button _auto = null!;
    private bool _dragging;
    private SKPoint _grab;

    /// <summary>Builds the page, once, for the life of the window.</summary>
    /// <param name="shell">The window the page is shown in.</param>
    public BackdropFilterPage(DemoUi shell) : base(shell) => Initialize(Build());

    /// <summary>The controls, the floating card and the stage they both sit on.</summary>
    private Panel Build()
    {
        var card = Card();
        card.Controls.Add(Heading("Backdrop filter"));

        card.Controls.Add(Note(
            "The card floating over the grid blurs what is behind it, clipped to its own bounds. Its " +
            "own text is painted over the frost and stays sharp. Click a cell to recolour it, drag " +
            "the card by its body, and drag the radius: the reach grows with it."));

        card.Controls.Add(ScrollCaption(
            "Blur radius. The reach is ceil(3 sigma): damage within that distance of the card repaints it whole."));

        _sigma = new TrackBar
        {
            Dock = XDock.Top,
            Height = 28f,
            Minimum = 0f,
            Maximum = 16f,
            Value = 6f,
            SmallChange = 1f,
            LargeChange = 4f,
            TickFrequency = 4f,
            Margin = new Thickness(0f, 0f, 0f, 10f),
        };

        _sigma.AddValueChangedHandler(_ => ApplyRadius());
        card.Controls.Add(_sigma);

        _auto = DemoButton("Recolour the grid every 500 ms", ToggleAutoRecolour);
        card.Controls.Add(_auto);

        // The grid first and the card second: children paint in order, so the card is above the grid,
        // and the card's Bounds is in the stage's client coordinates, which is the space it is
        // dragged and clamped in.
        _stage = new Panel
        {
            Dock = XDock.Fill,
            Padding = new Thickness(0f),
            Border = Framed(8f),
        };

        _grid = new CellGrid(Seed);
        _stage.Controls.Add(_grid);

        _card = BuildCard();
        _stage.Controls.Add(_card);
        card.Controls.Add(_stage);

        ApplyRadius();
        return card;
    }

    /// <summary>The frosted card: a translucent fill, the assertion line, and the readout.</summary>
    private Panel BuildCard()
    {
        var card = new Panel
        {
            Bounds = CardStart,
            Padding = new Thickness(16f, 14f, 16f, 14f),
            Border = SimpleBorder.Rounded(12f),
            BackColor = new SKColor(0xFF, 0xFF, 0xFF, 0x40),
        };

        var assertion = new Label(
            "This text belongs to the card, so it is painted over the frost and is not blurred. " +
            "Only what is behind the card is.")
        {
            Dock = XDock.Fill,
            AutoSize = false,
            WrapText = true,
            TextAlign = ContentAlignment.TopLeft,
        };

        _readout = new Label
        {
            Dock = XDock.Bottom,
            AutoSize = false,
            Height = 42f,
            WrapText = true,
            Font = Theme.CaptionFont,
            ForeColor = ThemeColor.MutedForeground,
            TextAlign = ContentAlignment.TopLeft,
            Margin = new Thickness(0f, 6f, 0f, 0f),
        };

        card.Controls.Add(assertion);
        card.Controls.Add(_readout);

        // The labels cover most of the card, so the drag is attached to them as well as to the card
        // itself: a press anywhere on the glass drags it, which is what "movable panel" has to mean.
        AttachDrag(card);
        AttachDrag(assertion);
        AttachDrag(_readout);

        return card;
    }

    /// <summary>Applies the radius the slider holds, and reports the reach it implies.</summary>
    private void ApplyRadius()
    {
        var sigma = _sigma.Value;

        // A new description every change, which is the cheap assignment the property is built for:
        // an equal value realizes and invalidates nothing, and a different one disposes the handle it
        // replaced. The page owns no filter - the card owns what this realizes.
        _card.BackdropFilter = new BackdropBlur(sigma);

        _readout.Text = sigma > 0f
            ? $"blur sigma {sigma:0}, reaching {MathF.Ceiling(3f * sigma):0} px. This line changes; " +
              "the grid behind does not."
            : "no frost: a radius of zero realizes nothing, so the card repaints like any other control.";
    }

    /// <summary>Starts or stops the grid's 500 ms recolour, and says which it is.</summary>
    private void ToggleAutoRecolour()
    {
        _grid.AutoRecolour = !_grid.AutoRecolour;

        _auto.Text = _grid.AutoRecolour
            ? "Stop recolouring the grid"
            : "Recolour the grid every 500 ms";

        SetStatus(_grid.AutoRecolour
            ? "Recolouring the whole grid every 500 ms: the card repaints whole on every tick, which is the damage floor."
            : "The grid is still. Click a cell to damage one small rectangle.");
    }

    /// <summary>Makes a press anywhere on <paramref name="target"/> drag the card.</summary>
    private void AttachDrag(Control target)
    {
        target.AddMouseDownHandler((_, e) =>
        {
            _dragging = true;

            // The offset within the card, so the card does not jump to the pointer when it is picked
            // up by an edge rather than by its middle.
            _grab = PointInStage(target, e.Location) - _card.Bounds.Location;
            _card.CaptureMouse();
        });

        target.AddMouseMoveHandler((_, e) =>
        {
            if (!_dragging)
            {
                return;
            }

            var origin = PointInStage(target, e.Location) - _grab;
            var room = _stage.ClientRect;

            _card.Bounds = SKRect.Create(
                Math.Clamp(origin.X, 0f, MathF.Max(0f, room.Width - _card.Width)),
                Math.Clamp(origin.Y, 0f, MathF.Max(0f, room.Height - _card.Height)),
                _card.Width,
                _card.Height);
        });

        target.AddMouseUpHandler((_, _) =>
        {
            if (!_dragging)
            {
                return;
            }

            _dragging = false;
            _card.ReleaseMouseCapture();
        });
    }

    /// <summary>
    /// Maps a point in <paramref name="target"/>'s own coordinates into the stage's, so a press on any
    /// of the card's children positions the card the same way.
    /// </summary>
    private SKPoint PointInStage(Control target, SKPoint location) =>
        _stage.HostToClient(target.ClientToHost(location));

    /// <summary>
    /// The cell grid: one custom-painted control rather than a page of children, because a page's
    /// worth of 20 pixel cells would make the 500 ms recolour a layout benchmark instead of a cost
    /// measurement of the frost.
    /// </summary>
    /// <remarks>
    /// Clicks are hit tested here and recolour one cell, and the repaint is asked for with
    /// <c>invalidateChildren: false</c>: the damage really is one small rectangle, which is what the
    /// host's damage rule is given to work with. A table of child controls would have produced the
    /// same damage but at the price of a layout pass per tick.
    /// </remarks>
    private sealed class CellGrid : Control
    {
        private const float CellSize = 20f;
        private const float Gap = 1f;

        private readonly Random _random;
        private readonly Timer _timer;
        private SKColor[]? _cells;
        private int _columns;
        private int _rows;

        public CellGrid(int seed)
        {
            _random = new Random(seed);
            Dock = XDock.Fill;
            Padding = new Thickness(0f);
            Border = Border.None;

            // Created stopped and owned by this control, so it is disposed with the grid and never
            // ticks until the page's button starts it. The page is built once and kept, so a timer
            // that started itself would animate while another page was on the stage.
            _timer = CreateTimer(TimeSpan.FromMilliseconds(500), _ => RecolourAll());
        }

        /// <summary>Whether the grid is recolouring itself every 500 ms.</summary>
        public bool AutoRecolour
        {
            get => _timer.Enabled;
            set => _timer.Enabled = value;
        }

        protected override void OnPaint(SKCanvas canvas, SKRect rect)
        {
            FlushCells(rect);

            using var paint = new SKPaint();

            for (int row = 0; row < _rows; row++)
            {
                for (int column = 0; column < _columns; column++)
                {
                    paint.Color = _cells![(row * _columns) + column];
                    canvas.DrawRect(CellRect(rect, column, row), paint);
                }
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (_cells is null)
            {
                return;
            }

            int column = (int)MathF.Floor(e.Location.X / CellSize);
            int row = (int)MathF.Floor(e.Location.Y / CellSize);

            if (column < 0 || column >= _columns || row < 0 || row >= _rows)
            {
                return;
            }

            _cells[(row * _columns) + column] = NextColor();

            // One cell of damage, which the frosted card turns into a whole-card repaint when it is
            // within reach of it - the interaction this page exists to show.
            Invalidate(CellRect(ClientRect, column, row), invalidateChildren: false);
        }

        /// <summary>The rectangle of one cell, inside <paramref name="area"/>.</summary>
        private static SKRect CellRect(SKRect area, int column, int row) => new(
            area.Left + (column * CellSize) + Gap,
            area.Top + (row * CellSize) + Gap,
            area.Left + ((column + 1) * CellSize) - Gap,
            area.Top + ((row + 1) * CellSize) - Gap);

        /// <summary>Rebuilds the colours when the grid's shape changed, and leaves them alone otherwise.</summary>
        private void FlushCells(SKRect area)
        {
            int columns = Math.Max(1, (int)MathF.Ceiling(area.Width / CellSize));
            int rows = Math.Max(1, (int)MathF.Ceiling(area.Height / CellSize));

            if (_cells is not null && columns == _columns && rows == _rows)
            {
                return;
            }

            _columns = columns;
            _rows = rows;
            _cells = new SKColor[columns * rows];

            for (int index = 0; index < _cells.Length; index++)
            {
                _cells[index] = NextColor();
            }
        }

        /// <summary>Recolours every cell and repaints the grid in one piece.</summary>
        private void RecolourAll()
        {
            if (_cells is null)
            {
                return;
            }

            for (int index = 0; index < _cells.Length; index++)
            {
                _cells[index] = NextColor();
            }

            Invalidate(invalidateChildren: false);
        }

        /// <summary>
        /// The next cell colour from the seeded sequence. The seed is the page's, so the first frame
        /// of every run is the same picture.
        /// </summary>
        /// <remarks>
        /// SkiaSharp's <c>FromHsv</c> takes the saturation and the value as percentages, not as the
        /// fractions <c>ToHsv</c> reports - a distinction nothing but a rendered picture catches.
        /// </remarks>
        private SKColor NextColor() => SKColor.FromHsv(
            _random.Next(360),
            45f + ((float)_random.NextDouble() * 25f),
            78f + ((float)_random.NextDouble() * 18f),
            255);
    }
}
