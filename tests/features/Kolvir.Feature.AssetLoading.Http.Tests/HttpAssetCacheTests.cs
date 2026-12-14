using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.AssetLoading.Http.Tests;

/// <summary>
/// Stage 2 of the HTTP cache plan: the flat disk store, freshness, LRU pruning under MaxBytes, and
/// the file-backed shared fetch whose served file is the cache entry.
/// </summary>
[TestClass]
[TestCategory("Feature")]
[TestCategory("AssetLoading.Http")]
public sealed class HttpAssetCacheTests : HttpAssetLoadingTestBase
{
    private const string Uri = "https://example.test/cached.png";

    private readonly List<string> _directories = [];

    /// <summary>Removes the temporary cache directories a test made.</summary>
    [TestCleanup]
    public void CleanupDirectories()
    {
        foreach (string directory in _directories)
        {
            try
            {
                if (File.Exists(directory))
                {
                    File.Delete(directory);
                }
                else if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
            catch (IOException)
            {
                // Best-effort cleanup; the OS temp folder owns leftovers if a handle outlives the test.
            }
            catch (UnauthorizedAccessException)
            {
                // Same as above.
            }
        }

        _directories.Clear();
    }

    [TestMethod]
    public async Task AFreshEntryServesWithNoNetworkRequestAndNoTransportSlot()
    {
        string directory = NewDirectory();
        var transportOptions = new HttpAssetTransportOptions();
        var handler = new FakeHttpMessageHandler { ConfigureResponse = Cacheable() };
        var cacheOptions = new HttpAssetCacheOptions { Directory = directory, MaxBytes = 1024 * 1024 };
        using ServiceProvider provider = CreateCachedProvider(transportOptions, handler, cacheOptions);

        ImageData first = await Load(provider, Uri);

        Assert.AreEqual(2f, first.NaturalSize.Width);
        Assert.AreEqual(1, handler.Count);
        Assert.AreEqual(0, Transport(provider).InFlightSlotCount);
        Assert.AreEqual(1, Directory.GetFiles(directory, "*.body").Length);
        Assert.AreEqual(1, Directory.GetFiles(directory, "*.meta").Length);

        transportOptions.MaxConcurrentRequests = 0;

        ImageData second = await Load(provider, Uri);

        Assert.AreEqual(2f, second.NaturalSize.Width);
        Assert.AreEqual(1, handler.Count, "the fresh entry is served from disk with no request");
        Assert.AreEqual(0, Transport(provider).InFlightSlotCount, "a cache hit takes no transport slot");
    }

    [TestMethod]
    public async Task AnEntrySurvivesARestart()
    {
        string directory = NewDirectory();
        var handler = new FakeHttpMessageHandler { ConfigureResponse = Cacheable() };
        var cacheOptions = new HttpAssetCacheOptions { Directory = directory, MaxBytes = 1024 * 1024 };

        ServiceProvider firstProvider = CreateCachedProvider(new HttpAssetTransportOptions(), handler, cacheOptions);
        ImageData first = await Load(firstProvider, Uri);

        Assert.AreEqual(2f, first.NaturalSize.Width);
        Assert.AreEqual(1, handler.Count);

        firstProvider.Dispose();

        var restartedHandler = new FakeHttpMessageHandler { ConfigureResponse = Cacheable() };
        using ServiceProvider restarted = CreateCachedProvider(
            new HttpAssetTransportOptions(),
            restartedHandler,
            new HttpAssetCacheOptions { Directory = directory, MaxBytes = 1024 * 1024 });

        ImageData second = await Load(restarted, Uri);

        Assert.AreEqual(2f, second.NaturalSize.Width);
        Assert.AreEqual(0, restartedHandler.Count, "the restarted cache scans the directory and serves the entry");
        Assert.AreEqual(0, Transport(restarted).InFlightSlotCount);
    }

    [TestMethod]
    public async Task LruPrunesTheLeastRecentlyUsedEntryUntilTheNewWriteFits()
    {
        string directory = NewDirectory();
        long entrySize = TestPng.Bytes.Length;
        var handler = new FakeHttpMessageHandler { ConfigureResponse = Cacheable() };
        var cacheOptions = new HttpAssetCacheOptions { Directory = directory, MaxBytes = entrySize * 2 };
        using ServiceProvider provider = CreateCachedProvider(new HttpAssetTransportOptions(), handler, cacheOptions);
        const string first = "https://example.test/a.png";
        const string second = "https://example.test/b.png";
        const string third = "https://example.test/c.png";

        await Load(provider, first);
        await Load(provider, second);

        Assert.AreEqual(2, handler.Count);
        Assert.AreEqual(2, Directory.GetFiles(directory, "*.body").Length);

        await Load(provider, first);

        Assert.AreEqual(2, handler.Count, "the hit is what makes the other entry the least recently used");

        await Load(provider, third);

        Assert.AreEqual(3, handler.Count);
        Assert.AreEqual(2, Directory.GetFiles(directory, "*.body").Length, "the write prunes until the limit fits");

        await Load(provider, first);

        Assert.AreEqual(3, handler.Count, "the recently used entry survived");

        await Load(provider, second);

        Assert.AreEqual(4, handler.Count, "the least recently used entry was the one pruned");
    }

    [TestMethod]
    public async Task ExpiresIsUsedForFreshnessWhenMaxAgeIsAbsent()
    {
        string directory = NewDirectory();
        var handler = new FakeHttpMessageHandler
        {
            ConfigureResponse = response => response.Content!.Headers.Expires =
                new DateTimeOffset(2999, 1, 1, 0, 0, 0, TimeSpan.Zero),
        };
        var cacheOptions = new HttpAssetCacheOptions { Directory = directory, MaxBytes = 1024 * 1024 };
        using ServiceProvider provider = CreateCachedProvider(new HttpAssetTransportOptions(), handler, cacheOptions);

        await Load(provider, Uri);
        await Load(provider, Uri);

        Assert.AreEqual(1, handler.Count, "a future Expires is fresh without max-age");
    }

    [TestMethod]
    public async Task AnExpiredExpiresEntryIsAMiss()
    {
        string directory = NewDirectory();
        var handler = new FakeHttpMessageHandler
        {
            ConfigureResponse = response => response.Content!.Headers.Expires =
                new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero),
        };
        var cacheOptions = new HttpAssetCacheOptions { Directory = directory, MaxBytes = 1024 * 1024 };
        using ServiceProvider provider = CreateCachedProvider(new HttpAssetTransportOptions(), handler, cacheOptions);

        await Load(provider, Uri);
        await Load(provider, Uri);

        Assert.AreEqual(2, handler.Count, "a past Expires is stale and re-fetched in stage 2");
    }

