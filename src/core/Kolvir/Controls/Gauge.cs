using System.Globalization;
using SkiaSharp;

namespace Kolvir;

/// <summary>
/// A single value as text inside a circular arc: a track for the whole sweep, a fill for the part
/// reached, and the value itself centred in the cavity the arc leaves.
/// </summary>
/// <remarks>
/// <para>
/// <b><see cref="Gauge"/> does not read <see cref="Control.Text"/>.</b> The property is inherited from
/// <see cref="Control"/> and has no effect here: the readout is <see cref="Value"/> formatted through
/// <see cref="ValueFormat"/> - or through a handler added with
/// <see cref="AddValueFormatCalculateHandler"/> - and there is deliberately no third way to say the
/// same thing. A gauge configured with <c>Text</c> therefore looks exactly like one that was not,
/// which is why this paragraph exists rather than a silently inert property.
/// </para>
/// <para>
/// <b>The arc is the visual and the readout is the truth.</b> <see cref="Percent"/> is the fraction the
/// arc is drawn from and <see cref="Value"/> is the number the readout shows, so an animation moving
/// the arc never changes what the text says: a gauge mid-flight shows the value the application
/// assigned, not a number derived from where the fill happens to be. The two agree unless something
/// drives <see cref="Percent"/> on its own, and an application that assigns it directly gets an arc at
/// that fraction with the readout still showing <see cref="Value"/> - a disagreement that is the
/// intended contract rather than a bug.
/// </para>
/// <para>
/// It is a readout, like <see cref="ProgressBar"/>: an application assigns a value and the control
/// draws it. There is no input, no focus, no tab stop and no timer, so an idle dashboard containing a
/// hundred of them runs nothing. The arc is painted as <b>one flat colour</b> - a colour ramp sampled
/// at the current fill, or what a calculate handler returns - and never as a gradient along the arc,
/// because the fill's colour is a state readout rather than a decoration.
/// </para>
/// <para>
/// The angles are Skia's: <see cref="StartAngle"/> and <see cref="SweepAngle"/> are degrees, 0 is 3
/// o'clock and a positive sweep is clockwise. A number written here is the same number
/// <c>SKCanvas.DrawArc</c> takes, so a developer can bring a call with them. The band's width
/// is a fraction of the outer radius rather than a pixel count, so one setting scales the whole
/// control, and the shape has a true intrinsic proportion: a semicircle drawn as a band with radial
/// ends is exactly 2:1 at every thickness.
/// </para>
/// <para>
/// <c>Kolvir.Feature.Animations</c> adds <c>ValueDuration</c> and <c>ValueEasing</c> as an opt-in
/// extension; without the package, and without <c>AddAnimations()</c>, a change of
/// <see cref="Value"/> moves the fill in one step.
/// </para>
/// </remarks>
public class Gauge : Control
{
    private const string DefaultValueFormat = "{0:0}%";
    private const float DefaultThicknessRatio = 0.4f;

    /// <summary>
    /// The fraction below which a change of <see cref="Percent"/> counts as the value it was being
    /// set to, so an animation's last frame - which lands within one float of its target - does not
    /// leave the gauge a hair short of it.
    /// </summary>
    private const float PercentTolerance = 0.000001f;

    private float _minimum;
    private float _maximum = 100f;
    private float _value;
    private float _percent;
    private bool _percentSteered;
    private float _thicknessRatio = DefaultThicknessRatio;
    private float _startAngle = 180f;
    private float _sweepAngle = 180f;
    private Union<SKColor, ThemeColor>[] _arcColor = [ThemeColor.Accent];
    private Union<SKColor, ThemeColor> _trackColor = ThemeColor.Border;
    private ColorSpace _arcColorSpace = ColorSpace.Oklab;
    private SKColor[]? _resolvedStops;
    private Palette? _resolvedPalette;
    private bool _showValue = true;
    private string _valueFormat = DefaultValueFormat;
    private ArcColorCalculateHandler? _arcColorCalculate;
    private ValueFormatCalculateHandler? _valueFormatCalculate;
    private Action<object>? _valueChanged;
    private SKPaint? _paint;

