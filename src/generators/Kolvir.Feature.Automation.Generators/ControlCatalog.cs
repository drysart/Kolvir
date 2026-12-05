using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Kolvir.Feature.Automation.Generators;

/// <summary>One property an accessor knows how to read, write, or both.</summary>
internal sealed record PropertyModel(
    string Name,
    string DeclaredTypeName,
    Conversion Conversion,
    bool Readable,
    bool Writable);

/// <summary>
/// One event an accessor can subscribe to: the pair of methods the control exposes for it, and what
/// the handler is called with.
/// </summary>
/// <remarks>
/// Kolvir does not use C# <c>event</c> members: a control exposes <c>AddMouseDownHandler</c> and
/// <c>RemoveMouseDownHandler</c> and hands back an <see cref="System.IDisposable"/>. The generator
/// references those two methods directly, which is why subscribing is a compile-time call and not a
/// member lookup.
/// </remarks>
internal sealed record EventModel(
    string Name,
    string AddMethod,
    string RemoveMethod,
    ImmutableArray<IParameterSymbol> Parameters);

/// <summary>Every property and event one control type's accessor covers, merged up its base chain.</summary>
internal sealed record ControlModel(
    INamedTypeSymbol Type,
    string AccessorName,
    string TypeDisplay,
    string TypeName,
    int Depth,
    ImmutableArray<PropertyModel> Properties,
    ImmutableArray<EventModel> Events);

/// <summary>
/// Every control type a compilation can see, with the surface each one answers with.
/// </summary>
/// <remarks>
/// <para>
/// <b>Both halves of the compilation are walked.</b> A control an application declares is in its own
/// source; <c>Panel</c>, <c>TextBox</c>, <c>VirtualList</c> and the rest of the library's controls are
/// metadata symbols in a referenced assembly. A generator that only read the application's own source
/// would cover almost nothing useful, so this walks <see cref="Compilation.References"/> as well and
/// takes one pass over each referenced assembly that can name <c>Kolvir.Control</c>.
/// </para>
/// <para>
/// <b>The narrowing is complete rather than heuristic.</b> An assembly can only declare a type
/// derived from <c>Kolvir.Control</c> if it can name <c>Kolvir.Control</c>, so it has to reference the
/// assembly that declares it. That is what keeps the walk off the twenty thousand types a compilation
/// otherwise sees, and it is measured: the counts and the elapsed time are written into the generated
/// file's header, so the cost of walking metadata is a number rather than an adjective.
/// </para>
/// <para>
/// Types are deduplicated by symbol identity, because the same type is reachable through more than
/// one reference path in a real application graph, and sorted coherently so one compilation always
/// writes the same file.
/// </para>
/// </remarks>
internal sealed class ControlCatalog
{
    private const string ControlTypeName = "Kolvir.Control";

    private ControlCatalog(ImmutableArray<ControlModel> controls, int assembliesWalked, int typesWalked)
    {
        Controls = controls;
        AssembliesWalked = assembliesWalked;
        TypesWalked = typesWalked;
    }

    /// <summary>The covered types, most-derived first: a <c>Panel</c> before a <c>Control</c>.</summary>
    public ImmutableArray<ControlModel> Controls { get; }

    /// <summary>How many assemblies the narrowing left, which is the cost of the walk.</summary>
    public int AssembliesWalked { get; }

    /// <summary>How many types those assemblies declare, whether or not they were controls.</summary>
    public int TypesWalked { get; }

    /// <summary>A catalog with no control in it, which is what a compilation without Kolvir gets.</summary>
    public static ControlCatalog Empty { get; } = new(ImmutableArray<ControlModel>.Empty, 0, 0);

    /// <summary>Walks <paramref name="compilation"/> and builds the accessor surface for every control.</summary>
    /// <param name="compilation">The compilation being generated for.</param>
    /// <param name="conversions">The conversions the emitted code needs, filled in as types are met.</param>
    /// <param name="allowlist">
    /// Namespaces the application limited generation to, or empty for everything. A type is kept when
    /// its namespace equals an entry or sits beneath one, so <c>MyApp</c> keeps <c>MyApp.Controls</c>
    /// and leaves the library's own types out.
    /// </param>
    /// <param name="cancellationToken">Cancels the walk.</param>
    public static ControlCatalog Build(
        Compilation compilation,
        ConversionTable conversions,
        ImmutableArray<string> allowlist,
        CancellationToken cancellationToken)
    {
        INamedTypeSymbol? control = compilation.GetTypeByMetadataName(ControlTypeName);

        if (control is null)
        {
            return Empty;
        }

        var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var found = new List<INamedTypeSymbol>();
        var scan = new Scan();

        foreach (INamedTypeSymbol type in Types(compilation, control, cancellationToken, scan))
        {
            if (Eligible(type, control, compilation) && seen.Add(type))
            {
                found.Add(type);
            }
        }

        var models = ImmutableArray.CreateBuilder<ControlModel>();

        foreach (INamedTypeSymbol type in found)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (Allowed(type, allowlist))
            {
                models.Add(Describe(type, control, conversions));
            }
        }

