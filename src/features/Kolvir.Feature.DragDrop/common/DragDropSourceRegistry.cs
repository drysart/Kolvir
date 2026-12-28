using System.Collections.Concurrent;

namespace Kolvir.Feature.DragDrop;

/// <summary>
/// Maps the private token carried by an in-process drag to its live <see cref="DataObject"/>.
/// </summary>
/// <remarks>
/// The token is an unguessable random string registered only for the life of the drag. The drop
/// adapters check the platform's token format first and use the live object when it resolves;
/// unknown, expired, or spoofed tokens fall back to normal native decoding.
/// </remarks>
internal static class DragDropSourceRegistry
{
    internal const string WindowsTokenFormat = "Kolvir.DragSourceToken.v1";
    internal const string MacTokenType = "com.kolvir.drag-source-token.v1";
    internal const string GtkTokenMime = "application/x-kolvir-drag-source-token-v1";

    private static readonly ConcurrentDictionary<string, DataObject> Active = new(StringComparer.Ordinal);

    /// <summary>Registers a live data object and returns its private token.</summary>
    internal static string Register(DataObject data)
    {
        ArgumentNullException.ThrowIfNull(data);

        var token = Guid.NewGuid().ToString("N");
        Active[token] = data;
        return token;
    }

    /// <summary>Removes a token when its drag completes.</summary>
    internal static void Unregister(string token) => Active.TryRemove(token, out _);

    /// <summary>Resolves a token carried by a native drop, when it names an active local drag.</summary>
    internal static bool TryResolve(string? token, out DataObject? data)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            data = null;
            return false;
        }

        return Active.TryGetValue(token.Trim(), out data);
    }

    /// <summary>True when the token is currently registered; used by tests and diagnostics.</summary>
    internal static bool Contains(string token) => Active.ContainsKey(token);
}
