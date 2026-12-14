namespace Kolvir.Feature.AssetLoading.Http;

/// <summary>
/// The settings for the opt-in HTTP asset disk cache: where entries live, how many bytes they may use,
/// and which requests should bypass the cache.
/// </summary>
/// <remarks>
/// <para>
/// <b>One object, registered once, read while it runs.</b> <see cref="MaxBytes"/> is mutable behind a
/// private lock, in the same shape as <see cref="HttpAssetTransportOptions"/>' limits: the cache store
/// reads it on every write, so a change applies to the next write rather than to the next restart.
/// <see cref="Directory"/> and <see cref="ShouldCache"/> are also guarded by that lock so a read never
/// observes half of an update.
/// </para>
/// <para>
/// <b>Both required values have no default.</b> The library has no opinion about where an application
/// keeps its files, and an unbounded cache is a disk leak nobody chose. A missing or empty directory,
/// or a non-positive size, is refused when the options are registered and again when the store is
/// built.
/// </para>
/// </remarks>
public sealed class HttpAssetCacheOptions
{
    private readonly object _sync = new();

    private string? _directory;
    private long _maxBytes;
    private Func<string, bool>? _shouldCache;

    /// <summary>
    /// The directory the cache owns. Required, with no default.
    /// </summary>
    /// <remarks>
    /// The directory belongs to one application instance. It is created if it does not exist, is
    /// scanned at startup, and is the index: there is no separate index file that can disagree with it.
    /// </remarks>
    /// <exception cref="ArgumentException">The value is empty or whitespace.</exception>
    /// <exception cref="ArgumentNullException">The value is null.</exception>
    public string? Directory
    {
        get
        {
            lock (_sync)
            {
                return _directory;
            }
        }

        set
        {
            ArgumentNullException.ThrowIfNull(value);

            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException("The cache directory must not be empty.", nameof(value));
            }

            lock (_sync)
            {
                _directory = value;
            }
        }
    }

    /// <summary>
    /// The most bytes the cached bodies may occupy. Required, with no default.
    /// </summary>
    /// <remarks>
    /// A write that would take the directory over the limit prunes least-recently-used entries until
    /// it fits. An entry larger than the whole limit is served but not stored. The value is read on
    /// each write, so a change applies without a restart.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public long MaxBytes
    {
        get
        {
            lock (_sync)
            {
                return _maxBytes;
            }
        }

        set
        {
            if (value <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    "The cache size must be positive.");
            }

            lock (_sync)
            {
                _maxBytes = value;
            }
        }
    }

    /// <summary>
    /// An optional predicate that decides whether a request may use the cache. Null by default, which
    /// caches every cacheable response.
    /// </summary>
    /// <remarks>
    /// Return false for a URI that should never be written to disk (for example an authenticated audio
    /// stream). A false answer bypasses the disk store; the fetch still happens normally. The predicate
    /// is read under the same lock as the other properties and invoked outside it.
    /// </remarks>
    public Func<string, bool>? ShouldCache
    {
        get
        {
            lock (_sync)
            {
                return _shouldCache;
            }
        }

        set
        {
            lock (_sync)
            {
                _shouldCache = value;
            }
        }
    }
}