    /// <summary>
    /// Creates a gauge at zero on a 0..100 range: a semicircle opened at the bottom, a band four
    /// tenths of the outer radius wide, the accent colour, its value shown, and no tab stop and no
    /// focus.
    /// </summary>
    public Gauge()
    {
        Padding = Kolvir.Thickness.Empty;
        Border = Kolvir.Border.None;
        MinimumSize = new SKSize(48f, 24f);
        TabStop = false;
        Focusable = false;
        Cursor = Cursor.Default;
        AutoSize = true;
    }

    /// <summary>The value that fills none of the arc. Defaults to 0.</summary>
    public float Minimum
    {
        get => _minimum;
        set
        {
            if (_minimum == value)
            {
                return;
            }

            _minimum = value;
            Invalidate();
        }
    }

    /// <summary>The value that fills all of the arc. Defaults to 100.</summary>
    public float Maximum
    {
        get => _maximum;
        set
        {
            if (_maximum == value)
            {
                return;
            }

            _maximum = value;
            Invalidate();
        }
    }

    /// <summary>The value the gauge stands for, clamped to <see cref="Minimum"/>..<see cref="Maximum"/>.</summary>
    /// <remarks>
    /// <para>
    /// This is the target and the number the readout always shows; <see cref="Percent"/> is the
    /// fraction the arc is drawn from. They agree except while something is driving the fraction - an
    /// animation, or a handler that takes the transition over - and the readout is unaffected by that
    /// difference: it formats this value on every frame, so a gauge mid-flight shows the value the
    /// application assigned rather than a number derived from the fill.
    /// </para>
    /// <para>
    /// Assigning it raises the handlers added with <see cref="AddValueChangedHandler"/> before the
    /// fraction follows, so a handler that assigns <see cref="Percent"/> while it runs takes the
    /// transition over and the control leaves the fraction where that handler put it.
    /// </para>
    /// <para>
    /// The range is read as ordered, so an inverted <see cref="Minimum"/>/<see cref="Maximum"/> still
    /// has a valid value and a zero-width range reads as 0 percent, exactly as
    /// <see cref="ProgressBar"/> does.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is NaN.</exception>
    public float Value
    {
        get => _value;
        set
        {
            if (float.IsNaN(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The value must be a number.");
            }

            float low = MathF.Min(_minimum, _maximum);
            float high = MathF.Max(_minimum, _maximum);
            float clamped = MathF.Max(low, MathF.Min(high, value));

            if (_value == clamped)
            {
                return;
            }

            _value = clamped;
            Invalidate();

            // Raised before the fraction follows, so a handler can take the transition over; the
            // flag it sets is what tells the follow below to stand down.
            _percentSteered = false;
            _valueChanged?.Invoke(this);

            if (!_percentSteered)
            {
                Percent = PercentOf(clamped);
            }
        }
    }

    /// <summary>
    /// How far round the arc is drawn, from 0 to 1: the fill's length and its colour both come from
    /// it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It follows <see cref="Value"/> on its own, so an application that never animates never assigns
    /// it. It is public because something else - <c>ValueDuration</c> in
    /// <c>Kolvir.Feature.Animations</c> - drives it a frame at a time.
    /// </para>
    /// <para>
    /// It is the fraction of the <b>arc</b> and nothing else: the readout shows <see cref="Value"/>, so
    /// an application that assigns this directly gets an arc at one fraction and a number that may
    /// disagree with it. That is intended - the arc is the visual, the readout is the truth - and it is
    /// why the two properties exist rather than one.
    /// </para>
    /// <para>
    /// Out of range values are clamped, and the flag that records "something else is driving this" is
    /// set before the early-out below: a driver that wants the transition held where it is assigns
    /// the value the control already has, and that has to count as taking over just as much as a
    /// move would. <see cref="Control"/> has no NaN to clamp, so NaN is rejected rather than clamped.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is NaN.</exception>
    public float Percent
    {
        get => _percent;
        set
        {
            if (float.IsNaN(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The percent must be a number.");
            }

            // Set before the early-out: a driver that wants the transition held where it is assigns
            // the value the control already has, and that has to count as taking the transition over
            // just as much as a move would.
            _percentSteered = true;

            float clamped = Math.Clamp(value, 0f, 1f);
            if (MathF.Abs(clamped - _percent) < PercentTolerance)
            {
                return;
            }

            _percent = clamped;
            Invalidate();
        }
    }

    /// <summary>Moves <see cref="Value"/> on by <paramref name="delta"/>, clamped like any other assignment.</summary>
    /// <param name="delta">How much to add; a negative value subtracts.</param>
    public void Increment(float delta) => Value += delta;

    /// <summary>
    /// The width of the band as a fraction of the outer radius, from just above 0 to 1. Defaults to
    /// 0.4.
    /// </summary>
    /// <remarks>
    /// A ratio rather than a pixel width, so one setting scales the whole control: a fixed band that
    /// suits a 400 pixel gauge is a hairline on a 160 pixel one. At 1 the hole closes and the arc is
    /// still a band with a 2:1 box and no NaN anywhere, so the top of the range is a legitimate
    /// setting rather than a boundary to guard against.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="value"/> is not greater than 0, is greater than 1, or is NaN.
    /// </exception>
    public float ThicknessRatio
    {
        get => _thicknessRatio;
        set
        {
            if (float.IsNaN(value) || value <= 0f || value > 1f)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    "The thickness ratio must be greater than 0 and at most 1.");
            }

            if (MathF.Abs(_thicknessRatio - value) < 0.000001f)
            {
                return;
            }

            _thicknessRatio = value;
            Invalidate();
        }
    }

