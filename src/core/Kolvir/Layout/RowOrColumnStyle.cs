namespace Kolvir;

/// <summary>
/// Describes how a single row or column of a <see cref="TableLayoutPanel"/> is sized.
/// Mirrors the semantics of WinForms' <c>RowStyle</c>/<c>ColumnStyle</c>.
/// </summary>
/// <remarks>
/// <para>
/// A style is immutable. Its <see cref="SizeType"/> and value are <c>init</c>-only, so it is built
/// in a constructor or an object initialiser and is fixed from then on. Changing how a row is sized
/// means assigning a different style, which is what makes the assignment the one thing that can put
/// the change in front of the table: the collections it hands out lay the table out when their
/// contents change, and an in-place edit could not.
/// </para>
/// <para>
/// Immutability is also what makes value equality sound here. Two styles of the same kind are equal
/// when their <see cref="SizeType"/>, value and <see cref="Name"/> agree - and, for a row, when they
/// agree about <see cref="RowStyle.AlignBaselines"/> - and a hash cannot disagree with an
/// <c>Equals</c> computed before a mutation, because there is no mutation. A row style never equals
/// a column style with the same numbers: one is a height and the other a width, and swapping them
/// means something else.
/// </para>
/// <para>
/// This equality is the one the table uses to decide that a newly assigned sequence of styles says
/// the same thing as the current one, so a render that rebuilds its styles every time is free. A
/// style's <see cref="Name"/> is part of that comparison for the same reason the rest of it is: an
/// assignment that differs only in a name is a rename, and a comparison that did not see it would
/// drop the rename and leave every cell pointing at the old name.
/// </para>
/// <para>
/// The three kinds mean two different things depending on what the table is being asked for. When
/// it has a size - it is docked, or given a width and a height - <see cref="SizeType.Absolute"/>
/// tracks keep their pixels, <see cref="SizeType.AutoSize"/> ones fit their content and
/// <see cref="SizeType.Percent"/> ones split whatever the other two leave. When it is being sized
/// to its content, which is what an AutoSize track around it asks, every track contributes the least
/// it needs: an Absolute track its value, an AutoSize track its content and a Percent track its
/// content too, so an empty Percent track contributes nothing. A Percent track is therefore a share
/// of leftover room at arrange time and content at measure time, and never a claim on the room the
/// table was offered.
/// </para>
/// </remarks>
public class RowOrColumnStyle : IEquatable<RowOrColumnStyle>
{
    private readonly float _value;
    private readonly string? _name;

    /// <summary>
    /// Creates a style that sizes to content, the same as <see cref="AutoSize(string)"/>.
    /// </summary>
    public RowOrColumnStyle()
        : this(SizeType.AutoSize, 0f)
    {
    }

    /// <summary>Creates a style that sizes its row or column with <paramref name="sizeType"/>.</summary>
    /// <param name="sizeType">How the size is interpreted.</param>
    /// <param name="value">
    /// The pixels for <see cref="SizeType.Absolute"/>, or the percentage for
    /// <see cref="SizeType.Percent"/>. Ignored for <see cref="SizeType.AutoSize"/>.
    /// </param>
    public RowOrColumnStyle(SizeType sizeType, float value)
    {
        SizeType = sizeType;
        Value = value;
    }

    /// <summary>How the row or column decides its size.</summary>
    public SizeType SizeType { get; init; }

    /// <summary>
    /// Absolute height/width in pixels when <see cref="SizeType"/> is
    /// <see cref="SizeType.Absolute"/>, or a percentage (0-100) when it is
    /// <see cref="SizeType.Percent"/>. Ignored for <see cref="SizeType.AutoSize"/>.
    /// </summary>
    public float Value
    {
        get => _value;
        init => _value = float.IsNaN(value) ? 0f : MathF.Max(0f, value);
    }

