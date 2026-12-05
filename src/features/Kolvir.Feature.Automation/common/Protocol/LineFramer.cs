namespace Kolvir.Feature.Automation;

/// <summary>
/// Splits a byte stream into newline-terminated lines without ever holding more than the protocol's
/// line limit.
/// </summary>
/// <remarks>
/// <para>
/// The framer is separate from the socket on purpose. Framing is where the awkward cases live - a
/// line arriving in three reads, two objects arriving on one line, a blank line, a line longer than
/// the limit - and every one of them is a byte sequence a test can feed directly rather than a race
/// a test has to win against a network.
/// </para>
/// <para>
/// A line that reaches <see cref="AutomationProtocol.MaxLineLength"/> is reported once as an
/// overlong line and everything up to the next newline is dropped, so the buffer never grows past
/// the limit and the connection resynchronises on the following request. Only the terminating
/// <c>\n</c> is required; a <c>\r</c> before it is trimmed, so a client that speaks CRLF is served
/// without being told off.
/// </para>
/// </remarks>
internal sealed class LineFramer
{
    private byte[] _buffer = new byte[4096];
    private int _length;
    private bool _discarding;

    /// <summary>
    /// Feeds the bytes just read and appends every line they completed to <paramref name="output"/>.
    /// </summary>
    /// <param name="chunk">The bytes that arrived, which may hold no complete line at all.</param>
    /// <param name="output">Where completed lines go; the caller may reuse it between calls.</param>
    /// <remarks>
    /// A chunk may complete several lines, and the last one may be incomplete; the remainder is kept
    /// until the next call. Nothing is emitted for a trailing partial line.
    /// </remarks>
    public void Append(ReadOnlySpan<byte> chunk, ICollection<FramedLine> output)
    {
        ArgumentNullException.ThrowIfNull(output);

        while (chunk.Length > 0)
        {
            int newline = chunk.IndexOf((byte)'\n');

            if (newline < 0)
            {
                AppendSegment(chunk);
                return;
            }

            AppendSegment(chunk[..newline]);
            output.Add(CompleteLine());
            chunk = chunk[(newline + 1)..];
        }
    }

    /// <summary>
    /// Adds bytes to the line being built, or abandons it when they would take it past the limit.
    /// </summary>
    private void AppendSegment(ReadOnlySpan<byte> segment)
    {
        if (segment.Length == 0)
        {
            return;
        }

        if (_discarding)
        {
            // Still inside the abandoned line: nothing is kept until its newline arrives.
            return;
        }

        if (_length + segment.Length > AutomationProtocol.MaxLineLength)
        {
            _discarding = true;
            _length = 0;
            return;
        }

        if (_length + segment.Length > _buffer.Length)
        {
            int size = _buffer.Length;
            while (size < _length + segment.Length)
            {
                size = Math.Min(size * 2, AutomationProtocol.MaxLineLength);
            }

            Array.Resize(ref _buffer, size);
        }

        segment.CopyTo(_buffer.AsSpan(_length));
        _length += segment.Length;
    }

    /// <summary>
    /// Turns the bytes held for the current line into a <see cref="FramedLine"/> and resets for the
    /// next one.
    /// </summary>
    private FramedLine CompleteLine()
    {
        if (_discarding)
        {
            _discarding = false;
            return FramedLine.Overlong;
        }

        int length = _length;
        _length = 0;

        if (length > 0 && _buffer[length - 1] == (byte)'\r')
        {
            length--;
        }

        return length == 0
            ? FramedLine.Complete(string.Empty, byteCount: 0)
            : FramedLine.Complete(ProtocolText.Utf8.GetString(_buffer, 0, length), length);
    }
}
