using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// <c>control.action</c>: the things a script can do to one control that are not a property write.
/// </summary>
/// <remarks>
/// <para>
/// <b><c>focus</c> and <c>blur</c>, and nothing else.</b> Both are a single call on the host -
/// <see cref="UiHost.SetFocus"/> - so they are the tree's own surface rather than something this layer
/// invented. Clicking and typing are deliberately absent: they are input, they belong to layer 4, and
/// they mean something different in each of its two modes.
/// </para>
/// <para>
/// <b>The reply carries the frame the change settled at.</b> Focus changes what a control draws - a
/// caret, a focus ring - so the same D4 rule applies as to a property write: the window is still on
/// screen and still painting, so waiting for the frame is the difference between reading the model and
/// reading the screen.
/// </para>
/// </remarks>
internal static class ControlActionCommand
{
    internal const string Name = "control.action";

    internal const string Focus = "focus";
    internal const string Blur = "blur";

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        string action = ReadAction(request);
        Control control = ControlAddress.Resolve(context, request, out string id);

        bool focused = UiThread.Read(
            context.Application,
            () =>
            {
                UiHost? host = control.Host;

                if (host is null)
                {
                    throw new AutomationCommandException(
                        AutomationErrorCodes.ControlDetached,
                        $"Control \"{id}\" is not in a window's tree at the moment - something removed it from "
                        + "its parent - so it has no host to give focus. It is still there: `control.props get` "
                        + "answers for it, and its subscriptions keep running. Add it back and focus works again.");
                }

                switch (action)
                {
                    case Focus:
                        host.SetFocus(control);
                        break;

                    default:
                        if (ReferenceEquals(host.FocusedControl, control))
                        {
                            host.SetFocus(null);
                        }

                        break;
                }

                return control.IsFocused;
            });

        long frame = FrameSync.Settle(context, FrameSync.Timeout(context, request), force: false, out bool forced);

        result.WriteStartObject();
        result.WriteString("control", id);
        result.WriteString("action", action);
        result.WriteBoolean("focused", focused);
        result.WriteNumber("frame", frame);

        // Same rule as a property write: say when the frame was rendered instead of painted.
        if (forced)
        {
            result.WriteBoolean("painted", true);
            result.WriteBoolean("forced", true);
        }

        result.WriteEndObject();
    }

    private static string ReadAction(JsonElement request)
    {
        if (!request.TryGetProperty("action", out JsonElement element)
            || element.ValueKind != JsonValueKind.String
            || element.GetString() is not { Length: > 0 } action)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"action\" is what to do with the control: focus or blur.");
        }

        return action switch
        {
            Focus or Blur => action,
            _ => throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                $"\"{action}\" is not a control action this build performs. It performs focus and blur; "
                + "clicking and typing are input, and they arrive with the input layer."),
        };
    }
}
