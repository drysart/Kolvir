using System.Globalization;
using System.Net.Http.Headers;
using System.Text;

namespace Kolvir.Feature.AssetLoading.Http;

/// <summary>
/// The flat disk store behind the HTTP asset cache: one <c>&lt;key&gt;.body</c> and one
/// <c>&lt;key&gt;.meta</c> per entry, with the directory itself as the index.
/// </summary>
/// <remarks>
/// <para>
/// <b>Disk failures are misses, never load failures.</b> Every operation that touches the directory
/// catches its I/O failure and reports no entry or no storage; the caller keeps going with the network
/// path. The directory belongs to one application instance, so no cross-process coherence is promised:
/// metadata writes are atomic (temp + rename) and startup treats a body missing its metadata, metadata
/// missing its body, a size mismatch, and any temp file as debris to delete.
/// </para>
/// <para>
/// <b>One object, one lock.</b> Entries, sizes, the LRU sequence and reader counts are guarded by one
/// lock. The options object is read live so <see cref="HttpAssetCacheOptions.MaxBytes"/> can change
/// while the application runs. Open readers are counted on the entry itself, not on the content
/// disposal callback, so a detached stream still keeps its entry from being pruned.
/// </para>
/// </remarks>
internal sealed class HttpAssetCacheStore
{
    private const int CopyBufferSize = 4096;

