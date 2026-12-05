using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using SkiaSharp;

namespace Kolvir.Feature.Automation;

/// <summary>
/// <c>app</c>: process-wide information - what is running, what it costs, what runtime it is on and
/// which displays it has.
/// </summary>
/// <remarks>
/// <para>
/// Both memory figures are reported, labelled, because they answer different questions and this
/// repository's measurements depend on knowing which is which: <c>privateBytes</c> is what the
/// process has committed and is the number a task manager shows, while <c>workingSetBytes</c> is
/// what is resident and is the number that grows when a surface is uploaded to the GPU.
/// <c>managedHeapBytes</c> is the third, and the only one that says what the .NET heap is holding.
/// </para>
/// <para>
/// Screens come from the backend, which means the read belongs to the UI thread. It is marshalled
/// while the application is running; before its loop starts - or after it has returned - the
/// snapshot taken at startup answers instead, because there is no UI thread left to ask.
/// </para>
/// </remarks>
internal static class AppCommand
{
    internal const string Name = "app";

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        Application application = context.Application;

        using Process process = Process.GetCurrentProcess();

        result.WriteStartObject();
        result.WriteNumber("processId", Environment.ProcessId);
        result.WriteString("name", ApplicationIdentity.Name(application));
        result.WriteNumber("privateBytes", process.PrivateMemorySize64);
        result.WriteNumber("workingSetBytes", process.WorkingSet64);
        result.WriteNumber("managedHeapBytes", GC.GetTotalMemory(forceFullCollection: false));
        result.WriteNumber("threadCount", process.Threads.Count);
        result.WriteNumber("uptimeMs", UptimeMilliseconds(process));
        result.WriteString("runtime", RuntimeInformation.FrameworkDescription);
        result.WriteString("os", RuntimeInformation.OSDescription);
        result.WriteString(
            "backend",
            application.Backend.GetType().FullName ?? application.Backend.GetType().Name);
        result.WriteString("defaultMode", ProtocolText.ModeName(context.Options.DefaultMode));

        WriteScreens(result, ReadScreens(context));
        result.WriteEndObject();
    }

    /// <summary>
    /// How long the process has been up, from its own start time, or from the first time this type
    /// was touched when the platform will not say.
    /// </summary>
    private static double UptimeMilliseconds(Process process)
    {
        try
        {
            return Math.Max(0, (DateTime.Now - process.StartTime).TotalMilliseconds);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return Math.Max(0, Environment.TickCount64 - SnapshotReference.ProcessTicks);
        }
    }

    /// <summary>
    /// The displays to report: the live answer while the loop is running, the startup snapshot
    /// otherwise.
    /// </summary>
    private static IReadOnlyList<Screen> ReadScreens(CommandContext context)
    {
        Application application = context.Application;

        if (!application.IsRunning || application.IsExiting)
        {
            return context.Screens();
        }

        // The backend owns GetScreens, and a socket thread has no business calling into the UI
        // directly: this is the one marshalled read in the layer.
        IReadOnlyList<Screen>? live = null;
        application.Backend.Invoke(() => live = application.Screens, synchronous: true);
        return live ?? context.Screens();
    }

    private static void WriteScreens(Utf8JsonWriter result, IReadOnlyList<Screen> screens)
    {
        result.WriteStartArray("screens");

        foreach (Screen screen in screens)
        {
            result.WriteStartObject();
            WriteRect(result, "bounds", screen.Bounds);
            WriteRect(result, "workingArea", screen.WorkingArea);
            result.WriteNumber("scaleFactor", screen.ScaleFactor);
            result.WriteNumber("dpi", Math.Round(96.0 * screen.ScaleFactor, 3));
            result.WriteBoolean("isPrimary", screen.IsPrimary);

            if (screen.RefreshRate is { } refreshRate)
            {
                result.WriteNumber("refreshRate", Math.Round(refreshRate, 3));
            }
            else
            {
                result.WriteNull("refreshRate");
            }

            result.WriteEndObject();
        }

        result.WriteEndArray();
    }

    private static void WriteRect(Utf8JsonWriter writer, string name, SKRect rect)
    {
        writer.WriteStartObject(name);
        writer.WriteNumber("x", rect.Left);
        writer.WriteNumber("y", rect.Top);
        writer.WriteNumber("width", rect.Width);
        writer.WriteNumber("height", rect.Height);
        writer.WriteEndObject();
    }
}
