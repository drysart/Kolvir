using System.Reflection;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.AssetLoading.Http.Tests;

/// <summary>
/// The structural proof that the HTTP package cannot name an image or a clip, and the behavioural proof
/// that a transport can produce a result type it has never heard of
/// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D12).
/// </summary>
/// <remarks>
/// <para>
/// <b>Three checks, in the order they matter.</b> The assembly reference set is the mechanical one: with
/// the core project reference dropped, a file in this package that named <c>ImageData</c> would not
/// compile, so the runtime check is a lock on the project file rather than on the code - and it fails if
/// somebody puts the reference back, which is the regression it exists for. The declared type and member
/// names are a cheap second pass that catches a pass-through reintroduced as <c>object</c>. The
/// behavioural check is the proof the other two are guarding: a transport that hands bytes to a decoder
/// it knows nothing about produces a <c>string</c>, and if that works the seam is real.
/// </para>
/// <para>
/// <b>One honest limit.</b> The reference check is reflection, so it is a test-assembly concern and never
/// runs in a trimmed application. That is fine: it is a build-time property under test, not runtime
/// behaviour.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("AssetLoading.Http")]
public sealed class TransportIsTypeAgnosticTests
{
    /// <summary>
    /// The one <c>Kolvir.*</c> assembly this package may name, and the only <c>Kolvir</c> reference it
    /// may have at all.
    /// </summary>
    private const string BasePackage = "Kolvir.Feature.AssetLoading";

    /// <summary>The identifiers that must not appear in a type name, a member name or a signature here.
    /// </summary>
    private static readonly string[] ForbiddenIdentifiers =
    [
        "ImageData",
        "Image",
        "IImageDataFactory",
        "AudioClip",
        "AudioClipFactory",
    ];

    [TestMethod]
    public void TheAssemblyReferencesTheBasePackageAndTheFrameworkOnly()
    {
        Assembly http = typeof(HttpAssetTransport).Assembly;
        string[] references = http.GetReferencedAssemblies()
            .Select(static name => name.Name!)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();

        // The regression this exists for: core coming back, which would let a pass-through compile.
        CollectionAssert.DoesNotContain(references, "Kolvir", "the core library must not be referenced");
        CollectionAssert.DoesNotContain(
            references,
            "Kolvir.Feature.Audio",
            "and neither must anything that produces a clip");

        string[] unexpected = references
            .Where(static name =>
                !string.Equals(name, BasePackage, StringComparison.Ordinal)
                && !name.StartsWith("System.", StringComparison.Ordinal)
                && !name.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal))
            .ToArray();

        Assert.AreEqual(
            0,
            unexpected.Length,
            "the package may reference the base package, System.* and Microsoft.Extensions.* and nothing else: "
            + string.Join(", ", unexpected));

