using System.Diagnostics.CodeAnalysis;

namespace Kolvir.Feature.AssetLoading;

/// <summary>
/// Turns the transports and decoders an application registered into one question: may anything load
/// this URI as this kind of data, and if so with which loader.
/// </summary>
/// <remarks>
/// <para>
/// The two axes are separate. A transport answers where the bytes come from and is applicable to every
/// result type; a decoder answers what they become and is applicable to every transport. This provider
/// is the cross product: it looks the decoder up by exact result type and asks the transports in
/// registration order for a fetch (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D1 and D6).
/// </para>
/// <para>
/// The first transport that claims the URI wins. There is no "most specific transport" rule, because
/// there is no ordering the provider could compute that the application cannot express better by
/// registering its transports in the order it wants, and the container preserves registration order
/// (dev-docs/ASSET-LOADING.md section 2.3).
/// </para>
/// <para>
/// It is not a dictionary keyed by scheme: a transport may claim by scheme, by host, by file
/// extension, or by nothing at all - an embedded-resource transport claims a single prefix - and a
/// provider that enumerated the possible keyings would be inventing a taxonomy the transports already
/// know.
/// </para>
/// <para>
/// Calling <c>AddAssetLoading()</c> without registering anything is a legitimate state rather than a
/// mistake: this answers <see langword="false"/> for every URI.
/// </para>
/// </remarks>
public interface IAssetLoaderProvider
{
    /// <summary>
    /// Asks the registered transports, in registration order, for a fetch that reads
    /// <paramref name="uri"/> as a <typeparamref name="TResult"/>.
    /// </summary>
    /// <typeparam name="TResult">The type of data wanted - <c>ImageData</c> for the image integration.
    /// </typeparam>
    /// <param name="uri">Where the data is.</param>
    /// <param name="loader">A loader composed from a claiming transport's fetch and the decoder for
    /// <typeparamref name="TResult"/>, when both exist; otherwise <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when a transport claimed the URI and a decoder produces
    /// <typeparamref name="TResult"/>.</returns>
    /// <remarks>
    /// <para>
    /// The loader it hands back is a handle for one request; submitting it to
    /// <see cref="IAssetLoadManager"/> is the caller's next step and the handle's only use. A second
    /// request for the same URI asks this again and gets a second handle over a second fetch: a
    /// transport hands out streams, and a stream cannot be read by two decoders
    /// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D7).
    /// </para>
    /// <para>
    /// A transport with no decoder for the type answers false, and so does a decoder with no claiming
    /// transport. Neither is an error: the two halves are separate registrations, and the integration
    /// reports the miss as the URI's <c>SourceLoadError</c>.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="uri"/> is null.</exception>
    bool TryCreateAssetLoader<TResult>(string uri, [NotNullWhen(true)] out IAssetLoader<TResult>? loader);
}
