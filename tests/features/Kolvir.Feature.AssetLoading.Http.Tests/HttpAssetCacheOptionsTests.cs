using Kolvir.Feature.AssetLoading.Imaging;
using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.AssetLoading.Http.Tests;

/// <summary>
/// The cache options and the opt-in registration: required values have no default, changes are live,
/// and an application that never calls AddHttpAssetCache keeps today's transport.
/// </summary>
[TestClass]
[TestCategory("Feature")]
[TestCategory("AssetLoading.Http")]
public sealed class HttpAssetCacheOptionsTests
{
    [TestMethod]
    public void TheRequiredOptionsHaveNoDefault()
    {
        var options = new HttpAssetCacheOptions();

        Assert.IsNull(options.Directory);
        Assert.AreEqual(0, options.MaxBytes);
        Assert.IsNull(options.ShouldCache);
    }

    [TestMethod]
    public void ARequiredDirectoryAndSizeAreValidated()
    {
        var options = new HttpAssetCacheOptions();

        Assert.ThrowsExactly<ArgumentNullException>(() => options.Directory = null);
        Assert.ThrowsExactly<ArgumentException>(() => options.Directory = string.Empty);
        Assert.ThrowsExactly<ArgumentException>(() => options.Directory = "   ");
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => options.MaxBytes = 0);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => options.MaxBytes = -1);

        options.Directory = "cache";
        options.MaxBytes = 2048;

        Assert.AreEqual("cache", options.Directory);
        Assert.AreEqual(2048, options.MaxBytes);
    }

    [TestMethod]
    public void AddHttpAssetCacheRefusesAMissingDirectoryOrNonPositiveSize()
    {
        var services = new ServiceCollection();

        Assert.ThrowsExactly<ArgumentNullException>(() => services.AddHttpAssetCache(null!, 1024));
        Assert.ThrowsExactly<ArgumentException>(() => services.AddHttpAssetCache(string.Empty, 1024));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => services.AddHttpAssetCache("cache", 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => services.AddHttpAssetCache("cache", -1));
        Assert.ThrowsExactly<ArgumentException>(() => services.AddHttpAssetCache(new HttpAssetCacheOptions()));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            services.AddHttpAssetCache(new HttpAssetCacheOptions { Directory = "cache" }));
    }

    [TestMethod]
    public void AddHttpAssetCacheRegistersTheOptionsAndOneTransport()
    {
        string directory = Path.Combine(Path.GetTempPath(), "kolvir-http-cache-options-" + Guid.NewGuid().ToString("N"));
        var transportOptions = new HttpAssetTransportOptions();
        var cacheOptions = new HttpAssetCacheOptions { Directory = directory, MaxBytes = 1024 };
        var services = new ServiceCollection();
        services.AddSingleton<IImageDataFactory>(static _ => new ImageDataFactory());
        services.AddHttpAssetLoading(transportOptions);
        services.AddHttpAssetCache(cacheOptions);
        services.AddHttpAssetCache(cacheOptions);

        try
        {
            using ServiceProvider provider = services.BuildServiceProvider();

            Assert.AreSame(cacheOptions, provider.GetRequiredService<HttpAssetCacheOptions>());
            Assert.AreEqual(1, provider.GetServices<IAssetTransport>().Count());
            Assert.IsInstanceOfType<HttpAssetTransport>(provider.GetServices<IAssetTransport>().Single());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [TestMethod]
    public void AnApplicationWithoutAddHttpAssetCacheHasNoCacheOptions()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IImageDataFactory>(static _ => new ImageDataFactory());
        services.AddHttpAssetLoading();

        using ServiceProvider provider = services.BuildServiceProvider();

        Assert.IsNull(provider.GetService<HttpAssetCacheOptions>());
        Assert.AreEqual(1, provider.GetServices<IAssetTransport>().Count());
    }
}
