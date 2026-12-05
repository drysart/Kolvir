using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// <c>window.subwindows</c>: the things a window can show on top of itself.
/// </summary>
/// <remarks>
/// <para>
/// There are two, and the protocol reports exactly those rather than a taxonomy the library does not
/// have.
/// </para>
/// <para>
/// <b>Owned windows</b> are real windows of their own - <see cref="Window.Owner"/> says another
/// window shows them - and they nest: a dialog owned by a dialog is a child of a child, which
/// <see cref="OwnedWindowSnapshot.Children"/> expresses. They are reported here as well as in
/// <c>window.list</c>, because both questions are real and a script should not have to walk one to
/// answer the other.
/// </para>
/// <para>
/// <b>Overlays</b> are <see cref="UiHost.Overlays"/>: controls painted above the tree and hit tested
/// before it. That is where a popup lives when the platform cannot give it a window of its own, and a
/// popup is what a menu drop-down, a context menu and a tooltip bubble all are - so those three arrive
/// here, as controls, and the public surface does not say which kind each one is. This command does
/// not invent the distinction: it reports the overlay list as the host holds it, and a layer that
/// needs the kind asks the control rather than the host.
/// </para>
/// <para>
/// The menu bar is reported as <c>menuBarPresentation</c> and <c>menuBarOwner</c> rather than as a
/// subwindow, because it is not one: it is either drawn inside the client area by the library
/// (a <see cref="MenuBarView"/>, which is part of the host rather than an overlay) or owned by the
/// platform. <c>window.menu</c> reports its contents.
/// </para>
/// </remarks>
internal static class WindowSubwindowsCommand
{
    internal const string Name = "window.subwindows";

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        Window window = WindowAddress.Resolve(context, request, out string id);

        var subwindows = UiThread.Read(
            context.Application,
            () =>
            {
                if (window.IsClosed)
                {
                    throw WindowAddress.Closed(id);
                }

                IReadOnlyList<Window> open = WindowSnapshot.Live(context.Application.Windows);

                return (
                    Owned: OwnedWindowSnapshot.Take(context.Windows, window, open),
                    Overlays: OverlaySnapshot.Take(window),
                    Menu: window.MenuBar is null && context.Application.Options.MenuBar is null
                        ? null
                        : MenuBarState.Take(context.Application, window));
            });

        result.WriteStartObject();
        result.WriteString("window", id);

        WindowJson.WriteOverlays(result, "overlays", subwindows.Overlays);
        WindowJson.WriteOwnedWindows(result, "ownedWindows", subwindows.Owned);

        if (subwindows.Menu is { } menu)
        {
            result.WriteString("menuBarPresentation", menu.Presentation);
            result.WriteString("menuBarOwner", menu.Owner);
        }
        else
        {
            result.WriteNull("menuBarPresentation");
            result.WriteNull("menuBarOwner");
        }

        result.WriteEndObject();
    }
}
