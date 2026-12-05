using System.Diagnostics.CodeAnalysis;

namespace Kolvir.Feature.Automation;

/// <summary>
/// The ids a connection and its neighbours address windows by.
/// </summary>
/// <remarks>
/// <para>
/// <b>A registry, not a position.</b> The obvious id - a window's index in
/// <see cref="Application.Windows"/> - is exactly the wrong one: opening a second window shifts
/// every index after it, so a script that read <c>"id":"0"</c> and then asked for it again after a
/// dialog appeared would silently be talking about a different window. A position is not an
/// identity, and an identity that changes under a script is worse than no identity at all.
/// </para>
/// <para>
/// So an id is assigned the first time this server sees a window, is <c>w1</c>, <c>w2</c>, … in the
/// order windows are first named, and is never handed to another window. A closed window's id
/// stops resolving - it answers <see cref="AutomationErrorCodes.UnknownWindow"/> rather than the
/// window that took its place in the list, which is the failure a script can act on.
/// </para>
/// <para>
/// <b>The registry belongs to the server, not to a connection.</b> A second client therefore reads
/// the same ids for the same windows, which is what makes a transcript from one connection
/// meaningful in another. Ids still outlive no connection, which is the property D6 asks for: they
/// are stable while a script uses them and meaningless afterwards, so nothing can be hard-coded
/// into an application that later drifts.
/// </para>
/// <para>
/// Guarded, because the list of windows is read and the close that forgets a window both happen on
/// the UI thread while the socket threads are resolving ids.
/// </para>
/// </remarks>
internal sealed class WindowRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<Window, string> _ids = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, Window> _windows = new(StringComparer.Ordinal);
    private int _next;

    /// <summary>The id for <paramref name="window"/>, assigning one the first time it is asked for.</summary>
    public string IdOf(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        lock (_gate)
        {
            if (_ids.TryGetValue(window, out string? existing))
            {
                return existing;
            }

            // Never reused: a fresh number for a fresh window, whatever has closed in between.
            string id = $"w{++_next}";
            _ids.Add(window, id);
            _windows[id] = window;
            return id;
        }
    }

    /// <summary>
    /// Finds the window <paramref name="id"/> names, or reports that it does not name one.
    /// </summary>
    /// <remarks>
    /// A window that has closed since the id was issued is not found, and its id is dropped: the
    /// answer is "no window with that id" rather than a reference to something disposed, which is
    /// what a script that closed a window and asked about it again needs to see.
    /// </remarks>
    public bool TryGet(string id, [NotNullWhen(true)] out Window? window)
    {
        ArgumentNullException.ThrowIfNull(id);

        lock (_gate)
        {
            if (_windows.TryGetValue(id, out window) && !window.IsClosed)
            {
                return true;
            }

            if (window is not null)
            {
                ForgetLocked(window);
            }

            window = null;
            return false;
        }
    }

    /// <summary>Drops <paramref name="window"/>'s id, so nothing resolves to it any more.</summary>
    public void Forget(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        lock (_gate)
        {
            ForgetLocked(window);
        }
    }

    private void ForgetLocked(Window window)
    {
        if (_ids.Remove(window, out string? id))
        {
            _windows.Remove(id);
        }
    }
}
