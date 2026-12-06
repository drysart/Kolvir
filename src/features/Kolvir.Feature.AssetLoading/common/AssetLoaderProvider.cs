using System.Diagnostics.CodeAnalysis;

namespace Kolvir.Feature.AssetLoading;

/// <summary>
/// The provider behind <see cref="IAssetLoaderProvider"/>: the transports in registration order, the
/// decoders by exact result type, and the cross product the two make.
/// </summary>
/// <remarks>
/// <para>
/// <b>This type is where the split is multiplied.</b> The transports answer "where" and the decoders
/// answer "what"; a request names a URI and a result type, so the provider looks the decoder up and
/// asks each transport in turn for a fetch. Registrations go from N×M hand-written factories to N
/// transports plus M decoders (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D1 and D6).
/// </para>
/// <para>
/// The transport list is materialised once, in registration order, because that order is the rule the
/// first match wins by (dev-docs/ASSET-LOADING.md section 2.3). The decoder table is built once,
/// keyed on <see cref="IAssetDecoder.ResultType"/> compared exactly, because deciding it by
/// assignability would need reflection over the type (D5).
/// </para>
/// <para>
/// With nothing registered every question answers false, which is the legitimate state
/// <c>AddAssetLoading()</c> on its own produces (section 2.2).
/// </para>
/// </remarks>
internal sealed class AssetLoaderProvider : IAssetLoaderProvider
{
    private readonly IAssetTransport[] _transports;
    private readonly Dictionary<Type, IAssetDecoder> _decoders;

    /// <summary>Takes the transports and decoders once, in the order the container supplies them.
    /// </summary>
    /// <param name="transports">The registered transports, in registration order.</param>
    /// <param name="decoders">The registered decoders.</param>
    /// <exception cref="InvalidOperationException">
    /// Two decoders produce the same result type. There is no ordering that means anything for "which
    /// of these two turns bytes into an <c>ImageData</c>", so a silent winner would be exactly the
    /// failure the old provider's disagreement check existed to prevent
    /// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D5).
    /// </exception>
    public AssetLoaderProvider(IEnumerable<IAssetTransport> transports, IEnumerable<IAssetDecoder> decoders)
    {
        _transports = [.. transports];
        _decoders = [];

        foreach (IAssetDecoder decoder in decoders)
        {
            Type resultType = decoder.ResultType;

            if (!_decoders.TryAdd(resultType, decoder))
            {
                IAssetDecoder existing = _decoders[resultType];

                throw new InvalidOperationException(
                    $"{decoder.GetType().Name} and {existing.GetType().Name} both produce {resultType.Name}. " +
                    "A result type has exactly one decoder: there is no ordering that would say which of two " +
                    "decoders turns the same bytes into it, so register one and remove the other.");
            }
        }
    }

    /// <inheritdoc/>
    public bool TryCreateAssetLoader<TResult>(string uri, [NotNullWhen(true)] out IAssetLoader<TResult>? loader)
    {
        ArgumentNullException.ThrowIfNull(uri);

        // The decoder first, because the type is the routing key and a request nothing can decode costs
        // no fetch: the exact-type test comes before any transport's URI logic, which is the order the
        // old factory's default member enforced (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D5).
        if (!_decoders.TryGetValue(typeof(TResult), out IAssetDecoder? decoder)
            || decoder is not IAssetDecoder<TResult> typed)
        {
            loader = null;

            return false;
        }

        foreach (IAssetTransport transport in _transports)
        {
            if (!transport.TryCreateFetch(uri, out IAssetFetch? fetch))
            {
                continue;
            }

            loader = new AssetLoader<TResult>(fetch, typed);

            return true;
        }

        loader = null;

        return false;
    }
}
