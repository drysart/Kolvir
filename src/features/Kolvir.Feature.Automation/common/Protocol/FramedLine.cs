namespace Kolvir.Feature.Automation;

/// <summary>
/// One line the framer produced: either a complete request line, or the report that a line was
/// abandoned for being too long.
/// </summary>
internal readonly struct FramedLine
{
    private FramedLine(string? text, bool tooLong, int byteCount)
    {
        Text = text;
        TooLong = tooLong;
        ByteCount = byteCount;
    }

    /// <summary>The decoded line, or null when the line was too long.</summary>
    public string? Text { get; }

    /// <summary>True when the line grew past the limit and its bytes were discarded.</summary>
    public bool TooLong { get; }

    /// <summary>How many bytes the line occupied, not counting the newline.</summary>
    public int ByteCount { get; }

    /// <summary>A complete line, exactly as the client sent it apart from the terminator.</summary>
    public static FramedLine Complete(string text, int byteCount) => new(text, tooLong: false, byteCount);

    /// <summary>One abandoned line. The size is reported as the limit, which is all a client needs.</summary>
    public static FramedLine Overlong => new(null, tooLong: true, AutomationProtocol.MaxLineLength);
}
