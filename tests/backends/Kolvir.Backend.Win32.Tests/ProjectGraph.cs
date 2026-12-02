using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// Reads this repository's project files, so a structural guard can state a fact about the graph that
/// a build would produce rather than about the process it happens to be running in.
/// </summary>
/// <remarks>
/// It reads the project files and not the evaluated graph because these tests run before anything has
/// resolved a transitive reference, and because the answer wanted here is "what does this project
/// declare", which is what a reviewer edits.
/// </remarks>
internal static class ProjectGraph
{
    /// <summary>The full path of a project in this repository, by its file name without the extension.</summary>
    /// <param name="name">The project name, such as <c>Kolvir.Minimal</c>.</param>
    internal static string Project(string name)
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
    internal static HashSet<string> Reach(string project)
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
    /// The property values one project file sets, by name.
    /// </summary>
    /// <param name="project">The project file to read.</param>
    /// <param name="name">The property name, such as <c>KolvirHdr</c>.</param>
    /// <remarks>
    /// A property that is only ever given a condition is still reported: a build on some target
    /// framework or configuration would set it, which is the conservative reading a guard wants.
    /// </remarks>
    internal static IReadOnlyList<string> PropertyValues(string project, string name)
    {
        XDocument document = XDocument.Load(project);

        return document
            .Descendants()
            .Where(element => element.Name.LocalName == name)
            .Select(element => element.Value.Trim())
            .ToList();
    }

    /// <summary>
    /// The project references one project file declares.
    /// </summary>
    /// <param name="project">The project file to read.</param>
    /// <remarks>
    /// Conditioned references are followed as though the condition held, which is the conservative
    /// direction: a reference that might apply on some target framework still ships on that framework.
    /// </remarks>
    internal static IEnumerable<string> ReferencesOf(string project)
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
    internal static string RepositoryRoot()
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
    internal static string Relative(string project) =>
        Path.GetRelativePath(RepositoryRoot(), project).Replace(Path.DirectorySeparatorChar, '/');
}
