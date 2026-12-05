using System.Text;
using System.Text.Json;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// Reads a <c>shot</c> reply off a real socket, reassembling it when it arrives as continuations.
/// </summary>
/// <remarks>
/// A client has to do this - the reply is one response line per slice, all carrying the request's id -
/// so the suite does the same thing rather than reaching into the server. It also means the tests that
/// are about a picture are not also about chunking, except for the one that is.
/// </remarks>
internal static class ShotPayload
{
    /// <summary>Sends <paramref name="request"/> and reads the whole reply, however many lines it takes.</summary>
    /// <param name="client">The connection to drive.</param>
    /// <param name="request">One <c>shot</c> request line, without its newline.</param>
    /// <param name="reply">The header line, parsed. The caller disposes it.</param>
    /// <param name="png">The encoded image the slices add up to.</param>
    /// <exception cref="InvalidOperationException">The server answered with an error.</exception>
    public static void Read(
        RawAutomationClient client,
        string request,
        out JsonDocument reply,
        out byte[] png)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);

        string header = client.Send(request);

        reply = JsonDocument.Parse(header);

        if (reply.RootElement.TryGetProperty("error", out JsonElement error))
        {
            string code = error.GetProperty("code").GetString()!;
            string message = error.GetProperty("message").GetString()!;

            reply.Dispose();
            throw new InvalidOperationException($"shot refused: {code}: {message}");
        }

        JsonElement result = reply.RootElement.GetProperty("result");
        var base64 = new StringBuilder(result.GetProperty("data").GetString());
        bool last = result.GetProperty("last").GetBoolean();

        while (!last)
        {
            string line = client.Receive(TimeSpan.FromSeconds(60))
                ?? throw new IOException("the connection closed in the middle of a chunked reply");

            using JsonDocument slice = JsonDocument.Parse(line);
            JsonElement chunk = slice.RootElement.GetProperty("result");

            base64.Append(chunk.GetProperty("data").GetString());
            last = chunk.GetProperty("last").GetBoolean();
        }

        png = Convert.FromBase64String(base64.ToString());
    }
}
