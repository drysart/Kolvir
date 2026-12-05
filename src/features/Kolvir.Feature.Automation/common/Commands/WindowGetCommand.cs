using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// <c>window.get</c>: one window, in more detail than a listing carries.
/// </summary>
/// <remarks>
/// <para>
/// Everything <c>window.list</c> reports, plus how much of the window the platform draws, what the
/// backend says it can honour, the host's own layout size, the control that has focus and the one
/// under the pointer, how many controls are painted above the tree, and whether a menu is down.
/// </para>
/// <para>
/// <b>The focused and hovered controls are named, not described.</b> Layer 3 owns the control
/// description - generated property descriptors for the real control surface - and inventing a
/// smaller one here would have to be replaced by it. What this layer can say honestly is which
/// control it is: its id, its name and its type.
/// </para>
/// <para>
/// Like the listing, the read is marshalled onto the UI thread: a window's chrome, its host's focus
/// and its overlay list are the loop's state, and hover state in particular moves while a socket
/// thread is looking at it.
/// </para>
/// </remarks>
internal static class WindowGetCommand
{
    internal const string Name = "window.get";

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        Window window = WindowAddress.Resolve(context, request, out string id);

        WindowDetailSnapshot detail = UiThread.Read(
            context.Application,
            () =>
            {
                if (window.IsClosed)
                {
                    throw WindowAddress.Closed(id);
                }

                return WindowDetailSnapshot.Take(context, window, WindowSnapshot.Live(context.Application.Windows));
            });

        WindowJson.WriteDetail(result, detail);
    }
}
