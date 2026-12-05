using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// Which input modes a window's interactions have arrived in, so a script is told when its
/// observations and its inputs came from different worlds.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is D3's silent divergence, made loud.</b> A virtual click does not move the real pointer. A
/// window whose interactions arrived that way can therefore have a <c>Hovered</c> control that disagrees
/// with where the operating system thinks the pointer is, and the next native screenshot shows a
/// tooltip that a virtual one would not. Neither mode is wrong: it is what happens when a test mixes a
/// fiction with a fact. The server tracks it, so a script author sees the inconsistency named rather
/// than debugging a screenshot that looks wrong for no reason.
/// </para>
/// <para>
/// <b>It is a property of the window, not of the session and not of the connection.</b> Two clients
/// driving the same window are in the same world, so the ledger belongs to the server and is read the
/// same way by everyone - the same rule the window ids follow. It is not reset when a connection ends,
/// because the divergence outlives the client that caused it: the pointer is still wherever the last
/// native move left it, and the hover state is still whatever the last virtual move set.
/// </para>
/// <para>
/// Guarded, because it is recorded on the UI thread (the input itself is) and read on a socket thread
/// (the reply is), and forgotten when a window closes.
/// </para>
/// </remarks>
internal sealed class WindowModeLedger
{
    private readonly object _gate = new();
    private readonly Dictionary<Window, Entry> _entries = new(ReferenceEqualityComparer.Instance);

    /// <summary>Records that <paramref name="window"/> received an input in <paramref name="mode"/>.</summary>
    public void Record(Window window, AutomationInputMode mode)
    {
        ArgumentNullException.ThrowIfNull(window);

        lock (_gate)
        {
            if (!_entries.TryGetValue(window, out Entry? entry))
            {
                entry = new Entry();
                _entries.Add(window, entry);
            }

            if (mode == AutomationInputMode.Native)
            {
                entry.Native = true;
            }
            else
            {
                entry.Virtual = true;
            }
        }
    }

    /// <summary>What modes <paramref name="window"/>'s input has arrived in.</summary>
    public MixedState Of(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        lock (_gate)
        {
            if (!_entries.TryGetValue(window, out Entry? entry))
            {
                return MixedState.None;
            }

            return entry switch
            {
                { Native: true, Virtual: true } => MixedState.Both,
                { Native: true } => MixedState.NativeOnly,
                { Virtual: true } => MixedState.VirtualOnly,
                _ => MixedState.None,
            };
        }
    }

    /// <summary>Drops what was recorded for a window that has closed.</summary>
    public void Forget(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        lock (_gate)
        {
            _entries.Remove(window);
        }
    }

    private sealed class Entry
    {
        public bool Virtual { get; set; }

        public bool Native { get; set; }
    }
}

/// <summary>
/// The modes one window's input has arrived in, and whether they disagree.
/// </summary>
/// <param name="Modes">The mode names, sorted: <c>["virtual"]</c>, <c>["native"]</c>, or both.</param>
/// <remarks>
/// <c>mixed</c> is the field a script checks; <c>modes</c> is what it prints when the check fails. Both
/// are on every reply that mentions a window, with the same shape whether or not anything is wrong, so a
/// client never has to branch on the key existing.
/// </remarks>
internal readonly record struct MixedState(string[] Modes)
{
    /// <summary>A window nothing has been sent to.</summary>
    public static MixedState None { get; } = new([]);

    public static MixedState VirtualOnly { get; } = new(["virtual"]);

    public static MixedState NativeOnly { get; } = new(["native"]);

    public static MixedState Both { get; } = new(["native", "virtual"]);

    /// <summary>True when this window's interactions arrived in more than one mode.</summary>
    public bool Mixed => Modes.Length > 1;

    /// <summary>Writes the state as <c>{"mixed":…,"modes":[…]}</c>.</summary>
    public void Write(Utf8JsonWriter writer, string name)
    {
        ArgumentNullException.ThrowIfNull(writer);

        writer.WriteStartObject(name);
        writer.WriteBoolean("mixed", Mixed);
        writer.WriteStartArray("modes");

        foreach (string mode in Modes)
        {
            writer.WriteStringValue(mode);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }
}
