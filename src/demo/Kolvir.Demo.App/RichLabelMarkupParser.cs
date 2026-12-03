using System.Text;
using Kolvir;

namespace Kolvir.Demo;

/// <summary>One run of the markup page's preview: its text, and the styles in force where it appears.</summary>
/// <param name="Text">The characters the run carries, with escapes already resolved.</param>
/// <param name="Bold">Whether the run is inside a <c>&lt;b&gt;</c>.</param>
/// <param name="Italic">Whether the run is inside an <c>&lt;i&gt;</c>.</param>
/// <param name="Underline">Whether the run is inside a <c>&lt;u&gt;</c>.</param>
/// <param name="Shift">How far the run is moved from the baseline, or null for the plain baseline.</param>
/// <remarks>
/// A run is what a <see cref="TextSpan"/> can carry: text, the three styles the label derives from
/// its own font, and the vertical placement a <c>&lt;sup&gt;</c> or <c>&lt;sub&gt;</c> asks for. Colour
/// is the label's, not a span's, so the grammar has no tag for it. This type is deliberately not a
/// <c>VTextSpan</c>: the parser describes what the text says, and the page decides which node class
/// says it.
/// </remarks>
internal readonly record struct MarkupSpan(
    string Text,
    bool Bold,
    bool Italic,
    bool Underline,
    VerticalShift? Shift = null);

/// <summary>
/// Turns the markup typed into the demo's text box into the runs a rich label is made of.
/// </summary>
/// <remarks>
/// <para>
/// The grammar is deliberately small, and every run of it maps onto something a <see cref="TextSpan"/>
/// can express:
/// </para>
/// <list type="bullet">
/// <item><description><c>&lt;b&gt;</c>, <c>&lt;i&gt;</c> and <c>&lt;u&gt;</c> add a style until their closing tag;</description></item>
/// <item><description><c>&lt;sup&gt;</c> raises a run and <c>&lt;sub&gt;</c> lowers one, in the run's own ex units, until their closing tag;</description></item>
/// <item><description>the tags nest, and the styles combine, so <c>&lt;b&gt;a&lt;i&gt;b&lt;/i&gt;&lt;/b&gt;</c> is one bold run and one bold, italic run;</description></item>
/// <item><description><c>&amp;lt;</c> is the one escape: it stands for a literal <c>&lt;</c>;</description></item>
/// <item><description>an unclosed tag applies to the end of the text;</description></item>
/// <item><description>a stray closing tag, an unknown tag and a malformed one are all literal text.</description></item>
/// </list>
/// <para>
/// The function is total: it runs on every keystroke, over whatever is in the box, so no input can
/// make it throw. It makes one pass, a list, and - only if there is text - a string per run. Matching a
/// tag is a character comparison rather than a substring or a regular expression, which is what keeps a
/// long malformed input from allocating as it scans.
/// </para>
/// </remarks>
internal static class RichLabelMarkup
{
    /// <summary>How far <c>&lt;sup&gt;</c> raises a run: three quarters of its x-height.</summary>
    private static VerticalShift Superscript => VerticalShift.Ex(0.75f);

    /// <summary>How far <c>&lt;sub&gt;</c> lowers a run: a third of an x-height.</summary>
    private static VerticalShift Subscript => VerticalShift.Ex(-0.35f);

    /// <summary>The tags the grammar knows.</summary>
    private enum Tag
    {
        Bold,
        Italic,
        Underline,
        Superscript,
        Subscript,
    }

