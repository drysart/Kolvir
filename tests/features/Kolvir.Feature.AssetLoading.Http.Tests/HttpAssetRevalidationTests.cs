using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Kolvir.Feature.AssetLoading.Imaging;
using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.AssetLoading.Http.Tests;

/// <summary>
/// Stage 3 of the HTTP cache plan: conditional revalidation of stale entries with validators,
/// 304 metadata refresh without a body read, 200 replacement, and Vary-separated entries.
/// </summary>
[TestClass]
[TestCategory("Feature")]
[TestCategory("AssetLoading.Http")]
public sealed class HttpAssetRevalidationTests : HttpAssetLoadingTestBase
{
    private const string Uri = "https://example.test/revalidated.png";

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
    public async Task ExpiredETagEntryRevalidatesWithIfNoneMatchAnd304ServesStoredBytes()
    {
        string directory = NewDirectory();
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        var cacheOptions = new HttpAssetCacheOptions { Directory = directory, MaxBytes = 1024 * 1024 };
        using ServiceProvider provider = CreateCachedProvider(new HttpAssetTransportOptions(), handler, cacheOptions);
        byte[] storedBytes = [1, 2, 3, 4, 5];

        Task<AssetContent> firstTask = Fetch(provider, Uri).FetchAsync(CancellationToken.None);
        await handler.WaitForCountAsync(1);
        handler.Requests[0].Respond(HttpStatusCode.OK, new ByteArrayContent(storedBytes), response =>
        {
            response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.Zero };
            response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
        });

        AssetContent first = await firstTask;
        CollectionAssert.AreEqual(storedBytes, await ReadToEndAsync(first.Stream));
        first.Dispose();

        DateTimeOffset date = new(2040, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var unread = new UnreadContent();
        Task<AssetContent> secondTask = Fetch(provider, Uri).FetchAsync(CancellationToken.None);
        await handler.WaitForCountAsync(2);

        Assert.AreEqual(
            "\"v1\"",
            handler.Requests[1].GetHeader("If-None-Match"),
            "the stale entry's ETag is sent as If-None-Match");

        handler.Requests[1].Respond(HttpStatusCode.NotModified, unread, response =>
        {
            response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromMinutes(5) };
            response.Headers.ETag = new EntityTagHeaderValue("\"v2\"");
            response.Headers.Date = date;
        });

        AssetContent second = await secondTask;
        CollectionAssert.AreEqual(storedBytes, await ReadToEndAsync(second.Stream));
        second.Dispose();

        Assert.AreEqual(0, unread.BodyReadCount, "a 304 response body is never read");
        Assert.AreEqual(2, handler.Count);

        string metaPath = Directory.GetFiles(directory, "*.meta").Single();
        string meta = File.ReadAllText(metaPath);

        Assert.AreEqual("\"v2\"", DecodeMetaValue(meta, "etag"), "the 304 refreshed the stored ETag");
        Assert.AreEqual(
            date.ToString("O", CultureInfo.InvariantCulture),
            DecodeMetaValue(meta, "date"),
            "the 304 refreshed the stored Date");

        byte[] thirdBytes = await FetchBytesAsync(provider, Uri);

