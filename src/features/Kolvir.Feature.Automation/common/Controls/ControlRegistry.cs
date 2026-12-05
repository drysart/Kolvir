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
/// control the application has dropped is collected on the application's schedule rather than being
/// pinned by a script that once asked about it. An entry whose control has gone is <b>removed</b> -
/// opportunistically when it is looked up, and by <see cref="Prune"/> in the connection's sweep - because
/// keeping a record of every id that ever existed would be unbounded state that buys nothing.
/// </para>
/// <para>
/// <b>Ids are never reused, and that is what makes forgetting safe.</b> The counter only goes up, so a
/// number that has been retired is never handed out again. An id that stops resolving therefore fails
/// permanently rather than later resolving to some other control - a clean error instead of a silent
/// retarget, which is the one thing a UI test cannot survive.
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
    /// <remarks>
    /// "Names none" means the id does not currently resolve to a live control: it was never issued, or
    /// its control has been collected and the entry is being dropped here.
    /// </remarks>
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

    /// <summary>Drops every entry whose control has been collected. Answers how many went.</summary>
    /// <remarks>
    /// The other half of the sweep that retires dead subscriptions. Doing it here rather than waiting for
    /// someone to ask about the id keeps the map the size of the controls that exist, which is the point
    /// of holding them weakly in the first place.
    /// </remarks>
    public int Prune()
    {
        lock (_gate)
        {
            List<string>? dead = null;

            foreach (KeyValuePair<string, WeakReference<Control>> entry in _controls)
            {
                if (!entry.Value.TryGetTarget(out _))
                {
                    (dead ??= []).Add(entry.Key);
                }
            }

            if (dead is null)
            {
                return 0;
            }

            foreach (string id in dead)
            {
                _controls.Remove(id);
            }

            return dead.Count;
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