    /// <summary>Parses <paramref name="markup"/> into runs, in the order they should be laid out.</summary>
    /// <param name="markup">The text to parse; null and empty produce no runs.</param>
    /// <returns>
    /// The runs, in order, or an empty list. A run is never empty, so the list carries no run for a tag
    /// that sits between two others with no text around it.
    /// </returns>
    internal static IReadOnlyList<MarkupSpan> Parse(string? markup)
    {
        if (string.IsNullOrEmpty(markup))
        {
            return [];
        }

        var spans = new List<MarkupSpan>();
        var run = new StringBuilder(markup.Length);
        bool bold = false;
        bool italic = false;
        bool underline = false;
        Tag? script = null;

        // A tag that changes the styles ends the run that was in force before it, so the run that
        // ends and the one that begins carry the styles they were written under.
        void Flush()
        {
            if (run.Length == 0)
            {
                return;
            }

            spans.Add(new MarkupSpan(
                run.ToString(),
                bold,
                italic,
                underline,
                script switch
                {
                    Tag.Superscript => Superscript,
                    Tag.Subscript => Subscript,
                    _ => null,
                }));
            run.Clear();
        }

        bool InForce(Tag tag) => tag switch
        {
            Tag.Bold => bold,
            Tag.Italic => italic,
            Tag.Underline => underline,
            Tag.Superscript => script == Tag.Superscript,
            _ => script == Tag.Subscript,
        };

        void Set(Tag tag, bool value)
        {
            switch (tag)
            {
                case Tag.Bold:
                    bold = value;
                    break;
                case Tag.Italic:
                    italic = value;
                    break;
                case Tag.Underline:
                    underline = value;
                    break;
                default:
                    // The two script tags are one state rather than two flags: an open one is the
                    // placement in force, and closing either returns the run to the baseline.
                    script = value ? tag : null;
                    break;
            }
        }

        for (int index = 0; index < markup.Length; index++)
        {
            var rest = markup.AsSpan(index);

            if (rest[0] == '<' && TryTag(rest, out var tag, out bool closing, out int length))
            {
                // A closing tag with nothing to close is literal text, not an error: the box is being
                // typed into, and a half-typed pair spends a moment in exactly that state.
                if (closing && !InForce(tag))
                {
                    run.Append(rest[..length]);
                }
                else
                {
                    Flush();
                    Set(tag, !closing);
                }

                index += length - 1;
                continue;
            }

            if (rest[0] == '&' && rest.StartsWith("&lt;", StringComparison.Ordinal))
            {
                run.Append('<');
                index += 3;
                continue;
            }

            // Everything else - including a '<' or '&' that starts nothing recognised - is text.
            run.Append(rest[0]);
        }

        Flush();
        return spans;
    }

    /// <summary>Recognises one of the grammar's tags at the start of <paramref name="rest"/>.</summary>
    /// <param name="rest">The unparsed text, starting at a <c>&lt;</c>.</param>
    /// <param name="tag">The tag, or the default when there is none.</param>
    /// <param name="closing">Whether the tag closes a style rather than opening one.</param>
    /// <param name="length">How many characters the tag occupies, or zero when there is no tag.</param>
    /// <returns>True when <paramref name="rest"/> begins with a well-formed tag this parser knows.</returns>
    /// <remarks>
    /// Tags are lower case and take no arguments: <c>&lt;B&gt;</c>, <c>&lt;b &gt;</c> and
    /// <c>&lt;bold&gt;</c> are all unknown, and unknown tags are literal by design - the page shows
    /// what the user typed rather than silently eating it. Matching characters directly rather than
    /// with a substring or a regular expression is what lets a long malformed input scan without
    /// allocating.
    /// </remarks>
    private static bool TryTag(ReadOnlySpan<char> rest, out Tag tag, out bool closing, out int length)
    {
        tag = default;
        closing = false;
        length = 0;

        if (rest.Length >= 3 && rest[0] == '<' && rest[2] == '>')
        {
            if (rest[1] is 'b' or 'i' or 'u')
            {
                tag = rest[1] switch
                {
                    'b' => Tag.Bold,
                    'i' => Tag.Italic,
                    _ => Tag.Underline,
                };

                length = 3;
                return true;
            }

            return false;
        }

        if (rest.Length >= 4 && rest[0] == '<' && rest[1] == '/' && rest[3] == '>')
        {
            if (rest[2] is 'b' or 'i' or 'u')
            {
                tag = rest[2] switch
                {
                    'b' => Tag.Bold,
                    'i' => Tag.Italic,
                    _ => Tag.Underline,
                };

                closing = true;
                length = 4;
                return true;
            }

            return false;
        }

        if (rest.Length >= 5 && rest[0] == '<' && rest[1] == 's' && rest[4] == '>')
        {
            if (TryScript(rest[2], rest[3], out tag))
            {
                length = 5;
                return true;
            }

            return false;
        }

        if (rest.Length >= 6 && rest[0] == '<' && rest[1] == '/' && rest[2] == 's' && rest[5] == '>')
        {
            if (TryScript(rest[3], rest[4], out tag))
            {
                closing = true;
                length = 6;
                return true;
            }
        }

        return false;
    }

    /// <summary>Recognises <c>up</c> or <c>ub</c> as the tail of a script tag.</summary>
    /// <param name="second">The character after <c>s</c>.</param>
    /// <param name="third">The character after that.</param>
    /// <param name="tag">The tag, when the two characters name one.</param>
    /// <returns>True when the characters name a script tag.</returns>
    private static bool TryScript(char second, char third, out Tag tag)
    {
        if (second == 'u' && third == 'p')
        {
            tag = Tag.Superscript;
            return true;
        }

        if (second == 'u' && third == 'b')
        {
            tag = Tag.Subscript;
            return true;
        }

        tag = default;
        return false;
    }
}
