using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// The structural guard on the diagnostic split: <c>Kolvir.Minimal</c> must not be able to reach
/// <c>Kolvir.Diagnostics</c>, and the demo must.
/// </summary>
/// <remarks>
/// <para>
/// The split is not enforced by a conditional compilation symbol, so nothing would stop the next person
/// from adding a <c>ProjectReference</c> for a debugging convenience and silently putting the report, the
/// bench and the resize trace back into every application's image. This test walks the reference graph
/// that <c>Kolvir.Minimal</c> actually has — project references, recursively, following conditioned ones
/// too — and fails if the diagnostics assembly is anywhere in it.
/// </para>
/// <para>
/// The second test is what stops the first from passing for the wrong reason: if the demo stopped
/// referencing the assembly, the guard would still be green while the demo's commands were broken.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Platform.Win32")]
public sealed class TheDiagnosticsAssemblyNeverShips
{
    private const string Diagnostics = "Kolvir.Diagnostics.csproj";

    [TestMethod]
    public void TheMinimalApplicationCannotReachTheDiagnosticsAssembly()
    {
        HashSet<string> reached = Reach(Project("Kolvir.Minimal"));

        // The walk has to be proven before its verdict means anything: the fixture reaches the backend
        // and the core, and a walker that found nothing would pass the assertion below for the wrong
        // reason.
        Assert.IsTrue(
            reached.Any(project => Path.GetFileName(project).Equals("Kolvir.Backend.Win32.csproj", StringComparison.OrdinalIgnoreCase)),
            "the walk reaches the Win32 backend, which is where the diagnostics would attach");
        Assert.IsTrue(reached.Count > 5, $"the walk found {reached.Count} project(s), which is too few to be the real graph");

        Assert.IsFalse(
            reached.Any(project => Path.GetFileName(project).Equals(Diagnostics, StringComparison.OrdinalIgnoreCase)),
            $"{Diagnostics} is in Kolvir.Minimal's reference graph, so a diagnostic would ship. "
            + "Reached through: "
            + string.Join(" -> ", reached.Select(Relative)));
    }

    [TestMethod]
    public void TheDemoAndTheTestsReachTheDiagnosticsAssembly()
    {
        // The demo is where the commands live, so it must reach it, or the guard above would pass while
        // --present-ladder, --colour-report and --colour-bench were broken.
        Assert.IsTrue(
            Reach(Project("Kolvir.Demo.App")).Any(project => Path.GetFileName(project).Equals(Diagnostics, StringComparison.OrdinalIgnoreCase)),
            "the demo must reference the diagnostics assembly: it is what --present-ladder prints from");
    }

    /// <summary>The full path of a project in this repository, by its file name without the extension.</summary>
    /// <param name="name">The project name, such as <c>Kolvir.Minimal</c>.</param>
    private static string Project(string name)
    {
        string root = RepositoryRoot();
        string? found = Directory
            .EnumerateFiles(Path.Combine(root, "src"), $"{name}.csproj", SearchOption.AllDirectories)
            .FirstOrDefault();

        Assert.IsNotNull(found, $"{name}.csproj was not found under src");
        return found;
    }

    /// <summary>Every project reachable from one, itself included.</summary>
    /// <param name="project">The project to start from.</param>
    private static HashSet<string> Reach(string project)
    {
        var reached = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(Path.GetFullPath(project));

        while (pending.Count > 0)
        {
            string current = pending.Pop();

            if (!reached.Add(current))
            {
                continue;
            }

            foreach (string reference in ReferencesOf(current))
            {
                pending.Push(reference);
            }
        }

        return reached;
    }

    /// <summary>
    /// The project references one project file declares.
    /// </summary>
    /// <param name="project">The project file to read.</param>
    /// <remarks>
    /// Conditioned references are followed as though the condition held, which is the conservative
    /// direction: a reference that might apply on some target framework still ships on that framework.
    /// </remarks>
    private static IEnumerable<string> ReferencesOf(string project)
    {
        XDocument document = XDocument.Load(project);
        string folder = Path.GetDirectoryName(project)!;

        foreach (XElement element in document.Descendants().Where(element => element.Name.LocalName == "ProjectReference"))
        {
            string? include = element.Attribute("Include")?.Value;

            if (!string.IsNullOrWhiteSpace(include))
            {
                yield return Path.GetFullPath(Path.Combine(folder, include.Replace('\\', Path.DirectorySeparatorChar)));
            }
        }
    }

    /// <summary>The repository root, found by walking up from the test binary to the solution file.</summary>
    private static string RepositoryRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);

        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Kolvir.slnx")))
        {
            folder = folder.Parent;
        }

        Assert.IsNotNull(folder, "the repository root (the folder holding Kolvir.slnx) was not found above the test binary");
        return folder.FullName;
    }

    /// <summary>A project path relative to the repository root, for a message a reader can act on.</summary>
    /// <param name="project">The absolute path.</param>
    private static string Relative(string project) =>
        Path.GetRelativePath(RepositoryRoot(), project).Replace(Path.DirectorySeparatorChar, '/');
}
