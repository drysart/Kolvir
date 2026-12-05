using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Kolvir.Feature.Automation.Generators;

/// <summary>
/// Turns a compilation into the accessor set <c>Kolvir.Feature.Automation</c> uses to read and write
/// control properties and subscribe to control events.
/// </summary>
/// <remarks>
/// <para>
/// The generator is referenced by the <em>application</em>, not by the feature, which is why it walks
/// every referenced assembly rather than only the application's own source: the controls a script
/// wants to drive - <c>Panel</c>, <c>TextBox</c>, <c>VirtualList</c> - are metadata symbols in the
/// library's assembly. See <see cref="ControlCatalog"/> for the narrowing that makes that affordable.
/// </para>
/// <para>
/// <b>Registration is explicit.</b> The generated type is a static class the application names -
/// <c>ControlAccessors.All</c> - and there is no module initializer and no static hook that could
/// attach itself. An application that passes nothing gets no accessors, and every property command
/// then answers <c>no_accessors</c> naming the reason rather than throwing.
/// </para>
/// <para>
/// <b>The allowlist is a compile-time decision.</b> <c>KolvirAutomationTypes</c> limits generation to
/// some namespaces, trading coverage for image size; it arrives as a compiler-visible MSBuild property
/// from the package's <c>buildTransitive</c> props.
/// </para>
/// </remarks>
[Generator(LanguageNames.CSharp)]
public sealed class AutomationGenerator : IIncrementalGenerator
{
    /// <summary>The MSBuild property that limits generation to some namespaces.</summary>
    private const string AllowlistProperty = "build_property.KolvirAutomationTypes";

    /// <summary>The file name the accessor set is emitted under.</summary>
    private const string HintName = "Kolvir.Feature.Automation.ControlAccessors.g.cs";

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValueProvider<string> allowlist = context.AnalyzerConfigOptionsProvider
            .Select(static (provider, _) =>
                provider.GlobalOptions.TryGetValue(AllowlistProperty, out string? value) ? value ?? string.Empty : string.Empty);

        context.RegisterSourceOutput(
            context.CompilationProvider.Combine(allowlist),
            static (production, input) => Generate(production, input.Left, input.Right));
    }

    private static void Generate(SourceProductionContext production, Compilation compilation, string allowlist)
    {
        ImmutableArray<string> namespaces = Parse(allowlist);
        var clock = Stopwatch.StartNew();
        var conversions = new ConversionTable();
        ControlCatalog catalog = ControlCatalog.Build(compilation, conversions, namespaces, production.CancellationToken);

        clock.Stop();

        string source = AccessorEmitter.Emit(
            compilation,
            catalog,
            conversions,
            namespaces,
            clock.ElapsedMilliseconds);

        production.AddSource(HintName, SourceText.From(source, Encoding.UTF8));
    }

    /// <summary>
    /// Reads the semicolon-separated list MSBuild passes, ignoring the empty entries a trailing
    /// separator leaves behind.
    /// </summary>
    private static ImmutableArray<string> Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return ImmutableArray<string>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<string>();

        foreach (string entry in value!.Split([';', ','], StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = entry.Trim();

            if (trimmed.Length > 0)
            {
                builder.Add(trimmed);
            }
        }

        return builder.ToImmutable();
    }
}
