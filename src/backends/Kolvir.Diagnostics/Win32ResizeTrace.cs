using System.Globalization;
using System.Text;

using Kolvir.Backend.Win32;

namespace Kolvir.Diagnostics;

/// <summary>
/// A rolling record of what a resize actually costs on the machine it runs on: how many size messages
/// were folded into one rebuild, and the milliseconds spent in each step of it.
/// </summary>
/// <remarks>
/// <para>
/// <b>This exists because this machine cannot answer the question.</b> A resize measures about a
/// millisecond here, on a software rasteriser with a chain it can rebuild instantly, and the reader's
/// machine reports it as horrible. The difference is not in the code path but in the driver: a paced
/// chain waits on a real object on real hardware, an F16 retained surface is a 4K allocation, and
/// neither of those is visible from here. So the tier records its own numbers and a report carries
/// them back.
/// </para>
/// <para>
/// Recording costs two reads of the performance counter per rebuild and a list append, and nothing at
/// all while it is off - which is the state everything ships in.
/// </para>
/// </remarks>
internal static class Win32ResizeTrace
{
    private static readonly object Gate = new();
    private static readonly List<Entry> Entries = [];
    private static readonly List<ConfigurationEntry> Configurations = [];
    private static readonly List<PreferenceEntry> Preferences = [];
    private static readonly List<FrameEntry> Frames = [];
    private static readonly List<MoveEntry> Moves = [];
    private static double _lastPaintMilliseconds;
    private const int LastFrames = 400;

    /// <summary>Size messages seen since the last rebuild, which is what "coalesced" means here.</summary>
    private static int _queued;

    private static double _lastPresentMilliseconds;
    private static double _worstPresentMilliseconds;

    /// <summary>Whether anything is being recorded. Off unless a report was asked for.</summary>
    internal static bool IsEnabled { get; private set; }

    /// <summary>Starts recording, discarding anything recorded before.</summary>
    internal static void Enable()
    {
        lock (Gate)
        {
            Entries.Clear();
            Configurations.Clear();
            Preferences.Clear();
            Frames.Clear();
            _lastPaintMilliseconds = 0;
            _queued = 0;
            _lastPresentMilliseconds = 0;
            _worstPresentMilliseconds = 0;
            IsEnabled = true;
        }
    }

    /// <summary>Stops recording.</summary>
    internal static void Disable() => IsEnabled = false;

    /// <summary>Notes that a size message arrived just now, so the report can label the frames around it.</summary>
    internal static void Sized() => _lastSizeTicks = System.Diagnostics.Stopwatch.GetTimestamp();

