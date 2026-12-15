using System.Diagnostics;
using Kolvir;
using SkiaSharp;

namespace RichLabelBench;

/// <summary>
/// Prices the parallel <see cref="RichLabel"/> pre-measure: what attaching a chat channel full of
/// long, span-heavy messages costs the UI thread with background tokenizing on and off.
/// </summary>
/// <remarks>
/// <para>
/// Each run builds labels detached, attaches them to one panel under <see cref="Control.SuspendLayout"/>
/// - the way a channel is populated before it is shown - and then measures every label at the width
/// it will be drawn at, which is where the tokenizing used to happen serially on the UI thread. That
/// measurement is what is timed, so the two runs differ only in where the shaping work runs: on this
/// thread, or on threadpool threads started while the labels were attaching. The vocabulary is unique
/// per label and per run: the realization's width cache would otherwise make every run after the first
/// nearly free and the comparison meaningless. Run it in Release; Debug numbers measure the
/// debugger-shaped code paths.
/// </para>
/// <para>
/// Usage: <c>dotnet run -c Release --project tools/richlabel-bench</c>, optionally
/// <c>--labels 300 --words 120 --runs 3</c>.
/// </para>
/// </remarks>
internal static class Program
{
    private const string Family = "IBM Plex Sans";
    private const string ResourceName = "RichLabelBench.Fonts.IBMPlexSans-Regular.ttf";

    private static int Main(string[] args)
    {
        int labelCount = Option(args, "--labels", 200);
        int wordsPerLabel = Option(args, "--words", 100);
        int runs = Option(args, "--runs", 3);
        int styleSpans = Option(args, "--style-spans", 0);
        int spanWords = Option(args, "--span-words", 2);
        bool profile = HasFlag(args, "--profile");
        bool paint = HasFlag(args, "--paint");
        bool relayout = HasFlag(args, "--relayout");
        string engine = OptionString(args, "--engine", "legacy");
        if (string.Equals(engine, "legacy", StringComparison.OrdinalIgnoreCase))
        {
            Environment.SetEnvironmentVariable("KOLVIR_RICHLABEL_SKPARAGRAPH", "0");
        }
        else if (string.Equals(engine, "skparagraph", StringComparison.OrdinalIgnoreCase))
        {
            Environment.SetEnvironmentVariable("KOLVIR_RICHLABEL_SKPARAGRAPH", "1");
        }

        RegisterFont();
        RichLabel.PreMeasureMinTextLength = 0;
        RichLabel.ProfileTimings = profile;

        int totalWords = labelCount * wordsPerLabel;

        // Why tokenizing measures in batches: on this platform, concurrent short-text native
        // measuring calls collapse inside Skia - many threads measuring one word at a time run
        // far slower than one thread doing the same work - while long calls scale across cores.
        // Tokenizing therefore asks for a whole span's widths in one batched call per span.
        {
            var probeFont = new Font(Family, 13f);
            int probeWords = Math.Max(totalWords, 20000);
            string[] ProbeWords(string prefix) =>
                Enumerable.Range(0, probeWords).Select(i => $"{prefix}{i}w{i % 997}").ToArray();

            var serialWords = ProbeWords("scaleSer");
            Console.WriteLine($"Scaling, serial per-word Font.MeasureWidth over {probeWords} words: {Time(() => { foreach (var w in serialWords) { probeFont.MeasureWidth(w); } }):F0} ms");

            var parallelWords = ProbeWords("scalePar");
            Console.WriteLine($"Scaling, parallel per-word Font.MeasureWidth, degree 8:              {Time(() => Parallel.ForEach(parallelWords, new ParallelOptions { MaxDegreeOfParallelism = 8 }, w => probeFont.MeasureWidth(w))):F0} ms");

            var packedFont = probeFont.Realize().SkFont;
            var chunks = ProbeWords("scaleChunk").Chunk(100).Select(c => string.Join(" ", c)).ToArray();
            Console.WriteLine($"Scaling, parallel MeasureText over 100-word chunks, degree 8:         {Time(() => Parallel.ForEach(chunks, new ParallelOptions { MaxDegreeOfParallelism = 8 }, c => packedFont.MeasureText(c))):F0} ms");
            Console.WriteLine();
        }

        Console.WriteLine($"RichLabel pre-measure bench - {labelCount} labels x {wordsPerLabel} words" +
            (styleSpans > 0 ? " x " + styleSpans + " alternating style spans x " + spanWords + " words" : string.Empty) +
            (engine.Length > 0 ? " [" + engine + "]" : string.Empty) +
            $", {runs} runs each");
        Console.WriteLine($"Logical processors: {Environment.ProcessorCount}");
        Console.WriteLine();

        // A warm-up run first: the first measurement in a process pays for loading the face and
        // priming Skia, which is not the cost being compared.
        RunOnce(labelCount, wordsPerLabel, styleSpans, spanWords, preMeasure: false, run: 0, profile, paint, relayout);
        RunOnce(labelCount, wordsPerLabel, styleSpans, spanWords, preMeasure: true, run: 0, profile, paint, relayout);

        var serial = new List<double>();
        var parallel = new List<double>();

        for (int run = 1; run <= runs; run++)
        {
            serial.Add(RunOnce(labelCount, wordsPerLabel, styleSpans, spanWords, preMeasure: false, run, profile, paint, relayout));
            parallel.Add(RunOnce(labelCount, wordsPerLabel, styleSpans, spanWords, preMeasure: true, run, profile, paint, relayout));
        }

        Console.WriteLine();
        Console.WriteLine($"Synchronous tokenize : median {Median(serial),6:F0} ms  (runs: {string.Join(", ", serial.Select(ms => ms.ToString("F0")))})");
        Console.WriteLine($"Parallel pre-measure  : median {Median(parallel),6:F0} ms  (runs: {string.Join(", ", parallel.Select(ms => ms.ToString("F0")))})");
        Console.WriteLine($"Parallel is {Median(serial) / Median(parallel):F1}x the synchronous time (above 1 means faster)");
        return 0;
    }

