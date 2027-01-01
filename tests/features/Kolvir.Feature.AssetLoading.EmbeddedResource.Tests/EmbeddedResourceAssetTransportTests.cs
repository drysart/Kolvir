using Microsoft.Extensions.DependencyInjection;
using System.Text;

namespace Kolvir.Feature.AssetLoading.EmbeddedResource.Tests;

[TestClass]
[TestCategory("Feature")]
[TestCategory("AssetLoading.EmbeddedResource")]
public sealed class EmbeddedResourceAssetTransportTests
{
    private const string TestAssembly = "Kolvir.Feature.AssetLoading.EmbeddedResource.Tests";
    private const string ResourceName = TestAssembly + ".Fixtures.hello.txt";
    private const string Expected = "hello embedded resource";

    private readonly List<ServiceProvider> _providers = [];

    [TestCleanup]
    public void Cleanup()
    {
        foreach (ServiceProvider provider in _providers)
        {
            provider.Dispose();
        }

        _providers.Clear();
    }

    [TestMethod]
    public void OneCallRegistersTheManagerAndOneTransport()
    {
        var services = new ServiceCollection();
        services.AddEmbeddedResourceAssetTransport();
        services.AddEmbeddedResourceAssetTransport();
        using ServiceProvider provider = services.BuildServiceProvider();

        Assert.IsNotNull(provider.GetRequiredService<IAssetLoadManager>());
        Assert.AreEqual(1, provider.GetServices<IAssetTransport>().Count());
        Assert.IsInstanceOfType<EmbeddedResourceAssetTransport>(provider.GetServices<IAssetTransport>().Single());
    }

    [TestMethod]
    public void TheTransportClaimsWellFormedResUrisOnly()
    {
        using ServiceProvider provider = BytesAssetDecoder.CreateProvider();
        IAssetLoaderProvider loaders = provider.GetRequiredService<IAssetLoaderProvider>();

        Assert.IsTrue(loaders.TryCreateAssetLoader<byte[]>($"res://{TestAssembly}/{ResourceName}", out _));
        Assert.IsTrue(loaders.TryCreateAssetLoader<byte[]>($"RES://{TestAssembly}/{ResourceName}", out _));

        Assert.IsFalse(loaders.TryCreateAssetLoader<byte[]>("res://", out _));
        Assert.IsFalse(loaders.TryCreateAssetLoader<byte[]>("res://" + TestAssembly, out _));
        Assert.IsFalse(loaders.TryCreateAssetLoader<byte[]>("res://" + TestAssembly + "/", out _));
        Assert.IsFalse(loaders.TryCreateAssetLoader<byte[]>("res:///" + ResourceName, out _));
        Assert.IsFalse(loaders.TryCreateAssetLoader<byte[]>($"res://{TestAssembly}//{ResourceName}", out _));
        Assert.IsFalse(loaders.TryCreateAssetLoader<byte[]>("http://example.test/a.png", out _));
        Assert.IsFalse(loaders.TryCreateAssetLoader<byte[]>(ResourceName, out _));
    }

    [TestMethod]
    public async Task AnEmbeddedResourceLoadsItsBytes()
    {
        using ServiceProvider provider = BytesAssetDecoder.CreateProvider();

        byte[] bytes = await BytesAssetDecoder.Load(provider, $"res://{TestAssembly}/{ResourceName}");

        Assert.AreEqual(Expected, Encoding.UTF8.GetString(bytes));
    }

    [TestMethod]
    public async Task TheAssemblyNameIsCaseInsensitiveAndSlashSeparatedResourcePathsResolve()
    {
        using ServiceProvider provider = BytesAssetDecoder.CreateProvider();

        byte[] bytes = await BytesAssetDecoder.Load(
            provider,
            $"res://{TestAssembly.ToLowerInvariant()}/Fixtures/hello.txt");

        Assert.AreEqual(Expected, Encoding.UTF8.GetString(bytes));
    }

    [TestMethod]
    public async Task AWellFormedUriForAMissingAssemblyFailsAtFetchTime()
    {
        using ServiceProvider provider = BytesAssetDecoder.CreateProvider();

        await Assert.ThrowsExactlyAsync<FileNotFoundException>(
            () => BytesAssetDecoder.Load(provider, "res://Missing.Assembly/Missing.Resource"));
    }

    [TestMethod]
    public async Task AWellFormedUriForAMissingResourceFailsAtFetchTime()
    {
        using ServiceProvider provider = BytesAssetDecoder.CreateProvider();

        await Assert.ThrowsExactlyAsync<FileNotFoundException>(
            () => BytesAssetDecoder.Load(provider, $"res://{TestAssembly}/Missing.Resource"));
    }

    [TestMethod]
    public void ACancelledLoadIsCancelledBeforeTheResourceIsOpened()
    {
        using ServiceProvider provider = BytesAssetDecoder.CreateProvider();
        using var source = new CancellationTokenSource();
        source.Cancel();

        Task<byte[]> task = BytesAssetDecoder.Load(
            provider,
            $"res://{TestAssembly}/{ResourceName}",
            source.Token);

        Assert.IsTrue(task.IsCanceled);
    }
}