    /// <summary>True when a size message arrived within the last half second.</summary>
    /// <remarks>
    /// A label for the report, not a mode the present path can be in: nothing behaves differently because
    /// of it, and there is no state to leave set.
    /// </remarks>
    internal static bool SizedRecently =>
        _lastSizeTicks != 0
        && (System.Diagnostics.Stopwatch.GetTimestamp() - _lastSizeTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency < SizedRecentlyMilliseconds;

    private const double SizedRecentlyMilliseconds = 500;

    private static long _lastSizeTicks;

    /// <summary>Counts one size message, which a later rebuild will report as folded in.</summary>
    internal static void Queued()
    {
        if (IsEnabled)
        {
            Interlocked.Increment(ref _queued);
        }
    }

    /// <summary>Records one frame: what each step of its present cost, and at what size.</summary>
    /// <param name="width">The chain's width when the frame was presented.</param>
    /// <param name="height">The chain's height when the frame was presented.</param>
    /// <param name="paintMilliseconds">How long the UI thread spent painting it.</param>
    /// <param name="submitMilliseconds">How long the work took to reach the queue.</param>
    /// <param name="waitMilliseconds">How long the paced wait took, zero when it was skipped.</param>
    /// <param name="waitHitBound">True when the wait ran its whole bound and the frame went out anyway.</param>
    /// <param name="presentMilliseconds">How long the present call itself took.</param>
    /// <param name="resizing">True when a resize was in flight, which is the drag column.</param>
    /// <param name="presented">False when the frame was dropped rather than shown.</param>
    internal static void Frame(
        int width,
        int height,
        double paintMilliseconds,
        double submitMilliseconds,
        double waitMilliseconds,
        bool waitHitBound,
        double presentMilliseconds,
        bool resizing,
        bool presented)
    {
        if (!IsEnabled)
        {
            return;
        }

        lock (Gate)
        {
            // The first frame after a move is the answer to "did the window keep painting", so it is
            // stamped here rather than inferred later from a list that has already rolled over.
            for (int index = Moves.Count - 1; index >= 0; index--)
            {
                if (Moves[index].FirstFrameAt is not null)
                {
                    break;
                }

                if (Moves[index].FrameAtMove <= _framesSeen)
                {
                    Moves[index].FirstFrameAt = DateTimeOffset.Now;
                }
            }

            _framesSeen++;

            if (Frames.Count >= LastFrames)
            {
                Frames.RemoveAt(0);
            }

            Frames.Add(new FrameEntry(
                DateTimeOffset.Now,
                width,
                height,
                paintMilliseconds,
                submitMilliseconds,
                waitMilliseconds,
                waitHitBound,
                presentMilliseconds,
                resizing,
                presented));
        }
    }

    /// <summary>Records one paint the UI thread did, so the next frame can report it.</summary>
    /// <param name="milliseconds">How long the paint took.</param>
    internal static void Painted(double milliseconds) => _lastPaintMilliseconds = milliseconds;

    /// <summary>The paint duration the next frame reports.</summary>
    internal static double LastPaintMilliseconds => _lastPaintMilliseconds;

    /// <summary>Records one present's duration, in milliseconds.</summary>
    /// <param name="milliseconds">How long the present took.</param>
    internal static void Presented(double milliseconds)
    {
        if (!IsEnabled)
        {
            return;
        }

        _lastPresentMilliseconds = milliseconds;

        if (milliseconds > _worstPresentMilliseconds)
        {
            _worstPresentMilliseconds = milliseconds;
        }
    }

    /// <summary>Records one monitor move: what the ladder answered, and whether the window kept painting.</summary>
    /// <param name="from">The display the window was on before the move, by GDI name.</param>
    /// <param name="to">The display it is on now.</param>
    /// <param name="previous">The rung that was presenting before the move.</param>
    /// <param name="chosen">The rung the ladder answered with, or a refusal.</param>
    /// <param name="reallocated">Whether the chain's buffers were released and reallocated.</param>
    /// <param name="retained">Whether the window had a retained surface to draw into afterwards.</param>
    /// <param name="chain">Whether a swap chain existed afterwards.</param>
    /// <remarks>
    /// The columns are ordered so the failure reads as a sentence: the rung the window came from, what
    /// the moved-to display answered, whether anything was rebuilt, and whether a frame followed. A move
    /// that leaves <c>retained</c> or <c>chain</c> false is a window that cannot present, and the
    /// <c>first frame</c> column is how long that stayed true.
    /// </remarks>
    internal static void Moved(
        string from,
        string to,
        string previous,
        string chosen,
        bool reallocated,
        bool retained,
        bool chain)
    {
        if (!IsEnabled)
        {
            return;
        }

        lock (Gate)
        {
            Moves.Add(new MoveEntry(DateTimeOffset.Now, from, to, previous, chosen, reallocated, retained, chain, _framesSeen));
        }
    }

    /// <summary>One monitor move, and the first frame that followed it.</summary>
    private sealed class MoveEntry(
        DateTimeOffset at,
        string from,
        string to,
        string previous,
        string chosen,
        bool reallocated,
        bool retained,
        bool chain,
        long frameAtMove)
    {
        public DateTimeOffset At { get; } = at;

        public string From { get; } = from;

        public string To { get; } = to;

        public string Previous { get; } = previous;

        public string Chosen { get; } = chosen;

        public bool Reallocated { get; } = reallocated;

        public bool Retained { get; } = retained;

        public bool Chain { get; } = chain;

        public long FrameAtMove { get; } = frameAtMove;

        public DateTimeOffset? FirstFrameAt { get; set; }
    }

    /// <summary>How many frames the trace has seen, which is how a move is timed to the next one.</summary>
    private static long _framesSeen;

    /// <summary>Records what the window was built as, before anything was clicked.</summary>
    /// <param name="preference">What the window was created with.</param>
    /// <param name="surface">The working surface creation resolved it to, by name.</param>
    /// <param name="note">What the window said about the choice.</param>
    /// <remarks>
    /// Creation and the switch ask the same question, and they once answered it differently on the same
    /// display: the surface resolved at creation is recorded here so a reader can compare it with the
    /// first row of the preference table instead of having to infer it from a page.
    /// </remarks>
    internal static void Started(HdrPreference preference, string surface, string? note)
    {
        if (!IsEnabled)
        {
            return;
        }

        lock (Gate)
        {
            StartedEntry = new CreationEntry(DateTimeOffset.Now, preference.ToString(), surface, note ?? string.Empty);
        }
    }

    /// <summary>What creation resolved, once the window exists.</summary>
    private static CreationEntry? StartedEntry;

    /// <summary>One creation-time resolution of the working surface.</summary>
    private readonly record struct CreationEntry(DateTimeOffset At, string Preference, string Surface, string Note);

    /// <summary>Records one preference change: one line per click, in the same report as the frames.</summary>
    /// <param name="from">What the application had asked for.</param>
    /// <param name="to">What the click asked for.</param>
    /// <param name="adopted">Whether the change is in force afterwards.</param>
    /// <param name="surfaceBefore">The working surface before the click, by name.</param>
    /// <param name="surfaceAfter">The working surface after it, by name.</param>
    /// <param name="note">What the window said about it.</param>
    internal static void Preference(HdrPreference from, HdrPreference to, bool adopted, string? surfaceBefore, string? surfaceAfter, string? note)
    {
        if (!IsEnabled)
        {
            return;
        }

        lock (Gate)
        {
            Preferences.Add(new PreferenceEntry(
                DateTimeOffset.Now,
                from.ToString(),
                to.ToString(),
                adopted,
                surfaceBefore ?? "unknown",
                surfaceAfter ?? "unknown",
                note ?? string.Empty));

            Win32ResizeReport.WriteNow();
        }
    }

    /// <summary>One preference change.</summary>
    private readonly record struct PreferenceEntry(DateTimeOffset At, string From, string To, bool Adopted, string SurfaceBefore, string SurfaceAfter, string Note);

    /// <summary>Records how a chain was configured, and when it was configured.</summary>
    /// <param name="waitable">The frame-latency waitable object the chain now has, or zero.</param>
    /// <param name="maximumFrameLatency">The latency it was set to, or zero when it was not set.</param>
    /// <param name="bufferCount">How many buffers it has.</param>
    /// <param name="how">What caused it: <c>created</c> or <c>resized</c>.</param>
    /// <remarks>
    /// A handle that changes without being re-acquired is a wait on something that never signals, which
    /// shows up as repaints arriving frames apart rather than as an error. Recording the handle at every
    /// configuration is what makes that visible in a report.
    /// </remarks>
    internal static void Configured(IntPtr waitable, uint maximumFrameLatency, uint bufferCount, string how)
    {
        if (!IsEnabled)
        {
            return;
        }

        lock (Gate)
        {
            Configurations.Add(new ConfigurationEntry(DateTimeOffset.Now, (long)waitable, maximumFrameLatency, bufferCount, how));
        }
    }

    /// <summary>One chain configuration.</summary>
    private readonly record struct ConfigurationEntry(DateTimeOffset At, long Waitable, uint MaximumFrameLatency, uint BufferCount, string How);

    /// <summary>Records one chain rebuild.</summary>
    /// <param name="width">The width rebuilt to.</param>
    /// <param name="height">The height rebuilt to.</param>
    /// <param name="format">The chain format in force.</param>
    /// <param name="waitMilliseconds">Time spent waiting for a paced frame before reallocating.</param>
    /// <param name="resizeMilliseconds">Time spent in the chain reallocation itself.</param>
    /// <param name="retainedMilliseconds">Time spent rebuilding the retained surface.</param>
    internal static void Applied(
        int width,
        int height,
        string format,
        double waitMilliseconds,
        double resizeMilliseconds,
        double retainedMilliseconds)
    {
        if (!IsEnabled)
        {
            return;
        }

        int coalesced = Interlocked.Exchange(ref _queued, 0);

        lock (Gate)
        {
            Entries.Add(new Entry(
                DateTimeOffset.Now,
                width,
                height,
                format,
                coalesced,
                waitMilliseconds,
                resizeMilliseconds,
                retainedMilliseconds,
                _lastPresentMilliseconds,
                _worstPresentMilliseconds));
        }

        _worstPresentMilliseconds = _lastPresentMilliseconds;

        // Written as soon as there is something to say, so a run that ends badly still leaves a file.
        Win32ResizeReport.WriteNow();
    }

    /// <summary>The report, one line per rebuild and a summary under it.</summary>
    internal static string Describe()
    {
        var report = new StringBuilder();

        Entry[] entries;

        lock (Gate)
        {
            entries = [.. Entries];
        }

        report.AppendLine("Kolvir resize trace");
        report.AppendLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{entries.Length} chain rebuild(s) recorded. Times are milliseconds on this machine, with the display path and the tier it actually used."));

        if (entries.Length == 0)
        {
            report.AppendLine();
            report.AppendLine("No chain rebuilds were recorded: no window was resized while the trace was running.");

            // Frames are still worth having: a window that repaints badly without ever rebuilding is
            // exactly the shape of "nothing hung, but the repaints are late".
            DescribeCreation(report);

            DescribeMoves(report);

            DescribePreferences(report);

            DescribeChains(report);

            DescribeFrames(report);
            return report.ToString();
        }

        int coalesced = entries.Sum(entry => entry.Coalesced);

        report.AppendLine();
        report.AppendLine("  time                 size        format                 folded   wait   realloc   retained   present(worst)");

        foreach (var entry in entries.Take(LastEntries))
        {
            report.AppendLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"  {entry.At:HH:mm:ss.fff}  {entry.Width,4}x{entry.Height,-4}  {entry.Format,-20}  {entry.Coalesced,6}  {entry.WaitMilliseconds,5:F1}  {entry.ResizeMilliseconds,7:F1}  {entry.RetainedMilliseconds,8:F1}  {entry.PresentMilliseconds,8:F1} ({entry.WorstPresentMilliseconds:F1})"));
        }

