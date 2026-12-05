using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// <c>window.menu</c>: the window's menu bar as a tree.
/// </summary>
/// <remarks>
/// <para>
/// <b>Which bar.</b> The model, not a view of it: <see cref="Window.MenuBar"/>, and
/// <see cref="ApplicationOptions.MenuBar"/> when the window has not overridden it. That is
/// authoritative for every presentation mode, because every presentation is built from it -
/// <see cref="MenuBarView"/> draws the same object inside the window, and the macOS backend mirrors
/// the active window's bar into the system bar AppKit owns. The reply names which of the two the
/// window is showing (<c>owner</c>) and who draws it (<c>presentation</c>), so a client reading a
/// macOS transcript knows it is looking at the bar the system will show.
/// </para>
/// <para>
/// A view of the bar would be the wrong answer even where one exists: a <see cref="MenuBarView"/>
/// knows which drop-down is open, which <c>window.get</c> reports, but it does not know what a menu
/// contains - it paints what the model says.
/// </para>
/// <para>
/// Each entry carries an index path (<c>"0"</c>, <c>"0.2"</c>, <c>"0.2.1"</c>), the text as written
/// and as drawn, and the item's live enabled, checked and shortcut state. <see cref="MenuItem"/> has
/// no id, so the path is the address and the text beside it is what a script checks it against.
/// </para>
/// </remarks>
internal static class WindowMenuCommand
{
    internal const string Name = "window.menu";

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        Window window = WindowAddress.Resolve(context, request, out string id);

        MenuBarSnapshot? bar = UiThread.Read(
            context.Application,
            () =>
            {
                if (window.IsClosed)
                {
                    throw WindowAddress.Closed(id);
                }

                return MenuBarSnapshot.Take(context.Application, window);
            });

        result.WriteStartObject();
        result.WriteString("window", id);
        WindowJson.WriteMenuBar(result, "menuBar", bar);
        result.WriteEndObject();
    }
}
