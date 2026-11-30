namespace Kolvir.Tests;

/// <summary>
/// The row or column a cell is given as a value: text read into a position, a name or a range, the
/// name a style answers to, and the two together as equality the table can compare.
/// </summary>
/// <remarks>
/// The parsing is exact and belongs in unit tests, and so is the answer
/// <see cref="TableRowOrColumnSpec.Resolve{T}"/> gives, because it is a pure function of the styles it
/// is handed. What a resolved cell means for placement is asserted against the arranged bounds in
/// <c>TableNamedCellTests</c>, where a wrong track is a wrong rectangle rather than a wrong integer.
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class TableRowOrColumnSpecTests
{
    [TestMethod]
    public void OneTokenIsANameAndATrackIsWhereItSays()
    {
        var named = TableRowOrColumnSpec.Parse("content");

        Assert.AreEqual(TableRowOrColumnSpecKind.Name, named.Kind);
        Assert.AreEqual("content", named.Name);
        Assert.IsNull(named.EndName, "one name is not a range");
        Assert.IsTrue(named.IsName);
        Assert.IsTrue(named.IsValid);
        Assert.AreEqual(0, named.Index, "a name does not know its position yet");
    }

    [TestMethod]
    public void TwoTokensAreARangeReadAcrossWhitespace()
    {
        foreach (string text in new[] { "header content", " header   content ", "header\tcontent" })
        {
            var range = TableRowOrColumnSpec.Parse(text);

            Assert.AreEqual(TableRowOrColumnSpecKind.Range, range.Kind, $"'{text}' is two names");
            Assert.AreEqual("header", range.Name);
            Assert.AreEqual("content", range.EndName);
            Assert.IsTrue(range.IsRange);
        }
    }

    [TestMethod]
    public void ThreeOrMoreTokensAreInvalid()
    {
        foreach (string text in new[] { "a b c", "a b c d", "a  b  c" })
        {
            var value = TableRowOrColumnSpec.Parse(text);

            Assert.AreEqual(TableRowOrColumnSpecKind.Invalid, value.Kind, $"'{text}' is not a cell");
            Assert.IsFalse(value.IsValid, "and it says so rather than turning into track 0 silently");
            Assert.AreEqual((0, 1), value.Resolve(Styles("a", "b", "c")), "while laying out as track 0");
        }
    }

    [TestMethod]
    public void EmptyTextAndNullAreInvalid()
    {
        foreach (string? text in new[] { "", "   ", "\t", null })
        {
            var value = TableRowOrColumnSpec.Parse(text);

            Assert.AreEqual(TableRowOrColumnSpecKind.Invalid, value.Kind, $"'{text}' is not a cell");
            Assert.IsFalse(TableRowOrColumnSpec.TryParse(text, out _));
        }
    }

    [TestMethod]
    public void APositionIsTheNumberToStringWritesForOne()
    {
        Assert.AreEqual(TableRowOrColumnSpec.At(2), TableRowOrColumnSpec.Parse("2"));
        Assert.AreEqual(7, TableRowOrColumnSpec.Parse("007").Index, "leading zeroes are still a number");
        Assert.AreEqual(TableRowOrColumnSpecKind.Index, TableRowOrColumnSpec.Parse(" 7 ").Kind);
        Assert.AreEqual(
            TableRowOrColumnSpecKind.Invalid,
            TableRowOrColumnSpec.Parse("99999999999999999999").Kind,
            "digits that are not a number are not a name either");
    }

    [TestMethod]
    public void ARangeIsAlwaysTwoNamesEvenWhenTheyLookLikeNumbers()
    {
        // The single-token rule has one exception and it does not reach here: a range is two names,
        // so a track cannot be placed by several positions at once.
        var range = TableRowOrColumnSpec.Parse("0 2");

        Assert.AreEqual(TableRowOrColumnSpecKind.Range, range.Kind);
        Assert.AreEqual("0", range.Name);
        Assert.AreEqual("2", range.EndName);
        Assert.AreEqual((0, 1), range.Resolve(Styles("a", "b", "c")), "and neither name exists, so it is track 0");
    }

    [TestMethod]
    public void ToStringWritesWhatParseReads()
    {
        foreach (string text in new[] { "0", "12", "content", "header-left", "header content" })
        {
            Assert.AreEqual(text, TableRowOrColumnSpec.Parse(text).ToString());
            Assert.AreEqual(
                TableRowOrColumnSpec.Parse(text),
                TableRowOrColumnSpec.Parse(TableRowOrColumnSpec.Parse(text).ToString()),
                $"'{text}' survives being written and read again");
        }
    }

    [TestMethod]
    public void AnInvalidValueWritesTheOneTextThatReadsBackAsInvalid()
    {
        Assert.AreEqual(string.Empty, TableRowOrColumnSpec.Invalid.ToString());
        Assert.AreEqual(TableRowOrColumnSpec.Invalid, TableRowOrColumnSpec.Parse(TableRowOrColumnSpec.Invalid.ToString()));
    }

    [TestMethod]
    public void ADashIsPartOfANameWhichIsWhyWhitespaceSeparatesARange()
    {
        Assert.AreEqual("header-left", TableRowOrColumnSpec.Parse("header-left").Name);
        Assert.AreEqual(
            ("header-left", "header-right"),
            (TableRowOrColumnSpec.Parse("header-left header-right").Name, TableRowOrColumnSpec.Parse("header-left header-right").EndName));
    }

    [TestMethod]
    public void ANamesTextIsTrimmedAndAnInteriorSpaceMakesItUnreadable()
    {
        Assert.AreEqual("content", TableRowOrColumnSpec.Named("  content ").Name, "the ends are not part of the name");

        // Whitespace is the range separator, so a name with whitespace inside it can never be
        // referenced: the text reads as something else, and the factory refuses it rather than
        // storing a name nothing can match.
        Assert.AreEqual(TableRowOrColumnSpecKind.Invalid, TableRowOrColumnSpec.Named("left header").Kind);
        Assert.AreEqual(TableRowOrColumnSpecKind.Invalid, TableRowOrColumnSpec.Named("  ").Kind);
        Assert.AreEqual(TableRowOrColumnSpecKind.Invalid, TableRowOrColumnSpec.Named(null).Kind);
        Assert.AreEqual(TableRowOrColumnSpecKind.Invalid, TableRowOrColumnSpec.Range("a b", "c").Kind);
    }

    [TestMethod]
    public void ANegativePositionIsTheFirstTrack()
    {
        Assert.AreEqual(TableRowOrColumnSpec.At(0), TableRowOrColumnSpec.At(-4));
        Assert.AreEqual(TableRowOrColumnSpec.At(0), (TableRowOrColumnSpec)(-4), "the conversion clamps too");
    }

    [TestMethod]
    public void EqualityComparesTheKindAndTheParts()
    {
        Assert.AreEqual(TableRowOrColumnSpec.At(1), TableRowOrColumnSpec.At(1));
        Assert.AreEqual(TableRowOrColumnSpec.At(1).GetHashCode(), TableRowOrColumnSpec.At(1).GetHashCode());

        Assert.AreNotEqual(TableRowOrColumnSpec.At(1), TableRowOrColumnSpec.At(2));
        Assert.AreNotEqual(TableRowOrColumnSpec.Named("a"), TableRowOrColumnSpec.Range("a", "b"));
        Assert.AreNotEqual(TableRowOrColumnSpec.Range("a", "b"), TableRowOrColumnSpec.Range("b", "a"));
        Assert.AreNotEqual(
            TableRowOrColumnSpec.At(0),
            TableRowOrColumnSpec.Invalid,
            "an invalid value is still tellable apart from the first track it behaves as");
    }

    [TestMethod]
    public void ANameDoesNotReadBackAsANumber()
    {
        Assert.AreEqual(3, (int)TableRowOrColumnSpec.At(3));
        Assert.AreEqual(-1, (int)TableRowOrColumnSpec.Named("3"), "a name called 3 is not the index 3");
        Assert.AreEqual(-1, (int)TableRowOrColumnSpec.Range("a", "b"));
        Assert.AreEqual(-1, (int)TableRowOrColumnSpec.Invalid);
    }

    [TestMethod]
    public void ResolvingANameAnswersTheFirstTrackWithThatNameAndHowFarARangeReaches()
    {
        var styles = Styles("header", "content", "footer");

        Assert.AreEqual((1, 1), TableRowOrColumnSpec.Named("content").Resolve(styles));
        Assert.AreEqual((0, 3), TableRowOrColumnSpec.Range("header", "footer").Resolve(styles));
        Assert.AreEqual((0, 2), TableRowOrColumnSpec.Range("header", "content").Resolve(styles));
        Assert.AreEqual((2, 1), TableRowOrColumnSpec.Range("footer", "header").Resolve(styles), "an end before the start is one track");
        Assert.AreEqual((1, 1), TableRowOrColumnSpec.Range("content", "content").Resolve(styles), "and so is an end at the start");
    }

    [TestMethod]
    public void ANameThatIsNotThereIsTheFirstTrack()
    {
        var styles = Styles("header", "content");

        Assert.AreEqual((0, 1), TableRowOrColumnSpec.Named("footer").Resolve(styles));
        Assert.AreEqual((0, 1), TableRowOrColumnSpec.Range("header", "footer").Resolve(styles), "an end that is missing takes the start with it");
        Assert.AreEqual((0, 1), TableRowOrColumnSpec.Named("content").Resolve(Styles()), "an undeclared table has no names at all");
        Assert.AreEqual((4, 1), TableRowOrColumnSpec.At(4).Resolve(Styles()), "a position is answered as given, for the table to clamp");
    }

    [TestMethod]
    public void TheFirstOfTwoTracksWithTheSameNameWins()
    {
        var styles = Styles("dup", "content", "dup");

        Assert.AreEqual((0, 1), TableRowOrColumnSpec.Named("dup").Resolve(styles));
        Assert.AreEqual((0, 2), TableRowOrColumnSpec.Range("dup", "content").Resolve(styles));
    }

    [TestMethod]
    public void NamesAreMatchedOrdinally()
    {
        var styles = Styles("Content");

        Assert.AreEqual(TableRowOrColumnSpecKind.Name, TableRowOrColumnSpec.Parse("content").Kind);
        Assert.AreEqual((0, 1), TableRowOrColumnSpec.Named("content").Resolve(styles), "a different case is a different name");
        Assert.AreEqual((0, 1), TableRowOrColumnSpec.Named("Content").Resolve(styles), "which is the one that is there");
    }

    [TestMethod]
    public void AStyleThatDiffersOnlyInItsNameIsADifferentStyle()
    {
        var named = RowStyle.Absolute(30f, "header");
        var renamed = new RowStyle(SizeType.Absolute, 30f) { Name = "title" };

        // The table drops an assignment whose sequence compares equal, so a name left out of the
        // comparison would be a rename the table never applied.
        Assert.AreNotEqual<RowOrColumnStyle>(named, renamed);
        Assert.AreNotEqual(named.GetHashCode(), renamed.GetHashCode(), "and the hash agrees with it");

        Assert.AreEqual(named, new RowStyle(SizeType.Absolute, 30f) { Name = " header " }, "the name is trimmed");
        Assert.AreEqual<RowOrColumnStyle>(new RowStyle(SizeType.Absolute, 30f), new RowStyle(SizeType.Absolute, 30f) { Name = null });
        Assert.AreNotEqual<RowOrColumnStyle>(new RowStyle(SizeType.Absolute, 30f) { Name = "header" }, new RowStyle(SizeType.Absolute, 30f) { Name = "HEADER" });
    }

    [TestMethod]
    public void TheFactoriesNameATrackAndTheInitializerSpellsTheSameThing()
    {
        Assert.AreEqual(ColumnStyle.Percent(50f, "half"), new ColumnStyle(SizeType.Percent, 50f) { Name = "half" });
        Assert.AreEqual("half", ColumnStyle.Percent(50f, "half").Name);
        Assert.AreEqual("half", ColumnStyle.Absolute(40f, "half").Name);
        Assert.AreEqual("half", ColumnStyle.AutoSize("half").Name);
        Assert.AreEqual("half", RowStyle.Percent(50f, "half").Name);
        Assert.AreEqual("half", RowStyle.Absolute(40f, "half").Name);
        Assert.AreEqual("half", RowStyle.AutoSize("half").Name);
        Assert.AreEqual("half", RowOrColumnStyle.AutoSize("half").Name);

        Assert.IsNull(ColumnStyle.Percent(50f).Name, "a factory that was given no name names nothing");
        Assert.AreEqual(new ColumnStyle(SizeType.Percent, 50f), ColumnStyle.Percent(50f), "so nothing that already wrote one changes");
    }

    /// <summary>
    /// A comparison against a bare integer compiles and compares the spec: both operands convert, so
    /// the record's own equality is the one that applies - the same shape
    /// <c>control.Width == 120</c> has had since <see cref="ControlLength"/>.
    /// </summary>
    /// <remarks>
    /// It answers "was this cell given the index 2", which is not the same question as "did it land in
    /// column 2": a name that resolves to column 2 is not equal to the index. The idiom for the
    /// resolved answer is <see cref="TableLayoutPanel.GetCellPosition"/>.
    /// </remarks>
    [TestMethod]
    public void AComparisonAgainstABareIntComparesTheTrackThatWasAssigned()
    {
        var child = new Panel { TableColumn = 2, TableRow = 1 };

        Assert.IsTrue(child.TableColumn == 2, "the spec compares equal to the index it was given");
        Assert.IsTrue(child.TableRow == 1);
        Assert.IsFalse(child.TableColumn == 1);

        child.TableColumn = "content";

        Assert.IsFalse(child.TableColumn == 2, "a name is not the index, whatever track it resolves to");
        Assert.IsTrue(child.TableColumn == "content", "it compares to the name it was given");

        // The same pair of conversions on a property that has carried them all along, for contrast:
        // a length reads back as its number and compares to it.
        child.Width = 120;
        Assert.IsTrue(child.Width == 120);
    }

    /// <summary>Named columns of one width each, which is all <see cref="TableRowOrColumnSpec.Resolve{T}"/> reads.</summary>
    private static ColumnStyle[] Styles(params string[] names)
    {
        var styles = new ColumnStyle[names.Length];

        for (int i = 0; i < names.Length; i++)
        {
            styles[i] = ColumnStyle.Absolute(10f, names[i]);
        }

        return styles;
    }
}
