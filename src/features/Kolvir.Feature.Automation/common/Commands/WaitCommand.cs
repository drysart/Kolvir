using System.Buffers;
using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// <c>wait</c>: block until a predicate holds or a timeout expires, and answer with the predicate's
/// final reading either way.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is D4's other half.</b> <c>sync</c> waits for a frame, which is what a script needs after a
/// change it made; <c>wait</c> waits for a condition, which is what it needs after a change the
/// application made - an animation finishing, a value settling, a control appearing. Both exist so that
/// no script has to sleep: a sleep guesses how long something takes on this machine with this content,
/// and is wrong on the next one.
/// </para>
/// <para>
/// <b>A timeout is an answer, not an error.</b> The reply reports <c>satisfied</c> and the reading the
/// predicate had when the wait gave up, so a script that timed out knows what it was looking at instead
/// of only knowing that it failed. That reading is the whole difference between "the value never became
/// 5" and "the value was 4".
/// </para>
/// <para>
/// Exactly one predicate is named per request, because two would need an ordering and a combine rule no
/// script has ever wanted from a primitive this small. Two conditions are two waits, and two waits are
/// deterministic too.
/// </para>
/// </remarks>
internal static class WaitCommand
{
    internal const string Name = "wait";

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        TimeSpan timeout = FrameSync.Timeout(context, request);
        string predicate = ReadPredicate(request, out JsonElement argument);
        long started = Environment.TickCount64;
        long deadline = started + (long)timeout.TotalMilliseconds;

        bool satisfied;
        byte[] reading;

        while (true)
        {
            context.Stopping.ThrowIfCancellationRequested();

            (satisfied, reading) = Read(context, request, predicate, argument);

            if (satisfied || Environment.TickCount64 >= deadline)
            {
                break;
            }

            // Ten milliseconds is a compromise rather than a clock: fast enough that a condition which
            // holds is reported promptly, slow enough that a long wait costs nothing. The condition is
            // read from the application rather than inferred from anything this layer counts, so the
            // interval decides latency and never correctness.
            Thread.Sleep(10);
        }

