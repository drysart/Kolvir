using SkiaSharp;

namespace Kolvir.Feature.InView;

/// <summary>
/// Rectangle arithmetic for the visibility test, in host coordinates.
/// </summary>
/// <remarks>
/// Everything here works in the host's logical pixels, because that is the one space two controls in
/// different subtrees share. Mapping a control into that space is the snapshot walk's job: it
/// threads the accumulated host transform down the tree (see InViewSnapshot), applying each
/// parent's paint transform to a child once, instead of folding the whole ancestor chain through
/// <see cref="Control.GetPositionInHost"/> and <see cref="Control.EffectiveScaleMultiplier"/> for
/// every control visited - which made one pass over a deep tree cost several times the tree's size
/// in chain walks, on every scroll tick.
/// </remarks>
internal static class InViewGeometry
{

    /// <summary>The overlap of two rectangles; empty when they do not.</summary>
    /// <param name="a">The first rectangle.</param>
    /// <param name="b">The second rectangle.</param>
    public static SKRect Intersect(SKRect a, SKRect b) => new(
        MathF.Max(a.Left, b.Left),
        MathF.Max(a.Top, b.Top),
        MathF.Min(a.Right, b.Right),
        MathF.Min(a.Bottom, b.Bottom));

    /// <summary>True when the rectangle has no area, which is the answer every failed intersection gives.</summary>
    /// <param name="rect">The rectangle to test.</param>
    /// <remarks>
    /// A non-finite rectangle counts as empty: a <c>NaN</c> edge compares false to everything, so without
    /// this check it would look like a rectangle with area and turn every control it touches into
    /// "visible".
    /// </remarks>
    public static bool IsEmpty(SKRect rect) =>
        !float.IsFinite(rect.Left) || !float.IsFinite(rect.Top) ||
        !float.IsFinite(rect.Right) || !float.IsFinite(rect.Bottom) ||
        rect.Right <= rect.Left || rect.Bottom <= rect.Top;

    /// <summary>
    /// Appends <paramref name="source"/> minus <paramref name="cut"/> to <paramref name="pieces"/>:
    /// nothing when the cut covers it, the source itself when they do not overlap, and up to four
    /// bands otherwise.
    /// </summary>
    /// <param name="source">The area being reduced.</param>
    /// <param name="cut">The area to remove.</param>
    /// <param name="pieces">Where the surviving rectangles are added.</param>
    public static void Subtract(SKRect source, SKRect cut, List<SKRect> pieces)
    {
        var overlap = Intersect(source, cut);

        if (IsEmpty(overlap))
        {
            pieces.Add(source);
            return;
        }

        if (overlap.Top > source.Top)
        {
            pieces.Add(new SKRect(source.Left, source.Top, source.Right, overlap.Top));
        }

        if (overlap.Bottom < source.Bottom)
        {
            pieces.Add(new SKRect(source.Left, overlap.Bottom, source.Right, source.Bottom));
        }

        if (overlap.Left > source.Left)
        {
            pieces.Add(new SKRect(source.Left, overlap.Top, overlap.Left, overlap.Bottom));
        }

        if (overlap.Right < source.Right)
        {
            pieces.Add(new SKRect(overlap.Right, overlap.Top, source.Right, overlap.Bottom));
        }
    }
}
