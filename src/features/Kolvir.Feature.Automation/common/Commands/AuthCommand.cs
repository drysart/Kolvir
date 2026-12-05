using System.Security.Cryptography;
using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// <c>auth</c>: present the shared secret.
/// </summary>
/// <remarks>
/// <para>
/// The whole of the v1 authentication model. When a token is configured, the first line a client
/// sends has to be this, and every other command is refused with
/// <see cref="AutomationErrorCodes.NotAuthenticated"/> until it succeeds. When no token is
/// configured the command still exists and still succeeds, because a client that authenticates
/// unconditionally should work against both configurations.
/// </para>
/// <para>
/// The comparison is constant time, which matters less for one local secret than for a password and
/// costs one call, so there is no reason to do the cheap thing. A refusal does not close the
/// connection: a client may have a stale token and a person may be about to fix it, and the cost of
/// allowing a retry is bounded by the same comparison.
/// </para>
/// </remarks>
internal static class AuthCommand
{
    internal const string Name = "auth";

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        if (context.Options.RequiresAuthentication)
        {
            string? supplied = request.TryGetProperty("token", out JsonElement token)
                && token.ValueKind == JsonValueKind.String
                ? token.GetString()
                : null;

            if (supplied is null)
            {
                throw new AutomationCommandException(
                    AutomationErrorCodes.AuthenticationFailed,
                    "An auth request carries the secret as {\"token\":\"...\"}.");
            }

            if (!TokenMatches(context.Options.Token!, supplied))
            {
                throw new AutomationCommandException(
                    AutomationErrorCodes.AuthenticationFailed,
                    "The token was refused.");
            }
        }

        context.IsAuthenticated = true;

        result.WriteStartObject();
        result.WriteBoolean("authenticated", true);
        result.WriteEndObject();
    }

    private static bool TokenMatches(string expected, string supplied)
    {
        byte[] expectedBytes = ProtocolText.Utf8.GetBytes(expected);
        byte[] suppliedBytes = ProtocolText.Utf8.GetBytes(supplied);

        return CryptographicOperations.FixedTimeEquals(expectedBytes, suppliedBytes);
    }
}
