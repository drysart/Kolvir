using System.Diagnostics;
using System.Globalization;
using Kolvir;

namespace Kolvir.Backend.Win32.HdrDiagnostics;

/// <summary>
/// The demo's on-demand Skia cache purge: it empties the window's GPU resource cache where the tier
/// already empties it on a resize, and reports what that did to the cache and to the process.
/// </summary>
/// <remarks>
/// <para>
/// <b>Two numbers, because one cannot answer the question.</b> A drag-resize that settles above its
/// baseline is either the cache refilling toward its budget or memory the purge cannot reach, and the
/// cache figure alone cannot tell those apart - both look like "the cache has something in it". Pairing
/// it with process private bytes either side of the purge does: a cache emptied to near zero that
/// leaves the process where it was says the retention is not the cache.
/// </para>
/// <para>
/// <b>It goes through the tier.</b> The purge is the backend's, not a <c>PurgeResources</c> call from
/// here, because the GL tier has to make its context current on the painting thread first and the
/// Direct3D tier has to drain its queue. This type only formats what the backend measured.
/// </para>
/// </remarks>
public static class Win32SkiaCachePurge
{
    /// <summary>
    /// Purges <paramref name="window"/>'s active tier and reports the cache and the process on either
    /// side of it.
    /// </summary>
    /// <param name="window">The window the sample is shown in, or null when it is not in one.</param>
    /// <remarks>
    /// Null is a real state rather than a mistake: a headless render builds the same control tree with
    /// no window at all, and a press there has to say so instead of failing.
    /// </remarks>
    public static Win32SkiaCachePurgeResult Purge(Window? window)
    {
        if (window is null)
        {
            return Win32SkiaCachePurgeResult.NotPurged("the sample is not in a window, so there is no surface to purge.");
        }

        if (window.Backend is not Win32WindowBackend backend)
        {
            return Win32SkiaCachePurgeResult.NotPurged("this window is not drawn by the Win32 backend.");
        }

        long processBefore = PrivateBytes();

        Win32SkiaCacheRefusal refusal = backend.TryPurgeSkiaCache(out string tier, out long cacheBefore, out long cacheAfter, out long limit);

        if (refusal != Win32SkiaCacheRefusal.None)
        {
            return Win32SkiaCachePurgeResult.NotPurged(
                refusal == Win32SkiaCacheRefusal.CpuPath
                    ? "this window has no Skia GPU context to purge - it is drawing on the CPU path."
                    : $"the window's Skia GPU cache could not be purged ({Describe(refusal)}).");
        }

        return Win32SkiaCachePurgeResult.FromPurge(
            tier,
            cacheBefore,
            cacheAfter,
            limit,
            processBefore,
            PrivateBytes());
    }

    /// <summary>A refusal as one clause, for the middle of a sentence.</summary>
    private static string Describe(Win32SkiaCacheRefusal refusal) => refusal switch
    {
        Win32SkiaCacheRefusal.Painting => "a frame was being painted",
        Win32SkiaCacheRefusal.WrongThread => "the call did not own the window's thread",
        _ => "its context is gone",
    };

    /// <summary>
    /// The process's private bytes, which is the conventional figure for what this process is holding.
    /// </summary>
    /// <remarks>
    /// Deliberately not the working set: that counts pages shared with every other process on the
    /// machine, so a figure taken either side of a purge would move for reasons the purge had no part
    /// in. Private bytes is the number the resize measurement was taken with.
    /// </remarks>
    private static long PrivateBytes()
    {
        using var process = Process.GetCurrentProcess();
        return process.PrivateMemorySize64;
    }
}

/// <summary>
/// What one on-demand purge did: the cache on either side of it with its budget, and the process on
/// either side, or the reason there was nothing to purge.
/// </summary>
public readonly struct Win32SkiaCachePurgeResult
{
    private const long Mebibyte = 1024 * 1024;
    private const double Megabyte = 1_000_000;

    private Win32SkiaCachePurgeResult(
        bool purged,
        string tier,
        string? reason,
        long cacheBefore,
        long cacheAfter,
        long limit,
        long processBefore,
        long processAfter)
    {
        Purged = purged;
        Tier = tier;
        Reason = reason;
        CacheBytesBefore = cacheBefore;
        CacheBytesAfter = cacheAfter;
        CacheLimitBytes = limit;
        ProcessBytesBefore = processBefore;
        ProcessBytesAfter = processAfter;
    }

    /// <summary>Whether a tier was purged at all.</summary>
    public bool Purged { get; }

    /// <summary>The tier that was purged, or empty when none was.</summary>
    public string Tier { get; }

    /// <summary>Why nothing was purged, or null when something was.</summary>
    public string? Reason { get; }

    /// <summary>What Skia's GPU resource cache held before the purge, in bytes.</summary>
    public long CacheBytesBefore { get; }

    /// <summary>What it held after the purge, in bytes.</summary>
    public long CacheBytesAfter { get; }

    /// <summary>The most the cache was allowed to hold, in bytes.</summary>
    public long CacheLimitBytes { get; }

    /// <summary>The process's private bytes before the purge.</summary>
    public long ProcessBytesBefore { get; }

    /// <summary>The process's private bytes after the purge.</summary>
    public long ProcessBytesAfter { get; }

    /// <summary>A purge that could not run.</summary>
    /// <param name="reason">One clause saying why, fit to follow a dash.</param>
    internal static Win32SkiaCachePurgeResult NotPurged(string reason) =>
        new(false, string.Empty, reason, 0, 0, 0, 0, 0);

    /// <summary>A purge that ran.</summary>
    /// <param name="tier">The tier it ran on.</param>
    /// <param name="cacheBefore">What the cache held before, in bytes.</param>
    /// <param name="cacheAfter">What it held after, in bytes.</param>
    /// <param name="limit">The cache's budget, in bytes.</param>
    /// <param name="processBefore">Private bytes before, in bytes.</param>
    /// <param name="processAfter">Private bytes after, in bytes.</param>
    internal static Win32SkiaCachePurgeResult FromPurge(
        string tier,
        long cacheBefore,
        long cacheAfter,
        long limit,
        long processBefore,
        long processAfter) =>
        new(true, tier, null, cacheBefore, cacheAfter, limit, processBefore, processAfter);

    /// <summary>The one line the demo's status bar shows for this result.</summary>
    /// <remarks>
    /// The cache is in MiB against its budget, because the budget is what says whether what is held is
    /// by design; the process is in decimal MB with its label, because a figure that is not named is
    /// read as the wrong one.
    /// </remarks>
    public string Describe() => Purged
        ? string.Create(
            CultureInfo.InvariantCulture,
            $"Purged - skia cache {CacheBytesBefore / Mebibyte} MiB of {CacheLimitBytes / Mebibyte} MiB -> {CacheBytesAfter / Mebibyte} MiB, process private bytes {ProcessBytesBefore / Megabyte:N1} MB -> {ProcessBytesAfter / Megabyte:N1} MB")
        : $"Not purged - {Reason}";
}
