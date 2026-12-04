namespace Kolvir.Backend.Win32;

/// <summary>
/// The release a GPU tier owes when it replaces the Skia objects it holds for one window size.
/// </summary>
/// <remarks>
/// <para>
/// Disposing an <c>SKSurface</c> does not give its memory back. Skia moves the texture into its
/// context's resource cache, where it waits for a purge; the cache is 256 MiB by default and a
/// drag-resize builds a new full-size surface dozens of times a second, so a tier that only disposes
/// ends the drag holding one surface per intermediate size it passed through and settles above where
/// it started, even though the window is back at the size it began at.
/// </para>
/// <para>
/// The count and the release live in one place, so the tiers that need it cannot disagree about
/// either. <see cref="Outstanding"/> is what a diagnostic reports and what the test asserts: one set
/// of per-size objects is in use, and a replacement is not released until the purge that frees it has
/// run. The purge is a delegate because the objects themselves are only visible through the driver's
/// own accounting - so what is pinned is the invariant that prevents the accumulation, on a machine
/// with no GPU, rather than a driver figure.
/// </para>
/// </remarks>
internal sealed class Win32ResizeRelease
{
    private readonly Action? _purge;
    private int _outstanding = 1;

    /// <summary>Creates the release.</summary>
    /// <param name="purge">
    /// Skia's flush and purge on this tier's context, or null for a tier with no context to purge,
    /// which is a stack that was abandoned and is also what the tests use.
    /// </param>
    internal Win32ResizeRelease(Action? purge) => _purge = purge;

    /// <summary>How many per-size sets of GPU objects are still waiting for a purge.</summary>
    internal int Outstanding => Volatile.Read(ref _outstanding);

    /// <summary>
    /// How long the last purge took, in milliseconds.
    /// </summary>
    /// <remarks>
    /// A diagnostic figure, never a decision: a drag sends a size message dozens of times a second, so
    /// what a purge costs is part of whether doing it on every one is acceptable, and the tier prints
    /// this beside the cache it emptied. It is measured rather than argued about because the answer
    /// depends on how much Skia is holding, which is the thing the purge just changed.
    /// </remarks>
    internal double LastTrimMilliseconds { get; private set; }

    /// <summary>
    /// Records that the tier has just dropped the objects it held for the old size, before it builds
    /// the new ones. They are the context's now rather than the tier's, so they stay outstanding
    /// until <see cref="Trim"/> has purged.
    /// </summary>
    internal void Replaced() => Interlocked.Increment(ref _outstanding);

    /// <summary>
    /// Gives the replaced sets back, at the point the old objects stop being needed. One purge
    /// releases everything the cache holds unused, so the count returns to the one set in use - and
    /// with no purge to run there is nothing that could have released them, so the count stands.
    /// </summary>
    internal void Trim()
    {
        if (_purge is null)
        {
            return;
        }

        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        _purge();
        LastTrimMilliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        Interlocked.Exchange(ref _outstanding, 1);
    }
}
