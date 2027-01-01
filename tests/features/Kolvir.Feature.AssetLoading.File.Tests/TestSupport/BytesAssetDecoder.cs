using Kolvir.Feature.AssetLoading;
using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.AssetLoading.File.Tests;

/// <summary>A decoder that returns the transport's bytes unchanged.</summary>
internal sealed class BytesAssetDecoder : IAssetDecoder<byte[]>
{
    public async Task<byte[]> DecodeAsync(AssetContent content, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await content.Stream.CopyToAsync(buffer, cancellationToken);

        return buffer.ToArray();
    }

    public static ServiceProvider CreateProvider(FileAssetTransportOptions? options = null)
    {
        var services = new ServiceCollection();

        if (options is null)
        {
            services.AddFileAssetTransport();
        }
        else
        {
            services.AddFileAssetTransport(options);
        }

        services.AddAssetDecoder(new BytesAssetDecoder());

        return services.BuildServiceProvider();
    }

    public static Task<byte[]> Load(
        IServiceProvider provider,
        string uri,
        CancellationToken cancellationToken = default)
    {
        var loaders = provider.GetRequiredService<IAssetLoaderProvider>();

        Assert.IsTrue(
            loaders.TryCreateAssetLoader(uri, out IAssetLoader<byte[]>? loader),
            $"the provider should make a loader for {uri}");

        return provider.GetRequiredService<IAssetLoadManager>().LoadAsync(loader, null, cancellationToken);
    }
}
