using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// One connection's protocol state: it turns complete lines into responses, and owns the
/// authentication decision and the command dispatch for that connection alone.
/// </summary>
/// <remarks>
/// <para>
/// The session is the whole protocol, and the socket is only its transport: it takes a
/// <see cref="FramedLine"/> and gives back the bytes to write, or nothing at all for a line that
/// does not deserve an answer. Keeping it separate is what lets the framing, the envelopes, the
/// error codes and the commands be asserted as strings a test produces, with no socket, no thread
/// and no timing in the way.
/// </para>
/// <para>
/// Every rule the protocol states is applied here and nowhere else: the id requirement, the
/// authentication gate, the unknown-command answer and the translation of a thrown
/// <see cref="AutomationCommandException"/> into an error envelope. A command therefore only has to
/// describe its own failures.
/// </para>
/// </remarks>
internal sealed class AutomationSession
{
    private readonly CommandContext _context;

    public AutomationSession(CommandContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        _context = context;
    }

    /// <summary>
    /// Answers one line, or returns null when the protocol has nothing to say about it.
    /// </summary>
    /// <returns>The response line including its newline, or null.</returns>
    /// <remarks>
    /// A blank or whitespace-only line is not a request and is ignored in silence: answering it
    /// would mean inventing an id for a client that never sent one, and a client that writes a
    /// stray newline should not have to read and discard an error for it.
    /// </remarks>
    public byte[]? Handle(FramedLine line)
    {
        // Every request passes through here, so this is where a connection finds out that a control it
        // subscribes to has been collected. Doing it per request rather than depending on a finalizer is
        // what makes detection reliable for a client that is still scripting; the finalizer exists only
        // for one that has gone quiet.
        _context.Events?.Sweep();

        if (line.TooLong)
        {
            return ResponseWriter.Error(
                id: null,
                AutomationErrorCodes.LineTooLong,
                $"The request line exceeded {AutomationProtocol.MaxLineLength} bytes and was discarded.");
        }

        string? text = line.Text;

        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        JsonDocument document;

        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return ResponseWriter.Error(
                id: null,
                AutomationErrorCodes.MalformedJson,
                "The line is not a single JSON object. One request per line, and no line may hold two.");
        }

        using (document)
        {
            JsonElement request = document.RootElement;

            if (request.ValueKind != JsonValueKind.Object)
            {
                return ResponseWriter.Error(
                    id: null,
                    AutomationErrorCodes.MalformedJson,
                    "A request is a single JSON object on one line.");
            }

            JsonElement id = default;

            if (!request.TryGetProperty("id", out JsonElement idElement) || !IsUsableId(idElement, out id))
            {
                return ResponseWriter.Error(
                    id: null,
                    AutomationErrorCodes.UnknownId,
                    "Every request carries an \"id\" that is a string or an integer, and every response echoes it.");
            }

            if (!request.TryGetProperty("cmd", out JsonElement command) || command.ValueKind != JsonValueKind.String)
            {
                return ResponseWriter.Error(
                    id,
                    AutomationErrorCodes.InvalidRequest,
                    "Every request carries a \"cmd\" that is the name of a command.");
            }

            string name = command.GetString() ?? string.Empty;
            CommandHandler? handler = _context.Registry.Find(name);

            if (handler is null)
            {
                return ResponseWriter.Error(
                    id,
                    AutomationErrorCodes.UnknownCommand,
                    $"No command named \"{name}\" is implemented by this build. Ask `hello` for the list.");
            }

            if (_context.Options.RequiresAuthentication
                && !_context.IsAuthenticated
                && !string.Equals(name, AuthCommand.Name, StringComparison.Ordinal))
            {
                return ResponseWriter.Error(
                    id,
                    AutomationErrorCodes.NotAuthenticated,
                    "This server requires a token. Send {\"cmd\":\"auth\",\"token\":\"...\"} first.");
            }

            try
            {
                byte[] response = ResponseWriter.Result(id, result => handler(_context, request, result));

                return ResponseWriter.WithContinuations(id, response, _context.TakeContinuations());
            }
            catch (AutomationCommandException ex)
            {
                return ResponseWriter.Error(id, ex.Code, ex.Message);
            }
            catch (OperationCanceledException)
            {
                // The server is stopping, so the connection is closing and there is nobody to answer.
                return null;
            }
            catch (Exception ex)
            {
                // One command's bug must not cost the client the connection, and it must not be
                // silent either: the message names the failure and the connection keeps serving.
                return ResponseWriter.Error(
                    id,
                    AutomationErrorCodes.InternalError,
                    $"{name}: {ex.Message}");
            }
            finally
            {
                // A command that added continuations and then threw has none worthy of being written,
                // and one left behind would be written after the *next* request's response.
                _context.TakeContinuations();
            }
        }
    }

    /// <summary>
    /// True for an id the protocol can echo: a string, or a number with no fractional part.
    /// </summary>
    private static bool IsUsableId(JsonElement element, out JsonElement id)
    {
        id = element;

        return element.ValueKind switch
        {
            JsonValueKind.String => true,
            JsonValueKind.Number => element.TryGetInt64(out _),
            _ => false,
        };
    }
}
