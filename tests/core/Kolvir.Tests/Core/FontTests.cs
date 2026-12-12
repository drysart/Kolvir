using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// The fluent modifiers on a complete font description: each one replaces a member and keeps the
/// other three.
/// </summary>
/// <remarks>
/// A <see cref="Font"/> names every member, so there is nothing for a null argument to leave unset:
/// it keeps the value the receiver already has. That is the same rule <see cref="FontOverride.With"/>
/// uses, and it is what makes a modifier a pure description operation rather than a partial one.
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class FontTests
{
    private static readonly Font Original = new(TestFont.Family, 11f, 500, italic: false);

    [TestMethod]
    public void WithReplacesOnlyTheMembersItNames()
    {
        Font derived = Original.With(family: "Courier New", weight: 700);

        Assert.AreEqual("Courier New", derived.FamilyName, "the family is one of the members named");
        Assert.AreEqual(700, derived.Weight, "the weight is the other");
        Assert.AreEqual(Original.Size, derived.Size, 0.01f, "the size keeps the receiver's value");
        Assert.AreEqual(Original.Italic, derived.Italic, "and so does the slant");
    }

    [TestMethod]
    public void WithWithEveryArgumentOmittedReturnsThisFont()
    {
        Assert.AreSame(Original, Original.With(), "a no-op allocates nothing and keeps identity");
    }

    [TestMethod]
    public void WithSizeChangesOnlyTheSize()
    {
        Font derived = Original.WithSize(19f);

        Assert.AreEqual(19f, derived.Size, 0.01f);
        Assert.AreEqual(Original.FamilyName, derived.FamilyName);
        Assert.AreEqual(Original.Weight, derived.Weight);
        Assert.AreEqual(Original.Italic, derived.Italic);
    }

    [TestMethod]
    public void WithFamilyChangesOnlyTheFamily()
    {
        Font derived = Original.WithFamily("Segoe UI");

        Assert.AreEqual("Segoe UI", derived.FamilyName);
        Assert.AreEqual(Original.Size, derived.Size, 0.01f);
        Assert.AreEqual(Original.Weight, derived.Weight);
        Assert.AreEqual(Original.Italic, derived.Italic);
    }

    [TestMethod]
    public void WithWeightChangesOnlyTheWeight()
    {
        Font derived = Original.WithWeight(300);

        Assert.AreEqual(300, derived.Weight);
        Assert.AreEqual(Original.FamilyName, derived.FamilyName);
        Assert.AreEqual(Original.Size, derived.Size, 0.01f);
        Assert.AreEqual(Original.Italic, derived.Italic);
    }

    [TestMethod]
    public void WithItalicChangesOnlyTheItalic()
    {
        Font derived = Original.WithItalic(true);

        Assert.IsTrue(derived.Italic);
        Assert.AreEqual(Original.FamilyName, derived.FamilyName);
        Assert.AreEqual(Original.Size, derived.Size, 0.01f);
        Assert.AreEqual(Original.Weight, derived.Weight);
    }

    [TestMethod]
    public void NullFamilyMeansThePlatformDefaultOnBothMethodsAndOmissionKeepsIt()
    {
        var font = new Font(TestFont.Family, 11f);
        string platformDefault = new Font(11f).FamilyName;

        Assert.AreEqual(
            platformDefault,
            font.WithFamily(null).FamilyName,
            "WithFamily(null) is the constructor's null: a complete description names a family, so it names the platform's default one");

        Assert.AreEqual(
            platformDefault,
            font.With(family: null).FamilyName,
            "With(family: null) agrees, because a supplied null is a value on this type");

        Assert.AreEqual(
            TestFont.Family,
            font.With(size: 14f).FamilyName,
            "keeping the family is spelled by omitting the argument, not by passing null");
    }

    [TestMethod]
    public void ConcurrentMeasuringAgreesWithSerialMeasuring()
    {
        // Background tokenizing measures from threadpool threads while the UI thread measures too,
        // so one realization's caches and native calls have to agree with a serial measurement
        // bit for bit - a race here would show up as words laid out at the wrong width.
        var font = new Font(TestFont.Family, 13f);
        var words = Enumerable.Range(0, 400)
            .Select(i => $"word{i}uniquename")
            .ToArray();
        var expected = words.Select(font.MeasureWidth).ToArray();

        Parallel.For(0, words.Length, i =>
        {
            float width = font.MeasureWidth(words[i]);
            if (width != expected[i])
            {
                throw new InvalidOperationException($"'{words[i]}' measured {width} concurrently and {expected[i]} serially");
            }
        });
    }

    [TestMethod]
    public void BatchedMeasuringAgreesWithPerFragmentMeasuring()
    {
        // Tokenizing measures a span's fragments in one batched call instead of one call per word,
        // because concurrent short native measuring calls collapse inside Skia. The batched widths
        // have to agree with measuring each fragment alone, including for text whose shaping makes
        // the batched glyph walk give up and measure word by word - a width that drifts here moves
        // every later word on its line.
        var font = new Font(TestFont.Family, 13f);
        string[] fragments =
        [
            "alpha", " ", "beta,", " ", "gamma.", " ",
            // The ligature-prone pair: batched shaping may join them into one glyph.
            "fi", " ", "first", " ",
            // A surrogate pair (emoji) and a combining mark: the batched walk has to count these
            // code points correctly or fall back - either way the widths must agree.
            "he\ud83d\ude00o cafe\u0301", " ",
            "delta!", " ", "epsilon?",
        ];
        string text = string.Concat(fragments);
        var starts = new int[fragments.Length];
        var lengths = new int[fragments.Length];
        int offset = 0;
        for (int i = 0; i < fragments.Length; i++)
        {
            starts[i] = offset;
            lengths[i] = fragments[i].Length;
            offset += fragments[i].Length;
        }

        float[] widths = font.MeasureRunWidths(text, starts, lengths);

        for (int i = 0; i < fragments.Length; i++)
        {
            Assert.AreEqual(
                font.MeasureWidth(fragments[i]),
                widths[i],
                0.1f,
                $"the batched width of '{fragments[i]}' should match measuring it alone");
        }
    }
}
