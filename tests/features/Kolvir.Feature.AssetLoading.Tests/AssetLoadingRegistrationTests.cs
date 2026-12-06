using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.AssetLoading.Tests;

/// <summary>
/// The registration and the provider: what <c>AddAssetLoading()</c> puts in the container, what
/// <c>AddAssetTransport</c> and <c>AddAssetDecoder</c> append, and how the cross product is asked
/// (dev-docs/ASSET-LOADING.md sections 2.2 and 2.3, dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D1, D5 and
/// D6).
/// </summary>
/// <remarks>
/// <para>
/// The two tests that proved the old <c>IAssetLoaderFactory</c> contract - that its untyped member saw
/// the result type, and that a factory which claimed a type and handed back a loader for another one
/// failed loudly - have no heir, because D1 removes the second answer they disagreed with: a decoder
/// <em>is</em> the answer to "what", so there is nothing left to contradict a transport.
/// </para>
/// <para>
/// What replaces them is the seam the split is about: a decoder is found by exact type, a transport
/// supplies the fetch, neither alone answers true, and the composed handle is the only thing the
/// manager ever sees.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("AssetLoading")]
public sealed class AssetLoadingRegistrationTests : AssetLoadingTestBase
{
    [TestMethod]
    public void AddAssetLoadingRegistersOneManagerAndOneProvider()
    {
        ServiceProvider provider = CreateProvider(services =>
        {
            services.AddAssetLoading();
            services.AddAssetLoading();
        });

        Assert.AreSame(
            provider.GetRequiredService<IAssetLoadManager>(),
            provider.GetRequiredService<IAssetLoadManager>(),
            "one queue for the application, and calling the opt-in twice changes nothing");

        Assert.AreSame(
            provider.GetRequiredService<IAssetLoaderProvider>(),
            provider.GetRequiredService<IAssetLoaderProvider>(),
            "and one provider over the one ordered list of transports");
    }

    [TestMethod]
    public void AddAssetLoadingAloneIsALegitimateStateThatAnswersFalseForEveryUri()
    {
        ServiceProvider provider = CreateProvider(services => services.AddAssetLoading());
        IAssetLoaderProvider loaderProvider = provider.GetRequiredService<IAssetLoaderProvider>();

        Assert.IsFalse(loaderProvider.TryCreateAssetLoader<string>("https://example.invalid/a.png", out IAssetLoader<string>? loader));
        Assert.IsNull(loader);
    }

    [TestMethod]
    public void TheFirstTransportThatClaimsTheUriWins()
    {
        var first = new StubAssetTransport();
        var second = new StubAssetTransport();

        ServiceProvider provider = CreateProvider(services =>
        {
            services.AddAssetLoading();
            services.AddAssetTransport(first);
            services.AddAssetTransport(second);
            services.AddAssetDecoder(new StubAssetDecoder<string>());
        });

        IAssetLoaderProvider loaderProvider = provider.GetRequiredService<IAssetLoaderProvider>();

        Assert.IsTrue(loaderProvider.TryCreateAssetLoader("any", out IAssetLoader<string>? loader));
        Assert.IsNotNull(loader);
        Assert.AreEqual(1, first.CreateCount, "the first claim wins");
        Assert.AreEqual(0, second.CreateCount, "and the transports behind it are not asked for a fetch");
    }

    [TestMethod]
    public void ATransportThatDeclinesLetsTheNextOneAnswer()
    {
        var first = new StubAssetTransport("first://");
        var second = new StubAssetTransport("second://");

        ServiceProvider provider = CreateProvider(services =>
        {
            services.AddAssetLoading();
            services.AddAssetTransport(first);
            services.AddAssetTransport(second);
            services.AddAssetDecoder(new StubAssetDecoder<string>());
        });

        IAssetLoaderProvider loaderProvider = provider.GetRequiredService<IAssetLoaderProvider>();

        Assert.IsTrue(loaderProvider.TryCreateAssetLoader("second://a", out IAssetLoader<string>? loader));
        Assert.IsNotNull(loader);
        CollectionAssert.AreEqual(new[] { "second://a" }, first.Asked, "registration order is the order they are asked");
        CollectionAssert.AreEqual(new[] { "second://a" }, second.Asked);
        Assert.AreEqual(0, first.CreateCount);
        Assert.AreEqual(1, second.CreateCount);
    }

