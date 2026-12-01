using System.Text;

namespace Kolvir.Spike.Hdr;

/// <summary>
/// Entry point for the HDR working-space spike. Every step writes into <c>spike-out/</c> and appends
/// its tables to <c>spike-out/RESULTS.md</c>, so the report is what the harness said rather than what
/// was remembered afterwards.
/// </summary>
internal static class Program
{
    /// <summary>Where the run writes. Overridden by <c>KOLVIR_SPIKE_OUT</c>.</summary>
    internal static string OutDirectory { get; } = ResolveOutDirectory();

    private static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.WriteLine("usage: Kolvir.Spike.Hdr <probe|demo|hdr|memory|perf|present|all>");
            return 2;
        }

        Directory.CreateDirectory(OutDirectory);

        var step = args[0];
        var log = new StringBuilder();
        log.AppendLine($"# HDR working space spike — measured results");
        log.AppendLine();
        log.AppendLine($"Run {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} on {Environment.MachineName}, "
            + $"SkiaSharp {typeof(SkiaSharp.SKSurface).Assembly.GetName().Version}, .NET {Environment.Version}.");
        log.AppendLine();

        try
        {
            switch (step)
            {
                case "probe":
                    CapabilityProbe.Run(log);
                    break;

                case "demo":
                    DemoSweep.Run(log);
                    break;

                case "crops":
                    Crops.Run(log);
                    break;

                case "hdr":
                    HdrScene.Run(log);
                    break;

                case "memory":
                    PerfAndMemory.Run(log, includePerf: false);
                    break;

                case "perf":
                    PerfAndMemory.Run(log, includePerf: true);
                    break;

                case "present":
                    PresentWindow.Run(log);
                    break;

                default:
                    Console.WriteLine($"unknown step '{step}'");
                    return 2;
            }
        }
        catch (Exception exception)
        {
            log.AppendLine();
            log.AppendLine($"## Run aborted");
            log.AppendLine();
            log.AppendLine("```");
            log.AppendLine(exception.ToString());
            log.AppendLine("```");
            Console.WriteLine(exception);
            File.WriteAllText(Path.Combine(OutDirectory, $"FAILED-{step}.md"), log.ToString());
            return 1;
        }

        string path = Path.Combine(OutDirectory, step == "probe" ? "RESULTS-probe.md" : $"RESULTS-{step}.md");
        File.WriteAllText(path, log.ToString());
        Console.WriteLine(log.ToString());
        Console.WriteLine($"written: {path}");
        return 0;
    }

    private static string ResolveOutDirectory()
    {
        if (Environment.GetEnvironmentVariable("KOLVIR_SPIKE_OUT") is { Length: > 0 } overridden)
        {
            return overridden;
        }

        // The harness lives in <repo>/spike/Kolvir.Spike.Hdr/, so the deliverable directory is five
        // levels up from the assembly's own build output: net10.0-windows, Release, bin, the project, spike.
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        return Path.Combine(directory.Parent?.Parent?.Parent?.Parent?.Parent?.FullName ?? Environment.CurrentDirectory, "spike-out");
    }
}
