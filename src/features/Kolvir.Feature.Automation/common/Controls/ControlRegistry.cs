using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Kolvir.Feature.Automation;

/// <summary>
/// The ids a script addresses controls by: <c>c1</c>, <c>c2</c>, … assigned on first sighting, kept
/// while the control is alive, and never handed out again.
/// </summary>
/// <remarks>
/// <para>
/// <b>A registry, not a position.</b> D6 rejects the index of a control in its parent's collection for
/// the same reason layer 2 rejects a window's index in <see cref="Application.Windows"/>: inserting a
/// control shifts every index after it, so a script that read a position and then asked for it again
/// would silently be talking about a different control.
/// </para>
/// <para>
/// <b>Nothing here keeps a control alive.</b> The forward map is a
/// <see cref="ConditionalWeakTable{TKey, TValue}"/> and the reverse map holds weak references, so a
/// control the application has dropped and collected stops resolving - its id is simply gone, which is
/// the same answer a closed window's id gives. And an id is never reused, so a stale id can never come
/// to mean a different control.
/// </para>
/// <para>
/// Guarded, because the tree is walked on the UI thread while socket threads resolve ids.
/// </para>
/// </remarks>
internal sealed class ControlRegistry
{
    private readonly object _gate = new();
    private readonly ConditionalWeakTable<Control, Box> _ids = new();
    private readonly Dictionary<string, WeakReference<Control>> _controls = new(StringComparer.Ordinal);
    private int _next;

    /// <summary>The id for <paramref name="control"/>, assigning one the first time it is asked for.</summary>
    public string IdOf(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);

        lock (_gate)
        {
            if (_ids.TryGetValue(control, out Box? existing))
            {
                return existing.Id;
            }

            string id = "c" + (++_next);
            _ids.Add(control, new Box(id));
            _controls[id] = new WeakReference<Control>(control);
            return id;
        }
    }

    /// <summary>Finds the control <paramref name="id"/> names, or reports that it names none.</summary>
    public bool TryGet(string id, [NotNullWhen(true)] out Control? control)
    {
        ArgumentNullException.ThrowIfNull(id);

        lock (_gate)
        {
            if (_controls.TryGetValue(id, out WeakReference<Control>? reference) && reference.TryGetTarget(out control))
            {
                return true;
            }

            _controls.Remove(id);
            control = null;
            return false;
        }
    }

    /// <summary>How many ids have been issued so far. A test uses it to see that one is never reused.</summary>
    public int Issued
    {
        get
        {
            lock (_gate)
            {
                return _next;
            }
        }
    }

    private sealed class Box
    {
        public Box(string id) => Id = id;

        public string Id { get; }
    }
}
