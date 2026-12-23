using System.Collections.Immutable;

using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Kolvir.Feature.VirtualDom.Generators;

/// <summary>
/// Turns <c>[VirtualDom]</c> registrations into node classes.
/// </summary>
/// <remarks>
/// <para>
/// The generator reads the manifest at compile time, which is the whole reason the virtual DOM is
/// trim-safe: it sees the exact control type from a <c>typeof</c>, so it can emit direct property
/// assignments. Nothing here reflects, and no member of the manifest survives into the build.
/// </para>
/// <para>
/// One file per manifest, each holding one class per registered control. The classes are emitted into
/// the manifest's namespace so that a view only needs `using` that namespace.
/// </para>
/// <para>
/// A control's node also exposes the C# 14 extension members that apply to it: the properties and
/// handler pairs an <c>extension(...)</c> block or a static class adds to a type the control is
/// assignable to. <see cref="ExtensionCatalog"/> finds them once per compilation; this class decides,
/// per control, which name wins and which becomes a placeholder. The design is in
/// <c>dev-docs/EXTENSION-MEMBERS-ON-VNODES.md</c>.
/// </para>
/// </remarks>
[Generator(LanguageNames.CSharp)]
public sealed class VirtualDomGenerator : IIncrementalGenerator
{
    private const string AttributeName = "Kolvir.Feature.VirtualDom.VirtualDomAttribute";
    private const string SweepAttributeName = "Kolvir.Feature.VirtualDom.VirtualDomAllAttribute";
    private const string OverrideAttributeName = "Kolvir.Feature.VirtualDom.VNodeExtensionPropertyNameAttribute";
    private const string UnsetValueAttributeName = "Kolvir.Feature.VirtualDom.VNodePropertyUnsetValueAttribute";
    private const string ElementAttributeName = "Kolvir.VirtualizableElementAttribute";
    private const string AssignmentOrderAttributeName = "Kolvir.PropertyAssignmentOrderAttribute";
    private const string ControlTypeName = "Kolvir.Control";

    /// <summary>
    /// The members the node base class and the generated body already have, which a flattened
    /// property cannot share.
    /// </summary>
    private static readonly string[] ReservedNames =
        ["Key", "Children", "NodeType", "ApplyTo", "PatchFrom", "ApplyToAfterChildren", "PatchFromAfterChildren",
         "Kind", "Pristine", "Extensions", "ApplyExtensionActuators",
         "GetSlots", "GetCollections", "UnassignedNode", "Unassigned"];

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // The reference documentation the build hands in (see the feature's buildTransitive targets).
        // One index for the compilation: which file documents which assembly does not depend on the
        // compilation, and parsing stays deferred until a member is asked about.
        var documentation = context.AdditionalTextsProvider
            .Collect()
            .Select(static (texts, _) => DocumentationIndex.Create(texts));