    [TestMethod]
    public void ADecoderIsMatchedByExactTypeEquality()
    {
        var transport = new StubAssetTransport();

        ServiceProvider provider = CreateProvider(services =>
        {
            services.AddAssetLoading();
            services.AddAssetTransport(transport);
            services.AddAssetDecoder(new StubAssetDecoder<object>());
        });

        IAssetLoaderProvider loaderProvider = provider.GetRequiredService<IAssetLoaderProvider>();

        Assert.IsTrue(loaderProvider.TryCreateAssetLoader<object>("any", out IAssetLoader<object>? exact));
        Assert.IsNotNull(exact, "the type the decoder produces is the type that matches");

        // Not assignability: a decoder producing object would otherwise claim every request in the
        // application, and deciding assignability needs reflection over the type (D5).
        Assert.IsFalse(loaderProvider.TryCreateAssetLoader<string>("any", out IAssetLoader<string>? derived));
        Assert.IsNull(derived);
        CollectionAssert.AreEqual(
            new[] { "any" },
            transport.Asked,
            "the equality test comes before the URI logic, so a mismatched type never reaches a transport");
    }

    [TestMethod]
    public void ATransportWithNoDecoderForTheTypeAnswersFalse()
    {
        var transport = new StubAssetTransport();

        ServiceProvider provider = CreateProvider(services =>
        {
            services.AddAssetLoading();
            services.AddAssetTransport(transport);
            services.AddAssetDecoder(new StubAssetDecoder<int>());
        });

        IAssetLoaderProvider loaderProvider = provider.GetRequiredService<IAssetLoaderProvider>();

        Assert.IsFalse(
            loaderProvider.TryCreateAssetLoader<string>("any", out IAssetLoader<string>? loader),
            "a transport alone is half a registration");
        Assert.IsNull(loader);
        Assert.AreEqual(0, transport.Asked.Count, "and the transport was not even asked");
    }

    [TestMethod]
    public void ADecoderWithNoClaimingTransportAnswersFalse()
    {
        ServiceProvider provider = CreateProvider(services =>
        {
            services.AddAssetLoading();
            services.AddAssetTransport(new RefusingAssetTransport());
            services.AddAssetDecoder(new StubAssetDecoder<string>());
        });

        IAssetLoaderProvider loaderProvider = provider.GetRequiredService<IAssetLoaderProvider>();

        Assert.IsFalse(
            loaderProvider.TryCreateAssetLoader<string>("any", out IAssetLoader<string>? loader),
            "a decoder alone is the other half");
        Assert.IsNull(loader);
    }

    [TestMethod]
    public void TwoDecodersForOneResultTypeFailLoudly()
    {
        ServiceProvider provider = CreateProvider(services =>
        {
            services.AddAssetLoading();
            services.AddAssetDecoder(new StubAssetDecoder<string>());
            services.AddAssetDecoder(new OtherStringDecoder());
        });

        Action resolve = () => provider.GetRequiredService<IAssetLoaderProvider>();
        var thrown = Assert.ThrowsExactly<InvalidOperationException>(resolve);

        StringAssert.Contains(thrown.Message, nameof(StubAssetDecoder<string>));
        StringAssert.Contains(thrown.Message, nameof(OtherStringDecoder));
        StringAssert.Contains(thrown.Message, nameof(String), "the message names the type that is doubled");
    }

    [TestMethod]
    public void RegisteringTheSameDecoderInstanceTwiceIsHarmless()
    {
        var decoder = new StubAssetDecoder<string>();

        ServiceProvider provider = CreateProvider(services =>
        {
            services.AddAssetLoading();
            services.AddAssetTransport(new StubAssetTransport());
            services.AddAssetDecoder(decoder);
            services.AddAssetDecoder(decoder);
        });

        IAssetLoaderProvider loaderProvider = provider.GetRequiredService<IAssetLoaderProvider>();

        Assert.AreEqual(
            1,
            provider.GetServices<IAssetDecoder>().Count(),
            "TryAddEnumerable recognises the decoder's implementation type");
        Assert.IsTrue(loaderProvider.TryCreateAssetLoader<string>("any", out _));
    }

