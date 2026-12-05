using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// Turns a request into the one window it names, by id or by title.
/// </summary>
/// <remarks>
/// <para>
/// <b>The id is the address; the title is the convenience.</b> An id comes from
/// <c>window.list</c> and is what a script should hold on to, because it is assigned once and never
/// changes hands. A title is what a script that has just opened a window it knows about can say
/// without a listing first - <c>{"cmd":"window.get","title":"Owned Window"}</c> - and it is matched
/// ordinally, exactly as the application wrote it, because a case-insensitive match would let
/// <c>"Save"</c> find <c>"save"</c> while the script believed it was looking at its own.
/// </para>
/// <para>
/// A title that names two windows is refused rather than resolved to the first one. The application
/// is allowed to have two windows with the same title, and a script that silently drove the wrong one
/// would be the worst kind of automation bug: it works until it does not.
/// </para>
/// </remarks>
internal static class WindowAddress
{
    /// <summary>
    /// The window <paramref name="request"/> names, and the id it is addressed by.
    /// </summary>
    /// <exception cref="AutomationCommandException">
    /// The request names no window, names one that is not open, or names several by title.
    /// </exception>
    public static Window Resolve(CommandContext context, JsonElement request, out string id)
    {
        ArgumentNullException.ThrowIfNull(context);

        bool hasId = request.TryGetProperty("window", out JsonElement idElement);
        bool hasTitle = request.TryGetProperty("windowTitle", out JsonElement titleElement);

        if (hasId && hasTitle)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "A request names one window: \"window\" for an id from `window.list`, or \"windowTitle\" for its title, not both.");
        }

        if (hasId)
        {
            if (idElement.ValueKind != JsonValueKind.String || idElement.GetString() is not { Length: > 0 } requested)
            {
                throw new AutomationCommandException(
                    AutomationErrorCodes.InvalidRequest,
                    "\"window\" is a window id such as \"w1\", as a string. `window.list` reports them.");
            }

            if (!context.Windows.TryGet(requested, out Window? window))
            {
                throw new AutomationCommandException(
                    AutomationErrorCodes.UnknownWindow,
                    $"No open window has the id \"{requested}\". An id is issued by `window.list` and stops working when that window closes.");
            }

            id = requested;
            return window;
        }

        if (hasTitle)
        {
            if (titleElement.ValueKind != JsonValueKind.String)
            {
                throw new AutomationCommandException(
                    AutomationErrorCodes.InvalidRequest,
                    "\"windowTitle\" is a window title, as a string.");
            }

            string title = titleElement.GetString() ?? string.Empty;

            // Application.Windows and Window.Title are both UI-thread reads, so the lookup happens
            // there and only its answer comes back.
            List<Window> matches = UiThread.Read(
                context.Application,
                () => context.Application.Windows
                    .Where(candidate => string.Equals(candidate.Title, title, StringComparison.Ordinal))
                    .ToList());

            if (matches.Count == 0)
            {
                throw new AutomationCommandException(
                    AutomationErrorCodes.UnknownWindow,
                    $"No open window has the title \"{title}\". `window.list` reports the titles that do.");
            }

            if (matches.Count > 1)
            {
                throw new AutomationCommandException(
                    AutomationErrorCodes.AmbiguousWindow,
                    $"{matches.Count} open windows have the title \"{title}\". Address one by its id from `window.list`.");
            }

            id = context.Windows.IdOf(matches[0]);
            return matches[0];
        }

        throw new AutomationCommandException(
            AutomationErrorCodes.InvalidRequest,
            "A request names its window with \"window\" (an id from `window.list`) or \"windowTitle\".");
    }

    /// <summary>
    /// The error for a window that closed between being resolved and being read.
    /// </summary>
    /// <remarks>
    /// A window can close between the resolve and the marshalled read - a script's own
    /// <c>window.action close</c> is enough - so every command that has an id and a window checks that
    /// the two still agree. Answering <c>unknown_window</c> is right: by the time the read ran, the
    /// id named nothing.
    /// </remarks>
    public static AutomationCommandException Closed(string id) =>
        new(
            AutomationErrorCodes.UnknownWindow,
            $"The window \"{id}\" closed before the request could be served.");
}