        result.WriteStartObject();
        result.WriteString("predicate", predicate);
        result.WriteBoolean("satisfied", satisfied);
        result.WriteNumber("frame", context.Frames.Count);
        result.WriteNumber("elapsedMs", Environment.TickCount64 - started);
        result.WritePropertyName("value");
        result.WriteRawValue(reading);
        result.WriteEndObject();
    }

    private static string ReadPredicate(JsonElement request, out JsonElement argument)
    {
        if (request.TryGetProperty("frame", out JsonElement frame) && frame.ValueKind != JsonValueKind.Null)
        {
            if (frame.ValueKind != JsonValueKind.Number || !frame.TryGetInt64(out long target) || target < 0)
            {
                throw new AutomationCommandException(
                    AutomationErrorCodes.InvalidRequest,
                    "\"frame\" is a whole frame count, zero or greater.");
            }

            argument = frame;
            return WaitPredicates.Frame;
        }

        if (request.TryGetProperty("exists", out JsonElement exists) && exists.ValueKind != JsonValueKind.Null)
        {
            if (exists.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new AutomationCommandException(
                    AutomationErrorCodes.InvalidRequest,
                    "\"exists\" is true to wait for a control to appear, false to wait for it to go.");
            }

            argument = exists;
            return WaitPredicates.Exists;
        }

        if (request.TryGetProperty("equals", out JsonElement equals))
        {
            argument = equals;
            return WaitPredicates.Property;
        }

        if (request.TryGetProperty("state", out JsonElement state) && state.ValueKind != JsonValueKind.Null)
        {
            if (state.ValueKind != JsonValueKind.String)
            {
                throw new AutomationCommandException(
                    AutomationErrorCodes.InvalidRequest,
                    "\"state\" is a window state: normal, minimized, maximized or fullscreen.");
            }

            argument = state;
            return WaitPredicates.WindowState;
        }

        throw new AutomationCommandException(
            AutomationErrorCodes.InvalidRequest,
            "A wait names one predicate: \"frame\" for a frame count, \"exists\" for a control's presence, "
            + "\"equals\" with \"control\" and \"property\" for a value, or \"state\" with \"window\" for a window's state.");
    }

    private static (bool Satisfied, byte[] Reading) Read(
        CommandContext context,
        JsonElement request,
        string predicate,
        JsonElement argument) => predicate switch
        {
            WaitPredicates.Frame => ReadFrame(context, argument),
            WaitPredicates.Exists => ReadExists(context, request, argument.GetBoolean()),
            WaitPredicates.WindowState => ReadWindowState(context, request, argument.GetString() ?? string.Empty),
            _ => ReadProperty(context, request, argument),
        };

    private static (bool Satisfied, byte[] Reading) ReadFrame(CommandContext context, JsonElement argument)
    {
        long target = argument.GetInt64();
        long count = context.Frames.Count;

        return (count >= target, JsonNumber(count));
    }

    private static (bool Satisfied, byte[] Reading) ReadExists(CommandContext context, JsonElement request, bool expected)
    {
        bool present;

        if (request.TryGetProperty("control", out JsonElement controlElement)
            && controlElement.ValueKind == JsonValueKind.String
            && controlElement.GetString() is { Length: > 0 } id)
        {
            present = context.Controls.TryGet(id, out _);
        }
        else if (request.TryGetProperty("controlName", out JsonElement nameElement)
            && nameElement.ValueKind == JsonValueKind.String
            && nameElement.GetString() is { Length: > 0 } name
            && (request.TryGetProperty("window", out _) || request.TryGetProperty("windowTitle", out _)))
        {
            Window window = WindowAddress.Resolve(context, request, out _);
            present = UiThread.Read(context.Application, () => ControlAddress.AnyNamed(window, name));
        }
        else
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "A wait for \"exists\" names its control with \"control\" (an id), or with \"controlName\" and the window to search.");
        }

        return (present == expected, present ? True : False);
    }

    private static (bool Satisfied, byte[] Reading) ReadProperty(
        CommandContext context,
        JsonElement request,
        JsonElement expected)
    {
        ControlAccessorSet accessors = ControlReader.Require(context);
        Control control = ControlAddress.Resolve(context, request, out _);

        if (!request.TryGetProperty("property", out JsonElement propertyElement)
            || propertyElement.ValueKind != JsonValueKind.String
            || propertyElement.GetString() is not { Length: > 0 } property)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"property\" is the name of the property to watch.");
        }

        ControlAccessor accessor = ControlReader.Accessor(accessors, control);
        byte[] reading = UiThread.Read(
            context.Application,
            () => ControlReader.Read(accessor, control, property));

        bool equal;

        using (JsonDocument document = JsonDocument.Parse(reading))
        {
            equal = ControlValues.Equivalent(document.RootElement, expected);
        }

        return (equal, reading);
    }

    private static (bool Satisfied, byte[] Reading) ReadWindowState(
        CommandContext context,
        JsonElement request,
        string expected)
    {
        Window window = WindowAddress.Resolve(context, request, out _);

        string? state = UiThread.Read(
            context.Application,
            () => window.IsClosed ? null : WindowText.StateName(window.State));

        bool satisfied = string.Equals(state, expected, StringComparison.Ordinal);

        return (satisfied, state is null ? Null : JsonText(state));
    }

    private static readonly byte[] True = "true"u8.ToArray();

    private static readonly byte[] False = "false"u8.ToArray();

    private static readonly byte[] Null = "null"u8.ToArray();

    private static byte[] JsonNumber(long value)
    {
        var buffer = new ArrayBufferWriter<byte>(24);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteNumberValue(value);
            writer.Flush();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] JsonText(string value)
    {
        var buffer = new ArrayBufferWriter<byte>(32);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStringValue(value);
            writer.Flush();
        }

        return buffer.WrittenSpan.ToArray();
    }
}

/// <summary>The names <c>wait</c> reports for its predicates.</summary>
internal static class WaitPredicates
{
    internal const string Frame = "frame";

    internal const string Exists = "exists";

    internal const string Property = "property";

    internal const string WindowState = "windowState";
}
