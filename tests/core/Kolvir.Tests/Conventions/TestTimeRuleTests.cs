using System.Text.RegularExpressions;

namespace Kolvir.Tests.Conventions;

/// <summary>
/// The rule from <c>dev-docs/TESTING-RUNBOOK.md</c> ("Deterministic tests"), enforced rather than
/// merely written down: no test source waits on the system clock or measures it, unless the line
/// says why it has to.
/// </summary>
/// <remarks>
/// <para>
/// A rule nobody can enforce decays, and this one had already decayed twice: a frame-floor test
/// compared the system clock across a sleep (#248 fixed it), and a Win32 resource test compared
/// processor time over two 1.5-second sleeps against a fixed tolerance. Both passed, both were the
/// wrong question, and both failed on a busy machine rather than on a broken build. A paragraph in a
/// runbook does not stop the next person from reaching for <c>Thread.Sleep</c>, because a sleep is
/// the shortest route to "wait until it has happened" - which is exactly why the answer to it is
/// mechanical.
/// </para>
/// <para>
/// This scans every <c>.cs</c> file under <c>tests/</c> - the suites and their support code - and
/// fails with the file, the line and the pattern. The escape hatch is a comment,
/// <c>// wall-clock-exempt: &lt;reason&gt;</c>, on the line or in the contiguous comment block
/// immediately above it: a test that genuinely cannot be made deterministic (a GPU present path, a
/// real compositor's pacing) states its reason where the number is taken, and a reviewer sees the
/// decision instead of having to infer it. The reason's text is not parsed, because a machine cannot
/// judge a justification - only require one.
/// </para>
/// <para>
/// What this cannot see, and the runbook says so instead: an assertion whose tolerance is expressed
/// against a value measured three lines up (<c>worst &lt; 1500</c>, where <c>worst</c> came from a
/// stopwatch). The assertion-on-elapsed rule below catches the direct spelling; the measured-variable
/// form is covered by requiring the marker on the measurement itself, which is why a stopwatch is one
/// of the patterns and not only a sleep.
/// </para>
/// <para>
/// <c>TimeProvider.System</c> is deliberately not a pattern. Restoring the process's clock in a test
/// cleanup is the one legitimate appearance of it - <c>UndoClock.Current</c> is static, so a suite
/// that never put it back would leak one test's clock into the next - and no mechanical scan can tell
/// that assignment apart from a test that installs the system clock and then measures it. The runbook
/// draws that line; this file cannot.
/// </para>
/// </remarks>
[TestClass]
public sealed class TestTimeRuleTests
{
    /// <summary>The comment that turns a wall-clock use into a stated decision, with a reason after it.</summary>
    private const string Exemption = "wall-clock-exempt:";

    /// <summary>
    /// The mechanisms a test may not use: anything that sleeps, and anything that reads or measures
    /// the machine's own clock.
    /// </summary>
    /// <remarks>
    /// A signalling wait - <c>SemaphoreSlim.Wait</c>, <c>SpinWait.SpinUntil</c>,
    /// <c>ManualResetEventSlim.Wait</c> - is absent on purpose. The assertion is on the condition it
    /// waited for, and its timeout is a hang guard rather than a threshold: a slow runner makes it
    /// wait longer and changes nothing about the result.
    /// </remarks>
    private static readonly (string Name, Regex Pattern)[] WallClockMechanisms =
    [
        ("Thread.Sleep", new Regex(@"\bThread\.Sleep\s*\(", RegexOptions.CultureInvariant)),
        ("Task.Delay", new Regex(@"\bTask\.Delay\s*\(", RegexOptions.CultureInvariant)),
        ("Thread.SpinWait", new Regex(@"\bThread\.SpinWait\s*\(", RegexOptions.CultureInvariant)),
        ("Stopwatch.StartNew", new Regex(@"\bStopwatch\.StartNew\s*\(", RegexOptions.CultureInvariant)),
        ("Stopwatch.GetTimestamp", new Regex(@"\bStopwatch\.GetTimestamp\s*\(", RegexOptions.CultureInvariant)),
        ("Stopwatch.GetElapsedTime", new Regex(@"\bStopwatch\.GetElapsedTime\s*\(", RegexOptions.CultureInvariant)),
        ("new Stopwatch", new Regex(@"\bnew\s+(System\.Diagnostics\.)?Stopwatch\s*\(", RegexOptions.CultureInvariant)),
        ("DateTime.Now", new Regex(@"\bDateTime\.(Now|UtcNow)\b", RegexOptions.CultureInvariant)),
        ("DateTimeOffset.Now", new Regex(@"\bDateTimeOffset\.(Now|UtcNow)\b", RegexOptions.CultureInvariant)),
        ("Environment.TickCount", new Regex(@"\bEnvironment\.TickCount(64)?\b", RegexOptions.CultureInvariant)),
    ];

