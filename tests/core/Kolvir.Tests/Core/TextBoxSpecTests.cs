using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// <see cref="TextBoxSpec"/> as a value: the CSS <c>text-box</c> grammar it reads, the defaults it
/// applies when a part of the shorthand is omitted, and the equality a render relies on.
/// </summary>
/// <remarks>
/// Parsing is exact and belongs in unit tests. The one distinction worth naming twice is that
/// <c>auto</c> is a trimmed edge and <c>normal</c> is the no-trim state, so a declaration that reads
/// "trims nothing" has to say <c>normal</c>: every test below that looks like a synonym is checking
/// exactly that.
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class TextBoxSpecTests : HeadlessTestBase
{
    [TestMethod]
    public void TheDefaultValueIsNormalAndTrimsNothing()
    {
        Assert.AreEqual(TextBoxSpec.Normal, default(TextBoxSpec), "a field nobody assigned is the no-trim value");
        Assert.AreEqual(TextBoxSpec.TrimKind.None, TextBoxSpec.Normal.Trim);
        Assert.AreEqual(TextBoxSpec.StartEdge.Text, TextBoxSpec.Normal.Start);
        Assert.AreEqual(TextBoxSpec.EndEdge.Text, TextBoxSpec.Normal.End);
    }

    [TestMethod]
    public void EveryFormOfTheShorthandReadsAsTheGrammarSays()
    {
        Assert.AreEqual(TextBoxSpec.Normal, TextBoxSpec.Parse("normal"));
        Assert.AreEqual(TextBoxSpec.Normal, TextBoxSpec.Parse("none"), "no trim, and an omitted edge is auto");
        Assert.AreEqual(TextBoxSpec.TrimAll, TextBoxSpec.Parse("auto"), "an edge alone implies trim-both");
        Assert.AreEqual(TextBoxSpec.TrimAll, TextBoxSpec.Parse("text"), "text is the one keyword that reads alone");
        Assert.AreEqual(TextBoxSpec.TrimAll, TextBoxSpec.Parse("trim-both"));

        Assert.AreEqual(
            new TextBoxSpec(TextBoxSpec.TrimKind.Start, TextBoxSpec.StartEdge.Text, TextBoxSpec.EndEdge.Text),
            TextBoxSpec.Parse("trim-start"),
            "an omitted edge is auto, which is text text");

        Assert.AreEqual(
            new TextBoxSpec(TextBoxSpec.TrimKind.End, TextBoxSpec.StartEdge.Text, TextBoxSpec.EndEdge.Text),
            TextBoxSpec.Parse("trim-end"));

        Assert.AreEqual(
            new TextBoxSpec(TextBoxSpec.TrimKind.Start, TextBoxSpec.StartEdge.Cap, TextBoxSpec.EndEdge.Text),
            TextBoxSpec.Parse("trim-start cap"));

        Assert.AreEqual(
            new TextBoxSpec(TextBoxSpec.TrimKind.Both, TextBoxSpec.StartEdge.Cap, TextBoxSpec.EndEdge.Alphabetic),
            TextBoxSpec.Parse("cap alphabetic"),
            "a bare edge trims both ends, which is what makes it usable on its own");

        Assert.AreEqual(
            new TextBoxSpec(TextBoxSpec.TrimKind.End, TextBoxSpec.StartEdge.Ex, TextBoxSpec.EndEdge.Alphabetic),
            TextBoxSpec.Parse("trim-end ex alphabetic"));

        Assert.AreEqual(
            new TextBoxSpec(TextBoxSpec.TrimKind.Both, TextBoxSpec.StartEdge.Text, TextBoxSpec.EndEdge.Alphabetic),
            TextBoxSpec.Parse("text alphabetic"));

        Assert.AreEqual(
            new TextBoxSpec(TextBoxSpec.TrimKind.Both, TextBoxSpec.StartEdge.Cap, TextBoxSpec.EndEdge.Text),
            TextBoxSpec.Parse("cap text"));

        Assert.AreEqual(
            new TextBoxSpec(TextBoxSpec.TrimKind.None, TextBoxSpec.StartEdge.Cap, TextBoxSpec.EndEdge.Alphabetic),
            TextBoxSpec.Parse("none cap alphabetic"),
            "the edges are kept even though `none` leaves them unused");
    }

    [TestMethod]
    public void TheOrderOfTheTwoComponentsDoesNotMatter()
    {
        Assert.AreEqual(TextBoxSpec.Parse("trim-both cap"), TextBoxSpec.Parse("cap trim-both"));
        Assert.AreEqual(TextBoxSpec.Parse("trim-end ex alphabetic"), TextBoxSpec.Parse("ex alphabetic trim-end"));
        Assert.AreEqual(TextBoxSpec.Parse("trim-start cap alphabetic"), TextBoxSpec.Parse("cap alphabetic trim-start"));
    }

    [TestMethod]
    public void ParsingIgnoresCaseAndExtraWhitespace()
    {
        var expected = new TextBoxSpec(
            TextBoxSpec.TrimKind.Both,
            TextBoxSpec.StartEdge.Cap,
            TextBoxSpec.EndEdge.Alphabetic);

        Assert.AreEqual(expected, TextBoxSpec.Parse("  TRIM-BOTH   CAP\tAlphabetic  "));
        Assert.AreEqual(TextBoxSpec.TrimAll, TextBoxSpec.Parse("AUTO"));
        Assert.AreEqual(TextBoxSpec.Normal, TextBoxSpec.Parse(" NORMAL "));
    }

    [TestMethod]
    public void AutoIsNotTheNoTrimState()
    {
        var auto = TextBoxSpec.Parse("auto");

        Assert.AreNotEqual(TextBoxSpec.Normal, auto, "auto trims; normal does not");
        Assert.AreEqual(TextBoxSpec.TrimAll, auto);
        Assert.AreEqual(TextBoxSpec.TrimKind.Both, auto.Trim);
        Assert.AreEqual(TextBoxSpec.StartEdge.Text, auto.Start, "auto IS the text edges");
        Assert.AreEqual(TextBoxSpec.EndEdge.Text, auto.End);
        Assert.AreEqual(TextBoxSpec.Normal, TextBoxSpec.Parse("normal"), "and normal is the one that changes nothing");
    }

    [TestMethod]
    public void AKeywordAloneIsOnlyValidAsText()
    {
        Assert.IsTrue(TextBoxSpec.TryParse("text", out _), "text reads in both slots");

        foreach (string keyword in new[] { "cap", "ex", "alphabetic", "trim-end alphabetic", "auto auto" })
        {
            Assert.IsFalse(TextBoxSpec.TryParse(keyword, out var value), $"'{keyword}' is not a text-box value");
            Assert.AreEqual(TextBoxSpec.Normal, value, "an unreadable declaration is the no-trim value");
        }
    }

    [TestMethod]
    public void InvalidDeclarationsFallBackToNormalAndSaySo()
    {
        string[] invalid =
        [
            "bogus",
            "normal normal",
            "normal trim-both",
            "trim-start trim-end",
            "trim-both trim-both",
            "none none",
            "cap cap",
            "alphabetic cap",
            "auto cap",
            "cap alphabetic text",
            "ideographic",
            "ideographic-ink",
            "12px",
        ];

        foreach (string text in invalid)
        {
            Assert.IsFalse(TextBoxSpec.TryParse(text, out var value), $"'{text}' is not a text-box value");
            Assert.AreEqual(TextBoxSpec.Normal, value, $"'{text}' falls back to the value that changes nothing");
            Assert.AreEqual(TextBoxSpec.Normal, TextBoxSpec.Parse(text), "and so does Parse");
        }
    }

    [TestMethod]
    public void NullAndEmptyAreNormal()
    {
        foreach (string? text in new[] { null, string.Empty, "   " })
        {
            Assert.IsTrue(TextBoxSpec.TryParse(text, out var value), "the no-trim value can be spelled by saying nothing");
            Assert.AreEqual(TextBoxSpec.Normal, value);
            Assert.AreEqual(TextBoxSpec.Normal, TextBoxSpec.Parse(text));
        }
    }

    [TestMethod]
    public void AStringAssignedToAPropertyIsReadByTheConversion()
    {
        // This is the shape a Virtual DOM render writes, and it must never throw.
        TextBoxSpec parsed = "trim-start cap";
        TextBoxSpec typo = "trim-start capt";

        Assert.AreEqual(new TextBoxSpec(TextBoxSpec.TrimKind.Start, TextBoxSpec.StartEdge.Cap, TextBoxSpec.EndEdge.Text), parsed);
        Assert.AreEqual(TextBoxSpec.Normal, typo, "a typo is a dropped declaration, not an exception");
    }

    [TestMethod]
    public void EqualValuesAgreeOnEqualityAndHash()
    {
        var cap = new TextBoxSpec(TextBoxSpec.TrimKind.Both, TextBoxSpec.StartEdge.Cap, TextBoxSpec.EndEdge.Alphabetic);
        var sameCap = TextBoxSpec.Parse("cap alphabetic");
        var ex = new TextBoxSpec(TextBoxSpec.TrimKind.Both, TextBoxSpec.StartEdge.Ex, TextBoxSpec.EndEdge.Alphabetic);

        Assert.IsTrue(cap == sameCap);
        Assert.IsFalse(cap != sameCap);
        Assert.IsTrue(cap.Equals(sameCap));
        Assert.IsTrue(cap.Equals((object)sameCap));
        Assert.AreEqual(cap.GetHashCode(), sameCap.GetHashCode());

        Assert.IsFalse(cap == ex, "the start edge is part of the value");
        Assert.IsTrue(cap != ex);
        Assert.IsFalse(cap == TextBoxSpec.Normal);
        Assert.IsFalse(cap.Equals((object)"cap alphabetic"));
    }

    [TestMethod]
    public void ToStringWritesTheValueSoItParsesBack()
    {
        var values = new[]
        {
            TextBoxSpec.Normal,
            TextBoxSpec.TrimAll,
            TextBoxSpec.Parse("trim-start"),
            TextBoxSpec.Parse("trim-end"),
            TextBoxSpec.Parse("trim-start cap"),
            TextBoxSpec.Parse("cap alphabetic"),
            TextBoxSpec.Parse("trim-end ex alphabetic"),
            TextBoxSpec.Parse("none cap alphabetic"),
        };

        foreach (var value in values)
        {
            Assert.AreEqual(value, TextBoxSpec.Parse(value.ToString()), $"{value} round-trips");
        }

        Assert.AreEqual("normal", TextBoxSpec.Normal.ToString());
        Assert.AreEqual("trim-both", TextBoxSpec.TrimAll.ToString());
        Assert.AreEqual("cap alphabetic", TextBoxSpec.Parse("trim-both cap alphabetic").ToString());
    }
}
