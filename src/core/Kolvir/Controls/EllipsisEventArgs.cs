using SkiaSharp;

namespace Kolvir;

/// <summary>
/// What a <see cref="Label.EllipsisHandler"/> is given to decide how its text is shortened to fit:
/// the text itself, the width it has to fit, and the tools to measure a candidate shortening
/// against that width before offering it.
/// </summary>
/// <remarks>
/// <para>
/// The handler is only invoked when the text does not fit, so a handler can assume
/// <see cref="TextWidth"/> exceeds <see cref="AvailableWidth"/> and go straight to shortening.
/// <see cref="Fits"/> measures a candidate exactly as the label would paint it, so a candidate
/// that fits here fits on screen; binary-searching the longest fitting prefix, or keeping a head
/// and a tail with an ellipsis between them, are both a few calls away.
/// </para>
/// <para>
/// The instance belongs to the label and to this one shortening: keeping it and calling
/// <see cref="MeasureWidth"/> later measures against the width and font of that earlier moment.
/// </para>
/// </remarks>
public sealed class EllipsisEventArgs
{
    private readonly Func<string?, float> _measureWidth;

    internal EllipsisEventArgs(string text, float availableWidth, SKSize contentSize, Func<string?, float> measureWidth)
    {
        Text = text;
        AvailableWidth = availableWidth;
        ContentSize = contentSize;
        _measureWidth = measureWidth;
        TextWidth = measureWidth(text);
        EllipsisWidth = measureWidth("…");
    }

    /// <summary>The label's full text: the string that did not fit.</summary>
    public string Text { get; }

    /// <summary>
    /// The width, in pixels, the shortened text has to fit: the label's arranged content width,
    /// padding already removed.
    /// </summary>
    public float AvailableWidth { get; }

    /// <summary>How wide <see cref="Text"/> measures, so how far it overshoots can be read off.</summary>
    public float TextWidth { get; }

    /// <summary>
    /// How much <see cref="Text"/> overshoots <see cref="AvailableWidth"/> by. A character-count
    /// budget is not a width budget - a page of narrow letters and a word of wide ones shorten by
    /// very different counts for the same overshoot - which is why the handler is handed pixels
    /// and a way to measure, rather than a number of characters to drop.
    /// </summary>
    public float ExcessWidth => MathF.Max(0f, TextWidth - AvailableWidth);

    /// <summary>
    /// The width of the ellipsis ("…") itself, for a handler that reserves room for it before
    /// shortening what is left.
    /// </summary>
    public float EllipsisWidth { get; }

    /// <summary>
    /// The width <paramref name="candidate"/> measures at in the label's font.
    /// </summary>
    /// <param name="candidate">The shortened text being considered; null or empty measures zero.</param>
    /// <returns>Its width in pixels.</returns>
    public float MeasureWidth(string? candidate) => _measureWidth(candidate);

    /// <summary>True when <paramref name="candidate"/> fits <see cref="AvailableWidth"/>.</summary>
    /// <param name="candidate">The shortened text being considered.</param>
    /// <returns>True when it measures no wider than the room there is.</returns>
    public bool Fits(string? candidate) => MeasureWidth(candidate) <= AvailableWidth;

    /// <summary>
    /// The content size the display text is laid out into, for a handler that also has to fit the
    /// height: wrapping and multi-line text shorten against both axes.
    /// </summary>
    internal SKSize ContentSize { get; }
}
