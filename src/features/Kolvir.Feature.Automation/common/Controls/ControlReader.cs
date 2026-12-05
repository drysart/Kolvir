using System.Buffers;
using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// Reads control state where it is legal to read it, and hands the socket thread bytes.
/// </summary>
/// <remarks>
/// <para>
/// Every read in this layer goes through <see cref="UiThread"/>, and every response is written
/// afterwards, on the connection's own thread. That split is not ceremony: a control's properties are
/// laid out, painted and mutated on the UI thread, so a read from the socket thread is a data race with
/// a paint, and a write from it would be worse.
/// </para>
/// <para>
/// The value is captured as JSON bytes rather than as an object, because the runtime is not allowed to
/// know the property's type - the generated accessor is - and because <see cref="Utf8JsonWriter.WriteRawValue(ReadOnlySpan{byte}, bool)"/>
/// lets a whole value be spliced into a larger response without being parsed back.
/// </para>
/// </remarks>
internal static class ControlReader
{
    private static readonly JsonWriterOptions Options = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Reads one property's value as JSON. UI-thread only, and the caller marshals.</summary>
    /// <param name="accessor">The accessor for the control.</param>
    /// <param name="control">The control to read.</param>
    /// <param name="name">The property name.</param>
    /// <returns>The value as a JSON document's bytes.</returns>
    /// <exception cref="AutomationCommandException">The accessor has no such property.</exception>
    public static byte[] Read(ControlAccessor accessor, Control control, string name)
    {
        ArgumentNullException.ThrowIfNull(accessor);
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(name);

        var buffer = new ArrayBufferWriter<byte>(128);

        using (var writer = new Utf8JsonWriter(buffer, Options))
        {
            if (!accessor.TryGet(control, name, writer))
            {
                throw new AutomationCommandException(
                    AutomationErrorCodes.UnknownProperty,
                    $"\"{name}\" is not a property of {accessor.TypeName}. `control.props list` reports the ones that are.");
            }

            writer.Flush();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// The accessor set this connection may use.
    /// </summary>
    /// <exception cref="AutomationCommandException">
    /// <see cref="AutomationErrorCodes.NoAccessors"/> when the application attached automation without
    /// a generated accessor set.
    /// </exception>
    public static ControlAccessorSet Require(CommandContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return context.Accessors
            ?? throw new AutomationCommandException(
                AutomationErrorCodes.NoAccessors,
                "This application attached automation without a generated accessor set, so no control "
                + "property or event can be reached. Pass ControlAccessors.All to UseAutomation - the set "
                + "the Kolvir.Feature.Automation generator emits - and rebuild.");
    }

    /// <summary>The accessor for <paramref name="control"/>, which is never null: an uncovered type gets the floor.</summary>
    public static ControlAccessor Accessor(ControlAccessorSet accessors, Control control)
    {
        ArgumentNullException.ThrowIfNull(accessors);
        ArgumentNullException.ThrowIfNull(control);

        return accessors.For(control);
    }

    /// <summary>
    /// True when the accessor describes the control's own type rather than the <c>Control</c> floor.
    /// </summary>
    /// <remarks>
    /// This is what <c>covered</c> reports, and it is the difference between "this control has no
    /// <c>Value</c> property" and "this build has no accessor for this control's type, so it answered
    /// with the base surface".
    /// </remarks>
    public static bool Covers(ControlAccessor accessor, Control control)
    {
        ArgumentNullException.ThrowIfNull(accessor);
        ArgumentNullException.ThrowIfNull(control);

        return string.Equals(accessor.TypeName, control.GetType().FullName, StringComparison.Ordinal)
            || string.Equals(accessor.TypeName, control.GetType().Name, StringComparison.Ordinal);
    }
}

/// <summary>Writes the control layer's snapshots and descriptor tables as JSON.</summary>
/// <remarks>
/// Hand-written, one property at a time, for the same reason everything else in this feature is: a
/// reviewer can read the command and see the names on the wire, and nothing goes through the reflection
/// serializer, so the layer stays trim- and AOT-safe.
/// </remarks>
internal static class ControlJson
{
    /// <summary>Writes one property descriptor.</summary>
    public static void WriteDescriptor(Utf8JsonWriter writer, ControlPropertyDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(descriptor);

        writer.WriteStartObject();
        writer.WriteString("name", descriptor.Name);
        writer.WriteString("type", descriptor.TypeName);
        writer.WriteBoolean("readable", descriptor.Readable);
        writer.WriteBoolean("writable", descriptor.Writable);
        writer.WriteString("kind", descriptor.Kind);
        writer.WriteEndObject();
    }

    /// <summary>Writes one node of the control tree, and its children.</summary>
    public static void WriteNode(Utf8JsonWriter writer, ControlNodeSnapshot node)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(node);

        writer.WriteStartObject();
        writer.WriteString("id", node.Id);
        writer.WriteString("name", node.Name);
        writer.WriteString("type", node.Type);
        WriteRect(writer, "bounds", node.Bounds);
        WriteRect(writer, "parentBounds", node.ParentBounds);
        writer.WriteBoolean("visible", node.Visible);
        writer.WriteBoolean("enabled", node.Enabled);
        writer.WriteBoolean("inert", node.Inert);
        writer.WriteNumber("childCount", node.ChildCount);
        writer.WriteStartArray("children");

        foreach (ControlNodeSnapshot child in node.Children)
        {
            WriteNode(writer, child);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>Writes a rectangle as <c>{x, y, width, height}</c>.</summary>
    public static void WriteRect(Utf8JsonWriter writer, string name, SkiaSharp.SKRect rect)
    {
        ArgumentNullException.ThrowIfNull(writer);

        writer.WriteStartObject(name);
        writer.WriteNumber("x", rect.Left);
        writer.WriteNumber("y", rect.Top);
        writer.WriteNumber("width", rect.Width);
        writer.WriteNumber("height", rect.Height);
        writer.WriteEndObject();
    }

    /// <summary>
    /// Writes the control surface summary every reply starts with: which control, which type, and
    /// whether this build's generated set covers that type.
    /// </summary>
    public static void WriteSummary(Utf8JsonWriter writer, string id, Control control, ControlAccessor accessor)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(accessor);

        writer.WriteString("control", id);
        writer.WriteString("type", control.GetType().FullName ?? control.GetType().Name);
        writer.WriteString("accessor", accessor.TypeName);
        writer.WriteBoolean("covered", ControlReader.Covers(accessor, control));
    }
}
