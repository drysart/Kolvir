namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// Framing, as bytes: the cases that are awkward over a socket and trivial over a buffer.
/// </summary>
/// <remarks>
/// Newline-delimited JSON is a two-line format with a surprising number of edges - a line that
/// arrives in pieces, a client that sends two objects on one line because it forgot the terminator,
/// a line that never ends - and every one of them is a specific answer rather than an
/// implementation detail. These tests pin the answers.
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("Automation")]
public sealed class LineFramerTests
{
    [TestMethod]
    public void ALineSplitAcrossReadsIsDeliveredOnce()
    {
        var framer = new LineFramer();
        var lines = new List<FramedLine>();
        byte[] bytes = Bytes("""{"id":1,"cmd":"ping"}""" + "\n");

        framer.Append(bytes.AsSpan(0, 5), lines);
        framer.Append(bytes.AsSpan(5, 7), lines);
        Assert.AreEqual(0, lines.Count, "a partial line produces nothing");

        framer.Append(bytes.AsSpan(12), lines);

        Assert.AreEqual(1, lines.Count);
        Assert.AreEqual("""{"id":1,"cmd":"ping"}""", lines[0].Text);
        Assert.IsFalse(lines[0].TooLong);
    }

    [TestMethod]
    public void TwoObjectsOnOneLineArriveAsOneLine()
    {
        var framer = new LineFramer();
        var lines = new List<FramedLine>();

        framer.Append(Bytes("""{"id":1}{"id":2}""" + "\n"), lines);

        Assert.AreEqual(1, lines.Count, "the framer splits on newlines, not on objects");
        Assert.AreEqual("""{"id":1}{"id":2}""", lines[0].Text);
    }

    [TestMethod]
    public void TwoLinesInOneReadAreTwoLines()
    {
        var framer = new LineFramer();
        var lines = new List<FramedLine>();

        framer.Append(Bytes("first\nsecond\n"), lines);

        Assert.AreEqual(2, lines.Count);
        Assert.AreEqual("first", lines[0].Text);
        Assert.AreEqual("second", lines[1].Text);
    }

    [TestMethod]
    public void ATrailingPartialLineProducesNothing()
    {
        var framer = new LineFramer();
        var lines = new List<FramedLine>();

        framer.Append(Bytes("one\ntwo\nthree"), lines);

        Assert.AreEqual(2, lines.Count, "the trailing partial line waits for its newline");
    }

    [TestMethod]
    public void ABlankLineIsALineWithNoText()
    {
        var framer = new LineFramer();
        var lines = new List<FramedLine>();

        framer.Append(Bytes("\n"), lines);

        Assert.AreEqual(1, lines.Count);
        Assert.AreEqual(string.Empty, lines[0].Text);
        Assert.IsFalse(lines[0].TooLong, "an empty line is short, not overlong");
    }

    [TestMethod]
    public void ACarriageReturnBeforeTheNewlineIsTrimmed()
    {
        var framer = new LineFramer();
        var lines = new List<FramedLine>();

        framer.Append(Bytes("""{"id":1}""" + "\r\n"), lines);

        Assert.AreEqual(1, lines.Count);
        Assert.AreEqual("""{"id":1}""", lines[0].Text, "a client that speaks CRLF is served, not refused");
    }

    [TestMethod]
    public void ALineExactlyAtTheLimitIsAccepted()
    {
        var framer = new LineFramer();
        var lines = new List<FramedLine>();
        string line = new('x', AutomationProtocol.MaxLineLength);

        framer.Append(Bytes(line + "\n"), lines);

        Assert.AreEqual(1, lines.Count);
        Assert.IsFalse(lines[0].TooLong, "the limit is the longest line accepted, not the first one refused");
        Assert.AreEqual(AutomationProtocol.MaxLineLength, lines[0].Text!.Length);
    }

    [TestMethod]
    public void ALinePastTheLimitIsReportedOnceAndTheNextLineIsIntact()
    {
        var framer = new LineFramer();
        var lines = new List<FramedLine>();
        string oversized = new('x', AutomationProtocol.MaxLineLength + 1);

        framer.Append(Bytes(oversized + "\n" + """{"id":1,"cmd":"ping"}""" + "\n"), lines);

        Assert.AreEqual(2, lines.Count, "one report for the abandoned line, then the next request");
        Assert.IsTrue(lines[0].TooLong);
        Assert.AreEqual("""{"id":1,"cmd":"ping"}""", lines[1].Text, "the framer resynchronises on the newline");
    }

    [TestMethod]
    public void AnOverlongLineSpanningSeveralReadsIsReportedOnce()
    {
        var framer = new LineFramer();
        var lines = new List<FramedLine>();
        byte[] chunk = new byte[64 * 1024];
        Array.Fill(chunk, (byte)'x');

        for (int i = 0; i < 20; i++)
        {
            framer.Append(chunk, lines);
        }

        Assert.AreEqual(0, lines.Count, "nothing is reported until the line ends");

        framer.Append(Bytes("\n"), lines);

        Assert.AreEqual(1, lines.Count);
        Assert.IsTrue(lines[0].TooLong);
    }

    [TestMethod]
    public void AUTF8LineIsDecodedExactly()
    {
        var framer = new LineFramer();
        var lines = new List<FramedLine>();

        framer.Append(Bytes("""{"id":1,"text":"héllo — ünïcode"}""" + "\n"), lines);

        Assert.AreEqual("""{"id":1,"text":"héllo — ünïcode"}""", lines[0].Text);
    }

    private static byte[] Bytes(string text) => ProtocolText.Utf8.GetBytes(text);
}
