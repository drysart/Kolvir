using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace Kolvir.Feature.AssetLoading.Http;

/// <summary>
/// A case-insensitive snapshot of the headers this transport sends on a request, used to build
/// <c>Vary</c>-aware cache keys and to keep different variants of one URI apart while in flight.
/// </summary>
internal sealed class HttpAssetRequestHeaders
{
    private readonly Dictionary<string, string> _values;

    private HttpAssetRequestHeaders(Dictionary<string, string> values)
    {
        _values = values;
        Identity = BuildIdentity(values);
    }

    /// <summary>A request with no headers this transport knows about.</summary>
    public static HttpAssetRequestHeaders Empty { get; } = new(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    /// <summary>A stable fingerprint of every header value this transport sends.</summary>
    public string Identity { get; }

    /// <summary>Builds a snapshot with one header value.</summary>
    /// <param name="name">The header name.</param>
    /// <param name="value">The raw header value, or null/empty to leave it absent.</param>
    /// <returns>The snapshot.</returns>
    public static HttpAssetRequestHeaders FromSingle(string name, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return Empty;
        }

        return new HttpAssetRequestHeaders(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [name] = value.Trim(),
            });
    }

    /// <summary>Copies an application client's default request headers into a snapshot.</summary>
    /// <param name="headers">The client's default headers.</param>
    /// <returns>The snapshot.</returns>
    public static HttpAssetRequestHeaders FromRequestHeaders(HttpRequestHeaders headers)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (KeyValuePair<string, IEnumerable<string>> header in headers)
        {
            string value = string.Join(", ", header.Value.Select(static part => part.Trim()));

            if (value.Length > 0)
            {
                values[header.Key] = value;
            }
        }

        return values.Count == 0 ? Empty : new HttpAssetRequestHeaders(values);
    }

    /// <summary>Reads one request header's normalized value.</summary>
    /// <param name="name">The header name, matched case-insensitively.</param>
    /// <returns>The value, or null when the request does not send it.</returns>
    public string? Get(string name) =>
        _values.TryGetValue(name, out string? value) ? value : null;

    private static string BuildIdentity(Dictionary<string, string> values)
    {
        if (values.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();

        foreach (KeyValuePair<string, string> pair in values
            .OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            builder.Append(pair.Key.ToLowerInvariant()).Append('=').Append(pair.Value).Append('\n');
        }

        return builder.ToString();
    }
}

/// <summary>Builds and describes cache keys from a URI and the request headers its response varies on.</summary>
internal static class HttpAssetCacheKeys
{
    private const string AbsentValue = "\u0000";

    /// <summary>Normalizes a <c>Vary</c> header into its distinct field names.</summary>
    /// <param name="vary">The header value as stored in metadata.</param>
    /// <returns>The field names, sorted case-insensitively.</returns>
    public static string[] ParseVary(string? vary)
    {
        if (string.IsNullOrWhiteSpace(vary))
        {
            return [];
        }

        return vary.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(static token => token.Trim())
            .Where(static token => token.Length > 0 && token != "*")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static token => token, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Computes the cache key: the URI alone when <c>Vary</c> names nothing, otherwise the URI plus
    /// the request value of every named header.
    /// </summary>
    /// <param name="uri">The canonical request URI.</param>
    /// <param name="vary">The response's <c>Vary</c> header, or null.</param>
    /// <param name="headers">The request headers the key is built from.</param>
    /// <returns>A lower-case SHA-256 key.</returns>
    public static string ComputeKey(string uri, string? vary, HttpAssetRequestHeaders headers)
    {
        string[] names = ParseVary(vary);

        if (names.Length == 0)
        {
            return Hash(uri);
        }

        var builder = new StringBuilder(uri);

        foreach (string name in names)
        {
            builder.Append('\n')
                .Append(name.ToLowerInvariant())
                .Append('=')
                .Append(headers.Get(name) ?? AbsentValue);
        }

        return Hash(builder.ToString());
    }

    /// <summary>Records the request values a variant was stored for, for diagnostics and persistence.</summary>
    /// <param name="vary">The response's <c>Vary</c> header, or null.</param>
    /// <param name="headers">The request headers the variant matched.</param>
    /// <returns>The serialized variant values, or null when the response does not vary.</returns>
    public static string? FormatVaryValues(string? vary, HttpAssetRequestHeaders headers)
    {
        string[] names = ParseVary(vary);

        if (names.Length == 0)
        {
            return null;
        }

        return string.Join(
            "\n",
            names.Select(name => name.ToLowerInvariant() + "=" + (headers.Get(name) ?? AbsentValue)));
    }

    /// <summary>
    /// The cache key for a URI and its variant values: the first ten hex characters of a SHA-256 of
    /// the canonical string.
    /// </summary>
    /// <param name="value">What to key on.</param>
    /// <returns>Ten lowercase hex characters.</returns>
    /// <remarks>
    /// Ten, because the key becomes a file name on disk and a full SHA-256 is sixty-four characters of
    /// name that a deep cache directory pushes towards Windows' path limit for no gain. Forty bits is
    /// plenty to separate the entries one application makes; two entries colliding would share a slot
    /// and the stored metadata's URL and variant values are what decide whether a stored entry answers
    /// a lookup, so a collision costs a miss rather than serving the wrong bytes
    /// (dev-docs/ASSET-CACHE-PLAN.md, C5).
    /// </remarks>
    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..10];
}
