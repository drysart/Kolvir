using SkiaSharp;

namespace Kolvir.Feature.Automation;

/// <summary>How the search for this process's window ended.</summary>
internal enum MacWindowLookup
{
    /// <summary>Exactly one window of this process matches the window's own geometry.</summary>
    Found,

    /// <summary>No window of this process matches it.</summary>
    NotFound,

    /// <summary>More than one does, so there is no one window to drive or capture.</summary>
    Ambiguous,
}

/// <summary>One window as the window server describes it.</summary>
/// <param name="Number">The CoreGraphics window number, which is what a capture takes.</param>
/// <param name="Bounds">Its frame, in global display points.</param>
/// <param name="OnScreen">Whether the window server says it is currently on a display.</param>
internal readonly record struct MacWindow(uint Number, SKRect Bounds, bool OnScreen);

/// <summary>
/// Finds the CoreGraphics window number for a <see cref="Window"/>, without an AppKit seam.
/// </summary>
/// <remarks>
/// <para>
/// <b>This exists because there is no public seam to the <c>NSWindow</c>, and this layer does not widen
/// one.</b> The AppKit backend's <c>NSWindow</c> is <c>internal</c>, its <c>InternalsVisibleTo</c> names
/// only its own tests and harness, and neither the portable <see cref="Window"/> nor
/// <see cref="IWindowBackend"/> exposes a native handle - deliberately, because a handle is platform
/// state the portable surface exists to hide. That is a finding, reported in the documentation rather
/// than fixed by adding a public member to a backend for a feature's benefit. What is left is the window
/// server's own public list, which is the same CoreGraphics surface the capture uses: every window of
/// this process, with its number and its frame.
/// </para>
/// <para>
/// <b>The match is geometry, and it is exact enough to be safe.</b> A window is identified by its owner
/// process, its layer (0, an ordinary application window rather than a panel or a menu), its frame's
/// top-left corner and its frame's width. Those are all values this library already knows: the portable
/// window reports its location and its client size, macOS windows have no side borders so the frame's
/// width <em>is</em> the client area's, and the title bar changes the frame's height and not its corner.
/// Two points of tolerance cover the difference between a point reported from AppKit's own rounded frame
/// and one reported by the window server. A process with two windows at the same place and size is the
/// one case this cannot resolve - and it is answered as ambiguous, because guessing would drive the
/// wrong window.
/// </para>
/// <para>
/// Nothing here reads the window's title: the window server withholds <c>kCGWindowName</c> from a process
/// without Screen Recording, so a lookup that depended on it would fail for input, which does not need
/// that permission at all.
/// </para>
/// </remarks>
internal static class MacWindowList
{
    /// <summary>
    /// How far a frame may differ from the window's own geometry and still be the same window, in points.
    /// </summary>
    private const float Tolerance = 2f;

    /// <summary>Finds the window server's entry for <paramref name="window"/>.</summary>
    /// <param name="window">The window to find. Read on the UI thread, like everything else here.</param>
    /// <param name="found">The entry, when the result is <see cref="MacWindowLookup.Found"/>.</param>
    public static MacWindowLookup Find(Window window, out MacWindow found)
    {
        ArgumentNullException.ThrowIfNull(window);

        found = default;

        IntPtr list = MacNativeMethods.CopyWindowList();

        if (list == IntPtr.Zero)
        {
            return MacWindowLookup.NotFound;
        }

        try
        {
            int pid = Environment.ProcessId;
            SKPoint location = window.Location;
            float width = window.ClientSize.Width;
            nint count = MacNativeMethods.WindowCount(list);
            int matches = 0;

            for (nint index = 0; index < count; index++)
            {
                IntPtr entry = MacNativeMethods.WindowAt(list, index);

                if (entry == IntPtr.Zero
                    || MacNativeMethods.Integer(MacNativeMethods.DictionaryValue(entry, "kCGWindowOwnerPID")) != pid
                    || MacNativeMethods.Integer(MacNativeMethods.DictionaryValue(entry, "kCGWindowLayer")) != 0
                    || MacNativeMethods.Integer(MacNativeMethods.DictionaryValue(entry, "kCGWindowNumber")) is not { } number
                    || MacNativeMethods.Rectangle(MacNativeMethods.DictionaryValue(entry, "kCGWindowBounds")) is not { } bounds)
                {
                    continue;
                }

                if (Math.Abs(bounds.Left - location.X) > Tolerance
                    || Math.Abs(bounds.Top - location.Y) > Tolerance
                    || Math.Abs(bounds.Width - width) > Tolerance)
                {
                    continue;
                }

                bool onScreen = MacNativeMethods.Boolean(
                    MacNativeMethods.DictionaryValue(entry, "kCGWindowIsOnscreen")) ?? true;

                found = new MacWindow((uint)number, bounds, onScreen);
                matches++;
            }

            return matches switch
            {
                0 => MacWindowLookup.NotFound,
                1 => MacWindowLookup.Found,
                _ => MacWindowLookup.Ambiguous,
            };
        }
        finally
        {
            MacNativeMethods.Release(list);
        }
    }
}
