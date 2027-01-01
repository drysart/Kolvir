using Kolvir.Feature.AssetLoading;
using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.AssetLoading.File.Tests;

[TestClass]
[TestCategory("Feature")]
[TestCategory("AssetLoading.File")]
public sealed class FileAssetTransportTests
{
    private readonly List<string> _paths = [];
    private readonly List<ServiceProvider> _providers = [];

    [TestCleanup]
    public void Cleanup()
    {
        foreach (ServiceProvider provider in _providers)
        {
            provider.Dispose();
        }

        _providers.Clear();

        foreach (string path in _paths)
        {
            if (System.IO.File.Exists(path))
            {
                System.IO.File.Delete(path);
            }
        }

        _paths.Clear();
    }

    [TestMethod]
    public void OneCallRegistersTheManagerAndOneTransport()
    {
        var services = new ServiceCollection();
        services.AddFileAssetTransport();
        services.AddFileAssetTransport();
        using ServiceProvider provider = services.BuildServiceProvider();

        Assert.IsNotNull(provider.GetRequiredService<IAssetLoadManager>());
        Assert.AreEqual(1, provider.GetServices<IAssetTransport>().Count());
        Assert.IsInstanceOfType<FileAssetTransport>(provider.GetServices<IAssetTransport>().Single());
    }

    [TestMethod]
    public void TheTransportClaimsAbsoluteRelativeAndEncodedFileUris()
    {
        using ServiceProvider provider = BytesAssetDecoder.CreateProvider();
        IAssetLoaderProvider loaders = provider.GetRequiredService<IAssetLoaderProvider>();

        Assert.IsTrue(loaders.TryCreateAssetLoader<byte[]>("file:relative/asset.bin", out _));
        Assert.IsTrue(loaders.TryCreateAssetLoader<byte[]>("FILE:relative/asset.bin", out _));
        Assert.IsTrue(loaders.TryCreateAssetLoader<byte[]>("file:C:/images/asset.png", out _));
        Assert.IsTrue(loaders.TryCreateAssetLoader<byte[]>("file:///C:/images/asset.png", out _));
        Assert.IsTrue(loaders.TryCreateAssetLoader<byte[]>("file:/tmp/images/asset.png", out _));
        Assert.IsTrue(loaders.TryCreateAssetLoader<byte[]>("file:my%20asset.png", out _));

        Assert.IsFalse(loaders.TryCreateAssetLoader<byte[]>("http://example.test/a.png", out _));
        Assert.IsFalse(loaders.TryCreateAssetLoader<byte[]>("/tmp/images/asset.png", out _));
        Assert.IsFalse(loaders.TryCreateAssetLoader<byte[]>("file:", out _));
        Assert.IsFalse(loaders.TryCreateAssetLoader<byte[]>("not a uri", out _));
    }

    [TestMethod]
    public async Task AnAbsoluteFileUriLoadsItsBytes()
    {
        string path = CreateFile([1, 2, 3, 4, 5]);
        using ServiceProvider provider = BytesAssetDecoder.CreateProvider();

        byte[] bytes = await BytesAssetDecoder.Load(provider, "file:" + path);

        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5 }, bytes);
    }

    [TestMethod]
    public async Task AFileUriWithThreeSlashesAndEscapedSpacesLoadsItsBytes()
    {
        string path = CreateFile([9, 8, 7], "space name");
        Uri uri = new(path);
        using ServiceProvider provider = BytesAssetDecoder.CreateProvider();

        byte[] bytes = await BytesAssetDecoder.Load(provider, uri.AbsoluteUri);

        CollectionAssert.AreEqual(new byte[] { 9, 8, 7 }, bytes);
    }

    [TestMethod]
    public async Task ARelativeFileUriLoadsAgainstTheBaseDirectoryOptionOrTheCurrentDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), "kolvir-file-transport-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "relative.bin");
        System.IO.File.WriteAllBytes(path, [4, 5, 6]);
        _paths.Add(path);

        try
        {
            var options = new FileAssetTransportOptions { BaseDirectory = directory };
            using ServiceProvider configured = BytesAssetDecoder.CreateProvider(options);
            CollectionAssert.AreEqual(
                new byte[] { 4, 5, 6 },
                await BytesAssetDecoder.Load(configured, "file:relative.bin"));

            using ServiceProvider current = BytesAssetDecoder.CreateProvider();
            string relative = Path.GetRelativePath(Environment.CurrentDirectory, path);
            CollectionAssert.AreEqual(
                new byte[] { 4, 5, 6 },
                await BytesAssetDecoder.Load(current, "file:" + relative));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public async Task AMissingFileFailsWhenItIsFetched()
    {
        string path = Path.Combine(Path.GetTempPath(), "kolvir-missing-" + Guid.NewGuid().ToString("N") + ".bin");
        using ServiceProvider provider = BytesAssetDecoder.CreateProvider();

        await Assert.ThrowsExactlyAsync<FileNotFoundException>(
            () => BytesAssetDecoder.Load(provider, "file:" + path));
    }

    [TestMethod]
    public void ACancelledLoadIsCancelledBeforeTheFileIsOpened()
    {
        using ServiceProvider provider = BytesAssetDecoder.CreateProvider();
        using var source = new CancellationTokenSource();
        source.Cancel();

        Task<byte[]> task = BytesAssetDecoder.Load(provider, "file:" + CreateFile([1]), source.Token);

        Assert.IsTrue(task.IsCanceled);
    }

    private string CreateFile(byte[] bytes, string? label = null)
    {
        string name = $"kolvir-file-{label ?? "asset"}-{Guid.NewGuid():N}.bin";
        string path = Path.Combine(Path.GetTempPath(), name);
        System.IO.File.WriteAllBytes(path, bytes);
        _paths.Add(path);

        return path;
    }
}
