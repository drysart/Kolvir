using System.Diagnostics.CodeAnalysis;

namespace Kolvir.Feature.AssetLoading;

/// <summary>
/// Answers "where does this URI's bytes come from", and vends one fetch per request that asks.
/// </summary>
/// <remarks>
/// <para>
/// A transport knows one thing: where bytes are. It does not know what they become. HTTP, a file, an
/// embedded resource and a byte array in memory are each one answer to "where", and each is
/// applicable to every answer to "what" - which is why this member takes no result type and why the
/// package that ships <c>http</c> cannot name an image (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D1).
/// The provider is what multiplies the two: it looks a decoder up by result type and pairs it with
/// whichever transport claims the URI (D6).
/// </para>
/// <para>
/// A transport is per application, not per request: it is registered once, in
/// <c>AddAssetTransport</c>, and it is a singleton because it holds the counting state its fetches
/// coordinate through - a total limit, a per-host limit - which is process-wide by definition. The
/// counting lives here rather than in the manager because only the transport knows what its own
/// capacity is (dev-docs/ASSET-LOADING.md section 3.1).
/// </para>
/// <para>
/// <b>A transport hands out a stream, and each fetch gets its own.</b> There is no shared buffer under
/// several decoders: a stream has a position, so two decoders reading one would interleave. The
/// consequence is recorded rather than absorbed - two handles on one URI are two requests
/// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D7) - and the seam for a cache that would undo it is a
/// decorator over this interface, not a change to it.
/// </para>
/// </remarks>
public interface IAssetTransport
{
    /// <summary>
    /// Vends a fetch for <paramref name="uri"/> when this transport is where those bytes come from.
    /// </summary>
    /// <param name="uri">Where the data is. Not every transport has one in a conventional form: an
    /// embedded-resource transport claims a single prefix, which is still a string it can match.</param>
    /// <param name="fetch">The fetch, when this transport answered <see langword="true"/>;
    /// otherwise <see langword="null"/>. It is not created at all on a <see langword="false"/>, so a
    /// transport that declines costs a predicate rather than an allocation.</param>
    /// <returns><see langword="true"/> when this transport holds the URI's bytes.</returns>
    /// <remarks>
    /// <para>
    /// The claim and the fetch are one decision rather than two members, because two members that
    /// must agree about the same URI are the hazard the old <c>IAssetLoaderFactory</c> had to
    /// document. One member parses the URI once, allocates nothing on a refusal, and cannot drift
    /// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D2).
    /// </para>
    /// <para>
    /// A transport that is asked must not start a request: a fetch is a handle for one consumer, and
    /// the request it will make starts when that consumer's load does. Nothing here may be counted
    /// until <see cref="IAssetFetch.FetchAsync"/> runs, for the same reason a gate reserves nothing
    /// (dev-docs/ASSET-LOADING.md section 4.2).
    /// </para>
    /// </remarks>
    bool TryCreateFetch(string uri, [NotNullWhen(true)] out IAssetFetch? fetch);
}
