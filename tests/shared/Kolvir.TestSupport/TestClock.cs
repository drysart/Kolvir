namespace Kolvir.TestSupport;

/// <summary>
/// A clock that only moves when a test says so, at one tick per millisecond so an advance reads as
/// the time it is.
/// </summary>
/// <remarks>
/// <para>
/// Every time-dependent behaviour in the library reads a <see cref="TimeProvider"/>: the undo
/// journal's coalescing window, a tool tip's delay, a caret's blink, the spinner's and the marquee
/// bar's frame floors, the animation scheduler's timeline, the audio clock's position. A test
/// installs one of these where the library asks for the system clock and advances it instead of
/// waiting, so an assertion about "after five seconds" is about five seconds rather than about how
/// busy the machine was for the wall-clock equivalent.
/// </para>
/// <para>
/// This lives in a project of its own rather than once per suite because it <em>was</em> once per
/// suite: the same twenty lines in three assemblies, which made copying it the shortest route to a
/// fake clock and left the suite with no copy sleeping instead. One clock, referenced by every
/// suite, makes the deterministic choice the cheap one.
/// </para>
/// <para>
/// It is not thread-safe, and does not need to be: a test advances it from the test's own thread
/// while nothing else is running.
/// </para>
/// </remarks>
public sealed class TestClock : TimeProvider
{
    /// <summary>One tick per millisecond, so <see cref="Advance(long)"/> is readable as milliseconds.</summary>
    private long _ticks;

    /// <inheritdoc />
    public override long TimestampFrequency => 1_000;

    /// <inheritdoc />
    public override long GetTimestamp() => _ticks;

    /// <inheritdoc />
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(_ticks);

    /// <summary>Moves the clock forward by <paramref name="milliseconds"/>.</summary>
    /// <param name="milliseconds">How far to move, in whole milliseconds since 1970-01-01T00:00:00Z.</param>
    public void Advance(long milliseconds) => _ticks += milliseconds;

    /// <summary>
    /// Moves the clock forward by <paramref name="elapsed"/>, rounded to the whole millisecond one
    /// tick stands for.
    /// </summary>
    /// <param name="elapsed">How far to move.</param>
    public void Advance(TimeSpan elapsed) => _ticks += (long)Math.Round(elapsed.TotalMilliseconds);

    /// <summary>Puts the clock back to zero, which every scenario starts from.</summary>
    public void Reset() => _ticks = 0;
}
