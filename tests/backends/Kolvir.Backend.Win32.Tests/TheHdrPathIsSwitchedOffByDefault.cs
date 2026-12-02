using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// The structural guard on the HDR feature switch: the default is off and it ships in Kolvir's own build
/// assets, the fixture does not opt in, the demo does, and the property the whole thing hangs on is
/// declared in the one shape the trimmer recognises.
/// </summary>
/// <remarks>
/// <para>
/// A feature switch is a quiet thing to break. Misspelling the attribute's name, moving the switch name
/// into a constant, or replacing <c>AppContext.TryGetSwitch</c> with a field all leave code that
/// compiles, runs, and reports the right answer at run time - while the trimmer stops folding and the
/// published image silently grows by a sixth. The last test here is the one that catches that, because
/// it reads the attribute the trimmer reads.
/// </para>
/// <para>
/// The first three tests are about where the default lives. The user's objection to a feature switch
/// was that it reads as opt-<i>out</i>: an application would have to ask to be trimmed. It does not,
/// because the false default is declared in Kolvir's build assets and every referencing project
/// inherits it, so the tests assert that this stays true and that nothing quietly overrides it.
/// </para>
/// <para>
/// What these tests cannot see is the published image. They read the same declarations the build reads,
/// so a change that breaks the fold without changing a declaration - an unreachable-by-reasoning root,
/// say - passes here. The image is where that is settled, by publishing <c>Kolvir.Minimal</c> and
/// reading the size; the numbers are in <c>dev-docs/PRESENT-LADDER.md</c>.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Platform.Win32")]
public sealed class TheHdrPathIsSwitchedOffByDefault
{
    private const string Switch = "Kolvir.Hdr";

    [TestMethod]
    public void TheBuildAssetsDeclareTheHdrSwitchOff()
    {
        // The file NuGet consumers import automatically and this repository imports once from
        // Directory.Build.targets. A default that lived in an application would be the opt-out the user
        // rejected; a default that lives here is inherited by doing nothing.
        string targets = Path.Combine(
            ProjectGraph.RepositoryRoot(),
            "src", "core", "Kolvir", "buildTransitive", "Kolvir.targets");

        Assert.IsTrue(File.Exists(targets), "Kolvir's build assets were not found where the package puts them");

        string text = File.ReadAllText(targets);

        StringAssert.Contains(
            text,
            "<KolvirHdr Condition=\"'$(KolvirHdr)' == ''\">false</KolvirHdr>",
            "the build assets must default KolvirHdr to false, so an application that says nothing pays nothing");

        StringAssert.Contains(
            text,
            "Include=\"Kolvir.Hdr\"",
            "the build assets must declare the runtime configuration option the switch is read from");

        StringAssert.Contains(
            text,
            "Trim=\"true\"",
            "the option must be marked for trimming, or it is a runtime value the trimmer cannot fold on");
    }

    [TestMethod]
    public void TheMinimalApplicationDoesNotOptIntoTheHdrPath()
    {
        // The measurement fixture is the one application whose size is the floor every feature is judged
        // against. Opting it in would put the ladder into the number it exists to exclude.
        string minimal = ProjectGraph.Project("Kolvir.Minimal");

        IReadOnlyList<string> declared = ProjectGraph.PropertyValues(minimal, "KolvirHdr");

        Assert.AreEqual(
            0,
            declared.Count,
            "Kolvir.Minimal must not set KolvirHdr: it is the fixture every feature's cost is measured against, "
            + "and it must publish the stripped image. Found: " + string.Join(", ", declared));
    }

    [TestMethod]
    public void TheDemoOptsIntoTheHdrPath()
    {
        // If the demo stopped opting in, every ladder command would still compile and would quietly
        // measure the SDR fall-through - and the guard above would be green while the user's workflow
        // answered the wrong question.
        string demo = ProjectGraph.Project("Kolvir.Demo.App");

        IReadOnlyList<string> declared = ProjectGraph.PropertyValues(demo, "KolvirHdr");

        Assert.AreEqual(1, declared.Count, "the demo must set KolvirHdr exactly once");
        Assert.AreEqual("true", declared[0], "the demo is the application that carries the ladder");
    }

    [TestMethod]
    public void TheSwitchIsDeclaredInTheShapeTheTrimmerRecognises()
    {
        // The trimmer substitutes a property annotated with FeatureSwitchDefinitionAttribute, and only
        // when its body is AppContext.TryGetSwitch with the same literal. Reading the attribute here is
        // what makes a rename or a refactor of that property fail a test instead of costing 150 KB.
        PropertyInfo property = typeof(KolvirHdrFeature).GetProperty(
            "IsEnabled",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            ?? throw new AssertFailedException("KolvirHdrFeature.IsEnabled was not found: the switch the whole gate hangs on is gone");

        FeatureSwitchDefinitionAttribute? definition = property.GetCustomAttribute<FeatureSwitchDefinitionAttribute>();

        Assert.IsNotNull(
            definition,
            "KolvirHdrFeature.IsEnabled must carry [FeatureSwitchDefinition(\"" + Switch + "\")], "
            + "or the trimmer keeps every branch it guards");

        Assert.AreEqual(Switch, definition.SwitchName, "the switch name must be the one the build assets declare");
        Assert.AreEqual(typeof(bool), property.PropertyType, "a feature switch property is a bool, so it can fold to a constant");
    }
}
