using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Kolvir.Feature.Automation.Generators;

/// <summary>
/// The families of value the generated accessors can move across the wire without reflection.
/// </summary>
/// <remarks>
/// This is a closed set on purpose. A member whose type is outside it is not approximated, guessed
/// at or dropped: it is reported as <c>{"$unsupported":"TypeName"}</c> on read and refused with a
/// typed error on write, which is the only honest answer a generator that never reflects can give.
/// </remarks>
internal enum ValueFamily
{
    /// <summary>Nothing generated code can read or write. <c>Control.Tag</c> is the canonical one.</summary>
    Unsupported,

    Boolean,
    Integer,
    Number,
    String,
    Character,
    Enumeration,
    Color,
    Size,
    Point,
    Rectangle,
    Nullable,
    Union,
}

/// <summary>One enum member, by the name the compiler declared it under and the number it holds.</summary>
internal readonly record struct EnumMember(string Name, long Number);

/// <summary>
/// One type the generated code knows how to write and read, and the key its two helper methods are
/// emitted under.
/// </summary>
/// <remarks>
/// The key is an identifier fragment rather than the type's name: two types from different
/// namespaces can share a short name, and a generic union has no name of its own worth using. It is
/// derived from the type's structure, so the same type always gets the same key and one compilation
/// emits one helper per distinct type rather than one per property.
/// </remarks>
internal sealed class Conversion
{
    /// <summary>The identifier fragment: <c>Int32</c>, <c>Enum_Kolvir_Alignment</c>, â€¦</summary>
    public string Key { get; init; } = string.Empty;

    /// <summary>The C# spelling the generated code uses, fully qualified: <c>global::Kolvir.Alignment</c>.</summary>
    public string TypeDisplay { get; init; } = string.Empty;

    /// <summary>The type's own name, which <c>$unsupported</c> and the descriptor's <c>type</c> report.</summary>
    public string TypeName { get; init; } = string.Empty;

    public ValueFamily Family { get; init; }

    /// <summary>The protocol's name for the value's shape: <c>boolean</c>, <c>enum</c>, <c>union</c>, â€¦</summary>
    public string Kind { get; init; } = string.Empty;

    /// <summary>True when generated code can move a value of this type in both directions.</summary>
    public bool Supported => Family != ValueFamily.Unsupported;

    /// <summary>The value inside a <see cref="ValueFamily.Nullable"/>.</summary>
    public Conversion? Inner { get; init; }

    /// <summary>The arms of a <see cref="ValueFamily.Union"/>, in declaration order.</summary>
    public ImmutableArray<Conversion> Arms { get; init; } = ImmutableArray<Conversion>.Empty;

    /// <summary>The members of a <see cref="ValueFamily.Enumeration"/>, deduplicated by number.</summary>
    public ImmutableArray<EnumMember> Members { get; init; } = ImmutableArray<EnumMember>.Empty;

    /// <summary>The C# type of each enum member, for a <c>switch</c> arm.</summary>
    public string EnumMemberSpelling(EnumMember member) => $"{TypeDisplay}.{member.Name}";
}

/// <summary>
/// The conversions one compilation needs: one <see cref="Conversion"/> per distinct type, built on
/// demand and reused.
/// </summary>
/// <remarks>
/// Built once per generation run, in the order the accessors first ask for them, so the emitted
/// helpers are stable from one build to the next for the same source.
/// </remarks>
internal sealed class ConversionTable
{
    private const string UnionNamespace = "Kolvir";

    private readonly Dictionary<string, Conversion> _byKey = new(StringComparer.Ordinal);
    private readonly List<Conversion> _order = [];

    /// <summary>Every conversion, in the order they were first asked for.</summary>
    public IEnumerable<Conversion> All => _order;

    /// <summary>
    /// The helper key an enum type is emitted under, derivable from its metadata name so that code
    /// which knows only a name - the event argument writers know <c>Kolvir.Modifiers</c> - can name it.
    /// </summary>
    public static string EnumKeyOf(string fullName) => "Enum_" + Sanitize(fullName);

    /// <summary>A type's metadata name without the <c>global::</c> prefix, for a name-keyed match.</summary>
    /// <remarks>
    /// The same spelling <see cref="Global"/> produces, minus the prefix. It has to be this one rather
    /// than <see cref="SymbolDisplayFormat.FullyQualifiedFormat"/>, which renders the well-known types
    /// by their keyword - <c>object</c> rather than <c>System.Object</c> - and would silently stop
    /// matching every name this generator compares.
    /// </remarks>
    public static string FullNameOf(ITypeSymbol type) => Visible(Global(type));

