using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// <c>control.props</c>: the descriptor table for a control, its current values, and a write.
/// </summary>
/// <remarks>
/// <para>
/// <b><c>list</c> answers with the generated accessor's own table.</b> It is not a hand-written list of
/// "interesting" properties: it is every public property the generator merged up the control's base
/// chain, with the type it declares, whether it can be read or written, and which family of value it
/// carries. A property that exists but whose type this build cannot move is still listed, as
/// <c>unsupported</c>, so a script can tell the two apart without guessing.
/// </para>
/// <para>
/// <b><c>get</c> reads on the UI thread and answers bytes.</b> The value is captured where the control
/// lives and spliced into the response afterwards, so nothing in this file touches a control from the
/// socket thread.
/// </para>
/// <para>
/// <b><c>set</c> returns the frame the change settled at.</b> D4's rule, and it survives here for the
/// reason it does not survive a window action: a window that is written to stays on screen and paints,
/// so waiting for that frame is the difference between reading the model and reading the screen.
/// </para>
/// </remarks>
internal static class ControlPropsCommand
{
    internal const string Name = "control.props";

    internal const string List = "list";
    internal const string Get = "get";
    internal const string Set = "set";

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        ControlAccessorSet accessors = ControlReader.Require(context);
        Control control = ControlAddress.Resolve(context, request, out string id);
        ControlAccessor accessor = ControlReader.Accessor(accessors, control);

