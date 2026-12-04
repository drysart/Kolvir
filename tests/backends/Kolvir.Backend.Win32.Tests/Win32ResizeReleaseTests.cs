using System.Reflection;
using Kolvir.Backend.Win32;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// The resize release the GL and Vulkan tiers owe when they replace the Skia objects they hold for one
/// window size.
/// </summary>
/// <remarks>
/// <para>
/// <b>These are wiring guards, and they cannot prove the cache stays small.</b> The objects in
/// question - the retained surface and the render target Skia was handed - are only visible through
/// the driver's and Skia's own accounting, which a test on a machine with no GPU cannot see. What is
/// pinned here is the invariant that prevents the accumulation: one set of per-size objects is
/// outstanding, a replacement is only released by the purge that frees it, and both tiers hold the
/// release their rebuild calls. The memory claim itself rests on the probe run on the hardware that
/// reported the growth; until that runs the fix is proposed, not measured.
/// </para>
/// <para>
/// The second test is what stops the first from passing for the wrong reason: a counter that always
/// answered one would satisfy it in any state, including the unfixed one.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Platform.Win32")]
public sealed class Win32ResizeReleaseTests
{
    [TestMethod]
    public void SixtyResizesEndWithNoMoreThanOneRetainedBufferOutstanding()
    {
        int purges = 0;
        var release = new Win32ResizeRelease(() => purges++);
        int worst = release.Outstanding;

        // A drag: a size message roughly every ten milliseconds for a second, each replacing the set
        // of Skia objects the tier holds for one size, which is what CreateTarget and CreateRetained
        // do at the point the old ones stop being needed.
        for (int index = 0; index < 60; index++)
        {
            release.Replaced();
            worst = Math.Max(worst, release.Outstanding);
            release.Trim();
        }

        Assert.AreEqual(
            1,
            release.Outstanding,
            "sixty resizes leave exactly one set of per-size GPU objects outstanding, however many sizes the drag passed through");
        Assert.AreEqual(
            60,
            purges,
            "every rebuild purges once, at the point the old objects stop being needed");
        Assert.IsTrue(
            worst <= 2,
            $"at most two sets were ever outstanding - the one being given back and the one being built - but the worst was {worst}");
    }

    [TestMethod]
    public void AReleaseWithNothingToPurgeCountsEveryReplacementAsOutstanding()
    {
        // The shape both tiers had before this fix, and the shape a lost context leaves: the surface
        // is disposed and nothing purges, so every size the drag passed through is still the
        // context's. This is the state the first test would report if the purge were removed.
        var release = new Win32ResizeRelease(purge: null);

        for (int index = 0; index < 60; index++)
        {
            release.Replaced();
            release.Trim();
        }

        Assert.AreEqual(
            61,
            release.Outstanding,
            "sixty replacements and no purge are sixty-one sets outstanding: the one in use and the sixty waiting");
        Assert.AreEqual(0, release.LastTrimMilliseconds, "no purge ran, so there is no trim time to report");
    }

    [TestMethod]
    public void BothGpuTiersHoldTheReleaseTheirRebuildCalls()
    {
        // Holds the release, not "calls it": a tier that stops calling Trim is a one-line change a
        // reviewer sees in the diff, while a tier that loses the field entirely - the shape of
        // deleting the wiring rather than forgetting one statement - is invisible.
        foreach (var tier in new[] { typeof(Win32GlSurface), typeof(Win32VulkanSurface) })
        {
            var field = tier.GetField("_release", BindingFlags.Instance | BindingFlags.NonPublic);

            Assert.IsNotNull(field, $"{tier.Name} must hold the release its rebuild calls");
            Assert.AreEqual(
                typeof(Win32ResizeRelease),
                field.FieldType,
                $"{tier.Name}'s _release is the shared release, so the tiers cannot disagree about what a rebuild owes");
        }
    }
}