    [TestMethod]
    public void TheRegisteredTransportsAreAskedInRegistrationOrder()
    {
        var first = new StubAssetTransport();
        var second = new StubAssetTransport();
        var third = new RefusingAssetTransport();

        ServiceProvider provider = CreateProvider(services =>
        {
            services.AddAssetTransport(first);
            services.AddAssetTransport(second);
            services.AddAssetTransport(third);
        });

        CollectionAssert.AreEqual(
            new IAssetTransport[] { first, second, third },
            provider.GetServices<IAssetTransport>().ToArray(),
            "the order the application registered them in is the order the provider asks, with nothing sorting it");
    }

    [TestMethod]
    public void TheComposedHandleForwardsAvailabilityAndReRaisesAsItself()
    {
        var transport = new StubAssetTransport();
        var decoder = new StubAssetDecoder<string>();

        ServiceProvider provider = CreateProvider(services =>
        {
            services.AddAssetLoading();
            services.AddAssetTransport(transport);
            services.AddAssetDecoder(decoder);
        });

        IAssetLoaderProvider loaderProvider = provider.GetRequiredService<IAssetLoaderProvider>();
        Assert.IsTrue(loaderProvider.TryCreateAssetLoader("any", out IAssetLoader<string>? loader));
        Assert.IsNotNull(loader);

        StubAssetFetch fetch = transport.Last!;
        Assert.IsTrue(loader.CanLoadNow, "the handle asks the fetch rather than caching an answer");

        fetch.CanLoadNow = false;
        Assert.IsFalse(loader.CanLoadNow, "which is how a closed gate reaches the manager");

        object? sender = null;
        int raised = 0;
        using (loader.AddCanLoadNowChangedHandler(notification =>
        {
            raised++;
            sender = notification;
        }))
        {
            Assert.AreEqual(1, fetch.Handlers.Count, "the handle is the fetch's single subscriber");

            fetch.RaiseCanLoadNowChanged();

            Assert.AreEqual(1, raised);
            Assert.AreSame(loader, sender, "and it re-raises as the loader, which is the documented sender");
        }

        Assert.AreEqual(0, fetch.Handlers.Count, "the last handler leaving removes the fetch's subscription too");
    }

    [TestMethod]
    public async Task TheComposedHandleDecodesThroughTheRegisteredDecoder()
    {
        var transport = new StubAssetTransport();
        var decoder = new StubAssetDecoder<string>();

        using var content = new AssetContent(new MemoryStream("body"u8.ToArray()));

        ServiceProvider provider = CreateProvider(services =>
        {
            services.AddAssetLoading();
            services.AddAssetTransport(transport);
            services.AddAssetDecoder(decoder);
        });

        IAssetLoaderProvider loaderProvider = provider.GetRequiredService<IAssetLoaderProvider>();
        Assert.IsTrue(loaderProvider.TryCreateAssetLoader("any", out IAssetLoader<string>? loader));
        Assert.IsNotNull(loader);

        transport.Last!.Content = () => content;
        decoder.OnDecode = decoded =>
        {
            using var reader = new StreamReader(decoded.Stream);
            return reader.ReadToEnd();
        };

        string result = await loader.LoadAsync(CancellationToken.None);

        Assert.AreEqual("body", result);
        Assert.AreEqual(1, decoder.DecodeCount, "the fetch's bytes went through the decoder exactly once");

        // The loader's using disposed the content, which closes the stream: a decoder that consumed it
        // is not the one that had to.
        Assert.ThrowsExactly<ObjectDisposedException>(() => content.Stream.ReadByte());
    }
}

/// <summary>
/// A second decoder for <see cref="string"/>, so a duplicate is two different implementation types
/// rather than the same instance twice.
/// </summary>
internal sealed class OtherStringDecoder : IAssetDecoder<string>
{
    /// <inheritdoc/>
    public Task<string> DecodeAsync(AssetContent content, CancellationToken cancellationToken) =>
        Task.FromResult(string.Empty);
}
