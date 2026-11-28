using SkiaSharp;

namespace Kolvir;

/// <summary>Describes the filter that blurs what is behind a control.</summary>
/// <remarks>
/// <para>
/// A description, not a rendering object: it is immutable, cheap to construct and compares by value,
/// so a render pass can build a fresh instance every time and assign it - <see
/// cref="Control.BackdropFilter"/> ignores an assignment that equals the current one. The filter Skia
/// draws with is created per control that uses the description and is owned by that control, so one
/// instance may be shared by any number of controls and is never disposed by them.
/// </para>
/// <para>
/// This type can only be extended inside the library, so the set of backdrop filters available is
/// Kolvir's. See <see cref="Control.BackdropFilter"/> for the cost guidance that applies to all of
/// them.
/// </para>
/// </remarks>
public abstract class BackdropFilter : IEquatable<BackdropFilter>
{
    /// <summary>
    /// The constructor an assembly outside this one cannot chain to, which is what keeps the set of
    /// backdrop filters to the library's own subclasses.
    /// </summary>
    internal BackdropFilter()
    {
    }

    /// <summary>
    /// Creates this description's own realization, for one control to own and dispose. It is called
    /// once per assignment, never per frame, and it never touches this instance.
    /// </summary>
    internal abstract BackdropFilterRealization Realize();

    /// <summary>Answers whether another filter describes exactly the same effect.</summary>
    /// <param name="other">The filter to compare with.</param>
    /// <returns>
    /// True when both are the same concrete kind and agree on everything they describe. Two different
    /// kinds are never equal, even when their numbers match.
    /// </returns>
    /// <remarks>
    /// <see cref="Control.BackdropFilter"/> compares an assignment with this to decide that a render
    /// pass said nothing new, so a difference this missed would be a difference the control dropped.
    /// </remarks>
    public abstract bool Equals(BackdropFilter? other);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as BackdropFilter);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(GetType());

    /// <summary>Answers whether two filters describe the same effect.</summary>
    /// <param name="left">The first.</param>
    /// <param name="right">The second.</param>
    /// <returns>True when they are equal, or both are null.</returns>
    public static bool operator ==(BackdropFilter? left, BackdropFilter? right) =>
        left is null ? right is null : left.Equals(right);

    /// <summary>Answers whether two filters describe different effects.</summary>
    /// <param name="left">The first.</param>
    /// <param name="right">The second.</param>
    /// <returns>True when they are not equal.</returns>
    public static bool operator !=(BackdropFilter? left, BackdropFilter? right) => !(left == right);
}

/// <summary>
/// One control's own copy of what a <see cref="BackdropFilter"/> describes: the Skia object the
/// layer is drawn with, and what the invalidation rules need to know about it.
/// </summary>
/// <remarks>
/// <para>
/// A <see cref="BackdropFilter"/> is immutable and may be shared by any number of controls, so it
/// cannot hand out anything the controls have to free. It hands out this instead - one per
/// assignment, created by <see cref="BackdropFilter.Realize"/> and owned by the control that asked
/// for it. A control disposes its realization when it replaces the filter, when it clears it and
/// when it is disposed; it never disposes the description.
/// </para>
/// <para>
/// The vocabulary follows <see cref="FontManager.Realize"/>, which turns a shared
/// <see cref="Font"/> into a <see cref="RealizedFont"/> the same way and for the same reason.
/// </para>
/// </remarks>
internal abstract class BackdropFilterRealization : IDisposable
{
    /// <summary>
    /// The filter to hand to the layer's backdrop, or null when this is a no-op. Disposing the
    /// realization clears it, which is what makes a second dispose a no-op.
    /// </summary>
    public SKImageFilter? ImageFilter { get; protected set; }

    /// <summary>
    /// How far inside its own bounds this control's pixels depend on the surface behind it, in
    /// logical pixels: the distance damage outside the control can be felt from.
    /// </summary>
    /// <remarks>
    /// It is the inward sampling reach, which is why it is not called a margin: a
    /// <see cref="ControlFilter"/>'s margin points the other way, at how far its output reaches past
    /// its input. A realization that reads nothing from the surface reports zero, which is what
    /// keeps an effect like a tint on the ordinary small-repaint path.
    /// </remarks>
    public float Reach { get; protected init; }

    /// <summary>
    /// The realization of a filter that draws nothing, shared by every control that assigns one. It
    /// owns no state, so sharing it breaks no ownership rule, and its <see cref="Dispose"/> does
    /// nothing.
    /// </summary>
    internal static BackdropFilterRealization None { get; } = new NoneRealization();

    /// <summary>
    /// Releases the Skia object this realization owns and clears <see cref="ImageFilter"/>, so a
    /// second call is a no-op by this class's own act rather than by SkiaSharp's disposal
    /// idempotence. <see cref="Reach"/> is left alone: it still describes what the control painted.
    /// </summary>
    public abstract void Dispose();

    /// <summary>The one realization that owns nothing.</summary>
    private sealed class NoneRealization : BackdropFilterRealization
    {
        public override void Dispose()
        {
        }
    }
}
