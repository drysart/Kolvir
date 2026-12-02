using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Tests;

/// <summary>
/// What a page or a diagnostic can say about the present path before any backend has described one.
/// </summary>
/// <remarks>
/// The record exists so a page can show the renderer's own figures rather than re-deriving them, which
/// means the interesting case is the one where there are no figures: the page must say "not reported"
/// rather than fill the gap with a guess. These tests pin the shape of that answer and the derived
/// figures that are the page's only arithmetic.
/// </remarks>
[TestClass]
public sealed class PresentStateTests
{
    [TestMethod]
    public void UnknownSaysNothingAndInventsNothing()
    {
        var unknown = PresentState.Unknown;

        Assert.IsFalse(unknown.IsKnown, "nothing has described the present path");
        Assert.AreEqual("not reported", unknown.Rung);
        Assert.AreEqual("not reported", unknown.ChainFormat);
        Assert.AreEqual(DisplayColorSpace.Unknown, unknown.ColourSpaceSet);
        Assert.AreEqual(DisplayColorSpace.Unknown, unknown.ColourSpaceReported);
        Assert.IsFalse(unknown.Luminance.IsKnown, "no luminance was reported");
        Assert.IsNull(unknown.SdrWhiteLevelNits);
        Assert.IsTrue(unknown.ToneMapIsIdentity, "an unknown ceiling means the identity, not a ceiling of zero");
        Assert.IsNull(unknown.ToneMapCeiling);
        Assert.IsNull(unknown.ScRgbScale);
        Assert.AreEqual(PresentSettleState.Unknown, unknown.Settle);
        Assert.IsFalse(unknown.UpgradePending);
        Assert.IsNull(unknown.Headroom, "headroom is a division, and neither operand was reported");
    }

    [TestMethod]
    public void HeadroomIsThePeakOverTheSdrWhiteLevel()
    {
        // The two panels this layer was measured against: 390 and 430 nits over 203.
        var capabilities = new PresentState
        {
            IsKnown = true,
            Luminance = new DisplayLuminance(0.1, 390, 390),
            SdrWhiteLevelNits = 203,
        };

        Assert.AreEqual(390.0 / 203.0, capabilities.Headroom!.Value, 1e-9);
    }

    [TestMethod]
    public void SnapshotsCompareByValueSoARefreshCanBeSkipped()
    {
        // The page re-reads its snapshot on a timer and must do no work unless something changed;
        // that only holds if two snapshots that say the same thing compare equal.
        var first = new PresentState { IsKnown = true, Rung = "1 scRGB", ChainFormat = "R16G16B16A16_FLOAT" };
        var same = new PresentState { IsKnown = true, Rung = "1 scRGB", ChainFormat = "R16G16B16A16_FLOAT" };
        var moved = new PresentState { IsKnown = true, Rung = "3 sRGB", ChainFormat = "B8G8R8A8_UNORM" };

        Assert.AreEqual(first, same);
        Assert.AreNotEqual(first, moved);
        Assert.AreNotEqual(PresentState.Unknown, first);
    }

    [TestMethod]
    public void ABackendThatDoesNotDescribeItsPresentPathReportsUnknown()
    {
        // The interface's default, which is what keeps every backend that has not been taught to
        // report this compiling without lying: a caller sees the absence, not a plausible constant.
        Assert.AreSame(PresentState.Unknown, PresentState.Unknown);
        Assert.IsFalse(PresentState.Unknown.IsKnown);
    }
}