    [TestMethod]
    public async Task LoweringMaxBytesAppliesToTheNextWrite()
    {
        string directory = NewDirectory();
        long entrySize = TestPng.Bytes.Length;
        var handler = new FakeHttpMessageHandler { ConfigureResponse = Cacheable() };
        var cacheOptions = new HttpAssetCacheOptions { Directory = directory, MaxBytes = entrySize * 4 };
        using ServiceProvider provider = CreateCachedProvider(new HttpAssetTransportOptions(), handler, cacheOptions);
        const string first = "https://example.test/a.png";
        const string second = "https://example.test/b.png";
        const string third = "https://example.test/c.png";

        await Load(provider, first);
        await Load(provider, second);

        Assert.AreEqual(2, Directory.GetFiles(directory, "*.body").Length);

        cacheOptions.MaxBytes = entrySize;

        await Load(provider, third);

        Assert.AreEqual(1, Directory.GetFiles(directory, "*.body").Length, "the next write prunes until it fits the live limit");

        await Load(provider, first);

        Assert.AreEqual(4, handler.Count, "the lowered limit had already pruned the other entries");
    }

    [TestMethod]
    public async Task AnEntryWithAnOpenReaderIsNotPruned()
    {
        string directory = NewDirectory();
        long entrySize = TestPng.Bytes.Length;
        var handler = new FakeHttpMessageHandler { ConfigureResponse = Cacheable() };
        var cacheOptions = new HttpAssetCacheOptions { Directory = directory, MaxBytes = entrySize * 2 };
        using ServiceProvider provider = CreateCachedProvider(new HttpAssetTransportOptions(), handler, cacheOptions);
        const string first = "https://example.test/a.png";
        const string second = "https://example.test/b.png";
        const string third = "https://example.test/c.png";

        await Load(provider, first);
        AssetContent open = await Fetch(provider, first).FetchAsync(CancellationToken.None);
        await Load(provider, second);
        await Load(provider, third);

        Assert.AreEqual(2, Directory.GetFiles(directory, "*.body").Length);
        Assert.AreEqual(3, handler.Count, "the open reader's entry survived and the other was pruned");
        CollectionAssert.AreEqual(TestPng.Bytes, await ReadToEndAsync(open.Stream));

        open.Dispose();

        await Load(provider, first);

        Assert.AreEqual(3, handler.Count, "the surviving entry is still a fresh cache hit");
        await Load(provider, second);

        Assert.AreEqual(4, handler.Count, "the pruned entry is a miss");
    }