        CollectionAssert.AreEqual(storedBytes, thirdBytes);
        Assert.AreEqual(2, handler.Count, "the refreshed freshness serves the next load from disk");
    }

    [TestMethod]
    public async Task A200ResponseToAConditionalRequestReplacesTheStoredBodyAndMetadata()
    {
        string directory = NewDirectory();
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        var cacheOptions = new HttpAssetCacheOptions { Directory = directory, MaxBytes = 1024 * 1024 };
        using ServiceProvider provider = CreateCachedProvider(new HttpAssetTransportOptions(), handler, cacheOptions);
        byte[] oldBytes = [10, 20, 30];
        byte[] newBytes = [40, 50, 60];

        Task<AssetContent> firstTask = Fetch(provider, Uri).FetchAsync(CancellationToken.None);
        await handler.WaitForCountAsync(1);
        handler.Requests[0].Respond(HttpStatusCode.OK, new ByteArrayContent(oldBytes), response =>
        {
            response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.Zero };
            response.Headers.ETag = new EntityTagHeaderValue("\"old\"");
        });

        AssetContent first = await firstTask;
        CollectionAssert.AreEqual(oldBytes, await ReadToEndAsync(first.Stream));
        first.Dispose();

        Task<AssetContent> secondTask = Fetch(provider, Uri).FetchAsync(CancellationToken.None);
        await handler.WaitForCountAsync(2);

        Assert.AreEqual("\"old\"", handler.Requests[1].GetHeader("If-None-Match"));

        handler.Requests[1].Respond(HttpStatusCode.OK, new ByteArrayContent(newBytes), response =>
        {
            response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromMinutes(5) };
            response.Headers.ETag = new EntityTagHeaderValue("\"new\"");
        });

        AssetContent second = await secondTask;
        CollectionAssert.AreEqual(newBytes, await ReadToEndAsync(second.Stream));
        second.Dispose();

        string metaPath = Directory.GetFiles(directory, "*.meta").Single();
        string bodyPath = Directory.GetFiles(directory, "*.body").Single();

        CollectionAssert.AreEqual(newBytes, File.ReadAllBytes(bodyPath), "the 200 replaced the stored body");
        Assert.AreEqual(
            "\"new\"",
            DecodeMetaValue(File.ReadAllText(metaPath), "etag"),
            "the 200 replaced the stored metadata");

        AssetContent third = await Fetch(provider, Uri).FetchAsync(CancellationToken.None);
        CollectionAssert.AreEqual(newBytes, await ReadToEndAsync(third.Stream));
        third.Dispose();
        Assert.AreEqual(2, handler.Count, "the replacement is fresh and needs no request");
    }

    [TestMethod]
    public async Task ExpiredLastModifiedEntryRevalidatesWithIfModifiedSinceAnd304ServesStoredBytes()
    {
        string directory = NewDirectory();
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        var cacheOptions = new HttpAssetCacheOptions { Directory = directory, MaxBytes = 1024 * 1024 };
        using ServiceProvider provider = CreateCachedProvider(new HttpAssetTransportOptions(), handler, cacheOptions);
        byte[] storedBytes = [7, 8, 9, 10];
        DateTimeOffset lastModified = new(2025, 1, 2, 3, 4, 5, TimeSpan.Zero);

        Task<AssetContent> firstTask = Fetch(provider, Uri).FetchAsync(CancellationToken.None);
        await handler.WaitForCountAsync(1);
        handler.Requests[0].Respond(HttpStatusCode.OK, new ByteArrayContent(storedBytes), response =>
        {
            response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.Zero };
            response.Content!.Headers.LastModified = lastModified;
        });

        AssetContent first = await firstTask;
        CollectionAssert.AreEqual(storedBytes, await ReadToEndAsync(first.Stream));
        first.Dispose();

        var unread = new UnreadContent();
        Task<AssetContent> secondTask = Fetch(provider, Uri).FetchAsync(CancellationToken.None);
        await handler.WaitForCountAsync(2);

        Assert.IsNull(
            handler.Requests[1].GetHeader("If-None-Match"),
            "a Last-Modified-only entry sends no If-None-Match");
        Assert.AreEqual(
            lastModified.ToString("R", CultureInfo.InvariantCulture),
            handler.Requests[1].GetHeader("If-Modified-Since"),
            "the stale entry's Last-Modified is sent as an HTTP-date If-Modified-Since");

        handler.Requests[1].Respond(HttpStatusCode.NotModified, unread, response =>
        {
            response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromMinutes(5) };
        });

        AssetContent second = await secondTask;
        CollectionAssert.AreEqual(storedBytes, await ReadToEndAsync(second.Stream));
        second.Dispose();

        Assert.AreEqual(0, unread.BodyReadCount, "a 304 response body is never read");

        string metaPath = Directory.GetFiles(directory, "*.meta").Single();
        Assert.AreEqual(
            lastModified.ToString("O", CultureInfo.InvariantCulture),
            DecodeMetaValue(File.ReadAllText(metaPath), "lastModified"),
            "the stored Last-Modified is retained when the 304 omits it");

        CollectionAssert.AreEqual(storedBytes, await FetchBytesAsync(provider, Uri));
        Assert.AreEqual(2, handler.Count, "the refreshed entry is fresh");
    }

    [TestMethod]
    public async Task VarySeparatesEntriesByRequestHeaderValue()
    {
        string directory = NewDirectory();
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        var transportOptions = new HttpAssetTransportOptions { UserAgent = "variant-one" };
        var cacheOptions = new HttpAssetCacheOptions { Directory = directory, MaxBytes = 1024 * 1024 };
        using ServiceProvider provider = CreateCachedProvider(transportOptions, handler, cacheOptions);
        byte[] firstBytes = [1, 1, 1];
        byte[] secondBytes = [2, 2, 2];

        Task<AssetContent> firstTask = Fetch(provider, Uri).FetchAsync(CancellationToken.None);
        await handler.WaitForCountAsync(1);
        Assert.AreEqual("variant-one", handler.Requests[0].UserAgent);
        handler.Requests[0].Respond(HttpStatusCode.OK, new ByteArrayContent(firstBytes), response =>
        {
            response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromMinutes(5) };
            response.Headers.Vary.Add("User-Agent");
        });

        AssetContent first = await firstTask;
        CollectionAssert.AreEqual(firstBytes, await ReadToEndAsync(first.Stream));
        first.Dispose();

        transportOptions.UserAgent = "variant-two";

        Task<AssetContent> secondTask = Fetch(provider, Uri).FetchAsync(CancellationToken.None);
        await handler.WaitForCountAsync(2);
        Assert.AreEqual("variant-two", handler.Requests[1].UserAgent);
        handler.Requests[1].Respond(HttpStatusCode.OK, new ByteArrayContent(secondBytes), response =>
        {
            response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromMinutes(5) };
            response.Headers.Vary.Add("User-Agent");
        });

        AssetContent second = await secondTask;
        CollectionAssert.AreEqual(secondBytes, await ReadToEndAsync(second.Stream));
        second.Dispose();

        Assert.AreEqual(2, Directory.GetFiles(directory, "*.body").Length, "Vary produced two entries");
        Assert.AreEqual(2, Directory.GetFiles(directory, "*.meta").Length);

        string[] varyValues = Directory.GetFiles(directory, "*.meta")
            .Select(path => DecodeMetaValue(File.ReadAllText(path), "varyValues") ?? string.Empty)
            .OrderBy(static value => value, StringComparer.Ordinal)
            .ToArray();
        CollectionAssert.AreEqual(
            new[] { "user-agent=variant-one", "user-agent=variant-two" },
            varyValues);

        transportOptions.UserAgent = "variant-one";

        CollectionAssert.AreEqual(firstBytes, await FetchBytesAsync(provider, Uri));
        Assert.AreEqual(2, handler.Count, "the first User-Agent variant is still fresh");

        transportOptions.UserAgent = "variant-two";

        CollectionAssert.AreEqual(secondBytes, await FetchBytesAsync(provider, Uri));
        Assert.AreEqual(2, handler.Count, "the second User-Agent variant is still fresh");
    }

    [TestMethod]
    public async Task VaryUsesTheNamedHeaderFromASuppliedClient()
    {
        string directory = NewDirectory();
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        using var client = new HttpClient(handler, disposeHandler: false);
        client.DefaultRequestHeaders.Add("X-Variant", "one");

        var transportOptions = new HttpAssetTransportOptions { HttpClient = client };
        var cacheOptions = new HttpAssetCacheOptions { Directory = directory, MaxBytes = 1024 * 1024 };
        var services = new ServiceCollection();
        services.AddSingleton<IImageDataFactory>(static _ => new ImageDataFactory());
        services.AddHttpAssetLoading(transportOptions);
        services.AddHttpAssetCache(cacheOptions);
        using ServiceProvider provider = services.BuildServiceProvider();
        byte[] firstBytes = [1, 3, 5];
        byte[] secondBytes = [2, 4, 6];

        Task<AssetContent> firstTask = Fetch(provider, Uri).FetchAsync(CancellationToken.None);
        await handler.WaitForCountAsync(1);
        Assert.AreEqual("one", handler.Requests[0].GetHeader("X-Variant"));
        handler.Requests[0].Respond(HttpStatusCode.OK, new ByteArrayContent(firstBytes), response =>
        {
            response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromMinutes(5) };
            response.Headers.Vary.Add("X-Variant");
        });

        AssetContent first = await firstTask;
        CollectionAssert.AreEqual(firstBytes, await ReadToEndAsync(first.Stream));
        first.Dispose();

        client.DefaultRequestHeaders.Remove("X-Variant");
        client.DefaultRequestHeaders.Add("X-Variant", "two");

        Task<AssetContent> secondTask = Fetch(provider, Uri).FetchAsync(CancellationToken.None);
        await handler.WaitForCountAsync(2);
        Assert.AreEqual("two", handler.Requests[1].GetHeader("X-Variant"));
        handler.Requests[1].Respond(HttpStatusCode.OK, new ByteArrayContent(secondBytes), response =>
        {
            response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromMinutes(5) };
            response.Headers.Vary.Add("X-Variant");
        });

        AssetContent second = await secondTask;
        CollectionAssert.AreEqual(secondBytes, await ReadToEndAsync(second.Stream));
        second.Dispose();

        Assert.AreEqual(2, Directory.GetFiles(directory, "*.body").Length, "Vary produced two entries");

        client.DefaultRequestHeaders.Remove("X-Variant");
        client.DefaultRequestHeaders.Add("X-Variant", "one");

        CollectionAssert.AreEqual(firstBytes, await FetchBytesAsync(provider, Uri));
        Assert.AreEqual(2, handler.Count, "the named header value selects the first variant");
    }

    [TestMethod]
    public async Task A304WithoutFreshnessHeadersRecomputesFreshnessFromTheStoredOnes()
    {
        string directory = NewDirectory();
        byte[] storedBytes = [5, 5, 5];
        var firstHandler = new FakeHttpMessageHandler
        {
            Body = storedBytes,
            ConfigureResponse = response =>
            {
                response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromMinutes(5) };
                response.Headers.ETag = new EntityTagHeaderValue("\"stored\"");
            },
        };
        var cacheOptions = new HttpAssetCacheOptions { Directory = directory, MaxBytes = 1024 * 1024 };

        ServiceProvider firstProvider = CreateCachedProvider(
            new HttpAssetTransportOptions(),
            firstHandler,
            cacheOptions);
        CollectionAssert.AreEqual(storedBytes, await FetchBytesAsync(firstProvider, Uri));
        firstProvider.Dispose();

        string metaPath = Directory.GetFiles(directory, "*.meta").Single();
        string meta = File.ReadAllText(metaPath);
        string[] lines = meta.Split('\n');

        for (int index = 0; index < lines.Length; index++)
        {
            if (lines[index].StartsWith("expires=", StringComparison.Ordinal))
            {
                lines[index] = "expires=2000-01-01T00:00:00.0000000+00:00";
            }
        }

        File.WriteAllText(metaPath, string.Join("\n", lines));

        var restartedHandler = new FakeHttpMessageHandler { RespondAutomatically = false };
        var restartedCacheOptions = new HttpAssetCacheOptions { Directory = directory, MaxBytes = 1024 * 1024 };
        using ServiceProvider restarted = CreateCachedProvider(
            new HttpAssetTransportOptions(),
            restartedHandler,
            restartedCacheOptions);
        var unread = new UnreadContent();

        Task<AssetContent> revalidationTask = Fetch(restarted, Uri).FetchAsync(CancellationToken.None);
        await restartedHandler.WaitForCountAsync(1);
        Assert.AreEqual("\"stored\"", restartedHandler.Requests[0].GetHeader("If-None-Match"));
        restartedHandler.Requests[0].Respond(HttpStatusCode.NotModified, unread);

        AssetContent revalidated = await revalidationTask;
        CollectionAssert.AreEqual(storedBytes, await ReadToEndAsync(revalidated.Stream));
        revalidated.Dispose();

        Assert.AreEqual(0, unread.BodyReadCount);
        CollectionAssert.AreEqual(storedBytes, await FetchBytesAsync(restarted, Uri));
        Assert.AreEqual(
            1,
            restartedHandler.Count,
            "the 304 omitted Cache-Control, so freshness was recomputed from the stored max-age");
    }

    private string NewDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), "kolvir-http-revalidate-" + Guid.NewGuid().ToString("N"));
        _directories.Add(directory);
        Directory.CreateDirectory(directory);

        return directory;
    }

    private static IAssetFetch Fetch(IServiceProvider provider, string uri)
    {
        Assert.IsTrue(Transport(provider).TryCreateFetch(uri, out IAssetFetch? fetch));

        return fetch!;
    }

    private static async Task<byte[]> FetchBytesAsync(IServiceProvider provider, string uri)
    {
        AssetContent content = await Fetch(provider, uri).FetchAsync(CancellationToken.None);

        try
        {
            return await ReadToEndAsync(content.Stream);
        }
        finally
        {
            content.Dispose();
        }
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

    private static string? DecodeMetaValue(string metadata, string key)
    {
        foreach (string rawLine in metadata.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');

            if (!line.StartsWith(key + "=", StringComparison.Ordinal))
            {
                continue;
            }

            string encoded = line[(key.Length + 1)..];

            return encoded.Length == 0
                ? null
                : System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        }

        return null;
    }

    private sealed class UnreadContent : HttpContent
    {
        public int BodyReadCount { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            BodyReadCount++;

            return Task.CompletedTask;
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
        {
            BodyReadCount++;

            return Task.FromResult<Stream>(new MemoryStream());
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;

            return true;
        }
    }
}