        // The floor is Control itself, so it is always present whatever the application declared. An
        // allowlist that excluded it would otherwise leave a generated set with no fallback, which is
        // the one thing this design must not produce.
        if (!models.Any(model => SymbolEqualityComparer.Default.Equals(model.Type, control)))
        {
            models.Add(Describe(control, control, conversions));
        }

        // Most-derived first is what makes the dispatch correct: an arm written above its base is the
        // arm that wins. Ties are broken by name so the file is identical from one build to the next.
        models.Sort(static (left, right) =>
        {
            int byDepth = right.Depth.CompareTo(left.Depth);

            return byDepth != 0
                ? byDepth
                : string.CompareOrdinal(left.TypeName, right.TypeName);
        });

        return new ControlCatalog(models.ToImmutable(), scan.Assemblies, scan.Types);
    }

    private sealed class Scan
    {
        public int Assemblies;
        public int Types;
    }

    private static IEnumerable<INamedTypeSymbol> Types(
        Compilation compilation,
        INamedTypeSymbol control,
        CancellationToken cancellationToken,
        Scan scan)
    {
        var references = new List<IAssemblySymbol>();
        var seenAssemblies = new HashSet<IAssemblySymbol>(SymbolEqualityComparer.Default);

        if (seenAssemblies.Add(compilation.Assembly))
        {
            references.Add(compilation.Assembly);
        }

        // The assembly that declares Kolvir.Control is always walked: it does not reference itself, so
        // the "can name the control" test below would otherwise exclude the one assembly that declares
        // every control the library ships.
        if (seenAssemblies.Add(control.ContainingAssembly))
        {
            references.Add(control.ContainingAssembly);
        }

        foreach (MetadataReference reference in compilation.References)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (compilation.GetAssemblyOrModuleSymbol(reference) is not IAssemblySymbol assembly)
            {
                continue;
            }

            if (!seenAssemblies.Add(assembly) || !References(assembly, control.ContainingAssembly))
            {
                continue;
            }

            references.Add(assembly);
        }

        foreach (IAssemblySymbol assembly in references)
        {
            scan.Assemblies++;

            foreach (INamedTypeSymbol type in Walk(assembly.GlobalNamespace, cancellationToken))
            {
                scan.Types++;
                yield return type;
            }
        }
    }

    /// <summary>Every type in a namespace or type, nested ones included.</summary>
    private static IEnumerable<INamedTypeSymbol> Walk(INamespaceOrTypeSymbol root, CancellationToken cancellationToken)
    {
        foreach (ISymbol member in root.GetMembers())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (member is INamespaceSymbol space)
            {
                foreach (INamedTypeSymbol nested in Walk(space, cancellationToken))
                {
                    yield return nested;
                }
            }
            else if (member is INamedTypeSymbol type)
            {
                yield return type;

                foreach (INamedTypeSymbol nested in Walk(type, cancellationToken))
                {
                    yield return nested;
                }
            }
        }
    }

    private static bool References(IAssemblySymbol assembly, IAssemblySymbol referenced) =>
        assembly.Modules.Any(module =>
            module.ReferencedAssemblySymbols.Any(candidate => SymbolEqualityComparer.Default.Equals(candidate, referenced)));

    /// <summary>
    /// Whether a type can be covered: concrete, non-generic, derived from <c>Control</c>, and
    /// nameable from the generated code.
    /// </summary>
    private static bool Eligible(INamedTypeSymbol type, INamedTypeSymbol control, Compilation compilation) =>
        type.TypeKind == TypeKind.Class
        && !type.IsAbstract
        && type.Arity == 0
        && Derives(type, control)
        && Accessible(type, compilation);

    private static bool Accessible(INamedTypeSymbol type, Compilation compilation) =>
        type.DeclaredAccessibility == Accessibility.Public
        || (type.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedOrInternal
            && SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.Assembly));

    private static bool Derives(INamedTypeSymbol type, INamedTypeSymbol control)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, control))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Allowed(INamedTypeSymbol type, ImmutableArray<string> allowlist)
    {
        if (allowlist.IsDefaultOrEmpty)
        {
            return true;
        }

        string space = type.ContainingNamespace.ToDisplayString();

        foreach (string entry in allowlist)
        {
            if (string.Equals(space, entry, StringComparison.Ordinal)
                || space.StartsWith(entry + ".", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static ControlModel Describe(
        INamedTypeSymbol type,
        INamedTypeSymbol control,
        ConversionTable conversions)
    {
        var properties = ImmutableArray.CreateBuilder<PropertyModel>();
        var events = ImmutableArray.CreateBuilder<EventModel>();
        var propertyNames = new HashSet<string>(StringComparer.Ordinal);
        var eventNames = new HashSet<string>(StringComparer.Ordinal);
        int depth = 0;

        for (INamedTypeSymbol? current = type; current is not null && Derives(current, control); current = current.BaseType)
        {
            depth++;

            foreach (ISymbol member in current.GetMembers())
            {
                if (member is IPropertySymbol property)
                {
                    PropertyModel? model = Read(property, conversions);

                    // Most-derived first, so a `new` declaration hides the member it replaces rather
                    // than sitting beside it: the first name seen is the one that survives.
                    if (model is not null && propertyNames.Add(model.Name))
                    {
                        properties.Add(model);
                    }
                }
                else if (member is IMethodSymbol method)
                {
                    EventModel? model = ReadEvent(method, current);

                    if (model is not null && eventNames.Add(model.Name))
                    {
                        events.Add(model);
                    }
                }
            }

            if (SymbolEqualityComparer.Default.Equals(current, control))
            {
                break;
            }
        }

        // The descriptor table is stable in a way a walk of the symbol table is not: sorted by name,
        // so `control.props list` answers in the same order from one build to the next.
        properties.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
        events.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));

        return new ControlModel(
            type,
            AccessorName(type),
            ConversionTable.Global(type),
            ConversionTable.FullTypeName(type),
            depth,
            properties.ToImmutable(),
            events.ToImmutable());
    }

    private static PropertyModel? Read(IPropertySymbol property, ConversionTable conversions)
    {
        if (property.IsStatic
            || property.IsIndexer
            || property.Parameters.Length != 0
            || property.DeclaredAccessibility != Accessibility.Public
            || property.GetMethod is not { DeclaredAccessibility: Accessibility.Public })
        {
            // A write-only property, an indexer and a non-public member are all excluded: the first
            // has nothing to read, the second is addressed by an argument rather than by a name, and
            // the third is not part of the surface an application can use.
            return null;
        }

        if (IsObsolete(property))
        {
            return null;
        }

        bool writable = property.SetMethod is { DeclaredAccessibility: Accessibility.Public };

        return new PropertyModel(
            property.Name,
            ConversionTable.ShortTypeName(property.Type),
            conversions.Describe(property.Type),
            Readable: true,
            writable);
    }

    private static EventModel? ReadEvent(IMethodSymbol method, INamedTypeSymbol owner)
    {
        if (method.MethodKind != MethodKind.Ordinary
            || method.IsStatic
            || method.DeclaredAccessibility != Accessibility.Public
            || method.Parameters.Length != 1
            || !method.Name.StartsWith("Add", StringComparison.Ordinal)
            || !method.Name.EndsWith("Handler", StringComparison.Ordinal)
            || method.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) != "global::System.IDisposable")
        {
            return null;
        }

        if (method.Parameters[0].Type is not INamedTypeSymbol { TypeKind: TypeKind.Delegate } handler)
        {
            return null;
        }

        // Only the Action family. A handler that returns a value - a scroll request filter answers
        // whether it consumed the request - is not something a notification can express, and pretending
        // otherwise would subscribe a callback whose return value the generator has to invent. Those
        // events are simply not offered, which `control.props list` reports by leaving them out.
        if (handler.OriginalDefinition.Name != "Action"
            || handler.OriginalDefinition.ContainingNamespace?.ToDisplayString() != "System")
        {
            return null;
        }

        string stem = method.Name.Substring(3, method.Name.Length - 3 - 7);

        if (stem.Length == 0 || IsObsolete(method))
        {
            return null;
        }

        string remove = "Remove" + stem + "Handler";

        if (!owner.GetMembers(remove).OfType<IMethodSymbol>().Any(candidate =>
                candidate.Parameters.Length == 1
                && SymbolEqualityComparer.Default.Equals(candidate.Parameters[0].Type, handler)))
        {
            return null;
        }

        IMethodSymbol? invoke = handler.DelegateInvokeMethod;

        if (invoke is null)
        {
            return null;
        }

        return new EventModel(CamelCase(stem), method.Name, remove, invoke.Parameters);
    }

    private static bool IsObsolete(ISymbol symbol) =>
        symbol.GetAttributes().Any(attribute =>
            attribute.AttributeClass?.ToDisplayString() == "System.ObsoleteAttribute");

    private static string CamelCase(string value) =>
        char.ToLowerInvariant(value[0]) + value.Substring(1);

    /// <summary>The generated class's identifier: the type's full name with the separators removed.</summary>
    private static string AccessorName(INamedTypeSymbol type)
    {
        string name = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", string.Empty);
        var builder = new StringBuilder("A_");

        foreach (char character in name)
        {
            builder.Append(char.IsLetterOrDigit(character) ? character : '_');
        }

        return builder.ToString();
    }
}