    [TestMethod]
    public async Task NoStoreIsNeverStored()
    {
        string directory = NewDirectory();
        var handler = new FakeHttpMessageHandler
        {
            ConfigureResponse = response => response.Headers.CacheControl = new CacheControlHeaderValue
            {
                MaxAge = TimeSpan.FromMinutes(5),
                NoStore = true,
            },
        };
        var cacheOptions = new HttpAssetCacheOptions { Directory = directory, MaxBytes = 1024 * 1024 };
        using ServiceProvider provider = CreateCachedProvider(new HttpAssetTransportOptions(), handler, cacheOptions);

        await Load(provider, Uri);
        await Load(provider, Uri);

        Assert.AreEqual(2, handler.Count, "no-store is never written and never served from disk");
        Assert.AreEqual(0, Directory.GetFiles(directory).Length, "nothing was written for a no-store response");
    }

    [TestMethod]
    public async Task PrivateResponseIsCached()
    {
        string directory = NewDirectory();
        var handler = new FakeHttpMessageHandler
        {
            ConfigureResponse = response => response.Headers.CacheControl = new CacheControlHeaderValue
            {
                MaxAge = TimeSpan.FromMinutes(5),
                Private = true,
            },
        };
        var cacheOptions = new HttpAssetCacheOptions { Directory = directory, MaxBytes = 1024 * 1024 };
        using ServiceProvider provider = CreateCachedProvider(new HttpAssetTransportOptions(), handler, cacheOptions);

        await Load(provider, Uri);
        await Load(provider, Uri);

        Assert.AreEqual(1, handler.Count, "private is cacheable in this single-application cache");
        Assert.AreEqual(1, Directory.GetFiles(directory, "*.body").Length);
    }

    [TestMethod]
    public async Task AnOversizedEntryIsServedButNotStored()
    {
        string directory = NewDirectory();
        var handler = new FakeHttpMessageHandler { ConfigureResponse = Cacheable() };
        var cacheOptions = new HttpAssetCacheOptions
        {
            Directory = directory,
            MaxBytes = TestPng.Bytes.Length - 1,
        };
        using ServiceProvider provider = CreateCachedProvider(new HttpAssetTransportOptions(), handler, cacheOptions);

        ImageData first = await Load(provider, Uri);

        Assert.AreEqual(2f, first.NaturalSize.Width);
        Assert.AreEqual(1, handler.Count);
        Assert.AreEqual(0, Directory.GetFiles(directory).Length, "an oversized entry leaves no body or temp behind");

        await Load(provider, Uri);

        Assert.AreEqual(2, handler.Count, "the oversized entry was served, not stored");
    }

