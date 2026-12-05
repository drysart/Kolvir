using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// <c>window.list</c>: every top-level window this application has open.
/// </summary>
/// <remarks>
/// <para>
/// "Top-level" is exactly <see cref="Application.Windows"/>: the windows the application registered
/// by showing them. An owned window - a dialog, the sample's own "Owned Window" - is one of those
/// too, because ownership changes stacking and lifetime rather than what kind of window it is. What
/// is not here is a control; that is the control tree, and it is layer 3.
/// </para>
/// <para>
/// <b>The list is read on the UI thread.</b> <see cref="Application.Windows"/> returns a copy, but
/// taking that copy races a window opening or closing on the loop, and every field of every window in
/// it is UI-thread state besides. <see cref="UiThread.Read"/> is what puts the read where the
/// application's own code would be.
/// </para>
/// <para>
/// Ids are per server and assigned on first sighting, which is what makes them survive this listing
/// being taken twice: a window keeps its id while it is open, and another window opening later does
/// not shift anyone else's. See <see cref="WindowRegistry"/> for why a position in this list is not
/// an id.
/// </para>
/// </remarks>
internal static class WindowListCommand
{
    internal const string Name = "window.list";

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        List<WindowSnapshot> windows = UiThread.Read(
            context.Application,
            () =>
            {
                List<Window> open = WindowSnapshot.Live(context.Application.Windows);
                var snapshots = new List<WindowSnapshot>(open.Count);

                foreach (Window window in open)
                {
                    snapshots.Add(WindowSnapshot.Take(context.Windows, window, open));
                }

                return snapshots;
            });

        result.WriteStartObject();
        result.WriteStartArray("windows");

        foreach (WindowSnapshot window in windows)
        {
            WindowJson.WriteSummary(result, window);
        }

        result.WriteEndArray();
        result.WriteEndObject();
    }
}
