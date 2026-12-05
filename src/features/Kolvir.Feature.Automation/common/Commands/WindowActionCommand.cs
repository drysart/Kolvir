using System.Text.Json;
using SkiaSharp;

namespace Kolvir.Feature.Automation;

/// <summary>
/// <c>window.action</c>: the window-management verbs, in <see cref="AutomationInputMode.Virtual"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>These go through the window's own surface</b> - <see cref="Window.State"/>,
/// <see cref="Window.Location"/>, <see cref="Window.ClientSize"/>, <see cref="Window.Title"/>,
/// <see cref="Window.Activate"/>, <see cref="Window.Close"/> - and the platform's implementation of
/// each, on the UI thread. That is what "virtual" means here: the request is applied at the Kolvir
/// level, so it works with no display, no pointer and no window manager, which is exactly what a
/// build machine has. It is not a photograph of a click on the minimise button; it is the same call
/// the application would make.
/// </para>
/// <para>
/// <b>A mode this layer cannot perform is refused, never approximated.</b> <c>native</c> window
/// actions do not exist as a separate thing, and layer 4 does not add them: the public surface's
/// <see cref="Window.State"/>, <see cref="Window.Location"/>, <see cref="Window.ClientSize"/>,
/// <see cref="Window.Title"/>, <see cref="Window.Activate"/> and <see cref="Window.Close"/> are
/// already the backend's own platform calls - on Win32, <c>State = Minimized</c> is <c>ShowWindow</c>
/// with <c>SW_MINIMIZE</c> - so the action this command performs *is* the window-manager action on a
/// real backend. Reaching past it with <c>WM_SYSCOMMAND</c> would give a script the same pixels and a
/// second set of bookkeeping. Answering the virtual thing to a request that asked for the native one
/// would give it a different meaning than the one it wrote, so the answer is
/// <see cref="AutomationErrorCodes.ModeNotSupported"/> instead, including when the session's own
/// default mode is native and the request did not say. <c>input</c> and <c>shot</c> are where the two
/// modes genuinely differ and are both implemented.
/// </para>
/// <para>
/// <b>Nothing here waits for a frame.</b> D4 says every mutating command in the layers above returns
/// the frame it settled at, and this layer does not: a minimise, a deactivate or a close means the
/// window will paint no further frame, so waiting for one would turn a successful action into a
/// timeout. The action reports the state it observed the moment it finished, and the caller's
/// <c>sync</c> is what waits for the change to reach the screen.
/// </para>
/// </remarks>
internal static class WindowActionCommand
{
    internal const string Name = "window.action";

    internal const string Close = "close";
    internal const string Minimize = "minimize";
    internal const string Maximize = "maximize";
    internal const string Restore = "restore";
    internal const string Activate = "activate";
    internal const string Deactivate = "deactivate";
    internal const string Move = "move";
    internal const string Resize = "resize";
    internal const string SetTitle = "set_title";

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        Window window = WindowAddress.Resolve(context, request, out string id);

        string action = ReadAction(request);
        RequireVirtualMode(context, request, action);

        // Everything the action needs is parsed before the UI thread is involved, so a request that
        // is wrong is answered without touching a window at all.
        SKPoint location = action == Move ? ReadPoint(request) : default;
        SKSize clientSize = action == Resize ? ReadSize(request) : default;
        string title = action == SetTitle ? ReadTitle(request) : string.Empty;

