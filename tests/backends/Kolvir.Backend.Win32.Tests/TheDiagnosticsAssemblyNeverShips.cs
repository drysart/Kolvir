using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// The structural guard on the diagnostic split: <c>Kolvir.Minimal</c> must not be able to reach
/// <c>Kolvir.Backend.Win32.HdrDiagnostics</c>, and the demo must.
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
    private const string Diagnostics = "Kolvir.Backend.Win32.HdrDiagnostics.csproj";

    [TestMethod]
    public void TheMinimalApplicationCannotReachTheDiagnosticsAssembly()
    {
        // The project this guard names has to exist, or a rename turns it into a walk that looks for
        // something that is no longer there and always finds nothing - green, and worthless.
        ProjectGraph.Project("Kolvir.Backend.Win32.HdrDiagnostics");

        HashSet<string> reached = ProjectGraph.Reach(ProjectGraph.Project("Kolvir.Minimal"));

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
            + string.Join(" -> ", reached.Select(ProjectGraph.Relative)));
    }

    [TestMethod]
    public void TheDemoAndTheTestsReachTheDiagnosticsAssembly()
    {
        // The demo is where the commands live, so it must reach it, or the guard above would pass while
        // --present-ladder, --colour-report and --colour-bench were broken.
        Assert.IsTrue(
            ProjectGraph.Reach(ProjectGraph.Project("Kolvir.Demo.App")).Any(project => Path.GetFileName(project).Equals(Diagnostics, StringComparison.OrdinalIgnoreCase)),
            "the demo must reference the diagnostics assembly: it is what --present-ladder prints from");
    }
}