    /// <summary>
    /// Where the sweep begins, in degrees clockwise from 3 o'clock. Defaults to 180, the left end of
    /// a semicircle.
    /// </summary>
    /// <remarks>
    /// The value is normalised modulo 360, so 540 and -180 are both 180 and neither is a special case
    /// in the fit. <see cref="SweepAngle"/> is what says which way the sweep runs.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is NaN.</exception>
    public float StartAngle
    {
        get => _startAngle;
        set
        {
            if (float.IsNaN(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The start angle must be a number.");
            }

            float normalized = ((value % 360f) + 360f) % 360f;
            if (normalized == _startAngle)
            {
                return;
            }

            _startAngle = normalized;
            Invalidate();
        }
    }

    /// <summary>
    /// How far the sweep runs, in degrees, with 360 as the full circle. Defaults to 180, so the
    /// default gauge is the semicircle opened at the bottom.
    /// </summary>
    /// <remarks>
    /// A negative sweep runs anticlockwise and the fill grows from the other end, so
    /// <c>180 / -180</c> is the same shape as <c>0 / 180</c> filled from the right instead of the
    /// left. A three-quarter gauge - one that opens at the bottom, symmetric about straight down - is
    /// <c>135 / 270</c>.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="value"/> is NaN, or its magnitude is greater than 360.
    /// </exception>
    public float SweepAngle
    {
        get => _sweepAngle;
        set
        {
            if (float.IsNaN(value) || MathF.Abs(value) > 360f)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    "The sweep cannot be more than a full turn; a larger one is a caller error rather than a clamp.");
            }

            if (_sweepAngle == value)
            {
                return;
            }

            _sweepAngle = value;
            Invalidate();
        }
    }

    /// <summary>
    /// The stops the fill's colour is sampled from: one is a flat colour, two are the ends of a ramp,
    /// and N are N equally spaced positions across the ramp. Defaults to a single
    /// <see cref="ThemeColor.Accent"/> stop.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The setter takes a snapshot, so a caller that assigns a <see cref="List{T}"/> and then mutates
    /// it does not change the gauge with no repaint and no measure invalidation behind its back.
    /// </para>
    /// <para>
    /// <see cref="ThemeColor"/> stops are resolved when the gauge paints, so a palette swap recolours
    /// a live gauge with no rebuild. A collection cannot inherit piecemeal, so
    /// <see cref="InheritedValue"/> is not one of the cases here; <see cref="ThemeColor.Foreground"/>
    /// is the themeable replacement.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="value"/> is empty.</exception>
    public IReadOnlyCollection<Union<SKColor, ThemeColor>> ArcColor
    {
        get => _arcColor;
        set
        {
            ArgumentNullException.ThrowIfNull(value);

            if (value.Count == 0)
            {
                throw new ArgumentException("A gauge needs at least one arc colour.", nameof(value));
            }

            var snapshot = new Union<SKColor, ThemeColor>[value.Count];
            int index = 0;
            foreach (var stop in value)
            {
                snapshot[index++] = stop;
            }

            _arcColor = snapshot;
            _resolvedStops = null;
            Invalidate();
        }
    }

    /// <summary>The space <see cref="ArcColor"/> is sampled in. Defaults to <see cref="ColorSpace.Oklab"/>.</summary>
    /// <remarks>
    /// A property rather than an argument to <see cref="ArcColorAt"/> so the control has one colour
    /// rule an application sets once, and so <see cref="ArcColorAt"/> answers in the same space the
    /// paint uses.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is not a member of <see cref="ColorSpace"/>.</exception>
    public ColorSpace ArcColorSpace
    {
        get => _arcColorSpace;
        set
        {
            if (value is not (ColorSpace.Oklab or ColorSpace.Srgb or ColorSpace.LinearSrgb))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    "The colour space must be one of Srgb, LinearSrgb or Oklab.");
            }

            if (_arcColorSpace == value)
            {
                return;
            }

            _arcColorSpace = value;
            Invalidate();
        }
    }

    /// <summary>
    /// The colour of the unfilled remainder of the sweep: a colour, or a palette role resolved when
    /// the gauge paints. Defaults to <see cref="ThemeColor.Border"/>, the palette's track colour.
    /// </summary>
    public Union<SKColor, ThemeColor> TrackColor
    {
        get => _trackColor;
        set
        {
            if (_trackColor.Equals(value))
            {
                return;
            }

            _trackColor = value;
            Invalidate();
        }
    }

    /// <summary>
    /// The colour <see cref="ArcColor"/> gives at <paramref name="percent"/>: the ramp sampled there,
    /// in <see cref="ArcColorSpace"/>.
    /// </summary>
    /// <param name="percent">How far along the ramp, from 0 to 1; values outside are clamped.</param>
    /// <returns>The colour the collection holds at that fill.</returns>
    /// <remarks>
    /// It is a pure function of the collection, so it answers even when a calculate handler is
    /// installed and the handler is what will be painted. It answers "what would the ramp say"
    /// rather than "what is on screen", and those are different questions once a handler exists - a
    /// handler that wants the ramp's colour calls this rather than repeating the arithmetic.
    /// </remarks>
    /// <exception cref="InvalidOperationException">A stop was never assigned a case.</exception>
    public SKColor ArcColorAt(float percent) =>
        ColorRamp.At(ResolvedStops(), percent, _arcColorSpace);

    /// <summary>
    /// Adds a handler that chooses the fill's colour, replacing the collection for as long as it is
    /// installed.
    /// </summary>
    /// <param name="handler">The handler, which receives the gauge and its current fill.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    /// <remarks>
    /// When one is installed the collection is not consulted at all: the handler is the authority,
    /// and a gauge that consulted both would have an ordering rule nobody could remember. Several
    /// handlers resolve to the last one's return value, which is what a multicast delegate already
    /// does, so they are invoked once rather than looped over.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    public IDisposable AddArcColorCalculateHandler(ArcColorCalculateHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _arcColorCalculate += handler;
        Invalidate();
        return new HandlerToken<ArcColorCalculateHandler>(RemoveArcColorCalculateHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddArcColorCalculateHandler"/> added.</summary>
    /// <param name="handler">The handler to remove.</param>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    public void RemoveArcColorCalculateHandler(ArcColorCalculateHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _arcColorCalculate -= handler;
        Invalidate();
    }

    /// <summary>Whether the value is drawn in the cavity. Defaults to true.</summary>
    /// <remarks>
    /// Hiding it changes nothing else: the cavity is part of the arc's proportion rather than
    /// something the text reserves, so the control keeps its size and the arc keeps its shape. A
    /// gauge with the value hidden formats nothing it does not draw, so <see cref="ValueText"/> is
    /// empty and a handler added with <see cref="AddValueFormatCalculateHandler"/> is not called at
    /// all.
    /// </remarks>
    public bool ShowValue
    {
        get => _showValue;
        set
        {
            if (_showValue == value)
            {
                return;
            }

            _showValue = value;
            Invalidate();
        }
    }

    /// <summary>
    /// The composite format string the readout is built with. Defaults to <c>"{0:0}%"</c>, which is
    /// <c>64%</c> for 64 on the default range.
    /// </summary>
    /// <remarks>
    /// It is a format string and nothing more: no units, no prefix and no culture decision of the
    /// control's own, because <c>string.Format</c> already takes the caller's culture and the format
    /// string is the whole of what a caller needs to say. The argument is <see cref="Value"/>, so the
    /// number does not move while the arc animates.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    public string ValueFormat
    {
        get => _valueFormat;
        set
        {
            ArgumentNullException.ThrowIfNull(value);

            if (_valueFormat == value)
            {
                return;
            }

            _valueFormat = value;
            Invalidate();
        }
    }

    /// <summary>
    /// The readout as it is drawn: <see cref="Value"/> formatted through a handler added with
    /// <see cref="AddValueFormatCalculateHandler"/>, or through <see cref="ValueFormat"/> when none is
    /// installed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The number is <see cref="Value"/> itself, formatted with the current culture, so a culture whose
    /// decimal separator is a comma produces a comma, and so an arc moving under an animation never
    /// changes the text. Empty when <see cref="ShowValue"/> is false.
    /// </para>
    /// <para>
    /// It is what the control paints, so a test that pins it is pinning what appears in the cavity
    /// rather than a number that happens to sit beside it.
    /// </para>
    /// </remarks>
    public string ValueText => _showValue
        ? _valueFormatCalculate is { } calculate
            ? calculate(this, _value) ?? string.Empty
            : string.Format(CultureInfo.CurrentCulture, _valueFormat, _value)
        : string.Empty;

    /// <summary>
    /// Adds a handler that formats the readout, replacing <see cref="ValueFormat"/> for as long as it
    /// is installed.
    /// </summary>
    /// <param name="handler">
    /// The handler, which receives the gauge and its current <see cref="Value"/>, and returns the text
    /// to draw.
    /// </param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    /// <remarks>
    /// <para>
    /// When one is installed <see cref="ValueFormat"/> is not consulted at all: the handler is the
    /// authority, and a gauge that consulted both would be two answers that could disagree. Several
    /// handlers resolve to the last one's return value, which is what a multicast delegate already
    /// does, so they are invoked once rather than looped over.
    /// </para>
    /// <para>
    /// <b>A null return is drawn as an empty readout rather than throwing.</b> The text is painted from
    /// inside a frame, where an exception takes the frame down with it, and a formatting bug should not
    /// do that. The readout is painted from <see cref="ValueText"/> and nothing else.
    /// </para>
    /// <para>
    /// The handler is not called while <see cref="ShowValue"/> is false: a hidden readout runs no
    /// application code. Both paths allocate one string per paint, which is inherent to painting text
    /// and is not a regression; the handler is not free and no cache pretends otherwise.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    public IDisposable AddValueFormatCalculateHandler(ValueFormatCalculateHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _valueFormatCalculate += handler;
        Invalidate();
        return new HandlerToken<ValueFormatCalculateHandler>(RemoveValueFormatCalculateHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddValueFormatCalculateHandler"/> added.</summary>
    /// <param name="handler">The handler to remove.</param>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    public void RemoveValueFormatCalculateHandler(ValueFormatCalculateHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _valueFormatCalculate -= handler;
        Invalidate();
    }

    /// <summary>
    /// Adds a handler that runs when <see cref="Value"/> was assigned a different value, before
    /// <see cref="Percent"/> follows it.
    /// </summary>
    /// <param name="handler">The handler, which receives the gauge.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    /// <remarks>
    /// The order is the contract: a handler that assigns <see cref="Percent"/> while it runs takes
    /// the transition over, and the control then leaves the fraction where that handler put it
    /// instead of jumping it to the new target. That is how an animation starts from wherever the
    /// fill happens to be - including halfway through a previous one - rather than from the target
    /// it is heading for.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    public IDisposable AddValueChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _valueChanged += handler;
        return new HandlerToken<Action<object>>(RemoveValueChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddValueChangedHandler"/> added.</summary>
    /// <param name="handler">The handler to remove.</param>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    public void RemoveValueChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _valueChanged -= handler;
    }

    /// <summary>
    /// The preferred size, derived from the readout: the inner radius is one and a half line
    /// heights, the outer radius follows from the thickness ratio, and the size is the arc's own box
    /// at that radius.
    /// </summary>
    /// <param name="availableSize">The room offered, which the preferred size is not limited by.</param>
    /// <returns>
    /// A 5 by 2.5 line-height rectangle for the default semicircle, and the same box a 270 degree
    /// gauge needs for that sweep.
    /// </returns>
    protected override SKSize MeasureContent(SKSize availableSize)
    {
        float innerRadius = 1.5f * TextLineHeight;
        float radius = innerRadius / (1f - _thicknessRatio);
        var unit = GaugeGeometry.UnitBounds(_startAngle, _sweepAngle, _thicknessRatio);

        return new SKSize(unit.Width * radius, unit.Height * radius);
    }

    /// <summary>Draws the track, the fill and the readout, in that order.</summary>
    /// <param name="canvas">The canvas, already translated to the control's origin and clipped.</param>
    /// <param name="rect">The client area, in the control's own coordinates.</param>
    protected override void OnPaint(SKCanvas canvas, SKRect rect)
    {
        if (rect.Width <= 0f || rect.Height <= 0f)
        {
            return;
        }

        var geometry = GaugeGeometry.Fit(ContentRect, _startAngle, _sweepAngle, _thicknessRatio);
        if (geometry.Radius <= 0f || geometry.Thickness <= 0f)
        {
            return;
        }

        bool enabled = EffectiveEnabled;
        var track = enabled ? Resolve(_trackColor) : Theme.DisabledBackground;
        var arc = enabled
            ? _arcColorCalculate is { } calculate ? calculate(this, _percent) : ArcColorAt(_percent)
            : Theme.DisabledForeground;

        DrawArc(canvas, geometry, _startAngle, _sweepAngle, track);

        if (_percent > 0f)
        {
            DrawArc(canvas, geometry, _startAngle, _sweepAngle * _percent, arc);
        }

        if (!_showValue)
        {
            return;
        }

        float innerRadius = geometry.Radius - geometry.Thickness;
        float left = MathF.Max(geometry.Bounds.Left, geometry.Center.X - innerRadius);
        float top = MathF.Max(geometry.Bounds.Top, geometry.Center.Y - innerRadius);
        float right = MathF.Min(geometry.Bounds.Right, geometry.Center.X + innerRadius);
        float bottom = MathF.Min(geometry.Bounds.Bottom, geometry.Center.Y + innerRadius);

        if (right <= left || bottom <= top)
        {
            return;
        }

        DrawText(
            canvas,
            ValueText,
            enabled ? EffectiveForeColor : Theme.DisabledForeground,
            new SKRect(left, top, right, bottom),
            ContentAlignment.MiddleCenter);
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _paint?.Dispose();
            _paint = null;
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// Strokes one arc of the band: <paramref name="sweepAngle"/> degrees from
    /// <paramref name="startAngle"/>, centred on the mid radius, with radial butt ends.
    /// </summary>
    /// <remarks>
    /// The paint is reused rather than allocated per arc, because this is the only place the control
    /// does any work and the claim is that painting allocates nothing. A full turn is drawn by
    /// <c>SKCanvas.DrawArc</c> itself: 4.154 closes the ring at exactly 360 degrees and paints the
    /// same pixels a stroked circle of that radius does, which the core suite pins.
    /// </remarks>
    private void DrawArc(
        SKCanvas canvas,
        in GaugeGeometry geometry,
        float startAngle,
        float sweepAngle,
        SKColor color)
    {
        if (MathF.Abs(sweepAngle) < 0.0001f)
        {
            return;
        }

        float midRadius = geometry.Radius - (geometry.Thickness / 2f);
        var oval = new SKRect(
            geometry.Center.X - midRadius,
            geometry.Center.Y - midRadius,
            geometry.Center.X + midRadius,
            geometry.Center.Y + midRadius);

        _paint ??= new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeCap = SKStrokeCap.Butt,
        };

        _paint.Color = color;
        _paint.StrokeWidth = geometry.Thickness;
        canvas.DrawArc(oval, startAngle, sweepAngle, false, _paint);
    }

    /// <summary>
    /// The fraction <paramref name="value"/> sits at between the two ends, clamped, with a
    /// zero-width or inverted range reading as 0.
    /// </summary>
    private float PercentOf(float value)
    {
        float range = _maximum - _minimum;
        return range <= 0f ? 0f : Math.Clamp((value - _minimum) / range, 0f, 1f);
    }

    private static SKColor Resolve(Union<SKColor, ThemeColor> color) =>
        color.Match(
            0,
            static (_, literal) => literal,
            static (_, role) => Theme.ColorOf(role));

    /// <summary>
    /// The collection as colours, with palette roles resolved as they are now.
    /// </summary>
    /// <remarks>
    /// The resolved array is cached against the palette instance, which is immutable and replaced on
    /// a swap, so a live gauge recolours on the next paint with no rebuild and painting allocates
    /// nothing in the steady state.
    /// </remarks>
    private SKColor[] ResolvedStops()
    {
        var palette = Theme.Palette;
        if (_resolvedStops is { } cached && ReferenceEquals(_resolvedPalette, palette))
        {
            return cached;
        }

        var stops = _arcColor;
        var resolved = _resolvedStops is { } existing && existing.Length == stops.Length
            ? existing
            : new SKColor[stops.Length];

        for (int index = 0; index < stops.Length; index++)
        {
            resolved[index] = Resolve(stops[index]);
        }

        _resolvedStops = resolved;
        _resolvedPalette = palette;
        return resolved;
    }
}

