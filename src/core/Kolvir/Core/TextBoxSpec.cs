namespace Kolvir;

/// <summary>
/// The CSS <c>text-box</c> shorthand: which outer edges of a block of text are trimmed, and what
/// each trimmed edge is measured to.
/// </summary>
/// <remarks>
/// <para>
/// A font's line box runs from its ascender to its descender, and most fonts reserve room above the
/// capital letters that empty or Latin text never uses - about six pixels of it at 16 px in Segoe UI.
/// Trimming the start edge to <see cref="StartEdge.Cap"/> or the end edge to
/// <see cref="EndEdge.Alphabetic"/> takes that room out of the height a control measures, so a card's
/// spacing can be the spacing the reader sees rather than the spacing the font's metrics ask for.
/// </para>
/// <para>
/// <b><see cref="Normal"/> is the no-trim state, and <c>auto</c> is not.</b> That is the one thing
/// this grammar gets wrong when it is guessed at: <c>auto</c> is a <em>trimmed</em> edge meaning "the
/// text edge", so an edge on its own implies <c>trim-both</c>, while the word that means "leave the
/// box alone" is <c>normal</c>. The value that comes back from a malformed string is
/// <see cref="Normal"/>, which is why a mistyped declaration changes nothing rather than shrinking
/// every label on the page.
/// </para>
/// <para>
/// This is a value description and follows the same conventions as <see cref="ControlLength"/> and
/// <see cref="Font"/>: it compares by value, a string assigns through the implicit conversion, and
/// that conversion answers <see cref="Normal"/> for text it cannot read rather than throwing, because
/// a CSS declaration that cannot be read is dropped. Use <see cref="TryParse"/> where the difference
/// matters.
/// </para>
/// <para>
/// The grammar is the CSS Inline Layout one, verbatim:
/// <c>text-box = normal | &lt;text-box-trim&gt; || &lt;text-box-edge&gt;</c> with
/// <c>text-box-trim = none | trim-start | trim-end | trim-both</c>,
/// <c>text-box-edge = auto | &lt;text-edge&gt;</c> and
/// <c>&lt;text-edge&gt; = [text|cap|ex] [text|alphabetic]</c>. The <c>||</c> makes the order
/// insensitive, so <c>"cap trim-both"</c> is the same value as <c>"trim-both cap"</c>. When the trim
/// is omitted it is <c>trim-both</c> and when the edge is omitted it is <c>auto</c>, so
/// <c>"cap alphabetic"</c> trims both ends and sets the edges in one declaration.
/// </para>
/// <para>
/// <c>ideographic</c> and <c>ideographic-ink</c> are part of the CSS edge grammar and are deliberately
/// not here: Skia's <c>SKFontMetrics</c> exposes no ideographic baseline, so there is no number to
/// trim to on this renderer. An application that writes one is told the value is unreadable rather
/// than silently given a different edge.
/// </para>
/// </remarks>
public readonly struct TextBoxSpec : IEquatable<TextBoxSpec>
{
    /// <summary>Which outer edges of the block are trimmed: the CSS <c>text-box-trim</c> grammar.</summary>
    public enum TrimKind
    {
        /// <summary>
        /// <c>none</c>: both outer edges keep the font's own metrics, which is the default and the
        /// height every control measured before this type existed.
        /// </summary>
        None = 0,

        /// <summary><c>trim-start</c>: the top edge moves to the start edge's value.</summary>
        Start = 1,

        /// <summary><c>trim-end</c>: the bottom edge moves to the end edge's value.</summary>
        End = 2,

        /// <summary>
        /// <c>trim-both</c>, and what an omitted trim means: both outer edges are trimmed, which is
        /// why a bare edge such as <c>"cap alphabetic"</c> works on its own.
        /// </summary>
        Both = 3,
    }

    /// <summary>What a trimmed start (top) edge is measured to: <c>text</c>, <c>cap</c> or <c>ex</c>.</summary>
    public enum StartEdge
    {
        /// <summary>
        /// <c>text</c>, which is also what <c>auto</c> means: the font's ascent. Trimming to this
        /// edge drops the leading below the last line but keeps the ascender room above the first.
        /// </summary>
        Text = 0,

        /// <summary>
        /// <c>cap</c>: the cap height, which is where capital letters actually reach. This is the
        /// edge that makes a baseline-aligned row line its capitals up across fonts of different
        /// sizes.
        /// </summary>
        Cap = 1,

        /// <summary><c>ex</c>: the x-height, which is where lowercase letters without ascenders reach.</summary>
        Ex = 2,
    }

    /// <summary>What a trimmed end (bottom) edge is measured to: <c>text</c> or <c>alphabetic</c>.</summary>
    public enum EndEdge
    {
        /// <summary><c>text</c>, which is also what <c>auto</c> means: the font's descent, with no leading.</summary>
        Text = 0,

        /// <summary><c>alphabetic</c>: zero, so the block ends on the last line's baseline.</summary>
        Alphabetic = 1,
    }

    private readonly TrimKind _trim;
    private readonly StartEdge _start;
    private readonly EndEdge _end;

    /// <summary>Creates a value from the three parts the shorthand is made of.</summary>
    /// <param name="trim">Which outer edges are trimmed.</param>
    /// <param name="start">What a trimmed start edge is measured to.</param>
    /// <param name="end">What a trimmed end edge is measured to.</param>
    /// <remarks>
    /// The edges are kept even when the trim leaves them unused, so
    /// <c>new TextBoxSpec(TrimKind.End, StartEdge.Cap, EndEdge.Alphabetic)</c> reports what it was
    /// given; reading the height is what decides which of the two applies.
    /// </remarks>
    public TextBoxSpec(TrimKind trim, StartEdge start, EndEdge end)
    {
        _trim = trim;
        _start = start;
        _end = end;
    }

    /// <summary>
    /// <c>normal</c>: no trimming, so the block is the font's line height per line. This is the
    /// default of <see cref="Control.TextBoxSpec"/> and of the shared renderer, which is what makes
    /// the feature change nothing until it is asked for.
    /// </summary>
    public static TextBoxSpec Normal => default;

    /// <summary>
    /// <c>trim-both</c> with <c>auto</c> edges: both outer edges are trimmed and both keep the text
    /// edges, which drops the half-leading below the block and nothing else.
    /// </summary>
    /// <remarks>
    /// This is what <c>"auto"</c>, <c>"text"</c> and a bare <c>"trim-both"</c> parse to, and it is
    /// <b>not</b> <see cref="Normal"/>: that distinction is the point of both this value and the
    /// warning on this type.
    /// </remarks>
    public static TextBoxSpec TrimAll => new(TrimKind.Both, StartEdge.Text, EndEdge.Text);

    /// <summary>Which outer edges of the block are trimmed.</summary>
    public TrimKind Trim => _trim;

    /// <summary>What a trimmed start edge is measured to.</summary>
    public StartEdge Start => _start;

    /// <summary>What a trimmed end edge is measured to.</summary>
    public EndEdge End => _end;

    /// <summary>Whether the top of the block is trimmed.</summary>
    internal bool TrimsStart => _trim is TrimKind.Start or TrimKind.Both;

    /// <summary>Whether the bottom of the block is trimmed.</summary>
    internal bool TrimsEnd => _trim is TrimKind.End or TrimKind.Both;

    /// <summary>Distance from the top of a trimmed block to the first baseline.</summary>
    /// <param name="font">The realized font the block is laid out with.</param>
    internal float StartValue(RealizedFont font) => _start switch
    {
        StartEdge.Cap => font.CapHeight,
        StartEdge.Ex => font.XHeight,
        _ => font.Ascent,
    };

    /// <summary>Distance from the last baseline to the bottom of a trimmed block.</summary>
    /// <param name="font">The realized font the block is laid out with.</param>
    internal float EndValue(RealizedFont font) => _end == EndEdge.Alphabetic ? 0f : font.Descent;

    /// <summary>
    /// Reads the CSS shorthand: <c>normal</c>, a trim, an edge, or a trim and an edge in either order.
    /// </summary>
    /// <param name="text">
    /// The declaration to read. Null, empty or whitespace is <c>normal</c> and reads successfully.
    /// </param>
    /// <param name="value">The value read, or <see cref="Normal"/> when the text cannot be read.</param>
    /// <returns>True when the text is a <c>text-box</c> value this renderer can honour.</returns>
    /// <remarks>
    /// <para>
    /// Parsing is culture-invariant and case-insensitive, and the tokens are separated by any run of
    /// whitespace. The value is resolved with the grammar's own defaults: an omitted trim is
    /// <c>trim-both</c> and an omitted edge is <c>auto</c>, so <c>"cap alphabetic"</c> is
    /// <c>trim-both cap alphabetic</c>.
    /// </para>
    /// <para>
    /// A single edge keyword that is the whole declaration is valid only as <c>text</c>, the one word
    /// that reads in both slots: <c>"cap"</c> alone is unreadable while <c>"text"</c> is
    /// <see cref="TrimAll"/>. Name the trim and the declaration is complete without a second edge
    /// keyword, so <c>"trim-start cap"</c> is valid and reads as <c>trim-start cap text</c>.
    /// <c>"alphabetic"</c> is never valid on its own, because it can only be the end slot.
    /// </para>
    /// </remarks>
    public static bool TryParse(string? text, out TextBoxSpec value)
    {
        value = Normal;

        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (text.Trim().Equals("normal", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        TrimKind? trim = null;
        string? first = null;
        string? second = null;
        int edges = 0;

        foreach (var token in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (TryTrim(token, out var kind))
            {
                // One trim component, because `||` allows one of each and `none` is one of them.
                if (trim is not null)
                {
                    value = Normal;
                    return false;
                }

                trim = kind;
                continue;
            }

            if (edges == 2)
            {
                value = Normal;
                return false;
            }

            if (edges == 0)
            {
                first = token;
            }
            else
            {
                second = token;
            }

            edges++;
        }

        var start = StartEdge.Text;
        var end = EndEdge.Text;

        if (edges == 1)
        {
            // A keyword on its own has to read in both slots when it is the whole declaration: that
            // is `auto`, or `text` - the first slot's own text edge - and nothing else. Once a trim
            // is named, the declaration is complete without the second slot, so a start edge stands
            // on its own and the end edge stays `text`.
            if (Is(first, "auto") || Is(first, "text"))
            {
                start = StartEdge.Text;
                end = EndEdge.Text;
            }
            else if (trim is not null && Is(first, "cap"))
            {
                start = StartEdge.Cap;
            }
            else if (trim is not null && Is(first, "ex"))
            {
                start = StartEdge.Ex;
            }
            else
            {
                return false;
            }
        }
        else if (edges == 2)
        {
            if (Is(first, "text"))
            {
                start = StartEdge.Text;
            }
            else if (Is(first, "cap"))
            {
                start = StartEdge.Cap;
            }
            else if (Is(first, "ex"))
            {
                start = StartEdge.Ex;
            }
            else
            {
                return false;
            }

            if (Is(second, "text"))
            {
                end = EndEdge.Text;
            }
            else if (Is(second, "alphabetic"))
            {
                end = EndEdge.Alphabetic;
            }
            else
            {
                return false;
            }
        }

        // An omitted trim is `trim-both`, which is what makes a bare edge work.
        value = new TextBoxSpec(trim ?? TrimKind.Both, start, end);
        return true;
    }

    /// <summary>Reads the CSS shorthand, answering <see cref="Normal"/> for text it cannot read.</summary>
    /// <param name="text">The declaration to read; null or empty is <see cref="Normal"/>.</param>
    public static TextBoxSpec Parse(string? text) => TryParse(text, out var value) ? value : Normal;

    /// <summary>
    /// Text, read with <see cref="Parse"/>: a declaration that cannot be read becomes
    /// <see cref="Normal"/>, which is the value that changes nothing.
    /// </summary>
    /// <param name="text">The text to read.</param>
    /// <remarks>
    /// The conversion cannot throw, because the strings it reads come from a Virtual DOM render and
    /// a CSS declaration that cannot be parsed is dropped rather than fatal. A caller that has to
    /// know whether the text was understood asks <see cref="TryParse"/> instead.
    /// </remarks>
    public static implicit operator TextBoxSpec(string? text) => Parse(text);

    /// <summary>True when <paramref name="other"/> trims the same edges to the same values.</summary>
    /// <param name="other">The value to compare with.</param>
    /// <returns>True when the two are equal.</returns>
    /// <remarks>
    /// Written by hand rather than inherited from <see cref="ValueType"/>: the default struct
    /// equality is reflection-based, and this is a value that a Virtual DOM render assigns on every
    /// pass, so it compares the three fields directly.
    /// </remarks>
    public bool Equals(TextBoxSpec other) =>
        _trim == other._trim && _start == other._start && _end == other._end;

    /// <summary>True when <paramref name="obj"/> is a value equal to this one.</summary>
    /// <param name="obj">The object to compare with.</param>
    /// <returns>True when it is an equal <see cref="TextBoxSpec"/>.</returns>
    public override bool Equals(object? obj) => obj is TextBoxSpec other && Equals(other);

    /// <summary>A hash code over the three parts of the value.</summary>
    /// <returns>The hash code, which agrees with <see cref="Equals(TextBoxSpec)"/>.</returns>
    public override int GetHashCode() => HashCode.Combine(_trim, _start, _end);

    /// <summary>True when the two values trim the same edges to the same places.</summary>
    /// <param name="left">The left value.</param>
    /// <param name="right">The right value.</param>
    /// <returns>True when the two are equal.</returns>
    public static bool operator ==(TextBoxSpec left, TextBoxSpec right) => left.Equals(right);

    /// <summary>True when the two values differ.</summary>
    /// <param name="left">The left value.</param>
    /// <param name="right">The right value.</param>
    /// <returns>True when the two differ.</returns>
    public static bool operator !=(TextBoxSpec left, TextBoxSpec right) => !left.Equals(right);

    /// <summary>Writes the value the way it would be parsed, so it round-trips.</summary>
    /// <returns>The shorthand, such as <c>normal</c>, <c>trim-both</c> or <c>cap alphabetic</c>.</returns>
    public override string ToString()
    {
        string trim = _trim switch
        {
            TrimKind.Start => "trim-start",
            TrimKind.End => "trim-end",
            TrimKind.Both => "trim-both",
            _ => _start == StartEdge.Text && _end == EndEdge.Text ? "normal" : "none",
        };

        string edge = (_start, _end) switch
        {
            (StartEdge.Text, EndEdge.Text) => string.Empty,
            (StartEdge.Text, _) => "text alphabetic",
            (StartEdge.Cap, EndEdge.Text) => "cap text",
            (StartEdge.Cap, EndEdge.Alphabetic) => "cap alphabetic",
            (StartEdge.Ex, EndEdge.Text) => "ex text",
            _ => "ex alphabetic",
        };

        if (edge.Length == 0)
        {
            return trim;
        }

        // `trim-both` is what an omitted trim means, so a value that already names an edge does not
        // have to spell it out - the shorter form is the one a stylesheet would have written.
        return _trim == TrimKind.Both ? edge : trim + " " + edge;
    }

    private static bool TryTrim(string token, out TrimKind kind)
    {
        if (Is(token, "none"))
        {
            kind = TrimKind.None;
            return true;
        }

        if (Is(token, "trim-start"))
        {
            kind = TrimKind.Start;
            return true;
        }

        if (Is(token, "trim-end"))
        {
            kind = TrimKind.End;
            return true;
        }

        if (Is(token, "trim-both"))
        {
            kind = TrimKind.Both;
            return true;
        }

        kind = TrimKind.None;
        return false;
    }

    private static bool Is(string? token, string keyword) =>
        string.Equals(token, keyword, StringComparison.OrdinalIgnoreCase);
}