        Assert.IsTrue(
            references.Contains(BasePackage, StringComparer.Ordinal),
            "and it does reference the base package, which is what the transport's interfaces live in");
    }

    [TestMethod]
    public void TheProjectFileDoesNotReferenceTheCoreLibrary()
    {
        // The check above reads the compiled assembly, and that is not the same thing as reading the
        // reference: the compiler emits an assembly reference only for an assembly whose types are used,
        // so a bare ProjectReference to core leaves no trace in the metadata at all. Verified by putting
        // the reference back without using it - the assembly check keeps passing. This one is what makes
        // the project file the lock that dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D12 says the test is.
        string project = ProjectFile();
        string directory = Path.GetDirectoryName(project)!;

        string[] core = XDocument.Load(project)
            .Descendants()
            .Where(static element => element.Name.LocalName == "ProjectReference")
            .Select(static element => (string?)element.Attribute("Include"))
            .Where(static include => include is not null)
            .Select(include => Path.GetFullPath(Path.Combine(directory, include!.Replace('\\', Path.DirectorySeparatorChar))))
            .Where(static path => string.Equals(Path.GetFileName(path), "Kolvir.csproj", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.AreEqual(
            0,
            core.Length,
            "the HTTP package must not reference the core library, or a file here could name ImageData again "
            + "and the compiler would stop being the guard: " + string.Join(", ", core));
    }

    [TestMethod]
    public void NoTypeOrMemberNamesAnImageOrAnAudioClip()
    {
        Assembly http = typeof(HttpAssetTransport).Assembly;
        var offenders = new List<string>();

        foreach (Type type in http.GetTypes())
        {
            string declared = type.FullName ?? type.Name;

            if (type.Namespace is string space
                && (string.Equals(space, "Kolvir", StringComparison.Ordinal)
                    || space.StartsWith("Kolvir.Imaging", StringComparison.Ordinal)
                    || space.StartsWith("Kolvir.Controls", StringComparison.Ordinal)))
            {
                offenders.Add($"{declared}: declared in {space}");
            }

            foreach (MemberInfo member in type.GetMembers(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (MentionsForbidden(member.Name))
                {
                    offenders.Add($"{declared}.{member.Name}: member name");
                }

                foreach (Type mentioned in MentionedTypes(member))
                {
                    if (MentionsForbidden(mentioned.Name))
                    {
                        offenders.Add($"{declared}.{member.Name}: {mentioned.Name} in its signature");
                    }
                }
            }
        }

        Assert.AreEqual(
            0,
            offenders.Count,
            "the package must not name imaging or audio anywhere, in a declaration or in a signature:"
            + Environment.NewLine
            + string.Join(Environment.NewLine, offenders));
    }

    [TestMethod]
    public async Task ATransportProducesAResultTypeItHasNeverHeardOf()
    {
        // The proof, not the guard: a decoder for string that this package has never seen, the real
        // HTTP transport under it, and the real manager between them. Nothing in the pipeline assumes
        // imaging - if it did, this would not compile, and if the transport narrowed what it could
        // produce, this would not return.
        var handler = new FakeHttpMessageHandler { Body = "the body's text"u8.ToArray() };
        var options = new HttpAssetTransportOptions { MessageHandler = handler };

        var services = new ServiceCollection();
        services.AddAssetLoading();
        services.AddAssetTransport(new HttpAssetTransport(options));
        services.AddAssetDecoder(new BodyTextDecoder());

        using ServiceProvider provider = services.BuildServiceProvider();
        IAssetLoaderProvider loaders = provider.GetRequiredService<IAssetLoaderProvider>();

        Assert.IsTrue(
            loaders.TryCreateAssetLoader("https://example.test/notes.txt", out IAssetLoader<string>? loader),
            "a decoder for another type is the whole of what a new result type needs");

        string text = await provider
            .GetRequiredService<IAssetLoadManager>()
            .LoadAsync(loader, null, CancellationToken.None);

        Assert.AreEqual("the body's text", text);
        Assert.AreEqual(1, handler.Count, "and it was one request, through the transport every image uses");
    }

    /// <summary>True when a name carries one of the identifiers that must not appear here.</summary>
    /// <param name="name">A member or type name.</param>
    private static bool MentionsForbidden(string name) =>
        ForbiddenIdentifiers.Any(identifier => name.Contains(identifier, StringComparison.Ordinal));

    /// <summary>
    /// The HTTP package's project file, found from the built test assembly by walking up to the solution
    /// rather than configured in a second place.
    /// </summary>
    /// <returns>The full path to the project under test.</returns>
    private static string ProjectFile()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (!File.Exists(Path.Combine(directory.FullName, "Kolvir.slnx")))
            {
                continue;
            }

            string project = Path.Combine(
                directory.FullName,
                "src",
                "features",
                "Kolvir.Feature.AssetLoading.Http",
                "Kolvir.Feature.AssetLoading.Http.csproj");

            Assert.IsTrue(File.Exists(project), $"the package's project file is not where the layout says: {project}");

            return project;
        }

        Assert.Fail($"No Kolvir.slnx above {AppContext.BaseDirectory}, so the project file cannot be found.");

        return string.Empty;
    }

    /// <summary>The types a member's signature names, so a pass-through parameter is caught.</summary>
    /// <param name="member">The member to read.</param>
    private static IEnumerable<Type> MentionedTypes(MemberInfo member)
    {
        switch (member)
        {
            case MethodBase method:
                foreach (ParameterInfo parameter in method.GetParameters())
                {
                    yield return parameter.ParameterType;
                }

                if (method is MethodInfo info)
                {
                    yield return info.ReturnType;
                }

                break;

            case PropertyInfo property:
                yield return property.PropertyType;

                break;

            case FieldInfo field:
                yield return field.FieldType;

                break;

            case EventInfo @event:
                yield return @event.EventHandlerType!;

                break;
        }
    }

    /// <summary>
    /// A decoder for <see cref="string"/>, which is the whole of what "a result type the transport has
    /// never heard of" costs an application.
    /// </summary>
    private sealed class BodyTextDecoder : IAssetDecoder<string>
    {
        /// <inheritdoc/>
        public async Task<string> DecodeAsync(AssetContent content, CancellationToken cancellationToken)
        {
            using var reader = new StreamReader(content.Stream, leaveOpen: true);

            return await reader.ReadToEndAsync(cancellationToken);
        }
    }
}