    private readonly HttpAssetCacheOptions _options;
    private readonly object _sync = new();
    private readonly Dictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);

    private long _totalBytes;
    private long _sequence;

    /// <summary>Builds the store and scans the directory, deleting debris and loading valid entries.</summary>
    /// <param name="options">The cache settings, which stay live.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">The directory is missing or empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="HttpAssetCacheOptions.MaxBytes"/> is
    /// not positive.</exception>
    public HttpAssetCacheStore(HttpAssetCacheOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(options.Directory))
        {
            throw new ArgumentException(
                "HttpAssetCacheOptions.Directory is required and has no default.",
                nameof(options));
        }

        if (options.MaxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "HttpAssetCacheOptions.MaxBytes is required and must be positive.");
        }

        _options = options;
        ScanDirectory();
    }

    /// <summary>Whether the options allow a request to use the disk cache.</summary>
    /// <param name="uri">The canonical URI to check.</param>
    /// <returns>True unless the per-URI opt-out says otherwise.</returns>
    public bool IsEnabledFor(string uri)
    {
        Func<string, bool>? predicate = _options.ShouldCache;

        if (predicate is null)
        {
            return true;
        }

        try
        {
            return predicate(uri);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Whether <paramref name="uri"/> currently has a fresh entry for these request headers.</summary>
    /// <param name="uri">The canonical URI to check.</param>
    /// <param name="headers">The request headers that select a <c>Vary</c> variant.</param>
    /// <returns>True when a stored entry exists and is still within its freshness lifetime.</returns>
    public bool HasFreshEntry(string uri, HttpAssetRequestHeaders headers)
    {
        if (!IsEnabledFor(uri))
        {
            return false;
        }

        lock (_sync)
        {
            CacheEntry? entry = FindEntryLocked(uri, headers);

            return entry is not null && IsFresh(entry.Metadata, DateTimeOffset.UtcNow);
        }
    }

    /// <summary>
    /// Opens a fresh cached body without touching the network, updating its last-access order and
    /// persisting the last-access stamp at most once per entry per run.
    /// </summary>
    /// <param name="uri">The canonical URI to open.</param>
    /// <param name="headers">The request headers that select a <c>Vary</c> variant.</param>
    /// <param name="stream">The body stream, on a hit.</param>
    /// <returns>True when a fresh entry was opened; false when the caller should treat it as a miss.</returns>
    public bool TryOpenFresh(string uri, HttpAssetRequestHeaders headers, out Stream? stream)
    {
        stream = null;

        if (!IsEnabledFor(uri))
        {
            return false;
        }

        lock (_sync)
        {
            CacheEntry? entry = FindEntryLocked(uri, headers);

            if (entry is null)
            {
                return false;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;

            if (!IsFresh(entry.Metadata, now))
            {
                return false;
            }

            FileStream file;

            try
            {
                file = new FileStream(
                    entry.BodyPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    CopyBufferSize,
                    FileOptions.Asynchronous);
            }
            catch (Exception ex) when (IsDiskFailure(ex))
            {
                RemoveEntryLocked(entry);
                TryDelete(entry.BodyPath);
                TryDelete(entry.MetaPath);

                return false;
            }

            entry.OpenReaders++;
            entry.LastAccessSequence = ++_sequence;

            if (!entry.StampedThisRun)
            {
                entry.StampedThisRun = true;
                entry.Metadata.LastAccessUtc = now;

                try
                {
                    WriteMetadataAtomic(entry.MetaPath, Serialize(entry.Metadata));
                }
                catch (Exception ex) when (IsDiskFailure(ex))
                {
                    // A stamp that could not be written is still an in-memory access for LRU; the
                    // cache hit itself must not fail because of bookkeeping.
                    TryDelete(entry.MetaPath + ".tmp");
                }
            }

            stream = new CacheReadStream(file, () => ReleaseReader(entry));

            return true;
        }
    }

    /// <summary>
    /// Finds the expired stored variant for <paramref name="uri"/> and returns its validators when it
    /// can be revalidated.
    /// </summary>
    /// <param name="uri">The canonical URI being requested.</param>
    /// <param name="headers">The request headers that select a <c>Vary</c> variant.</param>
    /// <returns>The stored validators, or null when there is no matching stale entry or it has no
    /// validator and should be treated as an ordinary miss.</returns>
    public CacheValidation? TryGetRevalidation(string uri, HttpAssetRequestHeaders headers)
    {
        if (!IsEnabledFor(uri))
        {
            return null;
        }

        lock (_sync)
        {
            CacheEntry? entry = FindEntryLocked(uri, headers);

            if (entry is null || IsFresh(entry.Metadata, DateTimeOffset.UtcNow))
            {
                return null;
            }

            CacheMetadata metadata = entry.Metadata;

            if (string.IsNullOrWhiteSpace(metadata.ETag)
                && string.IsNullOrWhiteSpace(metadata.LastModified))
            {
                return null;
            }

            return new CacheValidation(metadata.ETag, metadata.LastModified);
        }
    }

    /// <summary>
    /// Applies a <c>304 Not Modified</c> response to the matching stored variant, recomputing its
    /// freshness from the 304 headers (falling back to stored values) and opening the stored body.
    /// </summary>
    /// <param name="uri">The canonical URI that was revalidated.</param>
    /// <param name="headers">The request headers that select the <c>Vary</c> variant.</param>
    /// <param name="response">The 304 response; its body is never read.</param>
    /// <param name="stream">The stored body stream on success.</param>
    /// <returns>False when the matching entry or its body cannot be served.</returns>
    public bool TryRefreshFromNotModified(
        string uri,
        HttpAssetRequestHeaders headers,
        HttpResponseMessage response,
        out Stream? stream)
    {
        stream = null;

        if (!IsEnabledFor(uri))
        {
            return false;
        }

        lock (_sync)
        {
            CacheEntry? entry = FindEntryLocked(uri, headers);

            if (entry is null)
            {
                return false;
            }

            FileStream file;

            try
            {
                file = new FileStream(
                    entry.BodyPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    CopyBufferSize,
                    FileOptions.Asynchronous);
            }
            catch (Exception ex) when (IsDiskFailure(ex))
            {
                RemoveEntryLocked(entry);
                TryDelete(entry.BodyPath);
                TryDelete(entry.MetaPath);

                return false;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            CacheMetadata refreshed = RefreshMetadata(entry.Metadata, response, now);
            entry.Metadata = refreshed;
            entry.OpenReaders++;
            entry.LastAccessSequence = ++_sequence;
            entry.StampedThisRun = true;

            try
            {
                WriteMetadataAtomic(entry.MetaPath, Serialize(refreshed));
            }
            catch (Exception ex) when (IsDiskFailure(ex))
            {
                // The refreshed entry is still usable in memory; failing to update its sidecar is a
                // missed optimization, not a load failure.
                TryDelete(entry.MetaPath + ".tmp");
            }

            stream = new CacheReadStream(file, () => ReleaseReader(entry));

            return true;
        }
    }

    /// <summary>
    /// Starts writing a response body to a temp file for <paramref name="uri"/>.
    /// </summary>
    /// <param name="uri">The canonical URI being stored.</param>
    /// <param name="headers">The request headers that select a <c>Vary</c> variant.</param>
    /// <param name="response">The response whose headers describe freshness and validators. Its body is
    /// not read here.</param>
    /// <returns>The write session, or null when the cache cannot be written and the caller should fall
    /// back to the un-cached path.</returns>
    public CacheWriteSession? BeginWrite(
        string uri,
        HttpAssetRequestHeaders headers,
        HttpResponseMessage response)
    {
        if (!IsEnabledFor(uri))
        {
            return null;
        }

        try
        {
            string? directory = _options.Directory;

            if (string.IsNullOrWhiteSpace(directory) || _options.MaxBytes <= 0)
            {
                return null;
            }

            CacheMetadata metadata = CreateMetadata(uri, headers, response);
            string key = HttpAssetCacheKeys.ComputeKey(uri, metadata.Vary, headers);

            Directory.CreateDirectory(directory);

            string tempBodyPath = Path.Combine(directory, key + ".body.tmp");
            string finalBodyPath = Path.Combine(directory, key + ".body");
            string metaPath = Path.Combine(directory, key + ".meta");

            lock (_sync)
            {
                if (_entries.TryGetValue(key, out CacheEntry? existing))
                {
                    RemoveEntryLocked(existing);
                    TryDelete(existing.BodyPath);
                    TryDelete(existing.MetaPath);
                }
            }

            var writer = new FileStream(
                tempBodyPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete,
                CopyBufferSize,
                FileOptions.None);

            return new CacheWriteSession(
                this,
                key,
                tempBodyPath,
                finalBodyPath,
                metaPath,
                metadata,
                writer);
        }
        catch (Exception ex) when (IsDiskFailure(ex))
        {
            return null;
        }
    }

    /// <summary>Promotes a completed temp body into the cache, pruning LRU entries until it fits.</summary>
    /// <param name="session">The completed write session.</param>
    /// <param name="length">The body length that was written.</param>
    internal void Promote(CacheWriteSession session, long length)
    {
        try
        {
            lock (_sync)
            {
                long maxBytes = _options.MaxBytes;

                if (maxBytes <= 0 || length > maxBytes)
                {
                    TryDelete(session.TempBodyPath);

                    return;
                }

                long available = maxBytes - length;

                CacheEntry[] candidates = [.. _entries.Values];

                Array.Sort(candidates, static (left, right) =>
                {
                    int order = left.LastAccessSequence.CompareTo(right.LastAccessSequence);

                    return order != 0 ? order : string.CompareOrdinal(left.Key, right.Key);
                });

                foreach (CacheEntry candidate in candidates)
                {
                    if (_totalBytes <= available)
                    {
                        break;
                    }

                    if (candidate.OpenReaders > 0 || candidate.Key == session.Key)
                    {
                        continue;
                    }

                    RemoveEntryLocked(candidate);
                    TryDelete(candidate.BodyPath);
                    TryDelete(candidate.MetaPath);
                }

                if (_totalBytes > available)
                {
                    // The limit cannot be met without pruning a reader's entry; the new body is
                    // served but not stored.
                    TryDelete(session.TempBodyPath);

                    return;
                }

                CacheMetadata metadata = session.Metadata.Clone();
                metadata.Size = length;
                metadata.LastAccessUtc = DateTimeOffset.UtcNow;

                string metaTempPath = session.MetaPath + ".tmp";
                File.WriteAllText(metaTempPath, Serialize(metadata), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                TryDelete(session.FinalBodyPath);
                TryDelete(session.MetaPath);

                File.Move(session.TempBodyPath, session.FinalBodyPath, overwrite: true);

                try
                {
                    File.Move(metaTempPath, session.MetaPath, overwrite: true);
                }
                catch (Exception)
                {
                    TryDelete(session.FinalBodyPath);
                    TryDelete(metaTempPath);

                    throw;
                }

                var entry = new CacheEntry(session.Key, session.FinalBodyPath, session.MetaPath, metadata)
                {
                    LastAccessSequence = ++_sequence,
                    StampedThisRun = true,
                };

                _entries[session.Key] = entry;
                _totalBytes += length;
            }
        }
        catch (Exception ex) when (IsDiskFailure(ex))
        {
            TryDelete(session.TempBodyPath);
            TryDelete(session.FinalBodyPath);
            TryDelete(session.MetaPath + ".tmp");
        }
    }

    /// <summary>Deletes a temp body after a failed or aborted write.</summary>
    /// <param name="tempBodyPath">The temp body path.</param>
    internal void DiscardTemp(string tempBodyPath) => TryDelete(tempBodyPath);

    private void ReleaseReader(CacheEntry entry)
    {
        lock (_sync)
        {
            if (entry.OpenReaders > 0)
            {
                entry.OpenReaders--;
            }
        }
    }

    private void RemoveEntryLocked(CacheEntry entry)
    {
        if (_entries.TryGetValue(entry.Key, out CacheEntry? current) && ReferenceEquals(current, entry))
        {
            _entries.Remove(entry.Key);
            _totalBytes -= entry.Metadata.Size;

            if (_totalBytes < 0)
            {
                _totalBytes = 0;
            }
        }
    }

    private void ScanDirectory()
    {
        string? directory = _options.Directory;

        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(directory);

            foreach (string file in Directory.EnumerateFiles(directory))
            {
                if (Path.GetFileName(file).EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(file);
                }
            }

            var validKeys = new HashSet<string>(StringComparer.Ordinal);
            var loaded = new List<CacheEntry>();

            foreach (string metaPath in Directory.EnumerateFiles(directory, "*.meta"))
            {
                string name = Path.GetFileName(metaPath);
                string key = name[..^".meta".Length];
                string bodyPath = Path.Combine(directory, key + ".body");
                CacheMetadata? metadata = null;

                if (File.Exists(bodyPath))
                {
                    try
                    {
                        long length = new FileInfo(bodyPath).Length;
                        string text = File.ReadAllText(metaPath, Encoding.UTF8);
                        metadata = ParseMetadata(text);

                        if (metadata is not null && metadata.Size == length)
                        {
                            loaded.Add(new CacheEntry(key, bodyPath, metaPath, metadata));
                            validKeys.Add(key);
                        }
                        else
                        {
                            metadata = null;
                        }
                    }
                    catch (Exception ex) when (IsDiskFailure(ex))
                    {
                        metadata = null;
                    }
                }

                if (metadata is null)
                {
                    TryDelete(metaPath);
                    TryDelete(bodyPath);
                }
            }

            foreach (string bodyPath in Directory.EnumerateFiles(directory, "*.body"))
            {
                string name = Path.GetFileName(bodyPath);
                string key = name[..^".body".Length];

                if (!validKeys.Contains(key))
                {
                    TryDelete(bodyPath);
                }
            }

            loaded.Sort(static (left, right) =>
            {
                int order = left.Metadata.LastAccessUtc.CompareTo(right.Metadata.LastAccessUtc);

                return order != 0 ? order : string.CompareOrdinal(left.Key, right.Key);
            });

            lock (_sync)
            {
                _entries.Clear();
                _totalBytes = 0;
                _sequence = 0;

                foreach (CacheEntry entry in loaded)
                {
                    entry.LastAccessSequence = ++_sequence;
                    _entries[entry.Key] = entry;
                    _totalBytes += entry.Metadata.Size;
                }
            }
        }
        catch (Exception ex) when (IsDiskFailure(ex))
        {
            // An unusable directory is a cache that misses; the application still loads over HTTP.
        }
    }

    private CacheEntry? FindEntryLocked(string uri, HttpAssetRequestHeaders headers)
    {
        foreach (CacheEntry entry in _entries.Values)
        {
            if (!string.Equals(entry.Metadata.Url, uri, StringComparison.Ordinal))
            {
                continue;
            }

            string key = HttpAssetCacheKeys.ComputeKey(uri, entry.Metadata.Vary, headers);

            if (string.Equals(key, entry.Key, StringComparison.Ordinal))
            {
                return entry;
            }
        }

        return null;
    }

    private static CacheMetadata CreateMetadata(
        string uri,
        HttpAssetRequestHeaders headers,
        HttpResponseMessage response)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        CacheControlHeaderValue? cacheControl = response.Headers.CacheControl;
        DateTimeOffset? expires = response.Content?.Headers.Expires;
        DateTimeOffset? date = response.Headers.Date;

        string? vary = response.Headers.Vary.Count == 0
            ? null
            : string.Join(", ", response.Headers.Vary);

        return new CacheMetadata
        {
            Url = uri,
            StoredAtUtc = now,
            FreshUntilUtc = ComputeFreshUntil(cacheControl, expires, date, now),
            LastAccessUtc = now,
            ETag = response.Headers.ETag?.ToString(),
            LastModified = response.Content?.Headers.LastModified?.ToString("O", CultureInfo.InvariantCulture),
            CacheControl = cacheControl?.ToString(),
            ExpiresHeader = expires?.ToString("O", CultureInfo.InvariantCulture),
            DateHeader = date?.ToString("O", CultureInfo.InvariantCulture),
            Vary = vary,
            VaryValues = HttpAssetCacheKeys.FormatVaryValues(vary, headers),
            ContentLength = response.Content?.Headers.ContentLength,
        };
    }

    private static CacheMetadata RefreshMetadata(
        CacheMetadata stored,
        HttpResponseMessage response,
        DateTimeOffset now)
    {
        string? cacheControlText = response.Headers.CacheControl?.ToString() ?? stored.CacheControl;
        string? expiresText = response.Content?.Headers.Expires?.ToString("O", CultureInfo.InvariantCulture)
            ?? stored.ExpiresHeader;
        string? dateText = response.Headers.Date?.ToString("O", CultureInfo.InvariantCulture)
            ?? stored.DateHeader;

        CacheControlHeaderValue? cacheControl = null;

        if (!string.IsNullOrWhiteSpace(cacheControlText))
        {
            CacheControlHeaderValue.TryParse(cacheControlText, out cacheControl);
        }

        CacheMetadata refreshed = stored.Clone();
        refreshed.StoredAtUtc = now;
        refreshed.FreshUntilUtc = ComputeFreshUntil(
            cacheControl,
            ParseDate(expiresText),
            ParseDate(dateText),
            now);
        refreshed.LastAccessUtc = now;
        refreshed.ETag = response.Headers.ETag?.ToString() ?? stored.ETag;
        refreshed.LastModified = response.Content?.Headers.LastModified?.ToString("O", CultureInfo.InvariantCulture)
            ?? stored.LastModified;
        refreshed.CacheControl = cacheControlText;
        refreshed.ExpiresHeader = expiresText;
        refreshed.DateHeader = dateText;

        return refreshed;
    }

    private static DateTimeOffset? ComputeFreshUntil(
        CacheControlHeaderValue? cacheControl,
        DateTimeOffset? expires,
        DateTimeOffset? date,
        DateTimeOffset now)
    {
        if (cacheControl?.NoCache == true)
        {
            return null;
        }

        if (cacheControl?.MaxAge is TimeSpan maxAge)
        {
            return now + maxAge;
        }

        if (expires is DateTimeOffset expiresAt)
        {
            DateTimeOffset baseline = date ?? now;

            return now + (expiresAt - baseline);
        }

        return null;
    }

    private static DateTimeOffset? ParseDate(string? text) =>
        !string.IsNullOrWhiteSpace(text)
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed)
            ? parsed
            : null;

    private static bool IsFresh(CacheMetadata metadata, DateTimeOffset now) =>
        metadata.FreshUntilUtc is DateTimeOffset freshUntil && now < freshUntil;

    private static void WriteMetadataAtomic(string metaPath, string content)
    {
        string tempPath = metaPath + ".tmp";

        try
        {
            File.WriteAllText(tempPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, metaPath, overwrite: true);
        }
        catch (Exception)
        {
            TryDelete(tempPath);

            throw;
        }
    }

    private static string Serialize(CacheMetadata metadata)
    {
        var builder = new StringBuilder();

        builder.Append("version=1\n");
        builder.Append("url=").Append(Encode(metadata.Url)).Append('\n');
        builder.Append("stored=").Append(metadata.StoredAtUtc.ToString("O", CultureInfo.InvariantCulture)).Append('\n');
        builder.Append("expires=").Append(metadata.FreshUntilUtc?.ToString("O", CultureInfo.InvariantCulture)).Append('\n');
        builder.Append("lastAccess=").Append(metadata.LastAccessUtc.ToString("O", CultureInfo.InvariantCulture)).Append('\n');
        builder.Append("size=").Append(metadata.Size.ToString(CultureInfo.InvariantCulture)).Append('\n');
        builder.Append("etag=").Append(Encode(metadata.ETag)).Append('\n');
        builder.Append("lastModified=").Append(Encode(metadata.LastModified)).Append('\n');
        builder.Append("cacheControl=").Append(Encode(metadata.CacheControl)).Append('\n');
        builder.Append("expiresHeader=").Append(Encode(metadata.ExpiresHeader)).Append('\n');
        builder.Append("date=").Append(Encode(metadata.DateHeader)).Append('\n');
        builder.Append("vary=").Append(Encode(metadata.Vary)).Append('\n');
        builder.Append("varyValues=").Append(Encode(metadata.VaryValues)).Append('\n');
        builder.Append("contentLength=").Append(metadata.ContentLength?.ToString(CultureInfo.InvariantCulture)).Append('\n');

        return builder.ToString();
    }

    private static CacheMetadata? ParseMetadata(string text)
    {
        try
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (string rawLine in text.Split('\n'))
            {
                string line = rawLine.TrimEnd('\r');

                if (line.Length == 0)
                {
                    continue;
                }

                int equals = line.IndexOf('=');

                if (equals <= 0)
                {
                    return null;
                }

                values[line[..equals]] = line[(equals + 1)..];
            }

            if (!values.TryGetValue("version", out string? version) || version != "1"
                || !values.TryGetValue("url", out string? encodedUrl)
                || !values.TryGetValue("stored", out string? storedText)
                || !values.TryGetValue("lastAccess", out string? lastAccessText)
                || !values.TryGetValue("size", out string? sizeText)
                || !long.TryParse(sizeText, NumberStyles.None, CultureInfo.InvariantCulture, out long size))
            {
                return null;
            }

            string? url = Decode(encodedUrl);

            if (string.IsNullOrEmpty(url)
                || !DateTimeOffset.TryParse(storedText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset stored)
                || !DateTimeOffset.TryParse(lastAccessText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset lastAccess))
            {
                return null;
            }

            DateTimeOffset? expires = null;

            if (values.TryGetValue("expires", out string? expiresText) && !string.IsNullOrEmpty(expiresText))
            {
                if (!DateTimeOffset.TryParse(expiresText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsedExpires))
                {
                    return null;
                }

                expires = parsedExpires;
            }

            long? contentLength = null;

            if (values.TryGetValue("contentLength", out string? contentLengthText) && !string.IsNullOrEmpty(contentLengthText))
            {
                if (!long.TryParse(contentLengthText, NumberStyles.None, CultureInfo.InvariantCulture, out long parsedLength))
                {
                    return null;
                }

                contentLength = parsedLength;
            }

            return new CacheMetadata
            {
                Url = url,
                StoredAtUtc = stored,
                FreshUntilUtc = expires,
                LastAccessUtc = lastAccess,
                Size = size,
                ETag = Decode(values.GetValueOrDefault("etag")),
                LastModified = Decode(values.GetValueOrDefault("lastModified")),
                CacheControl = Decode(values.GetValueOrDefault("cacheControl")),
                ExpiresHeader = Decode(values.GetValueOrDefault("expiresHeader")),
                DateHeader = Decode(values.GetValueOrDefault("date")),
                Vary = Decode(values.GetValueOrDefault("vary")),
                VaryValues = Decode(values.GetValueOrDefault("varyValues")),
                ContentLength = contentLength,
            };
        }
        catch (Exception ex) when (IsDiskFailure(ex) || ex is FormatException)
        {
            return null;
        }
    }

    private static string Encode(string? value) =>
        value is null
            ? string.Empty
            : Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    private static string? Decode(string? value) =>
        string.IsNullOrEmpty(value)
            ? null
            : Encoding.UTF8.GetString(Convert.FromBase64String(value));

    private static bool IsDiskFailure(Exception exception) =>
        exception is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException
            or System.Security.SecurityException;

    private static void TryDelete(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (IsDiskFailure(ex))
        {
            // Best-effort cleanup: the directory scan treats leftovers as debris on the next run.
        }
    }

    private sealed class CacheEntry
    {
        public CacheEntry(string key, string bodyPath, string metaPath, CacheMetadata metadata)
        {
            Key = key;
            BodyPath = bodyPath;
            MetaPath = metaPath;
            Metadata = metadata;
        }

        public string Key { get; }

        public string BodyPath { get; }

        public string MetaPath { get; }

        public CacheMetadata Metadata { get; set; }

        public int OpenReaders { get; set; }

        public long LastAccessSequence { get; set; }

        public bool StampedThisRun { get; set; }
    }

    private sealed class CacheReadStream : Stream
    {
        private readonly FileStream _inner;
        private readonly Action _onClose;
        private int _disposed;

        public CacheReadStream(FileStream inner, Action onClose)
        {
            _inner = inner;
            _onClose = onClose;
        }

        public override bool CanRead => _inner.CanRead;

        public override bool CanSeek => _inner.CanSeek;

        public override bool CanWrite => _inner.CanWrite;

        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) => _inner.Read(buffer);

        public override int ReadByte() => _inner.ReadByte();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

        public override void SetLength(long value) => _inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        public override void Flush() => _inner.Flush();

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try
                {
                    _inner.Dispose();
                }
                finally
                {
                    _onClose();
                }
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>The metadata stored in one <c>&lt;key&gt;.meta</c> sidecar.</summary>
internal sealed class CacheMetadata
{
    public string Url { get; set; } = string.Empty;

    public DateTimeOffset StoredAtUtc { get; set; }

    public DateTimeOffset? FreshUntilUtc { get; set; }

    public DateTimeOffset LastAccessUtc { get; set; }

    public long Size { get; set; }

    public string? ETag { get; set; }

    public string? LastModified { get; set; }

    public string? CacheControl { get; set; }

    public string? ExpiresHeader { get; set; }

    public string? DateHeader { get; set; }

    public string? Vary { get; set; }

    public string? VaryValues { get; set; }

    public long? ContentLength { get; set; }

    public CacheMetadata Clone() => (CacheMetadata)MemberwiseClone();
}

/// <summary>The validators a stale cache entry sends on a conditional request.</summary>
internal sealed class CacheValidation
{
    public CacheValidation(string? etag, string? lastModified)
    {
        ETag = etag;
        LastModified = lastModified;
    }

    public string? ETag { get; }

    public string? LastModified { get; }
}

/// <summary>
/// One in-progress body write to a cache temp file: appended by the shared fetch pump and promoted or
/// discarded when the pump ends.
/// </summary>
internal sealed class CacheWriteSession
{
    private readonly HttpAssetCacheStore _store;
    private readonly object _sync = new();
    private FileStream? _writer;
    private bool _closed;
    private bool _failed;

    public CacheWriteSession(
        HttpAssetCacheStore store,
        string key,
        string tempBodyPath,
        string finalBodyPath,
        string metaPath,
        CacheMetadata metadata,
        FileStream writer)
    {
        _store = store;
        Key = key;
        TempBodyPath = tempBodyPath;
        FinalBodyPath = finalBodyPath;
        MetaPath = metaPath;
        Metadata = metadata;
        _writer = writer;
    }

    public string Key { get; }

    public string TempBodyPath { get; }

    public string FinalBodyPath { get; }

    public string MetaPath { get; }

    public CacheMetadata Metadata { get; }

    /// <summary>Appends bytes and flushes them so file readers can observe them; false on disk failure.
    /// </summary>
    public bool TryAppend(ReadOnlySpan<byte> data)
    {
        lock (_sync)
        {
            if (_closed || _failed || _writer is null)
            {
                return false;
            }

            try
            {
                _writer.Write(data);
                _writer.Flush();

                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                _failed = true;
                CloseWriterLocked();

                return false;
            }
        }
    }

    /// <summary>Finishes a successful write and promotes it into the cache.</summary>
    /// <param name="length">The number of body bytes written.</param>
    public void Complete(long length)
    {
        bool failed;

        lock (_sync)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            failed = _failed;
            CloseWriterLocked();
        }

        if (failed)
        {
            _store.DiscardTemp(TempBodyPath);

            return;
        }

        _store.Promote(this, length);
    }

    /// <summary>Closes and deletes an aborted write.</summary>
    public void Abort()
    {
        lock (_sync)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            CloseWriterLocked();
        }

        _store.DiscardTemp(TempBodyPath);
    }

    private void CloseWriterLocked()
    {
        FileStream? writer = _writer;
        _writer = null;

        if (writer is null)
        {
            return;
        }

        try
        {
            writer.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // The write failure is already the answer; closing cannot improve it.
        }
    }
}