        switch (ReadAction(request))
        {
            case List:
                WriteList(result, id, control, accessor);
                return;

            case Get:
                WriteGet(context, result, id, control, accessor, request);
                return;

            default:
                WriteSet(context, result, id, control, accessor, request);
                return;
        }
    }

    private static void WriteList(
        Utf8JsonWriter result,
        string id,
        Control control,
        ControlAccessor accessor)
    {
        // The descriptor table is generated data and immutable, so it is read here rather than on the
        // UI thread: there is no control state in it to race with.
        result.WriteStartObject();
        ControlJson.WriteSummary(result, id, control, accessor);
        result.WriteStartArray("properties");

        foreach (ControlPropertyDescriptor descriptor in accessor.Properties)
        {
            ControlJson.WriteDescriptor(result, descriptor);
        }

        result.WriteEndArray();
        result.WriteStartArray("events");

        foreach (string name in accessor.Events)
        {
            result.WriteStringValue(name);
        }

        result.WriteEndArray();

        if (!ControlReader.Covers(accessor, control))
        {
            result.WriteString(
                "note",
                "This build generated no accessor for this control's type, so the Control-level surface is "
                + "what answers. That is the designed floor rather than a failure: an uncovered type still "
                + "reports its name, bounds, text and the rest of the base surface.");
        }

        result.WriteEndObject();
    }

    private static void WriteGet(
        CommandContext context,
        Utf8JsonWriter result,
        string id,
        Control control,
        ControlAccessor accessor,
        JsonElement request)
    {
        string[] names = ReadNames(request, accessor);

        // Read on the UI thread, answer here: each value is already JSON by the time it leaves.
        List<KeyValuePair<string, byte[]>> values = UiThread.Read(
            context.Application,
            () =>
            {
                var read = new List<KeyValuePair<string, byte[]>>(names.Length);

                foreach (string name in names)
                {
                    read.Add(new KeyValuePair<string, byte[]>(name, ControlReader.Read(accessor, control, name)));
                }

                return read;
            });

        result.WriteStartObject();
        ControlJson.WriteSummary(result, id, control, accessor);
        result.WriteStartObject("values");

        foreach (KeyValuePair<string, byte[]> value in values)
        {
            result.WritePropertyName(value.Key);
            result.WriteRawValue(value.Value);
        }

        result.WriteEndObject();
        result.WriteEndObject();
    }

    private static void WriteSet(
        CommandContext context,
        Utf8JsonWriter result,
        string id,
        Control control,
        ControlAccessor accessor,
        JsonElement request)
    {
        if (!request.TryGetProperty("property", out JsonElement nameElement)
            || nameElement.ValueKind != JsonValueKind.String
            || nameElement.GetString() is not { Length: > 0 } property)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"property\" is the name of the property to write, as a string.");
        }

        if (!request.TryGetProperty("value", out JsonElement value))
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"value\" is the value to write. It may be null, but it has to be there.");
        }

        // The descriptor decides before the control is touched, so a request naming a property that
        // does not exist, cannot be written or has no generated conversion is answered with a fact
        // rather than by a refusal from generated code that already had to cast.
        ControlPropertyDescriptor descriptor = accessor.Find(property)
            ?? throw new AutomationCommandException(
                AutomationErrorCodes.UnknownProperty,
                $"\"{property}\" is not a property of {accessor.TypeName}. `control.props list` reports the ones that are.");

        if (!descriptor.Writable)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.PropertyNotWritable,
                $"\"{property}\" has no public setter, so it is readable and not writable.");
        }

        if (!descriptor.Supported)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.UnsupportedValue,
                $"\"{property}\" is of type {descriptor.TypeName}, and this build generated no conversion for "
                + "that type, so it cannot be written. The value is never guessed at: `control.props list` "
                + "marks it unsupported, and reading it answers {\"$unsupported\":\"...\"}.");
        }

        // The write's contract is the frame it settled at, and a control that is not in a tree has no
        // window to paint one. Refused precisely rather than performed with a frame that would mean
        // nothing: `get` still answers for a detached control, and `set` says why it will not.
        ControlAddress.RequireAttached(
            context,
            control,
            $"`control.props set` waits for the frame \"{property}\" settles at");

        UiThread.Run(
            context.Application,
            () =>
            {
                if (!accessor.TrySet(control, property, value, out string? error))
                {
                    throw new AutomationCommandException(
                        AutomationErrorCodes.UnsupportedValue,
                        error ?? $"\"{property}\" could not be written.");
                }
            });

        long frame = FrameSync.Settle(context, FrameSync.Timeout(context, request), force: false, out bool forced);

        byte[] settled = UiThread.Read(
            context.Application,
            () => ControlReader.Read(accessor, control, property));

        result.WriteStartObject();
        ControlJson.WriteSummary(result, id, control, accessor);
        result.WriteString("property", property);
        result.WritePropertyName("value");
        result.WriteRawValue(settled);
        result.WriteNumber("frame", frame);

        // A write to a window the platform will not paint is rendered rather than waited for, and the
        // reply says which happened: a client that cannot tell a real frame from a rendered one cannot
        // tell a change that reached the screen from one that did not.
        if (forced)
        {
            result.WriteBoolean("painted", true);
            result.WriteBoolean("forced", true);
        }

        result.WriteEndObject();
    }

    private static string[] ReadNames(JsonElement request, ControlAccessor accessor)
    {
        if (!request.TryGetProperty("names", out JsonElement names) || names.ValueKind == JsonValueKind.Null)
        {
            var all = new List<string>(accessor.Properties.Count);

            foreach (ControlPropertyDescriptor descriptor in accessor.Properties)
            {
                all.Add(descriptor.Name);
            }

            return [.. all];
        }

        if (names.ValueKind != JsonValueKind.Array)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"names\" is an array of property names, or absent for all of them.");
        }

        var requested = new List<string>();

        foreach (JsonElement element in names.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String || element.GetString() is not { Length: > 0 } name)
            {
                throw new AutomationCommandException(
                    AutomationErrorCodes.InvalidRequest,
                    "\"names\" holds property names, as strings.");
            }

            requested.Add(name);
        }

        return [.. requested];
    }

    private static string ReadAction(JsonElement request)
    {
        if (!request.TryGetProperty("action", out JsonElement element)
            || element.ValueKind != JsonValueKind.String
            || element.GetString() is not { Length: > 0 } action)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"action\" is what to do with the properties: list, get or set.");
        }

        return action switch
        {
            List or Get or Set => action,
            _ => throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                $"\"{action}\" is not a control.props action. It performs list, get and set."),
        };
    }
}