        if (entries.Length > LastEntries)
        {
            report.AppendLine($"  ... {entries.Length - LastEntries} earlier rebuild(s) not shown");
        }

        report.AppendLine();
        report.AppendLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"  {coalesced} size message(s) folded into {entries.Length} rebuild(s); wait median {Median(entries.Select(e => e.WaitMilliseconds)):F1} ms, worst {entries.Max(e => e.WaitMilliseconds):F1} ms; realloc median {Median(entries.Select(e => e.ResizeMilliseconds)):F1} ms, worst {entries.Max(e => e.ResizeMilliseconds):F1} ms; retained median {Median(entries.Select(e => e.RetainedMilliseconds)):F1} ms, worst {entries.Max(e => e.RetainedMilliseconds):F1} ms"));

        DescribeCreation(report);

        DescribeMoves(report);

        DescribePreferences(report);

        DescribeChains(report);

        DescribeFrames(report);

        return report.ToString();
    }

    /// <summary>Appends one line per monitor move, which is where a window that stopped painting shows.</summary>
    /// <param name="report">The report being built.</param>
    private static void DescribeMoves(StringBuilder report)
    {
        MoveEntry[] moves;

        lock (Gate)
        {
            moves = [.. Moves];
        }

        if (moves.Length == 0)
        {
            return;
        }

        report.AppendLine();
        report.AppendLine("Monitor moves");
        report.AppendLine();
        report.AppendLine("  time                 from            to                  previous          chosen            realloc  retained  chain  first frame");

        foreach (MoveEntry move in moves)
        {
            report.AppendLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"  {move.At:HH:mm:ss.fff}  {move.From,-15}  {move.To,-19}  {move.Previous,-16}  {move.Chosen,-17}  {(move.Reallocated ? "yes" : "no"),7}  {(move.Retained ? "yes" : "no"),8}  {(move.Chain ? "yes" : "no"),5}  {(move.FirstFrameAt is { } frame ? $"{(frame - move.At).TotalMilliseconds:F0} ms" : "none - nothing was painted after this move")}"));
        }
    }

    /// <summary>Appends what creation resolved the working surface to, before any click.</summary>
    /// <param name="report">The report being built.</param>
    private static void DescribeCreation(StringBuilder report)
    {
        CreationEntry? created;

        lock (Gate)
        {
            created = StartedEntry;
        }

        if (created is not { } entry)
        {
            return;
        }

        report.AppendLine();
        report.AppendLine("At creation");
        report.AppendLine();
        report.AppendLine("  time                 preference  working surface");

        report.AppendLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"  {entry.At:HH:mm:ss.fff}  {entry.Preference,-9}  {entry.Surface}"));

        if (entry.Note.Length > 0)
        {
            report.AppendLine($"      {entry.Note}");
        }
    }

    /// <summary>Appends one line per preference change.</summary>
    /// <param name="report">The report being built.</param>
    private static void DescribePreferences(StringBuilder report)
    {
        PreferenceEntry[] preferences;

        lock (Gate)
        {
            preferences = [.. Preferences];
        }

        if (preferences.Length == 0)
        {
            return;
        }

        report.AppendLine();
        report.AppendLine("Present path preference");
        report.AppendLine();
        report.AppendLine("  time                 from       to         adopted  surface before                 after");

        foreach (PreferenceEntry entry in preferences)
        {
            report.AppendLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"  {entry.At:HH:mm:ss.fff}  {entry.From,-9}  {entry.To,-9}  {(entry.Adopted ? "yes" : "no"),7}  {entry.SurfaceBefore,-28}  {entry.SurfaceAfter}"));
            report.AppendLine($"      {entry.Note}");
        }
    }

    /// <summary>Appends one line per chain configuration, which is where a stale handle shows up.</summary>
    /// <param name="report">The report being built.</param>
    private static void DescribeChains(StringBuilder report)
    {
        ConfigurationEntry[] configurations;

        lock (Gate)
        {
            configurations = [.. Configurations];
        }

        if (configurations.Length == 0)
        {
            return;
        }

        report.AppendLine();
        report.AppendLine("Chain configuration");
        report.AppendLine();
        report.AppendLine("  time                 how        waitable              latency  buffers");

        foreach (ConfigurationEntry entry in configurations)
        {
            report.AppendLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"  {entry.At:HH:mm:ss.fff}  {entry.How,-9}  0x{entry.Waitable:X}  {entry.MaximumFrameLatency,7}  {entry.BufferCount,7}"));
        }

        int distinct = configurations.Select(entry => entry.Waitable).Distinct().Count();
        report.AppendLine($"  {configurations.Length} configuration(s), {distinct} distinct waitable handle(s): a rebuild on each resize is expected, a handle that is waited on without being re-acquired is not.");
    }

    /// <summary>Appends the per-frame table and the drag-against-settled summary.</summary>
    /// <param name="report">The report being built.</param>
    /// <remarks>
    /// The two columns are the question the reader asks: is the delay while the edge is moving, or after
    /// it stops? A frame counts as a drag frame when a resize was in flight when it was presented, which
    /// is the window between the first size message and the rebuild that followed it.
    /// </remarks>
    private static void DescribeFrames(StringBuilder report)
    {
        FrameEntry[] frames;

        lock (Gate)
        {
            frames = [.. Frames];
        }

        report.AppendLine();
        report.AppendLine("Frames");
        report.AppendLine();

        if (frames.Length == 0)
        {
            report.AppendLine("  none recorded.");
            return;
        }

        report.AppendLine("  time                 size        paint   submit    wait  bound  present  state");

        foreach (FrameEntry frame in frames.TakeLast(LastFramesShown))
        {
            report.AppendLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"  {frame.At:HH:mm:ss.fff}  {frame.Width,4}x{frame.Height,-4}  {frame.PaintMilliseconds,6:F2}  {frame.SubmitMilliseconds,6:F2}  {frame.WaitMilliseconds,5:F2}  {(frame.WaitHitBound ? "yes" : "no"),5}  {frame.PresentMilliseconds,7:F2}  {(frame.Presented ? (frame.Resizing ? "drag" : "settled") : "dropped")}"));
        }

        Summarize(report, "during the drag", frames.Where(frame => frame.Resizing));
        Summarize(report, "after it settled", frames.Where(frame => !frame.Resizing));
    }

    private static void Summarize(StringBuilder report, string label, IEnumerable<FrameEntry> frames)
    {
        FrameEntry[] group = [.. frames];

        if (group.Length == 0)
        {
            report.AppendLine($"  {label}: no frames.");
            return;
        }

        int dropped = group.Count(frame => !frame.Presented);
        int bounded = group.Count(frame => frame.WaitHitBound);
        double longestPresent = group.Max(frame => frame.PresentMilliseconds);
        double longestPaint = group.Max(frame => frame.PaintMilliseconds);

        report.AppendLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"  {label}: {group.Length} frame(s), {dropped} dropped, wait hit its bound {bounded} time(s), paint worst {longestPaint:F1} ms, present worst {longestPresent:F1} ms, present mean {group.Average(frame => frame.PresentMilliseconds):F2} ms"));
    }

    private const int LastFramesShown = 80;

    private const int LastEntries = 60;

    private static double Median(IEnumerable<double> values)
    {
        double[] sorted = [.. values.OrderBy(value => value)];
        return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
    }

    /// <summary>One presented frame, or one the chain refused to take.</summary>
    private readonly record struct FrameEntry(
        DateTimeOffset At,
        int Width,
        int Height,
        double PaintMilliseconds,
        double SubmitMilliseconds,
        double WaitMilliseconds,
        bool WaitHitBound,
        double PresentMilliseconds,
        bool Resizing,
        bool Presented);

    /// <summary>One rebuild.</summary>
    private readonly record struct Entry(
        DateTimeOffset At,
        int Width,
        int Height,
        string Format,
        int Coalesced,
        double WaitMilliseconds,
        double ResizeMilliseconds,
        double RetainedMilliseconds,
        double PresentMilliseconds,
        double WorstPresentMilliseconds);
}

