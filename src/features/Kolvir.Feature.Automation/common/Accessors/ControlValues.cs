using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// Reads a control property's value back as JSON, so that two readings can be compared.
/// </summary>
/// <remarks>
/// <para>
/// <c>wait</c> asks "is this property equal to that value", and neither half of the question is a
/// string: the property's value is written by generated code straight into a writer, and the expected
/// value arrived in the request. Writing the current value to a buffer and comparing the two documents
/// is the one comparison that needs no knowledge of the property's type - which is the whole point,
/// since the runtime is not allowed to know one.
/// </para>
/// <para>
/// The comparison is structural and ignores formatting. A number is a number however many decimal
/// places it was written with, so <c>1</c> and <c>1.0</c> are equal; object property order is not
/// significant, because the protocol says it is not.
/// </para>
/// </remarks>
internal static class ControlValues
{
    /// <summary>
    /// Reads <paramref name="name"/> off <paramref name="control"/> and answers it as a parsed document.
    /// </summary>
    /// <param name="accessor">The accessor for the control.</param>
    /// <param name="control">The control to read.</param>
    /// <param name="name">The property to read.</param>
    /// <returns>
    /// The value, or null when the accessor has no such property. The caller owns the document.
    /// </returns>
    public static JsonDocument? Read(ControlAccessor accessor, Control control, string name)
    {
        ArgumentNullException.ThrowIfNull(accessor);
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(name);

        var buffer = new System.Buffers.ArrayBufferWriter<byte>(256);
        JsonDocument? document = null;

        using (var writer = new Utf8JsonWriter(buffer))
        {
            if (accessor.TryGet(control, name, writer))
            {
                writer.Flush();
                document = JsonDocument.Parse(buffer.WrittenMemory);
            }
        }

        return document;
    }

    /// <summary>True when two JSON values are the same value.</summary>
    /// <param name="left">One value.</param>
    /// <param name="right">The other.</param>
    /// <returns>True when they are structurally equal, ignoring number formatting.</returns>
    public static bool Equivalent(JsonElement left, JsonElement right)
    {
        if (left.ValueKind == JsonValueKind.Number && right.ValueKind == JsonValueKind.Number)
        {
            return NumbersEqual(left, right);
        }

        if (left.ValueKind != right.ValueKind)
        {
            return false;
        }

        switch (left.ValueKind)
        {
            case JsonValueKind.Object:
                return ObjectsEqual(left, right);

            case JsonValueKind.Array:
                return ArraysEqual(left, right);

            case JsonValueKind.String:
                return string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal);

            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return true;

            default:
                return false;
        }
    }

    private static bool ObjectsEqual(JsonElement left, JsonElement right)
    {
        int count = 0;

        foreach (JsonProperty property in left.EnumerateObject())
        {
            count++;

            if (!right.TryGetProperty(property.Name, out JsonElement other) || !Equivalent(property.Value, other))
            {
                return false;
            }
        }

        return count == right.EnumerateObject().Count();
    }

    private static bool ArraysEqual(JsonElement left, JsonElement right)
    {
        if (left.GetArrayLength() != right.GetArrayLength())
        {
            return false;
        }

        for (int index = 0; index < left.GetArrayLength(); index++)
        {
            if (!Equivalent(left[index], right[index]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool NumbersEqual(JsonElement left, JsonElement right)
    {
        if (left.TryGetDouble(out double a) && right.TryGetDouble(out double b))
        {
            return a.Equals(b);
        }

        return string.Equals(left.GetRawText(), right.GetRawText(), StringComparison.Ordinal);
    }
}