        if (action == Deactivate)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.UnsupportedAction,
                "No public API deactivates a window: focus is moved by activating the window that should "
                + "have it, so `activate` on that window is the action that expresses this. The gap is "
                + "recorded rather than worked around, because a command that reached past the window's "
                + "own surface into a backend would not be the virtual mode it claims to be.");
        }

        Outcome outcome = UiThread.Read(
            context.Application,
            () =>
            {
                if (window.IsClosed)
                {
                    throw WindowAddress.Closed(id);
                }

                return Apply(window, action, location, clientSize, title);
            });

        result.WriteStartObject();
        result.WriteString("window", id);
        result.WriteString("action", action);
        result.WriteBoolean("closed", outcome.Closed);

        if (!outcome.Closed)
        {
            result.WriteString("state", outcome.State);
            result.WriteBoolean("shown", outcome.Shown);
            result.WriteString("title", outcome.Title);
            WindowJson.WriteSize(result, "clientSize", outcome.ClientSize);
            WindowJson.WritePoint(result, "location", outcome.Location);
        }

        result.WriteEndObject();
    }

    /// <summary>Applies <paramref name="action"/> and reports what the window looks like afterwards. UI-thread only.</summary>
    private static Outcome Apply(Window window, string action, SKPoint location, SKSize clientSize, string title)
    {
        switch (action)
        {
            case Close:
                // Captured before the close: a closed window has handed back its backend, and the
                // question this response answers is what it was, not what a disposed object reports.
                Outcome closing = Read(window, closed: false);
                window.Close();
                return closing with { Closed = window.IsClosed };

            case Minimize:
                window.State = WindowState.Minimized;
                break;

            case Maximize:
                window.State = WindowState.Maximized;
                break;

            case Restore:
                window.State = WindowState.Normal;
                break;

            case Activate:
                window.Activate();
                break;

            case Move:
                window.Location = location;
                break;

            case Resize:
                window.ClientSize = clientSize;
                break;

            case SetTitle:
                window.Title = title;
                break;

            default:
                // Unreachable: ReadAction admits only the nine names above.
                throw new AutomationCommandException(
                    AutomationErrorCodes.InvalidRequest,
                    $"\"{action}\" is not an action this build performs.");
        }

        return Read(window, closed: false);
    }

    private static Outcome Read(Window window, bool closed) =>
        new(
            State: WindowText.StateName(window.State),
            Shown: window.IsShown,
            Title: window.Title,
            ClientSize: window.ClientSize,
            Location: window.Location,
            Closed: closed);

    private static string ReadAction(JsonElement request)
    {
        if (!request.TryGetProperty("action", out JsonElement element)
            || element.ValueKind != JsonValueKind.String
            || element.GetString() is not { Length: > 0 } action)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"action\" is the name of what to do: close, minimize, maximize, restore, activate, "
                + "deactivate, move, resize or set_title.");
        }

        return action switch
        {
            Close or Minimize or Maximize or Restore or Activate or Deactivate
                or Move or Resize or SetTitle => action,
            _ => throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                $"\"{action}\" is not an action this build performs. It performs close, minimize, "
                + "maximize, restore, activate, deactivate, move, resize and set_title."),
        };
    }

    /// <summary>
    /// Refuses any mode this layer cannot perform, including the session's default when the request
    /// does not name one.
    /// </summary>
    private static void RequireVirtualMode(CommandContext context, JsonElement request, string action)
    {
        AutomationInputMode mode = context.Options.DefaultMode;

        if (request.TryGetProperty("mode", out JsonElement element)
            && element.ValueKind != JsonValueKind.Null)
        {
            string? requested = element.ValueKind == JsonValueKind.String ? element.GetString() : null;

            mode = requested?.ToLowerInvariant() switch
            {
                "virtual" => AutomationInputMode.Virtual,
                "native" => AutomationInputMode.Native,
                _ => throw new AutomationCommandException(
                    AutomationErrorCodes.InvalidRequest,
                    "\"mode\" is \"virtual\" or \"native\"."),
            };
        }

        if (mode == AutomationInputMode.Native)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.ModeNotSupported,
                $"`window.action` has no native form of \"{action}\" to offer, so it is refused rather "
                + "than answered with the model-level one. The two are not interchangeable here because "
                + "there is no second, lower path: Window.State, Location, ClientSize, Title, Activate "
                + "and Close are already the backend's own platform calls - State is ShowWindow on "
                + "Win32 - so the virtual action IS the window-manager action on a real backend, and "
                + "the only thing reaching past it with WM_SYSCOMMAND would change is which layer owns "
                + "the bookkeeping. Input and screenshots do have two modes (see `input` and `shot`); "
                + "window management does not. Send \"mode\":\"virtual\" to accept the action.");
        }
    }

    private static SKPoint ReadPoint(JsonElement request)
    {
        float x = ReadFinite(request, "x");
        float y = ReadFinite(request, "y");
        return new SKPoint(x, y);
    }

    private static SKSize ReadSize(JsonElement request)
    {
        float width = ReadFinite(request, "width");
        float height = ReadFinite(request, "height");

        if (width <= 0f || height <= 0f)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"width\" and \"height\" are a client size in logical pixels, greater than zero.");
        }

        return new SKSize(width, height);
    }

    private static string ReadTitle(JsonElement request)
    {
        if (!request.TryGetProperty("title", out JsonElement element) || element.ValueKind != JsonValueKind.String)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"title\" is the new title, as a string. It may be empty.");
        }

        return element.GetString() ?? string.Empty;
    }

    private static float ReadFinite(JsonElement request, string name)
    {
        if (!request.TryGetProperty(name, out JsonElement element)
            || element.ValueKind != JsonValueKind.Number
            || !element.TryGetSingle(out float value)
            || !float.IsFinite(value))
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                $"\"{name}\" is a number in logical pixels.");
        }

        return value;
    }

    /// <summary>What the window looks like once the action has been applied.</summary>
    private readonly record struct Outcome(
        string State,
        bool Shown,
        string Title,
        SKSize ClientSize,
        SKPoint Location,
        bool Closed);
}
