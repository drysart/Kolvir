namespace Kolvir;

/// <summary>
/// The font metric a <see cref="VerticalShift"/> is measured in.
/// </summary>
/// <remarks>
/// The three font-relative units all resolve against the <em>run's own</em> font, after every weight,
/// slant, size and family override has been applied to it, so a superscript on a run with its own
/// <see cref="TextSpan.FontSize"/> is placed by that size and not by the label's.
/// </remarks>
public enum VerticalShiftUnit
{
    /// <summary>Logical pixels, independent of the font.</summary>
    Pixels = 0,

    /// <summary>The run's em size: <c>1em</c> is the font size the run is painted at.</summary>
    Em = 1,

    /// <summary>
    /// The run's x-height: where its lowercase letters without ascenders reach above the baseline.
    /// This is the unit CSS calls <c>ex</c>.
    /// </summary>
    Ex = 2,

    /// <summary>The run's cap height: where its capital letters reach above the baseline.</summary>
    CapHeight = 3,
}

/// <summary>
/// How far a <see cref="TextSpan"/> is moved from its line's baseline, and the unit that distance is
/// measured in.
/// </summary>
/// <remarks>
/// <para>
/// <b>Positive moves the run up</b>, away from the baseline and toward the top of the line; negative
/// moves it down. A superscript is therefore a positive shift and a subscript a negative one. This is
/// the same sign convention SVG's <c>baseline-shift</c> uses, and it is what makes
/// <see cref="TextSpan.VerticalShift"/> read as a rise when it is positive.
/// </para>
/// <para>
/// The value pairs a magnitude with a unit rather than being a bare number, so a caller cannot
/// accidentally pass pixels where a font metric was meant. It is immutable and equality is by value;
/// build one with the static factories (<see cref="Ex"/>, <see cref="CapHeight"/>, <see cref="Em"/>,
/// <see cref="Pixels"/>) and assign it to <see cref="TextSpan.VerticalShift"/>.
/// </para>
/// <para>
/// A shift changes position only. It does not shrink the font, so a conventional superscript is a
/// shift and a smaller <see cref="TextSpan.FontSize"/> written together.
/// </para>
/// <para>
/// A span that carries an inline <see cref="TextSpan.Control"/> ignores this; use
/// <see cref="TextSpan.InlineAlignment"/> to place a control.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var label = new RichLabel();
/// label.AddText("E = mc");
/// label.AddSpan(new TextSpan("2") { FontSize = 8f, VerticalShift = VerticalShift.Ex(0.6f) });
/// </code>
/// </example>
public readonly record struct VerticalShift
{
    private VerticalShift(float magnitude, VerticalShiftUnit unit)
    {
        Magnitude = magnitude;
        Unit = unit;
    }

    /// <summary>How far the run moves, in <see cref="Unit"/>s. Positive raises the run.</summary>
    public float Magnitude { get; }

    /// <summary>The unit <see cref="Magnitude"/> is measured in.</summary>
    public VerticalShiftUnit Unit { get; }

    /// <summary>True when the shift moves nothing, whatever unit it is expressed in.</summary>
    public bool IsZero => Magnitude == 0f;

    /// <summary>A shift of <paramref name="magnitude"/> logical pixels; positive is up.</summary>
    /// <param name="magnitude">The distance, in logical pixels.</param>
    /// <returns>The shift.</returns>
    public static VerticalShift Pixels(float magnitude) => new(magnitude, VerticalShiftUnit.Pixels);

    /// <summary>A shift of <paramref name="magnitude"/> ems, resolved against the run's font size.</summary>
    /// <param name="magnitude">The distance, in multiples of the run's em size.</param>
    /// <returns>The shift.</returns>
    public static VerticalShift Em(float magnitude) => new(magnitude, VerticalShiftUnit.Em);

    /// <summary>A shift of <paramref name="magnitude"/> ex, resolved against the run's x-height.</summary>
    /// <param name="magnitude">The distance, in multiples of the run's x-height.</param>
    /// <returns>The shift.</returns>
    public static VerticalShift Ex(float magnitude) => new(magnitude, VerticalShiftUnit.Ex);

    /// <summary>
    /// A shift of <paramref name="magnitude"/> cap heights, resolved against the run's cap height.
    /// </summary>
    /// <param name="magnitude">The distance, in multiples of the run's cap height.</param>
    /// <returns>The shift.</returns>
    public static VerticalShift CapHeight(float magnitude) => new(magnitude, VerticalShiftUnit.CapHeight);

    /// <summary>
    /// The distance the shift means in logical pixels for <paramref name="font"/>, positive up.
    /// </summary>
    /// <param name="font">The <em>run's</em> realized font, whose metrics the units resolve against.</param>
    /// <returns>The distance, in logical pixels. Zero for a zero magnitude, whatever the unit.</returns>
    /// <remarks>
    /// The x-height and cap height come from the realization rather than from
    /// <c>SKFontMetrics</c> directly, so a face that reports neither falls back to the same
    /// proportions the renderer already uses for its decorations.
    /// </remarks>
    internal float Resolve(RealizedFont font) => Unit switch
    {
        VerticalShiftUnit.Em => Magnitude * font.Size,
        VerticalShiftUnit.Ex => Magnitude * font.XHeight,
        VerticalShiftUnit.CapHeight => Magnitude * font.CapHeight,
        _ => Magnitude,
    };
}
