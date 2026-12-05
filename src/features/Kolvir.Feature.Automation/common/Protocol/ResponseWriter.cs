using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// Writes the two response envelopes the protocol has, one JSON object per line.
/// </summary>
/// <remarks>
/// <para>
/// Everything is written with <see cref="Utf8JsonWriter"/> and read with
/// <see cref="JsonDocument"/>, never with the reflection serializer. That is what keeps the wire
/// format explicit - a reviewer can read a command and see exactly the property names it sends,
/// rather than inferring them from a type's members - and it is also what keeps the transport,
/// protocol and process information usable in a trimmed or AOT application.
/// </para>
/// <para>
/// The id is echoed by writing the element the client sent rather than re-serializing its value, so
/// a string id comes back as the same string, a number as the same number, and neither goes through
/// a round trip that could change its shape.
/// </para>
/// </remarks>
internal static class ResponseWriter
{
    /// <summary>A successful response: the client's id and whatever the command wrote as its result.</summary>
    public static byte[] Result(JsonElement id, Action<Utf8JsonWriter> writeResult)
    {
        ArgumentNullException.ThrowIfNull(writeResult);

        return Build(writer =>
        {
            writer.WritePropertyName("id");
            id.WriteTo(writer);
            writer.WritePropertyName("result");
            writeResult(writer);
        });
    }

    /// <summary>
    /// An error response. <paramref name="id"/> is null when the request was too broken to carry one,
    /// and the envelope then says so rather than inventing a value.
    /// </summary>
    public static byte[] Error(JsonElement? id, string code, string message)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);

        return Build(writer =>
        {
            writer.WritePropertyName("id");

            if (id is { } echo && echo.ValueKind != JsonValueKind.Undefined)
            {
                echo.WriteTo(writer);
            }
            else
            {
                writer.WriteNullValue();
            }

            writer.WriteStartObject("error");
            writer.WriteString("code", code);
            writer.WriteString("message", message ?? string.Empty);
            writer.WriteEndObject();
        });
    }

    /// <summary>Runs <paramref name="body"/> inside one object and appends the newline terminator.</summary>
    private static byte[] Build(Action<Utf8JsonWriter> body)
    {
        var buffer = new ArrayBufferWriter<byte>(256);

        var options = new JsonWriterOptions
        {
            // The relaxed encoder rather than the default one: the default escapes every quote and
            // angle bracket as \uXXXX, which is valid JSON and unreadable on the wire, and the wire
            // is what a person debugging a script reads. This is a machine-to-machine protocol on a
            // socket rather than a document embedded in HTML, so the characters the default encoder
            // protects are not dangerous here; quotes, backslashes and control characters are still
            // escaped, so the encoding stays correct.
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        using (var writer = new Utf8JsonWriter(buffer, options))
        {
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
        }

        var written = buffer.WrittenSpan;
        var line = new byte[written.Length + 1];
        written.CopyTo(line);
        line[^1] = (byte)'\n';
        return line;
    }
}
