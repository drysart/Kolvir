using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Demo.Tests;

/// <summary>
/// What the HDR page says for every combination of preference and present state, asserted without a
/// window, a display or a driver.
/// </summary>
/// <remarks>
/// This is the only way the page can be checked on a machine that cannot present HDR: the states the
/// reader's hardware produces are constructed here and the words the page would show are read back. The
/// defect it exists for is the one that reached the reader's screen - a preference the window knew being
/// shown as "not reported", and an automatic preference shown beside the SDR rung as though neither knew
/// about the other.
/// </remarks>
[TestClass]
[TestCategory("Demo")]
public sealed class HdrPresentLabelTests
{
    [TestMethod]
    public void ThePreferenceIsShownWhateverTheBackendReports()
    {
        // The CPU tier describes no present path at all, and the preference is still answerable: it is
        // application intent, not an observation.
        string row = HdrPresentLabels.Describe(HdrPreference.Auto, PresentState.Unknown, 0);

        Assert.AreEqual(
            "automatic - the best rung the display allows",
            row,
            "a tier that reports nothing must not make the page pretend the preference is unknown");
    }

    [TestMethod]
    public void ARowTheBackendCannotAnswerSaysWhy()
    {
        string row = HdrPresentLabels.Describe(HdrPreference.Auto, PresentState.Unknown, 2);

        StringAssert.Contains(row, "does not describe a present path", "an empty row names the reason rather than the value");
    }

    [TestMethod]
    public void TheRungRowSaysWhetherItWasAskedFor()
    {
        PresentState asked = Snapshot(HdrPreference.Auto, "1 scRGB", fallback: false);
        PresentState dropped = Snapshot(HdrPreference.Auto, "3 sRGB", fallback: true);

        StringAssert.Contains(HdrPresentLabels.Describe(HdrPreference.Auto, asked, 2), "(as asked)");
        StringAssert.Contains(HdrPresentLabels.Describe(HdrPreference.Auto, dropped, 2), "fallback");
    }

    [TestMethod]
    public void TheCaptionFollowsThePreferenceRatherThanTheClick()
    {
        Assert.AreEqual("Present path: SDR only - click for automatic", HdrPresentLabels.Caption(HdrPreference.SdrOnly));
        Assert.AreEqual("Present path: automatic - click for SDR only", HdrPresentLabels.Caption(HdrPreference.Auto));
    }

    [TestMethod]
    public void TheThreeStatesTheReaderSawAreDescribedDistinctly()
    {
        // Automatic presenting scRGB, automatic that had to fall back, and SDR by request. Three
        // different pictures, three different sentences - the page is the instrument, so it must not
        // show two of them the same way.
        PresentState scRgb = Snapshot(HdrPreference.Auto, "1 scRGB", fallback: false);
        PresentState sdrFallback = Snapshot(HdrPreference.Auto, "3 sRGB", fallback: true);

        string automatic = HdrPresentLabels.Describe(HdrPreference.Auto, scRgb, 0) + HdrPresentLabels.Describe(HdrPreference.Auto, scRgb, 2);
        string fallen = HdrPresentLabels.Describe(HdrPreference.Auto, sdrFallback, 0) + HdrPresentLabels.Describe(HdrPreference.Auto, sdrFallback, 2);
        string sdr = HdrPresentLabels.Describe(HdrPreference.SdrOnly, scRgb, 0);

        Assert.AreNotEqual(automatic, fallen, "a fallback is not the same picture as the rung that was asked for");
        Assert.AreNotEqual(automatic, sdr, "and neither is the same as an application that asked for SDR");
        StringAssert.Contains(sdr, "SDR only");
    }

    [TestMethod]
    public void AnUnmeasuredDisplayIsNotRenderedAsAMeasurement()
    {
        // The defect this pins: "peak 0 nits, min 0 nits" for an output that described no luminance, and a
        // tone map that then reasoned from the zero. A page that invents a measurement is worse than one
        // that says it has none.
        var unknown = new PresentState
        {
            IsKnown = true,
            Rung = "3 sRGB",
            ChainFormat = "B8G8R8A8_UNORM",
            Luminance = DisplayLuminance.Unknown,
            SdrWhiteLevelNits = 80,
        };

        string display = HdrPresentLabels.Describe(HdrPreference.Auto, unknown, 5);

        StringAssert.Contains(display, "no luminance reported");
        Assert.IsFalse(display.Contains("peak 0 nits", StringComparison.Ordinal), "a zero must never be shown as a peak");
    }
    [TestMethod]
    public void TheNoteNeverSaysNothingChangedWhenThePreferenceDid()
    {
        // The defect this pins: "The preference did not change." appeared after both clicks, while the
        // rows, the working surface and "adopted yes" all said it had. The note's absence meant the
        // window was silent, and the page read that as no change - so the value decides now.
        Assert.AreEqual(
            "Automatic: the window now draws into 16-bit linear Rec.2020. The labels below show the preference, what is queued and the rung in force.",
            HdrPresentLabels.Note(HdrPreference.SdrOnly, HdrPreference.Auto, "Automatic: the window now draws into 16-bit linear Rec.2020."));

        string withoutNote = HdrPresentLabels.Note(HdrPreference.SdrOnly, HdrPreference.Auto, windowNote: null);

        Assert.IsFalse(withoutNote.Contains("did not change", StringComparison.OrdinalIgnoreCase), "a change with no commentary is still a change");
        StringAssert.Contains(withoutNote, "automatic");

        Assert.AreEqual(
            "The preference did not change.",
            HdrPresentLabels.Note(HdrPreference.Auto, HdrPreference.Auto, windowNote: null),
            "and no change is the only case that says so");

        Assert.AreEqual(
            "The preference is already in force.",
            HdrPresentLabels.Note(HdrPreference.Auto, HdrPreference.Auto, "The preference is already in force."),
            "where the window has a sentence for it, that sentence is what the reader gets");
    }
    private static PresentState Snapshot(HdrPreference preference, string rung, bool fallback) => new()
    {
        IsKnown = true,
        Preference = preference,
        Rung = rung,
        IsFallback = fallback,
        ChainFormat = "B8G8R8A8_UNORM",
        WorkingSurface = "16-bit linear Rec.2020",
    };
}
