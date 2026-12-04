using Kolvir.Backend.Win32.HdrDiagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// What the demo's on-demand Skia cache purge says it did.
/// </summary>
/// <remarks>
/// The numbers themselves come from Skia and from the process, so a test on a machine with no GPU
/// cannot produce them - which is why the purge is measured on hardware and this only pins the report.
/// The report is what the reader acts on: a cache figure with no process figure either side of it
/// cannot separate a cache refilling toward its budget from memory the purge never reached, and a
/// refusal that reads like a success would send someone measuring nothing.
/// </remarks>
[TestClass]
[TestCategory("Platform.Win32")]
public sealed class Win32SkiaCachePurgeTests
{
    [TestMethod]
    public void APurgeReportsTheCacheAgainstItsBudgetAndTheProcessEitherSide()
    {
        var result = Win32SkiaCachePurgeResult.FromPurge(
            "d3d12",
            cacheBefore: 214L * 1024 * 1024,
            cacheAfter: 1L * 1024 * 1024,
            limit: 256L * 1024 * 1024,
            processBefore: 569_200_000,
            processAfter: 571_000_000);

        Assert.AreEqual(
            "Purged - skia cache 214 MiB of 256 MiB -> 1 MiB, process private bytes 569.2 MB -> 571.0 MB",
            result.Describe());
    }

    [TestMethod]
    public void AWindowWithNoContextSaysSoRatherThanReportingAPurge()
    {
        var result = Win32SkiaCachePurge.Purge(window: null);

        Assert.IsFalse(result.Purged);
        Assert.AreEqual("Not purged - the sample is not in a window, so there is no surface to purge.", result.Describe());
    }
}