        var manifests = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                AttributeName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (syntaxContext, cancellationToken) => Read(syntaxContext, cancellationToken))
            .Collect();

        var sweeps = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                SweepAttributeName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (syntaxContext, cancellationToken) => ReadSweep(syntaxContext, cancellationToken))
            .Collect();

        // Once per compilation rather than once per manifest: both walks are the expensive half of this
        // generator, and their answers are the same for every manifest the compilation declares.
        var catalog = context.CompilationProvider
            .Combine(documentation)
            .Select(static (input, cancellationToken) => ExtensionCatalog.Scan(input.Left, input.Right, cancellationToken));

        // The sweep's half of the same discipline: what a [VirtualDomAll] manifest has to emit for.
        // Only walked when a manifest actually sweeps - a compilation that registers its controls by
        // name has no use for it, and the walk is half a millisecond it should not pay.
        var controls = sweeps.Combine(context.CompilationProvider)
            .Select(static (input, cancellationToken) =>
                input.Left.Any(model => model is not null)
                    ? ControlCatalog.Sweep(input.Right, cancellationToken)
                    : ControlCatalog.Empty);

        // Element types are only needed when a manifest exists at all: without one there is no
        // generated node to put a collection property on.
        var elements = manifests.Combine(sweeps).Combine(context.CompilationProvider)
            .Select(static (input, cancellationToken) =>
                input.Left.Left.Any(model => model is not null) || input.Left.Right.Any(model => model is not null)
                    ? ElementCatalog.Sweep(input.Right, cancellationToken)
                    : ElementCatalog.Empty);

        context.RegisterSourceOutput(
            manifests.Combine(sweeps).Combine(catalog).Combine(controls).Combine(documentation).Combine(context.CompilationProvider).Combine(elements),
            static (productionContext, input) => Emit(
                productionContext,
                input.Left.Left.Left.Left.Left.Left,
                input.Left.Left.Left.Left.Left.Right,
                input.Left.Left.Left.Left.Right,
                input.Left.Left.Left.Right,
                input.Left.Left.Right,
                input.Left.Right,
                input.Right));
    }

    private static ManifestModel? Read(GeneratorAttributeSyntaxContext context, CancellationToken cancellationToken)
    {
        if (context.TargetSymbol is not INamedTypeSymbol manifest)
        {
            return null;
        }

        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();
        var controls = ImmutableArray.CreateBuilder<ControlModel>();

        if (!IsPartial(manifest))
        {
            diagnostics.Add(Info(
                Diagnostics.ManifestIsNotPartial,
                context.Attributes[0].ApplicationSyntaxReference?.GetSyntax(cancellationToken).GetLocation(),
                manifest.Name));
        }

        var compilation = context.SemanticModel.Compilation;
        var controlSymbol = compilation.GetTypeByMetadataName(ControlTypeName);

        foreach (var attribute in context.Attributes)
        {
            var location = attribute.ApplicationSyntaxReference?.GetSyntax(cancellationToken).GetLocation()
                ?? manifest.Locations.FirstOrDefault()
                ?? Location.None;

            if (attribute.ConstructorArguments.Length == 0
                || attribute.ConstructorArguments[0].Value is not INamedTypeSymbol registered)
            {
                continue;
            }

            var name = registered.Name;

            foreach (var argument in attribute.NamedArguments)
            {
                if (argument.Key == "Name" && argument.Value.Value is string given)
                {
                    name = given;
                }
            }

            if (!Names.IsIdentifier(name))
            {
                diagnostics.Add(Info(Diagnostics.NameIsNotAnIdentifier, location, name));
                continue;
            }

            if (controlSymbol is null || !InheritsFrom(registered, controlSymbol))
            {
                diagnostics.Add(Info(Diagnostics.NotAControl, location, registered.ToDisplayString()));
                continue;
            }

            if (registered.IsAbstract || !HasParameterlessConstructor(registered))
            {
                diagnostics.Add(Info(Diagnostics.NotConstructible, location, registered.ToDisplayString()));
                continue;
            }

            controls.Add(Model(registered, name, location, diagnostics));
        }

        return new ManifestModel(
            manifest.Name,
            manifest.ContainingNamespace.IsGlobalNamespace ? null : manifest.ContainingNamespace.ToDisplayString(),
            controls.ToImmutable(),
            ImmutableArray<TypePlaceholderModel>.Empty,
            ReadOverrides(compilation),
            diagnostics.ToImmutable(),
            manifest.Locations.FirstOrDefault() ?? Location.None);
    }

    /// <summary>
    /// Reads a <c>[VirtualDomAll]</c> manifest, which names nothing: what it sweeps is added when the
    /// output is produced, because that list is the compilation's rather than the manifest's.
    /// </summary>
    private static ManifestModel? ReadSweep(GeneratorAttributeSyntaxContext context, CancellationToken cancellationToken)
    {
        if (context.TargetSymbol is not INamedTypeSymbol manifest)
        {
            return null;
        }

        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();

        if (!IsPartial(manifest))
        {
            diagnostics.Add(Info(
                Diagnostics.ManifestIsNotPartial,
                context.Attributes[0].ApplicationSyntaxReference?.GetSyntax(cancellationToken).GetLocation(),
                manifest.Name));
        }

        return new ManifestModel(
            manifest.Name,
            manifest.ContainingNamespace.IsGlobalNamespace ? null : manifest.ContainingNamespace.ToDisplayString(),
            ImmutableArray<ControlModel>.Empty,
            ImmutableArray<TypePlaceholderModel>.Empty,
            ReadOverrides(context.SemanticModel.Compilation),
            diagnostics.ToImmutable(),
            manifest.Locations.FirstOrDefault() ?? Location.None,
            Sweeps: true);
    }

    /// <summary>The node model for one control. Registration and a sweep differ only in how the control was named.</summary>
    private static ControlModel Model(
        INamedTypeSymbol control,
        string name,
        Location location,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics) =>
        new(
            "V" + name,
            control.DeclaredAccessibility == Accessibility.Public ? "public" : "internal",
            control.ToDisplayString(Formats.Type),
            control.ToDisplayString(Formats.Metadata),
            AcceptsChildren(control),
            ReadProperties(control, location, diagnostics),
            ImmutableArray<MemberPlaceholderModel>.Empty,
            Chain(control),
            Interfaces(control),
            location);

    internal static ImmutableArray<PropertyModel> ReadProperties(
        INamedTypeSymbol control,
        Location location,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics,
        bool collections = true)
    {
        var properties = ImmutableArray.CreateBuilder<PropertyModel>();

        // Whatever a name was taken by, so that a name met twice can be told apart from a name taken by
        // something else: a hidden base property and an inherited handler pair are both the same member
        // reached twice, while a property and an event with one name is a collision.
        var taken = new Dictionary<string, bool>(StringComparer.Ordinal);

        foreach (var (property, slot, creates) in NodeProperties(control))
        {
            if (ReservedNames.Contains(property.Name))
            {
                diagnostics.Add(Info(Diagnostics.MemberNameCollides, location, control.Name + "." + property.Name, "the base node class"));
                continue;
            }

            // A name already taken is a derived property hiding a base one, which is the property a
            // caller sees and which the walk reached first, so the base declaration is dropped in
            // silence: hiding is a normal thing for a control to do, not a mistake to report.
            if (taken.ContainsKey(property.Name))
            {
                continue;
            }

            taken.Add(property.Name, false);

            if (slot)
            {
                // A borrowed slot is typed with the node class for the control it already holds, so a
                // declared type that cannot have a node class cannot have a slot either. The property is
                // left off the node rather than typed by something that does not exist; the design note
                // says why that is the honest outcome. A creating slot needs no node class for its type,
                // because the node the caller gives it is the one that makes the control.
                if (creates || (property.Type is INamedTypeSymbol declared && CanHaveANode(declared)))
                {
                    properties.Add(SlotModel(property, creates));
                }

                continue;
            }

            properties.Add(new PropertyModel(
                property.Name,
                property.Type.ToDisplayString(Formats.Type),
                "_" + Lower(property.Name),
                "Pristine" + property.Name,
                Values.Unset(property),
                AddHandler: null,
                RemoveHandler: null,
                Container: null,
                Accessor: property.Name,

                // A control declared in the compilation being built has its documentation here, when
                // the project parses doc comments at all - without GenerateDocumentationFile the
                // compiler has discarded them and this is empty. A control from a reference never has
                // any here; its ID and assembly are what the emit step looks up instead.
                Documentation: DocumentationCleaner.Clean(property.GetDocumentationCommentXml()),
                DocumentationId: property.GetDocumentationCommentId(),
                DocumentationAssembly: property.ContainingAssembly?.Name,
                AssignmentOrder: AssignmentOrderOf(property)));
        }

        if (collections)
        {
            foreach (var (property, element, scalar) in CollectionProperties(control))
            {
                if (ReservedNames.Contains(property.Name))
                {
                    diagnostics.Add(Info(Diagnostics.MemberNameCollides, location, control.Name + "." + property.Name, "the base node class"));
                    continue;
                }

                // A derived property hides a base one, and the walk reached the derived declaration
                // first, exactly as it does for ordinary properties.
                if (taken.ContainsKey(property.Name))
                {
                    continue;
                }

                taken.Add(property.Name, false);
                properties.Add(new PropertyModel(
                    property.Name,
                    "<collection>",
                    "_" + Lower(property.Name),
                    Pristine: null,
                    PristineLiteral: null,
                    AddHandler: null,
                    RemoveHandler: null,
                    Container: null,
                    Accessor: property.Name,
                    Documentation: DocumentationCleaner.Clean(property.GetDocumentationCommentXml()),
                    DocumentationId: property.GetDocumentationCommentId(),
                    DocumentationAssembly: property.ContainingAssembly?.Name,
                    Collection: true,
                    ScalarCollection: scalar,
                    CollectionElementType: element.ToDisplayString(Formats.Type),
                    CollectionElementMetadataName: element.ToDisplayString(Formats.Metadata),
                    CollectionMoves: HasMove(property.Type),
                    AssignmentOrder: AssignmentOrderOf(property)));
            }
        }

        foreach (var (name, add, remove, handlerType, documentation, documentationId, documentationAssembly) in HandlerPairs(control))
        {
            if (ReservedNames.Contains(name))
            {
                diagnostics.Add(Info(Diagnostics.MemberNameCollides, location, control.Name + "." + name, "the base node class"));
                continue;
            }

            if (taken.TryGetValue(name, out var isEvent))
            {
                // An inherited or hidden handler pair is the same event reached twice; a property that
                // already owns the name is a real collision, and losing the event silently would be
                // worse than an error.
                if (!isEvent)
                {
                    diagnostics.Add(Info(Diagnostics.MemberNameCollides, location, control.Name + "." + name, "another generated member"));
                }

                continue;
            }

            taken.Add(name, true);
            properties.Add(new PropertyModel(
                name,
                handlerType,
                "_" + Lower(name),
                Pristine: null,
                PristineLiteral: null,
                AddHandler: add,
                RemoveHandler: remove,
                Container: null,
                Accessor: name,
                Documentation: documentation,
                DocumentationId: documentationId,
                DocumentationAssembly: documentationAssembly));
        }

        return properties.ToImmutable();
    }

    /// <summary>
    /// Adds the extension members that apply to <paramref name="control"/>, resolving every name to one
    /// exposable member or to an inert placeholder.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The rules are the language's own. A member of the control wins over an extension member of the
    /// same name, because C# resolves an instance member before it looks at an extension. A member on a
    /// more specific receiver wins over one on a base, exactly as a derived property hides a base one;
    /// the catalogue is ordered per control by how specific each receiver is, so that is the order the
    /// members are met in. What is left - two containers extending the same receiver with the same name
    /// - cannot be resolved by choosing without choosing silently, so the name becomes a placeholder
    /// and the analyzer reports its use.
    /// </para>
    /// <para>
    /// An override wins over the member's own name, and one that lands on a name the control already
    /// gives the node is reported (VD015) rather than placed in a conflict, because then the
    /// application has to say which of the two it meant.
    /// </para>
    /// </remarks>
    private static ControlModel Resolve(
        ControlModel control,
        ExtensionCatalog catalog,
        ImmutableArray<OverrideModel> overrides,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics)
    {
        if (catalog.Members.IsEmpty)
        {
            return control;
        }

        var claims = new List<Claim>(control.Properties.Length + catalog.Members.Length);
        var order = new List<string>(control.Properties.Length + catalog.Members.Length);

        foreach (var property in control.Properties)
        {
            claims.Add(Claim.ForNative(property));
            order.Add(property.Name);
        }

        var applicable = catalog.Members
            .Select(member => (Member: member, Rank: Rank(control, member)))
            .Where(entry => entry.Rank < int.MaxValue)
            .OrderBy(entry => entry.Rank)
            .ThenBy(entry => entry.Member.ContainerMetadataName, StringComparer.Ordinal)
            .ThenBy(entry => entry.Member.Name, StringComparer.Ordinal);

        foreach (var (member, _) in applicable)
        {
            var overridden = FindOverride(member, overrides);
            var name = overridden?.Name ?? member.Name;

            if (!Names.IsIdentifier(name))
            {
                diagnostics.Add(Info(Diagnostics.NameIsNotAnIdentifier, overridden?.Location ?? control.Location, name));
                continue;
            }

            if (ReservedNames.Contains(name))
            {
                diagnostics.Add(Info(Diagnostics.MemberNameCollides, control.Location, member.Contender, "the base node class"));
                continue;
            }

            var claim = claims.FirstOrDefault(candidate => candidate.Name == name);

            if (claim is null)
            {
                claims.Add(Claim.ForExtension(name, member));
                order.Add(name);
                continue;
            }

            if (claim.IsNative)
            {
                if (overridden is not null)
                {
                    diagnostics.Add(Info(
                        Diagnostics.ExtensionNameIsTaken,
                        overridden.Location,
                        member.ContainerMetadataName + "." + member.Name,
                        name,
                        control.ControlMetadataName + "." + name));
                }

                continue;
            }

            claim.Add(member);
        }

        var properties = ImmutableArray.CreateBuilder<PropertyModel>();
        var placeholders = ImmutableArray.CreateBuilder<MemberPlaceholderModel>();

        foreach (var name in order)
        {
            var claim = claims.First(candidate => candidate.Name == name);

            if (claim.Holds > 1)
            {
                placeholders.Add(new MemberPlaceholderModel(name, [.. claim.Contenders]));
            }
            else
            {
                properties.Add(claim.PropertyFor(name));
            }
        }

        return control with { Properties = properties.ToImmutable(), Placeholders = placeholders.ToImmutable() };
    }

    /// <summary>
    /// Fills in the documentation of every member whose text has to come from a reference's XML file.
    /// </summary>
    /// <remarks>
    /// A member declared in the compilation being built carries its own documentation and was read
    /// while the model was built. A member of a referenced assembly does not, so it is looked up here,
    /// by documentation ID in that assembly's file - which is why this runs at emit time: the model
    /// walk has no access to the additional files, and the sweep's models are built here anyway.
    /// </remarks>
    private static ControlModel Documentate(ControlModel control, DocumentationIndex documentation)
    {
        if (!control.Properties.Any(property => property.Documentation is null && property.DocumentationId is not null))
        {
            return control;
        }

        var properties = ImmutableArray.CreateBuilder<PropertyModel>(control.Properties.Length);

        foreach (var property in control.Properties)
        {
            properties.Add(
                property.Documentation is null
                    && property.DocumentationId is { } id
                    && property.DocumentationAssembly is { } assembly
                    && documentation.MemberOf(assembly, id) is { } text
                    ? property with { Documentation = text }
                    : property);
        }

        return control with { Properties = properties.ToImmutable() };
    }

    private static OverrideModel? FindOverride(ExtensionMember member, ImmutableArray<OverrideModel> overrides)
    {
        foreach (var candidate in overrides)
        {
            if (candidate.Container == member.ContainerMetadataName && candidate.Member == member.Name)
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// How specific a member's receiver is for this control: its distance in the control's own chain,
    /// and after every class, the interfaces. A receiver the control is not assignable to is not
    /// applicable at all.
    /// </summary>
    private static int Rank(ControlModel control, ExtensionMember member)
    {
        var index = control.Chain.IndexOf(member.Receiver);

        if (index >= 0)
        {
            return index;
        }

        return control.Interfaces.Contains(member.Receiver) ? control.Chain.Length : int.MaxValue;
    }

    private static ImmutableArray<string> Chain(INamedTypeSymbol control)
    {
        var chain = ImmutableArray.CreateBuilder<string>();

        for (var type = control; type is not null; type = type.BaseType)
        {
            chain.Add(type.ToDisplayString(Formats.Metadata));
        }

        return chain.ToImmutable();
    }

    private static ImmutableArray<string> Interfaces(INamedTypeSymbol control) =>
        [.. control.AllInterfaces.Select(@interface => @interface.ToDisplayString(Formats.Metadata))];

    private static ImmutableArray<OverrideModel> ReadOverrides(Compilation compilation)
    {
        var overrides = ImmutableArray.CreateBuilder<OverrideModel>();

        foreach (var attribute in compilation.Assembly.GetAttributes())
        {
            if (attribute.AttributeClass?.ToDisplayString() != OverrideAttributeName
                || attribute.ConstructorArguments.Length != 3
                || attribute.ConstructorArguments[0].Value is not INamedTypeSymbol container
                || attribute.ConstructorArguments[1].Value is not string member
                || attribute.ConstructorArguments[2].Value is not string name)
            {
                continue;
            }

            overrides.Add(new OverrideModel(
                container.ToDisplayString(Formats.Metadata),
                member,
                name,
                attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? Location.None));
        }

        return overrides.ToImmutable();
    }

    /// <summary>
    /// The control's properties a node describes, and whether each is a property slot - and, when it
    /// is, whether the reconciler makes the control for it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A settable property that is not control-typed is an ordinary node property. A control-typed one
    /// is a slot either way: a public setter means the node's node is what the property should hold, so
    /// the reconciler makes the control and assigns it, while <em>no setter at all</em> means the
    /// control made the instance, keeps it where it wants it, and hands it out for someone else to
    /// fill - which is exactly what a node describing contents is for.
    /// </para>
    /// <para>
    /// A control-typed property whose setter the control keeps to itself is not a slot. That is
    /// <c>Control.Parent</c>, which the parent's <c>Controls</c> collection writes: it is the
    /// control's own state, not a place for a node, and the rule says so structurally instead of naming
    /// it.
    /// </para>
    /// <para>
    /// Nor is a property of the declaring control's <em>own kind</em> - one whose type is that control's
    /// type or a base of it. <c>MenuView.RootMenu</c> is the case: it returns the outermost view of the
    /// chain, which is this view itself when there is no parent. It is a reference to a control that
    /// already exists and already has a node describing it, so filling it would apply a second node to
    /// the same control rather than describe anything new. A control of <em>another</em> kind -
    /// <c>SplitContainer.Panel1</c>, <c>ComboBox.DropDownList</c> - is a subtree of its own and is a slot.
    /// </para>
    /// </remarks>
    private static IEnumerable<(IPropertySymbol Property, bool Slot, bool Creates)> NodeProperties(INamedTypeSymbol control)
    {
        for (var type = control; type is not null; type = type.BaseType)
        {
            foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.IsStatic
                    || property.IsIndexer
                    || property.IsAbstract
                    || property.GetMethod is not { DeclaredAccessibility: Accessibility.Public })
                {
                    continue;
                }

                bool controlTyped = IsControl(property.Type) && !IsOfTheSameKind(property, type);

                if (property.SetMethod is { DeclaredAccessibility: Accessibility.Public })
                {
                    yield return (property, controlTyped, controlTyped);
                    continue;
                }

                if (property.SetMethod is null && controlTyped && !MayBeNull(property))
                {
                    yield return (property, Slot: true, Creates: false);
                }
            }
        }
    }

    /// <summary>
    /// Whether a property's type is the declaring control's type or a base of it, which makes the value
    /// a reference to a control of the same kind rather than a subtree of its own.
    /// </summary>
    private static bool IsOfTheSameKind(IPropertySymbol property, INamedTypeSymbol declaring)
    {
        for (var current = property.Type as INamedTypeSymbol; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, declaring))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The property's <c>[PropertyAssignmentOrder]</c> value, or 0 when it has none.
    /// </summary>
    private static int AssignmentOrderOf(IPropertySymbol property)
    {
        foreach (var attribute in property.GetAttributes())
        {
            if (attribute.AttributeClass?.ToDisplayString(Formats.Metadata) == AssignmentOrderAttributeName
                && attribute.ConstructorArguments.Length == 1
                && attribute.ConstructorArguments[0].Value is int order)
            {
                return order;
            }
        }

        return 0;
    }

    /// <summary>
    /// Whether a property can hold no control at all.
    /// </summary>
    /// <remarks>
    /// A get-only control-typed property that may be null is not a slot: there is nothing at mount time
    /// to fill, and the control is the one that decides when to make it and when to drop it. That is
    /// <c>Panel.HorizontalScrollBar</c> and its siblings on every scrolling control - lazily created by
    /// the scrolling feature and null until it is - as opposed to <c>SplitContainer.Panel1</c>, which
    /// the container's constructor makes and keeps. A settable property is unaffected: null is a value
    /// the node can carry, and the reconciler makes the control itself.
    /// </remarks>
    private static bool MayBeNull(IPropertySymbol property) =>
        property.Type.NullableAnnotation == NullableAnnotation.Annotated
        || (property.Type.IsValueType && property.Type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T);

    /// <summary>
    /// The get-only collection properties a node describes: an <see cref="IList{T}"/> whose element
    /// type is marked <c>[VirtualizableElement]</c>, or one of plain values (<see cref="object"/> or
    /// <see cref="string"/>) that needs no description at all.
    /// </summary>
    /// <remarks>
    /// A property with a public setter is not one of these; the ordinary property path already
    /// assigns it and the control compares the sequence it was given. What is left is a collection the
    /// control owns and hands out, which a node can only describe by mutating it in place. Plain-value
    /// elements are values rather than described objects - there is nothing to patch or retain - so
    /// they are replaced wholesale, and see <c>ScalarElementOf</c> for why they are not routed through
    /// the element-description machinery.
    /// </remarks>
    private static IEnumerable<(IPropertySymbol Property, INamedTypeSymbol Element, bool Scalar)> CollectionProperties(INamedTypeSymbol control)
    {
        for (var type = control; type is not null; type = type.BaseType)
        {
            foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.IsStatic
                    || property.IsIndexer
                    || property.IsAbstract
                    || property.GetMethod is not { DeclaredAccessibility: Accessibility.Public }
                    || property.SetMethod is { DeclaredAccessibility: Accessibility.Public }
                    || IsControl(property.Type))
                {
                    continue;
                }

                if (ScalarCollectionElement(property.Type) is { } scalar)
                {
                    yield return (property, scalar, true);
                }
                else if (CollectionElement(property.Type) is { } element)
                {
                    yield return (property, element, false);
                }
            }
        }
    }

    /// <summary>The element type a collection property exposes, or null when it exposes none.</summary>
    private static INamedTypeSymbol? CollectionElement(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol named && ElementOf(named) is { } own)
        {
            return own;
        }

        foreach (var candidate in type.AllInterfaces)
        {
            if (ElementOf(candidate) is { } element)
            {
                return element;
            }
        }

        return null;
    }

    /// <summary>
    /// The element type of a plain-value collection property, or null when it is not one.
    /// </summary>
    /// <remarks>
    /// A scalar element - <see cref="object"/> or <see cref="string"/> - cannot be a described
    /// element: a description creates its element through a parameterless constructor, and neither a
    /// string nor an arbitrary object value can be made that way. <c>ListBox.Items</c> and, through
    /// it, <c>ComboBox.Items</c> hold exactly those, and a virtual-DOM application had no way at all to
    /// put anything in either. So a scalar collection is seeded by the node itself: the value sequence
    /// replaces the live collection's contents before any other property is assigned, which is what
    /// lets a selection bound on the same node find its index (selection against an empty list would
    /// clamp to nothing, and collections are otherwise reconciled after properties). Any other
    /// reference type is not scalar: <c>ListViewItem</c> and <c>ToolStripItem</c> collections stay
    /// undescribed until their elements are marked, rather than being silently treated as values,
    /// because their elements carry state a wholesale replace would discard.
    /// </remarks>
    private static INamedTypeSymbol? ScalarCollectionElement(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol named && ScalarElementOf(named) is { } own)
        {
            return own;
        }

        foreach (var candidate in type.AllInterfaces)
        {
            if (ScalarElementOf(candidate) is { } element)
            {
                return element;
            }
        }

        return null;
    }

    private static INamedTypeSymbol? ScalarElementOf(INamedTypeSymbol type)
    {
        if (type.OriginalDefinition.MetadataName != "IList`1"
            || !type.OriginalDefinition.ContainingNamespace.ToDisplayString().Equals("System.Collections.Generic", StringComparison.Ordinal)
            || type.TypeArguments.Length != 1
            || type.TypeArguments[0] is not INamedTypeSymbol element
            || IsControl(element))
        {
            return null;
        }

        return element.SpecialType is SpecialType.System_Object or SpecialType.System_String
            ? element
            : null;
    }

    private static INamedTypeSymbol? ElementOf(INamedTypeSymbol type)
    {
        if (type.OriginalDefinition.MetadataName != "IList`1"
            || !type.OriginalDefinition.ContainingNamespace.ToDisplayString().Equals("System.Collections.Generic", StringComparison.Ordinal)
            || type.TypeArguments[0] is not INamedTypeSymbol element
            || IsControl(element)
            || !HasElementAttribute(element)
            || !CanHaveANode(element))
        {
            return null;
        }

        return element;
    }

    private static bool HasElementAttribute(INamedTypeSymbol type) =>
        type.GetAttributes().Any(attribute =>
            attribute.AttributeClass?.ToDisplayString(Formats.Metadata) == ElementAttributeName);

    /// <summary>
    /// Whether a collection type offers a public <c>Move(int, int)</c>, which lets a reorder keep
    /// ownership and the inline control's place instead of removing and re-inserting.
    /// </summary>
    private static bool HasMove(ITypeSymbol type)
    {
        for (var current = type as INamedTypeSymbol; current is not null; current = current.BaseType)
        {
            foreach (var method in current.GetMembers("Move").OfType<IMethodSymbol>())
            {
                if (!method.IsStatic
                    && method.DeclaredAccessibility == Accessibility.Public
                    && method.ReturnsVoid
                    && method.Parameters.Length == 2
                    && method.Parameters[0].Type.SpecialType == SpecialType.System_Int32
                    && method.Parameters[1].Type.SpecialType == SpecialType.System_Int32)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// The node model for a slot.
    /// </summary>
    /// <remarks>
    /// A <em>creating</em> slot takes the covariant marker, because the reconciler makes the control the
    /// node describes and a node for a derived control belongs in a property typed as the base. A
    /// <em>borrowed</em> slot takes the node class for the control the property already holds, and only
    /// that class: the instance the node is applied to is the control's own, with a type of its own, so
    /// a node for a derived control is a compile error rather than a cast that fails later. The node
    /// class name is a default here - the emit step knows which name and namespace it was claimed under.
    /// </remarks>
    private static PropertyModel SlotModel(IPropertySymbol property, bool creates)
    {
        // A control is a class, so the nullable annotation on the property belongs outside the type
        // argument - IVNodeFor<Panel>? rather than IVNodeFor<Panel?> - and the interface's constraint
        // would reject the latter.
        var controlType = property.Type.ToDisplayString(Formats.Type).TrimEnd('?');
        var metadataName = property.Type.ToDisplayString(Formats.Metadata).TrimEnd('?');

        return new PropertyModel(
            property.Name,
            creates
                ? "global::Kolvir.Feature.VirtualDom.IVNodeFor<" + controlType + ">?"
                // A default only: the emit step has no type yet and replaces this with the node class
                // the control was actually claimed under, in the namespace it was emitted into.
                : "V" + property.Type.Name + "?",
            "_" + Lower(property.Name),
            Pristine: null,
            PristineLiteral: null,
            AddHandler: null,
            RemoveHandler: null,
            Container: null,
            Accessor: property.Name,
            Documentation: DocumentationCleaner.Clean(property.GetDocumentationCommentXml()),
            DocumentationId: property.GetDocumentationCommentId(),
            DocumentationAssembly: property.ContainingAssembly?.Name,
            Slot: true,
            SlotCreates: creates,
            SlotControlType: controlType,
            SlotControlMetadataName: metadataName);
    }

    /// <summary>
    /// Whether a control type can have a node class at all, which is what a borrowed slot is typed with:
    /// a node needs a type it can construct, and the generator emits one node class per control.
    /// </summary>
    private static bool CanHaveANode(INamedTypeSymbol type) =>
        type.TypeKind == TypeKind.Class
        && !type.IsAbstract
        && !type.IsStatic
        && type.Arity == 0
        && HasParameterlessConstructor(type);

    /// <summary>Whether a type is <c>Kolvir.Control</c> or derives from it.</summary>
    private static bool IsControl(ITypeSymbol type)
    {
        for (var current = type as INamedTypeSymbol; current is not null; current = current.BaseType)
        {
            var name = current.ToDisplayString(Formats.Metadata);

            if (name == ControlTypeName || name == ControlTypeName + "?")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Finds the <c>AddXxxHandler</c>/<c>RemoveXxxHandler</c> pairs Kolvir uses instead of events.
    /// </summary>
    private static IEnumerable<(string Name, string Add, string Remove, string HandlerType, string? Documentation, string? DocumentationId, string? DocumentationAssembly)> HandlerPairs(
        INamedTypeSymbol control)
    {
        var methods = new List<IMethodSymbol>();

        for (var type = control; type is not null; type = type.BaseType)
        {
            methods.AddRange(type.GetMembers().OfType<IMethodSymbol>());
        }

        foreach (var add in methods)
        {
            if (add.IsStatic
                || add.DeclaredAccessibility != Accessibility.Public
                || !add.Name.StartsWith("Add", StringComparison.Ordinal)
                || !add.Name.EndsWith("Handler", StringComparison.Ordinal)
                || add.Parameters.Length != 1)
            {
                continue;
            }

            var kind = add.Name.Substring(3, add.Name.Length - 3 - 7);

            if (!Names.IsIdentifier(kind))
            {
                continue;
            }

            var handlerType = add.Parameters[0].Type;

            if (handlerType.TypeKind != TypeKind.Delegate)
            {
                continue;
            }

            var remove = methods.FirstOrDefault(m =>
                m.Name == "Remove" + kind + "Handler"
                && m.Parameters.Length == 1
                && SymbolEqualityComparer.Default.Equals(m.Parameters[0].Type, handlerType));

            if (remove is null)
            {
                continue;
            }

            var display = handlerType.ToDisplayString(Formats.Type);

            yield return (
                kind,
                add.Name,
                remove.Name,
                display.EndsWith("?", StringComparison.Ordinal) ? display : display + "?",
                DocumentationCleaner.Clean(add.GetDocumentationCommentXml()),
                add.GetDocumentationCommentId(),
                add.ContainingAssembly?.Name);
        }
    }

    /// <summary>
    /// Whether a control arranges children, which is what makes its node a container rather than a leaf.
    /// </summary>
    /// <remarks>
    /// A container's answer to "where do my children go" is its <c>OnLayout</c> override - that is
    /// the method <c>Control</c> calls on an arrange pass and that every container type in the
    /// library overrides. So a type that does not override it anywhere in its chain puts its children
    /// nowhere, and a node for it carries <c>[LeafNode]</c> for the analyzer to find.
    /// </remarks>
    private static bool AcceptsChildren(INamedTypeSymbol control)
    {
        for (var type = control; type is not null && type.SpecialType == SpecialType.None; type = type.BaseType)
        {
            foreach (var method in type.GetMembers("OnLayout").OfType<IMethodSymbol>())
            {
                if (method.IsOverride && method.Parameters.Length == 0 && method.ReturnsVoid)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsPartial(INamedTypeSymbol manifest) =>
        manifest.DeclaringSyntaxReferences.Any(
            reference => reference.GetSyntax() is ClassDeclarationSyntax declaration
                && declaration.Modifiers.Any(SyntaxKind.PartialKeyword));

    private static bool HasParameterlessConstructor(INamedTypeSymbol control) =>
        control.InstanceConstructors.Any(
            constructor => constructor.Parameters.Length == 0
                && constructor.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal);

    private static bool InheritsFrom(INamedTypeSymbol type, INamedTypeSymbol baseType)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, baseType))
            {
                return true;
            }
        }

        return false;
    }

    private static string Lower(string name) =>
        name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name.Substring(1);

    private static DiagnosticInfo Info(DiagnosticDescriptor descriptor, Location? location, params string[] arguments) =>
        new(descriptor, location ?? Location.None, arguments.ToImmutableArray());

    private static void Emit(
        SourceProductionContext context,
        ImmutableArray<ManifestModel?> models,
        ImmutableArray<ManifestModel?> sweeps,
        ExtensionCatalog catalog,
        ControlCatalog controls,
        DocumentationIndex documentation,
        Compilation compilation,
        ElementCatalog elements)
    {
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();

        diagnostics.AddRange(elements.Reported);

        // The explicit manifests come first, then the sweeping ones, because the order of the claims
        // below is the order of the generated file: a control the application named keeps its place at
        // the top, and what a sweep adds follows it.
        var manifests = new List<ManifestModel>(models.Length + sweeps.Length);

        foreach (var model in models)
        {
            if (model is not null)
            {
                manifests.Add(model);
                diagnostics.AddRange(model.Diagnostics);
            }
        }

        foreach (var model in sweeps)
        {
            if (model is not null)
            {
                manifests.Add(model);
                diagnostics.AddRange(model.Diagnostics);
            }
        }

        // A class can carry both attributes: the controls it names and the ones it sweeps are one
        // manifest, and a second file for the same class would be a duplicate hint name. So a sweeping
        // manifest writes into the manifest of the class it was declared on.
        var owner = new int[manifests.Count];

        for (int index = 0; index < manifests.Count; index++)
        {
            owner[index] = index;

            if (!manifests[index].Sweeps)
            {
                continue;
            }

            for (int candidate = 0; candidate < manifests.Count; candidate++)
            {
                if (!manifests[candidate].Sweeps
                    && manifests[candidate].Name == manifests[index].Name
                    && manifests[candidate].Namespace == manifests[index].Namespace)
                {
                    owner[index] = candidate;
                    break;
                }
            }
        }

        // One node class per control, whichever manifest declared it: a control registered twice would
        // otherwise become two classes the reconciler can never patch between.
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var claims = new Dictionary<(string Namespace, string NodeName), List<(int Manifest, ControlModel Control)>>();
        var order = new List<(string Namespace, string NodeName)>();

        for (int index = 0; index < manifests.Count; index++)
        {
            if (manifests[index].Sweeps)
            {
                continue;
            }

            foreach (var control in manifests[index].Controls)
            {
                if (seen.ContainsKey(control.ControlType))
                {
                    diagnostics.Add(Info(Diagnostics.DuplicateRegistration, control.Location, control.ControlType));
                    continue;
                }

                seen.Add(control.ControlType, index);
                Claim(manifests[index], index, control);
            }
        }

        // A control the application named itself is left to that registration, including the error two
        // registrations of it would give it. That is what lets [VirtualDomAll] be added to a manifest
        // that already lists controls without turning every one of them into a duplicate.
        var explicitTypes = new HashSet<string>(seen.Keys, StringComparer.Ordinal);

        for (int index = 0; index < manifests.Count; index++)
        {
            if (!manifests[index].Sweeps)
            {
                continue;
            }

            foreach (var swept in controls.Controls)
            {
                var type = swept.ToDisplayString(Formats.Type);

                // Two sweeps in one compilation would otherwise claim every control twice; the first
                // one to claim a control keeps it, silently, because a sweep names no controls and so
                // has no names for a duplicate to collide with.
                if (explicitTypes.Contains(type) || seen.ContainsKey(type))
                {
                    continue;
                }

                seen.Add(type, owner[index]);
                Claim(manifests[index], owner[index], Model(swept, swept.Name, manifests[index].Location, diagnostics));
            }
        }

        // A borrowed slot is typed with the node class for the control it already holds, so that node
        // class has to exist even when nothing registered or swept the control - otherwise the property
        // could not be declared at all. The expansion is bounded on purpose: it adds the declared type of
        // a borrowed slot and nothing else, never the type's ancestors, and the `seen` map is what keeps
        // it to one class per control and stops it doubling what a sweep already produced.
        var pending = new Queue<(int Manifest, ControlModel Control)>();

        foreach (var key in order)
        {
            foreach (var (manifestIndex, control) in claims[key])
            {
                pending.Enqueue((manifestIndex, control));
            }
        }

        while (pending.Count > 0)
        {
            var (manifestIndex, control) = pending.Dequeue();

            foreach (var property in control.Properties)
            {
                if (!property.SlotBorrows || property.SlotControlType is not { } needed)
                {
                    continue;
                }

                // `seen` and the claim map are keyed the way every other registration is - the control
                // type as the generator writes it - so a control the sweep already took is recognised
                // here and is not claimed a second time under the same node name, which would read as a
                // duplicate-name conflict and replace the class with a placeholder.
                if (seen.ContainsKey(needed))
                {
                    continue;
                }

                // A declared type the compilation cannot name, or one that cannot have a node class, has
                // no slot: the property is left off the node by the pass below rather than typed by
                // something that does not exist.
                if (property.SlotControlMetadataName is not { } metadataName
                    || compilation.GetTypeByMetadataName(metadataName) is not { } declared
                    || !CanHaveANode(declared))
                {
                    continue;
                }

                seen.Add(needed, manifestIndex);

                var node = Model(declared, declared.Name, manifests[manifestIndex].Location, diagnostics);
                Claim(manifests[manifestIndex], manifestIndex, node);
                pending.Enqueue((manifestIndex, node));
            }
        }

        void Claim(ManifestModel model, int index, ControlModel control)
        {
            var key = (model.Namespace ?? string.Empty, control.NodeName);

            if (!claims.TryGetValue(key, out var list))
            {
                list = [];
                claims.Add(key, list);
                order.Add(key);
            }

            list.Add((index, control));
        }

        var perManifestControls = new List<ControlModel>[manifests.Count];
        var perManifestPlaceholders = new List<TypePlaceholderModel>[manifests.Count];
        var perManifestElements = new List<ElementModel>[manifests.Count];

        for (int index = 0; index < manifests.Count; index++)
        {
            perManifestControls[index] = [];
            perManifestPlaceholders[index] = [];
            perManifestElements[index] = [];
        }

        // Where each control's node class actually lives, fully qualified. A borrowed slot is typed with
        // this, because the control may be registered under a name of its own and its node may be emitted
        // into another manifest's namespace.
        var nodeClass = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var key in order)
        {
            var list = claims[key];

            if (list.Count == 1)
            {
                var single = list[0];
                perManifestControls[single.Manifest].Add(Documentate(
                    Resolve(single.Control, catalog, manifests[single.Manifest].Overrides, diagnostics),
                    documentation));

                nodeClass[single.Control.ControlType] = key.Namespace.Length == 0
                    ? "global::" + key.NodeName
                    : "global::" + key.Namespace + "." + key.NodeName;

                continue;
            }

            // Two controls, one name: neither node class is emitted, and the name becomes a placeholder
            // that reports its own use rather than producing one of the two and quietly dropping the
            // other.
            //
            // The placeholder is as visible as the most visible contender. A public control wants a
            // public name, and a placeholder that were internal instead would turn the conflict the
            // analyzer reports into an inconsistency the compiler reports: a public control's node name
            // is something a public declaration elsewhere in the application may use.
            perManifestPlaceholders[list[0].Manifest].Add(new TypePlaceholderModel(
                list[0].Control.NodeName,
                list.Any(entry => entry.Control.Accessibility == "public") ? "public" : "internal",
                [.. list.Select(entry => entry.Control.ControlMetadataName)]));
        }

        // A borrowed slot takes the node class for the control it holds, resolved to where that class was
        // emitted - the control may be registered under a name of its own, and its node may be in another
        // manifest's namespace. A slot whose node class never materialised, because the name went to a
        // placeholder or the type could not be named, is left off the node: a property typed by something
        // that does not exist would be worse than an absent property.
        for (int index = 0; index < perManifestControls.Length; index++)
        {
            var list = perManifestControls[index];

            for (int entry = 0; entry < list.Count; entry++)
            {
                var control = list[entry];

                if (!control.Properties.Any(property => property.SlotBorrows))
                {
                    continue;
                }

                var properties = ImmutableArray.CreateBuilder<PropertyModel>(control.Properties.Length);

                foreach (var property in control.Properties)
                {
                    if (!property.SlotBorrows)
                    {
                        properties.Add(property);
                    }
                    else if (property.SlotControlType is { } needed
                        && nodeClass.TryGetValue(needed, out var nodeTypeName))
                    {
                        properties.Add(property with { Type = nodeTypeName + "?" });
                    }
                }

                list[entry] = control with { Properties = properties.ToImmutable() };
            }
        }

        // An element description class is emitted once, in a manifest whose control needs it and
        // whose namespace has no control node class with the same name. Another manifest that needs
        // the same element type references the class where it was emitted, fully qualified.
        var elementModels = elements.Elements.ToDictionary(
            element => element.ElementMetadataName,
            StringComparer.Ordinal);
        var elementNodeClass = new Dictionary<string, string>(StringComparer.Ordinal);
        var emittedElements = new HashSet<(string Namespace, string Name)>();

        foreach (var metadataName in perManifestControls
            .SelectMany(list => list)
            .SelectMany(control => control.Properties)
            .Where(property => property.IsCollection && property.CollectionElementMetadataName is not null)
            .Select(property => property.CollectionElementMetadataName!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal))
        {
            if (!elementModels.TryGetValue(metadataName, out var element))
            {
                continue;
            }

            var host = -1;

            for (int index = 0; index < manifests.Count; index++)
            {
                bool needed = perManifestControls[index].Any(control => control.Properties.Any(
                    property => property.IsCollection && property.CollectionElementMetadataName == metadataName));

                if (!needed)
                {
                    continue;
                }

                var space = manifests[index].Namespace ?? string.Empty;

                if (claims.ContainsKey((space, element.NodeName)) || emittedElements.Contains((space, element.NodeName)))
                {
                    continue;
                }

                host = index;
                break;
            }

            if (host < 0)
            {
                diagnostics.Add(Info(
                    Diagnostics.ElementNameConflict,
                    element.Location,
                    element.NodeName,
                    element.ElementType,
                    element.NodeName));
                continue;
            }

            var hostSpace = manifests[host].Namespace ?? string.Empty;
            emittedElements.Add((hostSpace, element.NodeName));
            perManifestElements[host].Add(element);
            elementNodeClass[metadataName] = hostSpace.Length == 0
                ? "global::" + element.NodeName
                : "global::" + hostSpace + "." + element.NodeName;
        }

        // The collection property is typed by the element description class. An element type whose
        // class never materialised is left off the node for the same reason an unresolved borrowed
        // slot is: a property typed by something that does not exist would be worse than an absent
        // property. A scalar collection's element needs no class - it is a plain value - so its
        // property is typed by the value type itself and always survives.
        for (int index = 0; index < perManifestControls.Length; index++)
        {
            var list = perManifestControls[index];

            for (int entry = 0; entry < list.Count; entry++)
            {
                var control = list[entry];

                if (!control.Properties.Any(property => property.IsCollection || property.IsScalarCollection))
                {
                    continue;
                }

                var properties = ImmutableArray.CreateBuilder<PropertyModel>(control.Properties.Length);

                foreach (var property in control.Properties)
                {
                    if (!property.IsCollection && !property.IsScalarCollection)
                    {
                        properties.Add(property);
                    }
                    else if (property.IsScalarCollection)
                    {
                        properties.Add(property with
                        {
                            Type = "global::System.Collections.Generic.IReadOnlyList<"
                                + property.CollectionElementType + ">?",
                        });
                    }
                    else if (property.CollectionElementMetadataName is { } metadata
                        && elementNodeClass.TryGetValue(metadata, out var elementType))
                    {
                        properties.Add(property with
                        {
                            Type = "global::System.Collections.Generic.IReadOnlyList<" + elementType + ">?",
                            CollectionNodeType = elementType,
                        });
                    }
                }

                list[entry] = control with { Properties = properties.ToImmutable() };
            }
        }

        foreach (var diagnostic in diagnostics)
        {
            context.ReportDiagnostic(diagnostic.ToDiagnostic());
        }

        // Every control type a borrowed slot holds, across the whole output. A node class whose control is
        // one of these is the one that carries the all-unassigned instance a removal restores from; no
        // other node class pays for it, and a creating slot needs none because nothing is restored.
        var slotControls = new HashSet<string>(StringComparer.Ordinal);

        foreach (var manifestControls in perManifestControls)
        {
            foreach (var control in manifestControls)
            {
                foreach (var property in control.Properties)
                {
                    if (property.SlotBorrows && property.SlotControlMetadataName is { } slotControl)
                    {
                        slotControls.Add(slotControl);
                    }
                }
            }
        }

        for (int index = 0; index < manifests.Count; index++)
        {
            if (perManifestControls[index].Count == 0
                && perManifestPlaceholders[index].Count == 0
                && perManifestElements[index].Count == 0)
            {
                continue;
            }

            var model = manifests[index];
            var source = new StringBuilder();
            NodeEmitter.Write(
                model with
                {
                    Controls = [.. perManifestControls[index]],
                    Placeholders = [.. perManifestPlaceholders[index]],
                },
                perManifestElements[index],
                slotControls,
                source);

            var hint = (model.Namespace is null ? "Global" : model.Namespace.Replace('.', '_'))
                + "." + model.Name + ".VirtualDom.g.cs";
            context.AddSource(hint, source.ToString());
        }
    }

    /// <summary>One name on one node class, and what claimed it.</summary>
    private sealed class Claim
    {
        private Claim(string name, PropertyModel? native, ExtensionMember? member)
        {
            Name = name;
            Native = native;
            Member = member;
            Contenders = member is null ? [] : [member.Contender];
        }

        internal string Name { get; }

        internal PropertyModel? Native { get; }

        internal ExtensionMember? Member { get; private set; }

        internal bool IsNative => Native is not null;

        /// <summary>Every claim on the name; more than one means the name is in dispute.</summary>
        internal List<string> Contenders { get; }

        /// <summary>How many claims there are, which is what decides whether the name is a placeholder.</summary>
        internal int Holds => Contenders.Count;

        internal static Claim ForNative(PropertyModel property) => new(property.Name, property, member: null);

        internal static Claim ForExtension(string name, ExtensionMember member) =>
            new(name, native: null, member);

        /// <summary>
        /// Adds a second claim on an extension name. The C# rules decide it where they can: a claim on a
        /// more specific receiver hides the other, exactly as a derived property hides a base one, and
        /// anything else is a dispute the analyzer reports at the use site.
        /// </summary>
        internal void Add(ExtensionMember member)
        {
            if (Contenders.Count > 1)
            {
                Contenders.Add(member.Contender);
                return;
            }

            if (Member!.Receiver != member.Receiver && Member.ReceiverChain.Contains(member.Receiver))
            {
                return;
            }

            if (Member.Receiver != member.Receiver && member.ReceiverChain.Contains(Member.Receiver))
            {
                Member = member;
                Contenders.Clear();
                Contenders.Add(member.Contender);
                return;
            }

            Contenders.Add(member.Contender);
        }

        /// <summary>The property to emit for this name, once the name is known to be undisputed.</summary>
        internal PropertyModel PropertyFor(string name) =>
            Member is null ? Native! : PropertyOf(name, Member);

        private static PropertyModel PropertyOf(string name, ExtensionMember member) =>
            new(
                name,
                member.Type,
                "_" + Lower(name),
                member.IsEvent ? null : "Pristine" + name,
                PristineLiteral: member.UnsetLiteral,
                AddHandler: member.AddHandler,
                RemoveHandler: member.RemoveHandler,
                Container: member.Container,
                Accessor: member.Name,
                Receiver: member.ReceiverType,
                Documentation: member.Documentation);
    }
}

/// <summary>One <c>[assembly: VNodeExtensionPropertyName]</c> the application declared.</summary>
/// <param name="Container">The static class, the way a reader names it.</param>
/// <param name="Member">The name the node would otherwise expose.</param>
/// <param name="Name">The name to expose instead.</param>
/// <param name="Location">Where the attribute is, to report against.</param>
internal sealed record OverrideModel(string Container, string Member, string Name, Location Location);