    [TestMethod]
    public async Task ASharedFetchWritesTheCacheFilesAndJoinersReadTheGrowingFile()
    {
        string directory = NewDirectory();
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        var cacheOptions = new HttpAssetCacheOptions { Directory = directory, MaxBytes = 1024 * 1024 };
        using ServiceProvider provider = CreateCachedProvider(new HttpAssetTransportOptions(), handler, cacheOptions);
        byte[] bytes = TestPng.Bytes;
        var body = new GatedStream(bytes, 32);

        Task<AssetContent> firstTask = Fetch(provider, Uri).FetchAsync(CancellationToken.None);

        await handler.WaitForCountAsync(1);
        handler.RespondWith(0, new StreamContent(body), Cacheable());
        AssetContent first = await firstTask;
        await body.FirstReadCompleted;

        Assert.AreEqual(1, Directory.GetFiles(directory, "*.body.tmp").Length, "the body is written to the entry's temp file");

        IAssetFetch secondFetch = Fetch(provider, Uri);
        AssetContent second = await secondFetch.FetchAsync(CancellationToken.None);

        Assert.AreEqual(1, handler.Count, "the joiner uses the same fetch");

        byte[] firstHead = new byte[32];
        await first.Stream.ReadExactlyAsync(firstHead.AsMemory());
        byte[] secondHead = new byte[16];
        await second.Stream.ReadExactlyAsync(secondHead.AsMemory());

        body.Release();

        byte[] firstAll = [.. firstHead, .. await ReadToEndAsync(first.Stream)];
        byte[] secondAll = [.. secondHead, .. await ReadToEndAsync(second.Stream)];

        CollectionAssert.AreEqual(bytes, firstAll);
        CollectionAssert.AreEqual(bytes, secondAll);
        Assert.AreEqual(1, Directory.GetFiles(directory, "*.body").Length, "the served file was promoted as the cache entry");
        Assert.AreEqual(1, Directory.GetFiles(directory, "*.meta").Length);
        Assert.AreEqual(0, Directory.GetFiles(directory, "*.tmp").Length);

        first.Dispose();
        second.Dispose();

        AssetContent third = await Fetch(provider, Uri).FetchAsync(CancellationToken.None);
        byte[] thirdAll = await ReadToEndAsync(third.Stream);
        third.Dispose();

        CollectionAssert.AreEqual(bytes, thirdAll);
        Assert.AreEqual(1, handler.Count, "the completed shared fetch is already a fresh cache entry");
    }

    [TestMethod]
    public async Task AStaleEntryIsAMissThatReFetchesAndReplaces()
    {
        string directory = NewDirectory();
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        var cacheOptions = new HttpAssetCacheOptions { Directory = directory, MaxBytes = 1024 * 1024 };
        using ServiceProvider provider = CreateCachedProvider(new HttpAssetTransportOptions(), handler, cacheOptions);

        Task<ImageData> firstTask = Load(provider, Uri);
        await handler.WaitForCountAsync(1);
        handler.RespondWith(0, new ByteArrayContent(TestPng.Bytes), response =>
            response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.Zero });
        await firstTask;

        Assert.AreEqual(1, Directory.GetFiles(directory, "*.body").Length, "a zero max-age response is stored but stale");

        Task<ImageData> secondTask = Load(provider, Uri);
        await handler.WaitForCountAsync(2);
        handler.RespondWith(1, new ByteArrayContent(TestPng.Bytes), Cacheable());
        await secondTask;

        Assert.AreEqual(2, handler.Count, "the stale entry was a miss");
        Assert.AreEqual(1, Directory.GetFiles(directory, "*.body").Length, "the replacement replaced the old entry");

        await Load(provider, Uri);