/// <summary>
/// Chooses the colour a <see cref="Gauge"/> fills its arc with, from the gauge and the fraction that
/// is filled.
/// </summary>
/// <param name="sender">The gauge being painted.</param>
/// <param name="percent">How far round the arc is filled, from 0 to 1.</param>
/// <returns>The colour to paint the filled part with; with several handlers installed, the last one's.</returns>
/// <remarks>
/// Two parameters rather than an event-args object: an args object built per paint is an allocation
/// sixty times a second, and a cached mutable one is a "only valid during the call" contract a
/// handler will store and get wrong. A handler that wants the ramp's colour calls
/// <see cref="Gauge.ArcColorAt"/>, which answers in the gauge's own colour space.
/// </remarks>
public delegate SKColor ArcColorCalculateHandler(object sender, float percent);

/// <summary>
/// Formats the readout of a <see cref="Gauge"/>: the text drawn in the cavity, given the gauge and the
/// value it stands for.
/// </summary>
/// <param name="sender">The gauge being painted.</param>
/// <param name="value">The gauge's current <see cref="Gauge.Value"/>, which is not the fraction filled.</param>
/// <returns>
/// The text to draw, or null for an empty readout. With several handlers installed, the last one's.
/// </returns>
/// <remarks>
/// It replaces <see cref="Gauge.ValueFormat"/> while installed, for the same reason the arc-colour
/// handler replaces the stop collection: one answer rather than two that can disagree. The value it
/// receives is the target the application assigned, so it does not change while the arc animates.
/// A null return is painted as an empty readout rather than throwing, because the text is drawn from
/// inside a frame. Two parameters rather than an event-args object, for the same allocation reason
/// <see cref="ArcColorCalculateHandler"/> gives.
/// </remarks>
public delegate string? ValueFormatCalculateHandler(object sender, float value);