/// <summary>
/// The command that turns the resize trace into a file the reader can send back.
/// </summary>
/// <remarks>
/// The same shape as <see cref="Win32PresentReport"/>: the numbers that matter are on a machine this
/// one cannot see, so the trace is written to <c>%LOCALAPPDATA%\Kolvir\resize.txt</c> and the path is
/// printed. Started with <c>--resize-report</c>, the demo records from the first resize and writes the
/// file when the window closes, so the reader resizes the window the way it feels wrong and then quits.
/// </remarks>
public static class Win32ResizeReport
{
    /// <summary>Starts recording resizes. Call it before the window is shown.</summary>
    /// <remarks>
    /// Installing the observer is what makes the backend report at all: with nothing in the slot the
    /// present path keeps its numbers to itself and writes nothing, which is the state every application
    /// that references only the backend runs in.
    /// </remarks>
    public static void Begin()
    {
        Win32ResizeTrace.Enable();
        Win32PresentObservers.Current = new Win32PresentDiagnosticsObserver();

        // Reported through the console helper's own path so a windowed executable still says something.
        Console.WriteLine("Kolvir resize trace: recording. Resize the window, then close it.");
    }

    /// <summary>
    /// Writes the report without stopping recording, so a run that ends badly still leaves evidence.
    /// </summary>
    internal static void WriteNow()
    {
        if (!Win32ResizeTrace.IsEnabled)
        {
            return;
        }

        string path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kolvir",
            "resize.txt");

        try
        {
            string? folder = Path.GetDirectoryName(path);

            if (folder is not null)
            {
                Directory.CreateDirectory(folder);
            }

            File.WriteAllText(
                path,
                Win32ResizeTrace.Describe()
                    + $"Written {DateTimeOffset.Now:u} on {Environment.MachineName} while the window was still open."
                    + Environment.NewLine,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Best effort: the close-time write is the one that reports a failure.
        }
    }

    /// <summary>Stops recording and writes the report.</summary>
    /// <returns>The file the report was written to.</returns>
    public static string Flush()
    {
        Win32ResizeTrace.Disable();
        Win32PresentObservers.Current = null;

        string report = Win32ResizeTrace.Describe();

        string path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kolvir",
            "resize.txt");

        try
        {
            string? folder = Path.GetDirectoryName(path);

            if (folder is not null)
            {
                Directory.CreateDirectory(folder);
            }

            File.WriteAllText(
                path,
                report + $"Written {DateTimeOffset.Now:u} on {Environment.MachineName}." + Environment.NewLine,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"The resize trace could not be saved to {path}: {error.Message}");
            return string.Empty;
        }

        Console.WriteLine(report);
        Console.WriteLine($"Saved to {path} - send this file back.");
        return path;
    }
}