    /// <summary>
    /// An assertion that reads a duration straight off a stopwatch, which is the direct spelling of a
    /// wall-clock threshold. The measured-into-a-variable form (<c>worst &lt; 1500</c>, three lines
    /// below the stopwatch that produced <c>worst</c>) is out of a scan's reach; requiring the marker
    /// on the measurement is what covers that.
    /// </summary>
    /// <remarks>
    /// It is deliberately narrow. A control's own <c>Elapsed</c> - an animation's position on a
    /// timeline the test advanced by hand - is a deterministic value and matches nothing here, where a
    /// looser "an assertion mentions Elapsed" would flag every one of them.
    /// </remarks>
    private static readonly Regex ElapsedInAssertion = new(
        @"\bAssert\.[A-Za-z]+\s*\(.*(\bStopwatch\b|\.Elapsed\.Total)",
        RegexOptions.CultureInvariant);

    [TestMethod]
    public void NoTestWaitsOnTheSystemClockOrMeasuresIt()
    {
        string root = RepositoryRoot();
        var sources = TestSources(root, Path.Combine(root, "tests"));
        int scanned = sources.Count;

        // A rule that scans nothing passes for the wrong reason, so the scan says what it looked at.
        // The floor is a floor rather than an exact figure: adding a suite must not fail this test.
        Assert.IsTrue(
            scanned > 100,
            $"the rule scanned {scanned} test sources, which is too few to be the suites - the repository "
            + "root or the source list has gone wrong, and the rule would now pass by looking at nothing");

        var violations = new List<string>();

        foreach (string file in sources)
        {
            string relative = Path.GetRelativePath(root, file);
            string[] lines = File.ReadAllLines(file);

            for (int index = 0; index < lines.Length; index++)
            {
                string line = WithoutComment(lines[index]);

                foreach ((string name, Regex pattern) in WallClockMechanisms)
                {
                    if (pattern.IsMatch(line))
                    {
                        Record(violations, relative, index + 1, name, lines);
                    }
                }

                if (ElapsedInAssertion.IsMatch(line))
                {
                    Record(violations, relative, index + 1, "an assertion on elapsed time", lines);
                }
            }
        }

        Assert.AreEqual(
            0,
            violations.Count,
            "A test may not wait on or measure the system clock: it must drive an injected TimeProvider "
            + "instead (dev-docs/TESTING-RUNBOOK.md, \"Deterministic tests\"). "
            + $"{violations.Count} offending line(s), each needing a fix or a "
            + "\"// wall-clock-exempt: <reason>\" comment:"
            + Environment.NewLine
            + string.Join(Environment.NewLine, violations));
    }

    private static void Record(List<string> violations, string relative, int line, string name, string[] lines)
    {
        if (!HasExemption(lines, line - 1))
        {
            violations.Add($"{relative}:{line}: {name}");
        }
    }

    /// <summary>
    /// True when the line carries the exemption, or when the comment block immediately above it does.
    /// The block is contiguous and broken by a blank line, so an exemption states a decision about one
    /// measurement rather than about a whole file.
    /// </summary>
    private static bool HasExemption(string[] lines, int index)
    {
        if (lines[index].Contains(Exemption, StringComparison.Ordinal))
        {
            return true;
        }

        for (int above = index - 1; above >= 0; above--)
        {
            string text = lines[above].Trim();

            if (!text.StartsWith("//", StringComparison.Ordinal))
            {
                return false;
            }

            if (text.Contains(Exemption, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The line with its trailing comment removed, so a comment about a sleep is not a sleep. Only
    /// <c>//</c> is handled: a <c>/* */</c> block in a test source is rare enough that a hit inside one
    /// is cheaper to exempt than to parse around.
    /// </summary>
    private static string WithoutComment(string line)
    {
        int comment = line.IndexOf("//", StringComparison.Ordinal);
        return comment < 0 ? line : line[..comment];
    }

    private static List<string> TestSources(string root, string tests)
    {
        var sources = new List<string>();

        foreach (string file in Directory.EnumerateFiles(tests, "*.cs", SearchOption.AllDirectories))
        {
            // This file names every pattern it forbids, so it would fail itself.
            if (Path.GetFileName(file) == $"{nameof(TestTimeRuleTests)}.cs")
            {
                continue;
            }

            string relative = Path.GetRelativePath(root, file);

            if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(segment => segment is "bin" or "obj"))
            {
                continue;
            }

            sources.Add(file);
        }

        sources.Sort(StringComparer.Ordinal);
        return sources;
    }

    /// <summary>
    /// The repository root, found by walking up from the test binary until the solution is there. The
    /// scan needs the sources rather than the built assembly, and this is what tells the test where
    /// the checkout is without a path being configured in a second place.
    /// </summary>
    private static string RepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Kolvir.slnx")))
            {
                return directory.FullName;
            }
        }

        Assert.Fail($"No Kolvir.slnx above {AppContext.BaseDirectory}, so the test sources cannot be found.");
        return string.Empty;
    }
}
