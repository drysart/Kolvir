namespace Kolvir;

/// <summary>
/// A scroll a container has decided to make, handed to the handler registered through
/// <see cref="IScrollHost.AddScrollRequestedHandler(Func{ScrollRequest, bool})"/> before the content
/// moves.
/// </summary>
/// <remarks>
/// <para>
/// The pair it carries is the target the container has already clamped into its scrollable range and
/// already assigned, in the content space the container's own <c>ScrollTo</c> and offset properties
/// use. A handler that returns <c>true</c> has taken the displayed position over, and the content
/// stays where it is until <see cref="IScrollHost.SetDisplayOffset"/> moves it or
/// <see cref="IScrollHost.ReleaseDisplay"/> gives it back.
/// </para>
/// <para>
/// It is a value type so the common case - no handler subscribed - allocates nothing at all: the
/// container tests one field for null before it builds a request.
/// </para>
/// </remarks>
public readonly struct ScrollRequest
{
    /// <summary>Creates a request for an already-clamped target.</summary>
    /// <param name="cause">What prompted the scroll.</param>
    /// <param name="horizontalOffset">The assigned horizontal target, in content space.</param>
    /// <param name="verticalOffset">The assigned vertical target, in content space.</param>
    public ScrollRequest(ScrollCause cause, float horizontalOffset, float verticalOffset)
    {
        Cause = cause;
        HorizontalOffset = horizontalOffset;
        VerticalOffset = verticalOffset;
    }

    /// <summary>What prompted the scroll.</summary>
    public ScrollCause Cause { get; }

    /// <summary>The assigned horizontal target, in content space.</summary>
    public float HorizontalOffset { get; }

    /// <summary>The assigned vertical target, in content space.</summary>
    public float VerticalOffset { get; }
}