    /// <summary>
    /// The name a <see cref="TableRowOrColumnSpec"/> can refer to this track by, or null for a track
    /// that has none. The name is trimmed when it is assigned.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A control given <c>"content"</c> as its column is placed in the first column whose
    /// <see cref="Name"/> is <c>content</c> when the table lays out - so the track can be moved,
    /// reordered, or added after the cell was written, and the cell follows. Names are compared
    /// ordinally, so <c>Content</c> and <c>content</c> are different names, and the first match wins
    /// when two tracks share one.
    /// </para>
    /// <para>
    /// The name is trimmed on assignment, and a name with whitespace inside it is stored but cannot
    /// be referenced: whitespace is what separates the two names of a range, so
    /// <c>"left header"</c> reads as a range rather than as one name. A name is therefore worth
    /// keeping to one token, which is what makes a dash - <c>"header-left"</c> - a legal character
    /// in one.
    /// </para>
    /// </remarks>
    public string? Name
    {
        get => _name;
        init => _name = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>Creates a style of a fixed size in pixels.</summary>
    /// <param name="pixels">The size, in pixels. Negative values are clamped to zero.</param>
    /// <param name="name">The name a cell can refer to this track by; null for one with no name.</param>
    /// <returns>The new style.</returns>
    public static RowOrColumnStyle Absolute(float pixels, string? name = null) =>
        new(SizeType.Absolute, pixels) { Name = name };

    /// <summary>Creates a style that takes a share of the room the other tracks leave.</summary>
    /// <remarks>
    /// The share is of the room left when the table has a size; when the table is sized to its
    /// content the track is only as big as what is in it, so an empty Percent track asks for no room
    /// at all. See <see cref="RowOrColumnStyle"/>.
    /// </remarks>
    /// <param name="percent">The share of the leftover room, from 0 to 100.</param>
    /// <param name="name">The name a cell can refer to this track by; null for one with no name.</param>
    /// <returns>The new style.</returns>
    public static RowOrColumnStyle Percent(float percent, string? name = null) =>
        new(SizeType.Percent, percent) { Name = name };

    /// <summary>Creates a style that takes the size its content asks for.</summary>
    /// <param name="name">The name a cell can refer to this track by; null for one with no name.</param>
    /// <returns>The new style.</returns>
    public static RowOrColumnStyle AutoSize(string? name = null) =>
        new(SizeType.AutoSize, 0f) { Name = name };

    /// <summary>
    /// Answers whether another style sizes its row or column exactly the same way and has the same name.
    /// </summary>
    /// <param name="other">The style to compare with.</param>
    /// <returns>
    /// True when both are the same concrete kind and agree on <see cref="SizeType"/>,
    /// <see cref="Value"/> and <see cref="Name"/>. A row style and a column style are never equal.
    /// </returns>
    /// <remarks>
    /// A derived style that carries more than a size overrides this and its hash together, because
    /// the table compares sequences of styles with this equality to decide that an assignment says
    /// nothing new - and a difference this did not see would be a difference the table dropped.
    /// <see cref="Name"/> is part of the base comparison for exactly that reason: a sequence that
    /// differs only in a name is a rename, and dropping it would leave every cell placed by name
    /// pointing at a track that no longer answers to it.
    /// </remarks>
    public virtual bool Equals(RowOrColumnStyle? other) =>
        other is not null
            && other.GetType() == GetType()
            && other.SizeType == SizeType
            && other._value == _value
            && string.Equals(other._name, _name, StringComparison.Ordinal);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as RowOrColumnStyle);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(GetType(), SizeType, _value, _name);

    /// <summary>Answers whether two styles size their row or column the same way.</summary>
    /// <param name="left">The first.</param>
    /// <param name="right">The second.</param>
    /// <returns>True when they are equal, or both are null.</returns>
    public static bool operator ==(RowOrColumnStyle? left, RowOrColumnStyle? right) =>
        left is null ? right is null : left.Equals(right);

    /// <summary>Answers whether two styles size their row or column differently.</summary>
    /// <param name="left">The first.</param>
    /// <param name="right">The second.</param>
    /// <returns>True when they are not equal.</returns>
    public static bool operator !=(RowOrColumnStyle? left, RowOrColumnStyle? right) => !(left == right);
}

/// <summary>A row definition for <see cref="TableLayoutPanel"/>.</summary>
public sealed class RowStyle : RowOrColumnStyle
{
    /// <summary>Creates a row that sizes to content, the same as <see cref="AutoSize(string)"/>.</summary>
    public RowStyle()
    {
    }

    /// <summary>Creates a row that sizes itself with <paramref name="sizeType"/>.</summary>
    /// <param name="sizeType">How the size is interpreted.</param>
    /// <param name="value">
    /// The pixels for <see cref="SizeType.Absolute"/>, or the percentage for
    /// <see cref="SizeType.Percent"/>. Ignored for <see cref="SizeType.AutoSize"/>.
    /// </param>
    public RowStyle(SizeType sizeType, float value)
        : base(sizeType, value)
    {
    }

