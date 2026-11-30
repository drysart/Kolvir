using System.Globalization;

namespace Kolvir;

/// <summary>What a <see cref="TableRowOrColumnSpec"/> names.</summary>
public enum TableRowOrColumnSpecKind
{
    /// <summary>A position in the sequence, the way every cell was given one before.</summary>
    Index = 0,

    /// <summary>The first track whose <see cref="RowOrColumnStyle.Name"/> matches, read at layout time.</summary>
    Name = 1,

    /// <summary>Two names: the track the first one names, through the track the second one names.</summary>
    Range = 2,

    /// <summary>
    /// Text that could not be parsed. It behaves exactly as track 0 does, and keeps a kind of its own
    /// so a value that never was a cell can still be told apart from one that was.
    /// </summary>
    Invalid = 3,
}

/// <summary>
/// The row or column a control occupies in a <see cref="TableLayoutPanel"/>: a position in the
/// sequence, the name of a track, or two names meaning the run from one through the other.
/// </summary>
/// <remarks>
/// <para>
/// A number is what it always was - <c>control.TableRow = 2</c> is the third row - and the names this
/// type adds are how a cell says what it belongs to rather than where it happened to be. The name is
/// resolved against the styles the table has when it lays out, so reordering them, inserting a track
/// above a named one, or adding a track that was named before it existed moves the control with no
/// further assignment:
/// </para>
/// <code>
/// control.TableColumn = 2;                  // the third column, as before
/// control.TableColumn = "content";          // whichever column is named content when the table lays out
/// control.TableColumn = "header content";   // from the header track through the content track
/// control.TableColumn = "header-left";      // a dash is part of the name, not a separator
/// control.TableColumn = "a b c";            // Invalid: three tokens, laid out as track 0
/// </code>
/// <para>
/// Text is trimmed and split on whitespace, so one token is a name and two are a range from the first
/// to the second. Whitespace rather than a dash separates them on purpose - a dash stays legal inside
/// a name - and the price is that a name containing whitespace cannot be referenced: a track named
/// <c>"left header"</c> exists and can be sized, but no spec can name it.
/// </para>
/// <para>
/// A name is matched ordinally, against <see cref="RowOrColumnStyle.Name"/> in the order the styles
/// are declared, so the first track with a given name wins and a duplicate later in the list is never
/// reached. A name no style has yet, a range whose either end is missing, and an invalid spec all
/// resolve to track 0 for that pass and are asked again on the next one - so a name that is added
/// later starts working without the assignment being repeated, and nothing throws or sticks.
/// </para>
/// <para>
/// <see cref="Resolve{T}"/> is a pure function of the styles it is handed: it answers which track and
/// how many tracks, and a position past the last track is the table's to clamp when it arranges the
/// cell, exactly as it has always clamped one. Reading a spec back as a number gives the index for an
/// index spec and <c>-1</c> for everything else, so a name can never pass for a position by accident.
/// </para>
/// </remarks>
public readonly record struct TableRowOrColumnSpec
{
    private readonly TableRowOrColumnSpecKind _kind;
    private readonly int _index;
    private readonly string? _name;
    private readonly string? _endName;

    private TableRowOrColumnSpec(TableRowOrColumnSpecKind kind, int index, string? name, string? endName)
    {
        _kind = kind;
        _index = index;
        _name = name;
        _endName = endName;
    }

    /// <summary>Creates a spec for the track at <paramref name="index"/>. Prefer <see cref="At"/> and the conversions.</summary>
    /// <param name="index">The position in the sequence. Negative values are clamped to zero.</param>
    public TableRowOrColumnSpec(int index)
        : this(TableRowOrColumnSpecKind.Index, Math.Max(0, index), null, null)
    {
    }

    /// <summary>The value that parse failures produce. Behaves as track 0.</summary>
    public static TableRowOrColumnSpec Invalid { get; } = new(TableRowOrColumnSpecKind.Invalid, 0, null, null);

    /// <summary>What this spec names.</summary>
    public TableRowOrColumnSpecKind Kind => _kind;

    /// <summary>
    /// The position stored in an <see cref="TableRowOrColumnSpecKind.Index"/> spec: meaningful for that
    /// kind only, and zero for every other one.
    /// </summary>
    /// <remarks>
    /// A name or a range does not know where it will land until there are styles to look it up in, so
    /// there is nothing to report here for one - <see cref="Resolve{T}"/> is what answers the track,
    /// against the styles it is handed.
    /// </remarks>
    public int Index => _index;

    /// <summary>The name of a name or a range, and null for every other kind.</summary>
    public string? Name => _name;

    /// <summary>The second name of a range, and null for every other kind.</summary>
    public string? EndName => _endName;

    /// <summary>True unless the value came from text that could not be parsed.</summary>
    public bool IsValid => _kind != TableRowOrColumnSpecKind.Invalid;

    /// <summary>True for a position in the sequence.</summary>
    public bool IsIndex => _kind == TableRowOrColumnSpecKind.Index;

    /// <summary>True for one track named by a style.</summary>
    public bool IsName => _kind == TableRowOrColumnSpecKind.Name;

    /// <summary>True for two names, meaning the tracks from one through the other.</summary>
    public bool IsRange => _kind == TableRowOrColumnSpecKind.Range;

    /// <summary>A position in the sequence. Negative values are clamped to zero.</summary>
    /// <param name="index">The position.</param>
    public static TableRowOrColumnSpec At(int index) => new(index);

    /// <summary>A track named by a style, resolved when the table lays out.</summary>
    /// <param name="name">
    /// The name, trimmed. Null, empty, or text containing whitespace is <see cref="Invalid"/>, because
    /// a name is one token: whitespace is what separates the two names of a range.
    /// </param>
    public static TableRowOrColumnSpec Named(string? name) =>
        Token(name) is { } trimmed
            ? new(TableRowOrColumnSpecKind.Name, 0, trimmed, null)
            : Invalid;

    /// <summary>A run of tracks, from the one named <paramref name="start"/> through the one named <paramref name="end"/>.</summary>
    /// <param name="start">The name of the first track, trimmed.</param>
    /// <param name="end">The name of the last track, trimmed.</param>
    /// <remarks>
    /// Both names are resolved separately at layout time. An end that comes out on or before the
    /// start is one track - a range is never a negative span - and an end that does not exist yet is
    /// the whole spec resolving to track 0 until it does.
    /// </remarks>
    public static TableRowOrColumnSpec Range(string? start, string? end) =>
        Token(start) is { } first && Token(end) is { } last
            ? new(TableRowOrColumnSpecKind.Range, 0, first, last)
            : Invalid;

    /// <summary>
    /// Reads a position, a name, or two names, returning <see cref="Invalid"/> for anything else
    /// rather than throwing.
    /// </summary>
    /// <param name="text">The text to read. Null, empty or whitespace is invalid.</param>
    /// <remarks>
    /// <para>
    /// The text is trimmed and split on whitespace: one token is a name, two are a range from the
    /// first to the second, and three or more are invalid. A single token of digits is the exception,
    /// and is read as the position it spells, because that is the one form
    /// <see cref="ToString"/> writes an index in and the pattern requires the two to agree - so text
    /// of digits alone always means a position, and a track with a numeric name has to be named with
    /// <see cref="Named"/> instead.
    /// </para>
    /// <para>
    /// The separator is whitespace rather than a dash so that <c>"header-left"</c> is a name, which
    /// is why a name containing whitespace cannot be written here at all.
    /// </para>
    /// </remarks>
    public static TableRowOrColumnSpec Parse(string? text) => TryParse(text, out var value) ? value : Invalid;

    /// <summary>Reads a value, reporting whether the text could be understood.</summary>
    /// <param name="text">The text to read.</param>
    /// <param name="value">The value read, or <see cref="Invalid"/>.</param>
    public static bool TryParse(string? text, out TableRowOrColumnSpec value)
    {
        value = Invalid;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        switch (tokens.Length)
        {
            case 1:
                value = Single(tokens[0]);
                return value.IsValid;

            case 2:
                value = Range(tokens[0], tokens[1]);
                return value.IsValid;

            default:
                return false;
        }
    }

    /// <summary>
    /// The track this spec names, and how many tracks it covers, resolved against
    /// <paramref name="styles"/> as they are now.
    /// </summary>
    /// <param name="styles">The row or column styles the table currently has, in order.</param>
    /// <returns>
    /// The first track and a count of at least one: one for a position, a name or an invalid spec,
    /// and the distance from the start through the end for a range. An unresolved or invalid spec
    /// answers track 0, which is what lets a name that does not exist yet start working the moment a
    /// style with that name is added.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Nothing here changes: the answer is a function of the spec and the styles alone, so it is
    /// worked out again on every layout pass rather than remembered from the first one.
    /// </para>
    /// <para>
    /// A position is answered as it was given rather than clamped into
    /// <paramref name="styles"/>, because a table with no declared styles counts the tracks its
    /// children ask for - asking here and clamping would collapse every one of those cells onto the
    /// first track. The table clamps a cell past its last track when it arranges it, which is where
    /// that has always happened.
    /// </para>
    /// </remarks>
    public (int Index, int Count) Resolve<T>(IList<T> styles)
        where T : RowOrColumnStyle
    {
        ArgumentNullException.ThrowIfNull(styles);

        switch (_kind)
        {
            case TableRowOrColumnSpecKind.Index:
                return (_index, 1);

            case TableRowOrColumnSpecKind.Name:
            {
                int found = IndexOfName(styles, _name!);
                return found < 0 ? (0, 1) : (found, 1);
            }

            case TableRowOrColumnSpecKind.Range:
            {
                int first = IndexOfName(styles, _name!);
                int end = IndexOfName(styles, _endName!);

                if (first < 0 || end < 0)
                {
                    return (0, 1);
                }

                return (first, end > first ? end - first + 1 : 1);
            }

            default:
                return (0, 1);
        }
    }

    /// <summary>
    /// Writes the value the way it would be parsed: a position as its number, a name as the name, a
    /// range as its two names, and an invalid value as the empty string - which is the one text that
    /// reads back as invalid rather than as a name.
    /// </summary>
    public override string ToString() => _kind switch
    {
        TableRowOrColumnSpecKind.Index => _index.ToString(CultureInfo.InvariantCulture),
        TableRowOrColumnSpecKind.Name => _name!,
        TableRowOrColumnSpecKind.Range => _name + " " + _endName,
        _ => string.Empty,
    };

    /// <summary>The same track with its range end dropped, which is what an explicit span replaces.</summary>
    internal TableRowOrColumnSpec WithoutEnd() =>
        _kind == TableRowOrColumnSpecKind.Range
            ? new(TableRowOrColumnSpecKind.Name, 0, _name, null)
            : this;

    /// <summary>A position in the sequence.</summary>
    /// <param name="index">The position.</param>
    public static implicit operator TableRowOrColumnSpec(int index) => At(index);

    /// <summary>Text, read with <see cref="Parse"/>: an unreadable value becomes <see cref="Invalid"/>.</summary>
    /// <param name="text">The text to read.</param>
    public static implicit operator TableRowOrColumnSpec(string? text) => Parse(text);

    /// <summary>
    /// The position, for an index spec only: anything else is <c>-1</c>, so a name can never pass for
    /// an index by accident. Resolve the spec against the styles to find out where a name landed.
    /// </summary>
    /// <param name="spec">The spec to read.</param>
    public static implicit operator int(TableRowOrColumnSpec spec) => spec.IsIndex ? spec._index : -1;

    private static TableRowOrColumnSpec Single(string token)
    {
        if (IsDigits(token))
        {
            return int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                ? At(index)
                : Invalid;
        }

        return Named(token);
    }

    private static bool IsDigits(string token)
    {
        foreach (var character in token)
        {
            if (character is < '0' or > '9')
            {
                return false;
            }
        }

        return token.Length > 0;
    }

    private static string? Token(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var trimmed = text.Trim();

        foreach (var character in trimmed)
        {
            if (char.IsWhiteSpace(character))
            {
                return null;
            }
        }

        return trimmed;
    }

    private static int IndexOfName<T>(IList<T> styles, string name)
        where T : RowOrColumnStyle
    {
        for (int i = 0; i < styles.Count; i++)
        {
            if (string.Equals(styles[i].Name, name, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }
}