    /// <summary>
    /// Builds the labels detached, attaches them to one suspended panel - which is what starts the
    /// background tokenize - and times from just before the attaches to the end of measuring every
    /// label at the width it will be drawn at.
    /// </summary>
    private static double RunOnce(
        int labelCount,
        int wordsPerLabel,
        int styleSpans,
        int spanWords,
        bool preMeasure,
        int run,
        bool profile,
        bool paint,
        bool relayout)
    {
        RichLabel.PreMeasureEnabled = preMeasure;
        if (profile)
        {
            RichLabel.ResetSkParagraphProfile();
        }

        // The mode is part of every word so the parallel run cannot free-ride on widths the
        // synchronous run cached - the two runs must pay for shaping the same amount of text.
        string mode = preMeasure ? "par" : "ser";

        var labels = new List<RichLabel>(labelCount);
        for (int i = 0; i < labelCount; i++)
        {
            var label = new RichLabel { Font = new Font(Family, 13f) };
            if (styleSpans > 0)
            {
                for (int span = 0; span < styleSpans; span++)
                {
                    var prefix = $"r{run}{mode}s{span}l{i}";
                    var spanText = spanWords == 1
                        ? $"{prefix}word0"
                        : string.Join(" ", Enumerable.Range(0, spanWords).Select(w => $"{prefix}word{w}"));
                    label.AddSpan(new TextSpan(spanText)
                    {
                        Bold = span % 2 == 0,
                        Italic = span % 3 == 0,
                        ForeColor = span % 2 == 0
                            ? new SKColor(0x11, 0x22, 0x33)
                            : new SKColor(0x88, 0x22, 0x11),
                    });
                }
            }
            else
            {
                // Four spans per message, the way a chat line mixes prose, a mention and a link.
                for (int span = 0; span < 4; span++)
                {
                    label.AddText(Message($"r{run}{mode}s{span}l{i}", wordsPerLabel / 4));
                }
            }

            labels.Add(label);
        }

        var panel = new Panel { Font = new Font(Family, 13f) };
        var stopwatch = Stopwatch.StartNew();

        panel.SuspendLayout();
        foreach (var label in labels)
        {
            panel.Controls.Add(label);
        }

        panel.ResumeLayout();
        double attachMs = stopwatch.Elapsed.TotalMilliseconds;
        int pendingAfterResume = labels.Count(l => l.HasPendingPreMeasure);
        var measureWatch = Stopwatch.StartNew();

        // The panel arranges unsized children without measuring them, so the first layout of each
        // label is driven explicitly - at the width a chat column would give it - which is the pass
        // whose cost is being compared. Resuming layout first means the measurement cannot hide
        // inside a deferred pass.
        double totalHeight = 0;
        var sizes = new SKSize[labelCount];
        for (int i = 0; i < labelCount; i++)
        {
            sizes[i] = labels[i].Measure(new SKSize(480f, float.PositiveInfinity));
            totalHeight += sizes[i].Height;
        }

        measureWatch.Stop();
        double measureMs = measureWatch.Elapsed.TotalMilliseconds;
        string measureProfile = profile ? ProfileReport() : string.Empty;

        string paintReport = string.Empty;
        if (paint)
        {
            if (profile)
            {
                RichLabel.ResetSkParagraphProfile();
            }

            float maxHeight = MathF.Max(1f, sizes.Max(s => s.Height));
            using var bitmap = new SKBitmap(480, (int)MathF.Ceiling(maxHeight));
            using var canvas = new SKCanvas(bitmap);
            bitmap.Erase(SKColors.White);
            var paintWatch = Stopwatch.StartNew();
            for (int i = 0; i < labelCount; i++)
            {
                labels[i].Bounds = new SKRect(0f, 0f, 480f, sizes[i].Height);
                labels[i].Render(canvas);
            }

            paintWatch.Stop();
            paintReport = $" paint {paintWatch.Elapsed.TotalMilliseconds:F0} ms" + (profile ? ProfileReport("paint") : string.Empty);
        }

        string relayoutReport = string.Empty;
        if (relayout)
        {
            if (profile)
            {
                RichLabel.ResetSkParagraphProfile();
            }

            var relayoutWatch = Stopwatch.StartNew();
            foreach (var label in labels)
            {
                label.Measure(new SKSize(400f, float.PositiveInfinity));
            }

            relayoutWatch.Stop();
            relayoutReport = $" relayout {relayoutWatch.Elapsed.TotalMilliseconds:F0} ms" + (profile ? ProfileReport("relayout") : string.Empty);
        }

        stopwatch.Stop();

        foreach (var label in labels)
        {
            label.Dispose();
        }

        panel.Dispose();

        double ms = stopwatch.Elapsed.TotalMilliseconds;
        if (run > 0)
        {
            Console.WriteLine($"  {(preMeasure ? "parallel  " : "synchronous")} run {run}: {ms,6:F0} ms to lay out {labelCount} labels ({totalHeight:F0} px of text; attach {attachMs:F0} ms, pending {pendingAfterResume}, measure {measureMs:F0} ms{paintReport}{relayoutReport})");
            if (profile)
            {
                Console.WriteLine($"    measure phases: {measureProfile}");
            }
        }

        return ms;
    }

