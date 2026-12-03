#if WINDOWS
using Kolvir.Backend.Win32.HdrDiagnostics;
#endif

namespace Kolvir.Demo.App;

/// <summary>
/// The one place the sample writes diagnostic output, and so the one place that gives the process a
/// console to write it to.
/// </summary>
/// <remarks>
/// <para>
/// <b>The console is borrowed on the first write, not at start-up.</b> On Windows this application is
/// a <c>WinExe</c> and has no standard output of its own, so anything printed before a console is
/// bound goes nowhere. Binding once at the top of <c>Main</c> made every launch attach to the
/// launching console - or allocate one - including the ordinary windowed run that has nothing to
/// report. Binding here instead means a run that prints nothing never touches <c>AttachConsole</c>,
/// and a command added later is covered by writing through this type rather than by remembering to
/// add it to a list of commands that print.
/// </para>
/// <para>
/// <b>Not every line belongs here.</b> A line printed whether or not output was asked for - the
/// <c>gfx:</c> line a normal launch reports - goes through <see cref="WriteLineIfBound"/>: it appears
/// where a terminal already exists and never creates one. That is what keeps the binding tied to a run
/// that actually asked for something to be printed.
/// </para>
/// <para>
/// Outside Windows the application is a console executable, so standard output always works and
/// <see cref="IsBound"/> is simply true; the type exists for the platforms where it is not.
/// </para>
/// </remarks>
internal static class DiagnosticOutput
{
    private static readonly object Gate = new();
    private static bool _bound;

    /// <summary>
    /// True when a console has already been bound, or when the platform has one without binding.
    /// </summary>
    internal static bool IsBound
    {
        get
        {
#if WINDOWS
            return _bound;
#else
            return true;
#endif
        }
    }

    /// <summary>Binds a console if none has been bound yet. Idempotent and safe to call before a write.</summary>
    internal static void Bind()
    {
        if (_bound)
        {
            return;
        }

        lock (Gate)
        {
            if (_bound)
            {
                return;
            }

            _bound = true;

#if WINDOWS
            ConsoleAttachment.Attach();
#endif
        }
    }

    /// <summary>Writes <paramref name="text"/>, binding a console the first time anything is written.</summary>
    /// <param name="text">The text to write.</param>
    internal static void Write(string? text)
    {
        Bind();
        Console.Write(text);
    }

    /// <summary>Writes <paramref name="text"/> and a line break, binding a console the first time.</summary>
    /// <param name="text">The line to write.</param>
    internal static void WriteLine(string? text)
    {
        Bind();
        Console.WriteLine(text);
    }

    /// <summary>Writes an empty line, binding a console the first time.</summary>
    internal static void WriteLine()
    {
        Bind();
        Console.WriteLine();
    }

    /// <summary>
    /// Writes <paramref name="text"/> only where a console already exists, so a status line never
    /// causes one to be created.
    /// </summary>
    /// <param name="text">The line to write.</param>
    internal static void WriteLineIfBound(string text)
    {
        if (IsBound)
        {
            Console.WriteLine(text);
        }
    }
}
