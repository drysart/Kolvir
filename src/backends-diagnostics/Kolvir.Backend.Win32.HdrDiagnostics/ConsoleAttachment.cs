using System.Text;

namespace Kolvir.Backend.Win32.HdrDiagnostics;

/// <summary>
/// Gives this process a console to write to, whether it was started from one or not.
/// </summary>
/// <remarks>
/// <para>
/// <b>A windowed executable has no console.</b> <c>Kolvir.Demo.App</c> is a <c>WinExe</c> on Windows, so
/// its standard output is invalid and every <c>Console.WriteLine</c> goes nowhere when the reader starts
/// it from a shell. The present-ladder report bound a console for itself from the first version, which is
/// why that command worked; the colour report did not, returned from <c>Main</c> before the application
/// options were even constructed, and printed nothing at all. One command that cannot be read is one
/// instrument of the three-file protocol missing, so every diagnostic command binds when it prints rather
/// than relying on a binding at start-up: <see cref="Win32PresentReport"/> and
/// <see cref="Win32ColourBench"/> call this for themselves, and the demo's own output goes through its
/// <c>DiagnosticOutput</c> helper, which calls this on the first write. A launch that prints nothing
/// therefore never attaches - which is what an ordinary windowed run, with nothing to report, should
/// get.
/// </para>
/// <para>
/// <b>The standard handles are reset rather than assumed.</b> A <c>WinExe</c> was created with invalid
/// ones, and attaching to a console does not repair a handle that was bound to nothing. Opening
/// <c>CONOUT$</c> and handing it to <c>SetStdHandle</c> is what a rebind actually takes, and the writer is
/// replaced because <see cref="Console.Out"/> caches the stream it was first asked for.
/// </para>
/// <para>
/// <b>A handle that is already there is left alone</b>, which makes this safe to call more than once and
/// safe to call from a normal console application. <c>&gt; report.txt</c> and a pipe are real handles, and
/// they are the output the reader asked for - rebinding those to the console would throw away the
/// redirection.
/// </para>
/// </remarks>
public static class ConsoleAttachment
{
    /// <summary>
    /// Points this process's standard output at a console, attaching to the launching one or creating one
    /// when there is nothing to attach to.
    /// </summary>
    /// <remarks>
    /// Idempotent: a process that already has usable standard output is left exactly as it was.
    /// </remarks>
    public static void Attach()
    {
        IntPtr existing = NativeMethods.GetStdHandle(NativeMethods.StdOutputHandle);

        if (existing != IntPtr.Zero && existing != new IntPtr(-1))
        {
            // A real handle: a pipe, a redirect, or an inherited console. It is left exactly where it is,
            // and so is the writer. Rebinding it was measured and changed nothing - `| Out-String` returned
            // the report before and after - while a `>` redirect stays empty because PowerShell does not
            // hand a windowed executable that file at all. That case is answered by the report's own file,
            // not by anything this method can do.
            return;
        }

        if (!NativeMethods.AttachConsole(NativeMethods.AttachParentProcess))
        {
            NativeMethods.AllocConsole();
        }

        IntPtr console = NativeMethods.CreateFileW(
            "CONOUT$",
            NativeMethods.GenericRead | NativeMethods.GenericWrite,
            NativeMethods.FileShareReadWrite,
            IntPtr.Zero,
            NativeMethods.OpenExisting,
            0,
            IntPtr.Zero);

        if (console != IntPtr.Zero && console != new IntPtr(-1))
        {
            NativeMethods.SetStdHandle(NativeMethods.StdOutputHandle, console);
        }

        Rebind();
    }

    /// <summary>
    /// Replaces <see cref="Console.Out"/> with a writer over the console this method just attached or made.
    /// </summary>
    /// <remarks>
    /// The writer is replaced because <see cref="Console.Out"/> caches the stream it was first asked for, and
    /// a windowed executable's first answer was "nothing". A console that cannot be opened is left alone
    /// rather than thrown over: a missing console is the normal state of a GUI process, not an error.
    /// </remarks>
    private static void Rebind()
    {
        try
        {
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Nothing to write to; the caller's file output is what carries the report.
        }
    }
}