        Assert.AreEqual(2, handler.Count, "the replacement is fresh");
    }

    [TestMethod]
    public async Task StartupPrunesTempFilesAndOrphans()
    {
        string directory = NewDirectory();
        var handler = new FakeHttpMessageHandler { ConfigureResponse = Cacheable() };
        var cacheOptions = new HttpAssetCacheOptions { Directory = directory, MaxBytes = 1024 * 1024 };

        ServiceProvider firstProvider = CreateCachedProvider(new HttpAssetTransportOptions(), handler, cacheOptions);
        await Load(firstProvider, Uri);
        firstProvider.Dispose();

        string orphanBody = Path.Combine(directory, "orphan.body");
        string orphanMeta = Path.Combine(directory, "orphan.meta");
        string tempBody = Path.Combine(directory, "stray.body.tmp");
        string tempMeta = Path.Combine(directory, "stray.meta.tmp");
        File.WriteAllText(orphanBody, "body without metadata");
        File.WriteAllText(orphanMeta, "metadata without a body");
        File.WriteAllText(tempBody, "temp body");
        File.WriteAllText(tempMeta, "temp metadata");

        var restartedHandler = new FakeHttpMessageHandler { ConfigureResponse = Cacheable() };
        using ServiceProvider restarted = CreateCachedProvider(
            new HttpAssetTransportOptions(),
            restartedHandler,
            new HttpAssetCacheOptions { Directory = directory, MaxBytes = 1024 * 1024 });

        _ = Transport(restarted);

        Assert.IsFalse(File.Exists(orphanBody), "a body without metadata is an orphan");
        Assert.IsFalse(File.Exists(orphanMeta), "metadata without a body is an orphan");
        Assert.IsFalse(File.Exists(tempBody), "in-progress temp files are pruned at startup");
        Assert.IsFalse(File.Exists(tempMeta));
        Assert.AreEqual(1, Directory.GetFiles(directory, "*.body").Length, "the valid entry survived");
        Assert.AreEqual(1, Directory.GetFiles(directory, "*.meta").Length);

        await Load(restarted, Uri);

        Assert.AreEqual(0, restartedHandler.Count, "and the surviving entry is usable after the restart");
    }

    [TestMethod]
    public async Task DiskFailureIsAMissNeverAFailedLoad()
    {
        string directory = NewDirectory();
        Directory.Delete(directory);
        File.WriteAllText(directory, "not a directory");
        var handler = new FakeHttpMessageHandler { ConfigureResponse = Cacheable() };
        var cacheOptions = new HttpAssetCacheOptions { Directory = directory, MaxBytes = 1024 * 1024 };
        using ServiceProvider provider = CreateCachedProvider(new HttpAssetTransportOptions(), handler, cacheOptions);

        ImageData first = await Load(provider, Uri);

        Assert.AreEqual(2f, first.NaturalSize.Width, "an unusable cache directory does not fail the load");
        Assert.AreEqual(1, handler.Count);

        await Load(provider, Uri);

        Assert.AreEqual(2, handler.Count, "and with no cache entry the next load is a network miss");
    }

    [TestMethod]
    public async Task AShouldCacheFalseRequestBypassesTheDiskStore()
    {
        string directory = NewDirectory();
        var handler = new FakeHttpMessageHandler { ConfigureResponse = Cacheable() };
        var cacheOptions = new HttpAssetCacheOptions
        {
            Directory = directory,
            MaxBytes = 1024 * 1024,
            ShouldCache = uri => !uri.Contains("private", StringComparison.Ordinal),
        };
        using ServiceProvider provider = CreateCachedProvider(new HttpAssetTransportOptions(), handler, cacheOptions);
        const string publicUri = "https://example.test/public.png";
        const string privateUri = "https://example.test/private.png";

        await Load(provider, publicUri);
        await Load(provider, publicUri);
        await Load(provider, privateUri);
        await Load(provider, privateUri);

        Assert.AreEqual(3, handler.Count, "only the opted-out URI bypassed the cache");
        Assert.AreEqual(1, Directory.GetFiles(directory, "*.body").Length);
    }

    [TestMethod]
    public async Task CacheFileNamesAreATenCharacterHashPlusExtension()
    {
        string directory = NewDirectory();
        using ServiceProvider provider = CreateCachedProvider(
            new HttpAssetTransportOptions(),
            new FakeHttpMessageHandler { ConfigureResponse = Cacheable() },
            new HttpAssetCacheOptions { Directory = directory, MaxBytes = 1024 * 1024 });

        await Load(provider, Uri);

        List<string?> names = Directory.GetFiles(directory).Select(path => Path.GetFileName(path)).ToList();

        Assert.AreEqual(2, names.Count, "the entry's body and metadata");
        foreach (string? name in names)
        {
            string stem = Path.GetFileNameWithoutExtension(name ?? string.Empty);

            Assert.AreEqual(10, stem.Length, $"{name} is a ten-character key plus its extension");
            Assert.IsTrue(stem.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')), $"{name} is hex");
        }
    }

    private string NewDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), "kolvir-http-cache-" + Guid.NewGuid().ToString("N"));
        _directories.Add(directory);
        Directory.CreateDirectory(directory);

        return directory;
    }

    private static Action<HttpResponseMessage> Cacheable() => response =>
        response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromMinutes(5) };

    private static IAssetFetch Fetch(IServiceProvider provider, string uri)
    {
        Assert.IsTrue(Transport(provider).TryCreateFetch(uri, out IAssetFetch? fetch));

        return fetch!;
    }

    private static async Task<byte[]> ReadToEndAsync(Stream stream)
    {
        using var copy = new MemoryStream();
        byte[] buffer = new byte[256];
        int read;

        while ((read = await stream.ReadAsync(buffer.AsMemory())) > 0)
        {
            copy.Write(buffer, 0, read);
        }

        return copy.ToArray();
    }
}