    /// <summary>
    /// A type's name with its type arguments spelled out, which is what the helper keys are built from.
    /// </summary>
    /// <remarks>
    /// The constructed type rather than the definition, because the definition is not unique: the
    /// original definitions of <c>IReadOnlyList&lt;int&gt;</c> and <c>IReadOnlyList&lt;object&gt;</c> are
    /// both <c>IReadOnlyList&lt;T&gt;</c>, and a key built from that would make two unsupported members
    /// share one helper - which is a compile error in the generated code rather than a wrong answer,
    /// and still worth not writing.
    /// </remarks>
    public static string KeyName(ITypeSymbol type) =>
        Visible(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));

    /// <summary>
    /// The type's own name as the protocol reports it: fully qualified, without the C# prefix.
    /// </summary>
    /// <remarks>
    /// Fully qualified rather than minimally qualified, because the wire is where two types called
    /// <c>Panel</c> from different namespaces have to be told apart, and because
    /// <c>ControlAccessor.TypeName</c> is compared against the control's own
    /// <c>GetType().FullName</c> to decide whether the generated set covers it.
    /// </remarks>
    public static string FullTypeName(ITypeSymbol type) => Visible(Global(type));

    private static string Visible(string text) => text.Replace("global::", string.Empty);

    /// <summary>The <see cref="Conversion"/> for <paramref name="type"/>, building it if it is new.</summary>
    public Conversion Describe(ITypeSymbol type)
    {
        if (type is null)
        {
            throw new ArgumentNullException(nameof(type));
        }

        Conversion conversion = Build(type);

        if (_byKey.TryGetValue(conversion.Key, out Conversion? existing))
        {
            return existing;
        }

        _byKey.Add(conversion.Key, conversion);
        _order.Add(conversion);
        return conversion;
    }

    private Conversion Build(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol named)
        {
            if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T && named.TypeArguments.Length == 1)
            {
                Conversion inner = Describe(named.TypeArguments[0]);
                return new Conversion
                {
                    Key = "Nul_" + inner.Key,
                    TypeDisplay = Global(named),
                    TypeName = ShortTypeName(named),
                    Family = inner.Supported ? ValueFamily.Nullable : ValueFamily.Unsupported,
                    Kind = inner.Supported ? inner.Kind : "unsupported",
                    Inner = inner,
                };
            }

            if (IsUnion(named))
            {
                var arms = ImmutableArray.CreateBuilder<Conversion>();

                foreach (ITypeSymbol argument in named.TypeArguments)
                {
                    arms.Add(Describe(argument));
                }

                var key = new StringBuilder("Union");

                foreach (Conversion arm in arms)
                {
                    key.Append('_').Append(arm.Key);
                }

                return new Conversion
                {
                    Key = key.ToString(),
                    TypeDisplay = Global(named),
                    TypeName = ShortTypeName(named),
                    Family = arms.Any(arm => arm.Supported) ? ValueFamily.Union : ValueFamily.Unsupported,
                    Kind = arms.Any(arm => arm.Supported) ? "union" : "unsupported",
                    Arms = arms.ToImmutable(),
                };
            }
        }

        return Primitive(type);
    }

    private Conversion Primitive(ITypeSymbol type)
    {
        string? key = type.SpecialType switch
        {
            SpecialType.System_Boolean => "Bool",
            SpecialType.System_Byte => "Byte",
            SpecialType.System_SByte => "SByte",
            SpecialType.System_Int16 => "Int16",
            SpecialType.System_UInt16 => "UInt16",
            SpecialType.System_Int32 => "Int32",
            SpecialType.System_UInt32 => "UInt32",
            SpecialType.System_Int64 => "Int64",
            SpecialType.System_UInt64 => "UInt64",
            SpecialType.System_Single => "Single",
            SpecialType.System_Double => "Double",
            SpecialType.System_Decimal => "Decimal",
            SpecialType.System_Char => "Char",
            SpecialType.System_String => "String",
            _ => null,
        };

        if (key is not null)
        {
            return new Conversion
            {
                Key = key,
                TypeDisplay = Global(type),
                TypeName = ShortTypeName(type),
                Family = type.SpecialType switch
                {
                    SpecialType.System_Boolean => ValueFamily.Boolean,
                    SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal => ValueFamily.Number,
                    SpecialType.System_String => ValueFamily.String,
                    SpecialType.System_Char => ValueFamily.Character,
                    _ => ValueFamily.Integer,
                },
                Kind = type.SpecialType switch
                {
                    SpecialType.System_Boolean => "boolean",
                    SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal => "number",
                    SpecialType.System_String => "string",
                    SpecialType.System_Char => "string",
                    _ => "number",
                },
            };
        }

        if (type.TypeKind == TypeKind.Enum && type is INamedTypeSymbol enumeration)
        {
            var members = ImmutableArray.CreateBuilder<EnumMember>();
            var seen = new HashSet<long>();

            foreach (ISymbol member in enumeration.GetMembers())
            {
                if (member is IFieldSymbol { IsStatic: true, HasConstantValue: true } field
                    && field.ConstantValue is not null
                    && conversionToLong(field.ConstantValue) is { } number
                    && seen.Add(number))
                {
                    members.Add(new EnumMember(field.Name, number));
                }
            }

            return new Conversion
            {
                Key = "Enum_" + Sanitize(KeyName(enumeration)),
                TypeDisplay = Global(enumeration),
                TypeName = ShortTypeName(enumeration),
                Family = ValueFamily.Enumeration,
                Kind = "enum",
                Members = members.ToImmutable(),
            };
        }

        string fullName = FullName(type);

        string? skia = fullName switch
        {
            "SkiaSharp.SKColor" => "SKColor",
            "SkiaSharp.SKSize" => "SKSize",
            "SkiaSharp.SKPoint" => "SKPoint",
            "SkiaSharp.SKRect" => "SKRect",
            _ => null,
        };

        if (skia is not null)
        {
            return new Conversion
            {
                Key = skia,
                TypeDisplay = "global::SkiaSharp." + skia,
                TypeName = skia,
                Family = skia switch
                {
                    "SKColor" => ValueFamily.Color,
                    "SKSize" => ValueFamily.Size,
                    "SKPoint" => ValueFamily.Point,
                    _ => ValueFamily.Rectangle,
                },
                Kind = skia switch
                {
                    "SKColor" => "color",
                    "SKSize" => "size",
                    "SKPoint" => "point",
                    _ => "rect",
                },
            };
        }

        // Everything else - Thickness, Border, Font, ControlLength, object, a handler - is reported
        // rather than guessed. The key is still unique, so two unsupported members of different
        // types say so with their own names rather than sharing a placeholder.
        return new Conversion
        {
            Key = "Unsupported_" + Sanitize(KeyName(type)),
            TypeDisplay = Global(type),
            TypeName = ShortTypeName(type),
            Family = ValueFamily.Unsupported,
            Kind = "unsupported",
        };
    }

    private static long? conversionToLong(object value) => value switch
    {
        sbyte v => v,
        byte v => v,
        short v => v,
        ushort v => v,
        int v => v,
        uint v => v,
        long v => v,
        _ => null,
    };

    private static bool IsUnion(INamedTypeSymbol type)
    {
        INamedTypeSymbol definition = type.OriginalDefinition;

        return definition.Name.StartsWith("Union", StringComparison.Ordinal)
            && definition.ContainingNamespace is { } space
            && string.Equals(space.ToDisplayString(), UnionNamespace, StringComparison.Ordinal)
            && definition.TypeArguments.Length is >= 2 and <= 4;
    }

    /// <summary>
    /// The type name the protocol reports: the metadata name without the global prefix and without a
    /// generic arity marker, so it reads as a person would write it.
    /// </summary>
    internal static string ShortTypeName(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol named && IsUnionNamed(named))
        {
            // The arms rather than the bare word: a script reading `control.props list` needs to know
            // what cases "Union" has, and the generic spelling is what the application's own source
            // says.
            var text = new System.Text.StringBuilder("Union<");

            for (int index = 0; index < named.TypeArguments.Length; index++)
            {
                if (index > 0)
                {
                    text.Append(", ");
                }

                text.Append(ShortTypeName(named.TypeArguments[index]));
            }

            return text.Append('>').ToString();
        }

        return type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
    }

    private static bool IsUnionNamed(INamedTypeSymbol type) =>
        type.ContainingNamespace is { } space
        && string.Equals(space.ToDisplayString(), UnionNamespace, StringComparison.Ordinal)
        && type.OriginalDefinition.TypeArguments.Length is >= 2 and <= 4;

    /// <summary>The type's C# spelling inside generated code, which can name anything it can see.</summary>
    internal static string Global(ITypeSymbol type)
    {
        var format = new SymbolDisplayFormat(
            globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Included,
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
            genericsOptions: SymbolDisplayGenericsOptions.None,
            miscellaneousOptions: SymbolDisplayMiscellaneousOptions.None);

        if (type is INamedTypeSymbol { IsGenericType: true } generic)
        {
            var builder = new StringBuilder(generic.ConstructedFrom.ToDisplayString(format));
            builder.Append('<');

            for (int index = 0; index < generic.TypeArguments.Length; index++)
            {
                if (index > 0)
                {
                    builder.Append(", ");
                }

                builder.Append(Global(generic.TypeArguments[index]));
            }

            builder.Append('>');
            return builder.ToString();
        }

        return type.ToDisplayString(format);
    }

    private static string FullName(ITypeSymbol type) =>
        type.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            .Replace("global::", string.Empty);

    private static string Sanitize(string value)    {
        var builder = new StringBuilder(value.Length);

        foreach (char character in value)
        {
            builder.Append(char.IsLetterOrDigit(character) ? character : '_');
        }

        return builder.ToString();
    }
}
