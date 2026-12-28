namespace Kolvir.Backend.Win32;

/// <summary>
/// Decides when a window with a pending frame has to be painted without waiting for the message
/// loop to hand back <c>WM_PAINT</c>.
/// </summary>
/// <remarks>
/// <para>
/// Windows only returns <c>WM_PAINT</c> from <c>GetMessage</c> when the thread's queue holds nothing
/// else. A stream of pointer messages - a fast scrollbar drag or image pan produces hundreds a
/// second while the button is held - therefore keeps the queue non-empty and the frame never
/// arrives: the content freezes until the pointer pauses, even though every move has already
/// invalidated the window.
/// </para>
/// <para>
/// Pacing is the fix and a measure of the window's own display: a pending frame is painted
/// synchronously once the refresh interval has passed since the last one. The interval comes from
/// the display's reported rate and falls back to 60 Hz when Windows reports none. It is clamped so a
/// driver claiming an implausible rate cannot make the loop paint in a tight spin.
/// </para>
/// </remarks>
internal sealed class Win32PaintPacing
{
    /// <summary>The rate assumed when the display reports none or an unusable value.</summary>
    internal const float DefaultRefreshRate = 60f;

    /// <summary>The shortest interval the pacer will use, for a display claiming an absurd rate.</summary>
    private const double MinimumIntervalMilliseconds = 1.0;

    /// <summary>The longest interval the pacer will use, so a stalled report still paints periodically.</summary>
    private const double MaximumIntervalMilliseconds = 100.0;

    private long _intervalTicks;
    private long _lastPaintTimestamp;

    /// <summary>Creates a pacer running at <see cref="DefaultRefreshRate"/> from <paramref name="now"/>.</summary>
    /// <param name="now">The current timestamp, in <see cref="System.Diagnostics.Stopwatch"/> ticks.</param>
    /// <param name="frequency">The timestamp frequency, in ticks per second.</param>
    internal Win32PaintPacing(long now, long frequency)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frequency);

        SetRefreshRate(null, now, frequency);
    }

    /// <summary>How many ticks the current frame interval is.</summary>
    internal long IntervalTicks => _intervalTicks;

    /// <summary>
    /// Adopts a display refresh rate, measuring the next frame from <paramref name="now"/>.
    /// </summary>
    /// <param name="rate">The reported refresh rate in Hz, or null when the display reports none.</param>
    /// <param name="now">The current timestamp, in ticks.</param>
    /// <param name="frequency">The timestamp frequency, in ticks per second.</param>
    /// <remarks>
    /// Re-measuring from now is deliberate: a window that crosses to another display must not be
    /// painted immediately just because the new display's interval is shorter than the old one.
    /// </remarks>
    internal void SetRefreshRate(float? rate, long now, long frequency)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frequency);

        // A driver whose display runs at its hardware default reports 0 or 1 rather than a real
        // rate, which is why the backend's own reader filters those values out too.
        float hz = rate is > 1f ? rate.Value : DefaultRefreshRate;
        double milliseconds = Math.Clamp(1000.0 / hz, MinimumIntervalMilliseconds, MaximumIntervalMilliseconds);

        _intervalTicks = Math.Max(1, (long)Math.Round(milliseconds * frequency / 1000.0));
        _lastPaintTimestamp = now;
    }

    /// <summary>Records that a frame was just painted, starting the next interval.</summary>
    /// <param name="now">The current timestamp, in ticks.</param>
    internal void MarkPainted(long now) => _lastPaintTimestamp = now;

    /// <summary>True when a pending frame is due to be painted at <paramref name="now"/>.</summary>
    /// <param name="now">The current timestamp, in ticks.</param>
    internal bool IsDue(long now) => now - _lastPaintTimestamp >= _intervalTicks;
}