    /// <summary>A sentence of <paramref name="wordCount"/> words that no other label or run ever repeats.</summary>
    private static string Message(string prefix, int wordCount) =>
        string.Join(" ", Enumerable.Range(0, wordCount).Select(i => $"{prefix}word{i}"));

    private static double Time(Action action)
    {
        var stopwatch = Stopwatch.StartNew();
        action();
        stopwatch.Stop();
        return stopwatch.Elapsed.TotalMilliseconds;
    }

    private static string ProfileReport(string prefix = "profile")
    {
        double Ms(long ticks) => ticks / (double)Stopwatch.Frequency * 1000.0;
        return $"{prefix} (sum ms): req {Ms(RichLabel.ProfileRequestTicks):F1}/{RichLabel.ProfileRequestCount}, " +
               $"collect {Ms(RichLabel.ProfileCollectionTicks):F1} (create {Ms(RichLabel.ProfileCollectionCreateTicks):F1}/{RichLabel.ProfileCollectionCreateCount}), " +
               $"builder {Ms(RichLabel.ProfileBuilderTicks):F1}, add {Ms(RichLabel.ProfileAddTicks):F1}, " +
               $"build {Ms(RichLabel.ProfileBuildTicks):F1}, layout {Ms(RichLabel.ProfileLayoutTicks):F1}, " +
               $"finish {Ms(RichLabel.ProfileFinishTicks):F1}/{RichLabel.ProfileCompletionCount} lines {RichLabel.ProfileLineCount}, " +
               $"spans {RichLabel.ProfileSpanCount}, place {Ms(RichLabel.ProfilePlaceTicks):F1}, " +
               $"paintRec {Ms(RichLabel.ProfilePaintRecordTicks):F1}, paintReplay {Ms(RichLabel.ProfilePaintReplayTicks):F1}";
    }

    private static bool HasFlag(string[] args, string name)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == name)
            {
                return true;
            }
        }

        return false;
    }

    private static double Median(List<double> values)
    {
        var sorted = values.OrderBy(ms => ms).ToArray();
        return sorted.Length % 2 == 1
            ? sorted[sorted.Length / 2]
            : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2.0;
    }

    private static int Option(string[] args, string name, int fallback)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == name && int.TryParse(args[i + 1], out int value))
            {
                return value;
            }
        }

        return fallback;
    }

    private static string OptionString(string[] args, string name, string fallback)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == name)
            {
                return args[i + 1];
            }
        }

        return fallback;
    }

    private static byte[] FontBytes()
    {
        using var resource = typeof(Program).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The embedded font '{ResourceName}' is missing.");
        using var buffer = new MemoryStream();
        resource.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static void RegisterFont() => FontRegistry.Current.Register(Family, FontBytes());
}
