using SkiaSharp;

namespace Kolvir;

/// <summary>A Gaussian blur of what is behind the control.</summary>
/// <remarks>
/// <para>
/// The cost does not depend on the radius: a large, soft blur costs about what a tight one costs over
/// the same area, because the blur is a box approximation, so choose the radius for the look.
/// </para>
/// <para>
/// How far the blur samples past the control's edge grows with the radius as <c>ceil(3 sigma)</c>,
/// and so does the distance at which damage outside the control repaints it whole. See
/// <see cref="Control.BackdropFilter"/> for the rest of the cost guidance.
/// </para>
/// </remarks>
public sealed class BackdropBlur : BackdropFilter
{
    private readonly float _sigma;

    /// <summary>Creates a blur with the given radius.</summary>
    /// <param name="sigma">
    /// The standard deviation of the blur, in logical pixels. Zero disables the effect rather than
    /// drawing an unfiltered layer.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="sigma"/> is negative or not a number.
    /// </exception>
    public BackdropBlur(float sigma)
    {
        if (float.IsNaN(sigma) || sigma < 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(sigma), sigma, "A blur sigma cannot be negative.");
        }

        _sigma = sigma;
    }

    /// <summary>
    /// The standard deviation of the blur, in logical pixels. Zero means the filter draws nothing.
    /// </summary>
    public float Sigma => _sigma;

    /// <summary>
    /// A blur of nothing realizes nothing at all: no layer, no reach, and the control repaints
    /// exactly as it would without a filter.
    /// </summary>
    internal override BackdropFilterRealization Realize()
    {
        if (_sigma <= 0f)
        {
            return BackdropFilterRealization.None;
        }

        var filter = SKImageFilter.CreateBlur(_sigma, _sigma);

        // Skia answers null for a filter it cannot build, which is a no-op rather than a layer that
        // would blur by nothing.
        return filter is null
            ? BackdropFilterRealization.None
            : new RealizedBlur(filter, MathF.Ceiling(3f * _sigma));
    }

    /// <inheritdoc />
    public override bool Equals(BackdropFilter? other) =>
        other is not null && other.GetType() == GetType() && ((BackdropBlur)other)._sigma == _sigma;

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(GetType(), _sigma);

    /// <summary>
    /// The Skia side of one control's blur: the filter itself and the reach that goes with it. It
    /// owns the filter and is the only thing that frees it.
    /// </summary>
    private sealed class RealizedBlur : BackdropFilterRealization
    {
        public RealizedBlur(SKImageFilter imageFilter, float reach)
        {
            ImageFilter = imageFilter;
            Reach = reach;
        }

        public override void Dispose()
        {
            // Cleared rather than only disposed, so this class - not SkiaSharp - is what makes the
            // second call do nothing. The reach stays: it is what the control painted with.
            var filter = ImageFilter;
            ImageFilter = null;
            filter?.Dispose();
        }
    }
}