    /// <summary>
    /// When true, the cells of this row that declare a text baseline are arranged on one shared
    /// baseline instead of each being placed at the top of its own cell. Defaults to false.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The same rule <see cref="StackPanel.AlignBaselines"/> applies to a horizontal run, applied to a
    /// table row, and the two share it: the shared baseline is the lowest of the row's own baselines,
    /// every participant moves down to meet it, and an AutoSize row grows so the moved cells still
    /// fit. A cell takes part when its box is its own size rather than one the row decides - every
    /// dock value except <see cref="DockStyle.Fill"/> and <see cref="DockStyle.Bottom"/>, whose height
    /// or top is the row's - and when it spans one row, because a cell across several rows has no
    /// single row to be aligned in.
    /// </para>
    /// <para>
    /// A row of a fixed height (<see cref="SizeType.Absolute"/> or <see cref="SizeType.Percent"/>) is
    /// not grown: its height is what the style says, so a shift can push a participant past the bottom
    /// of the row, exactly as a cell taller than a fixed row already overflows it. A row of
    /// <see cref="SizeType.AutoSize"/> is measured tall enough for the row it then arranges.
    /// </para>
    /// </remarks>
    public bool AlignBaselines { get; init; }

    /// <summary>
    /// Answers whether another style sizes its row exactly the same way, has the same name, and aligns
    /// its cells the same.
    /// </summary>
    /// <param name="other">The style to compare with.</param>
    /// <returns>
    /// True when both are row styles that agree on <see cref="RowOrColumnStyle.SizeType"/>,
    /// <see cref="RowOrColumnStyle.Value"/>, <see cref="RowOrColumnStyle.Name"/> and
    /// <see cref="AlignBaselines"/>.
    /// </returns>
    public override bool Equals(RowOrColumnStyle? other) =>
        other is RowStyle row && base.Equals(other) && row.AlignBaselines == AlignBaselines;

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(base.GetHashCode(), AlignBaselines);

    /// <summary>Creates a row of a fixed height in pixels.</summary>
    /// <param name="pixels">The height, in pixels. Negative values are clamped to zero.</param>
    /// <param name="name">The name a cell can refer to this row by; null for one with no name.</param>
    /// <returns>The new row style.</returns>
    public static new RowStyle Absolute(float pixels, string? name = null) =>
        new(SizeType.Absolute, pixels) { Name = name };

    /// <summary>
    /// Creates a row that takes a share of the room the other rows leave, and only its content when
    /// the table is sized to its content.
    /// </summary>
    /// <param name="percent">The share of the leftover height, from 0 to 100.</param>
    /// <param name="name">The name a cell can refer to this row by; null for one with no name.</param>
    /// <returns>The new row style.</returns>
    public static new RowStyle Percent(float percent, string? name = null) =>
        new(SizeType.Percent, percent) { Name = name };

    /// <summary>Creates a row that takes the height its content asks for.</summary>
    /// <param name="name">The name a cell can refer to this row by; null for one with no name.</param>
    /// <returns>The new row style.</returns>
    public static new RowStyle AutoSize(string? name = null) =>
        new(SizeType.AutoSize, 0f) { Name = name };
}

/// <summary>A column definition for <see cref="TableLayoutPanel"/>.</summary>
public sealed class ColumnStyle : RowOrColumnStyle
{
    /// <summary>Creates a column that sizes to content, the same as <see cref="AutoSize(string)"/>.</summary>
    public ColumnStyle()
    {
    }

    /// <summary>Creates a column that sizes itself with <paramref name="sizeType"/>.</summary>
    /// <param name="sizeType">How the size is interpreted.</param>
    /// <param name="value">
    /// The pixels for <see cref="SizeType.Absolute"/>, or the percentage for
    /// <see cref="SizeType.Percent"/>. Ignored for <see cref="SizeType.AutoSize"/>.
    /// </param>
    public ColumnStyle(SizeType sizeType, float value)
        : base(sizeType, value)
    {
    }

    /// <summary>Creates a column of a fixed width in pixels.</summary>
    /// <param name="pixels">The width, in pixels. Negative values are clamped to zero.</param>
    /// <param name="name">The name a cell can refer to this column by; null for one with no name.</param>
    /// <returns>The new column style.</returns>
    public static new ColumnStyle Absolute(float pixels, string? name = null) =>
        new(SizeType.Absolute, pixels) { Name = name };

    /// <summary>
    /// Creates a column that takes a share of the room the other columns leave, and only its content
    /// when the table is sized to its content.
    /// </summary>
    /// <param name="percent">The share of the leftover width, from 0 to 100.</param>
    /// <param name="name">The name a cell can refer to this column by; null for one with no name.</param>
    /// <returns>The new column style.</returns>
    public static new ColumnStyle Percent(float percent, string? name = null) =>
        new(SizeType.Percent, percent) { Name = name };

    /// <summary>Creates a column that takes the width its content asks for.</summary>
    /// <param name="name">The name a cell can refer to this column by; null for one with no name.</param>
    /// <returns>The new column style.</returns>
    public static new ColumnStyle AutoSize(string? name = null) =>
        new(SizeType.AutoSize, 0f) { Name = name };
}
