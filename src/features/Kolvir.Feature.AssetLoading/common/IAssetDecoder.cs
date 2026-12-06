namespace Kolvir.Feature.AssetLoading;

/// <summary>
/// Answers "what does this URI's bytes become", and is registered once per result type.
/// </summary>
/// <remarks>
/// <para>
/// A decoder knows one thing: what the bytes are. It does not know where they came from. Neither this
/// interface nor <see cref="IAssetDecoder{TResult}"/> takes a URI or an
/// <see cref="IAssetTransport"/>, and that is the whole of the split: the provider pairs a transport
/// with a decoder, so adding <c>AudioClip</c> to the library touches no file in the HTTP package
/// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D1).
/// </para>
/// <para>
/// This member exists for the lookup. The provider keys its decoders by
/// <see cref="ResultType"/> and compares it exactly - the same rule, for the same reason, as the old
/// factory's default member: an assignability test would let a decoder for <see langword="object"/>
/// claim every request, and deciding it needs reflection over the type, which
/// <c>FEATURE-COST-POLICY.md</c> section 3 keeps alive (D5).
/// </para>
/// </remarks>
public interface IAssetDecoder
{
    /// <summary>The type this decoder produces, which is what a request is matched on.</summary>
    Type ResultType { get; }
}
