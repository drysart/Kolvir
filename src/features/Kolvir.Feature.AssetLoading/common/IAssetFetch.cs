namespace Kolvir.Feature.AssetLoading;

/// <summary>
/// One consumer's request for one URI, as its transport sees it: whether it may start, and how to
/// start it.
/// </summary>
/// <remarks>
/// <para>
/// It is the transport's per-request state, and it is not an <see cref="IAssetLoader"/>: a loader is
/// the manager's handle and carries the consumer's priority, which the transport has no business
/// preferring one consumer over another by. The three member names the two share look like
/// duplication and are not - they are the same questions asked at two layers
/// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D6).
/// </para>
/// <para>
/// The availability members are here rather than on <see cref="IAssetTransport"/> because a
/// notification has to say <em>which</em> waiter may start, and the waiter is per request. The
/// transport still owns the counts and the policy; it hands each request a small object that answers
/// for it (D2).
/// </para>
/// <para>
/// <b>Everything here is UI-thread state</b> except the notification, which a transport raises from
/// the thread that finished a request - exactly as a factory did before the split
/// (dev-docs/ASSET-LOADING.md sections 3.12 and 4.2).
/// </para>
/// </remarks>
public interface IAssetFetch
{
    /// <summary>
    /// Whether this request may start right now, according to the transport that vends it.
    /// </summary>
    /// <remarks>
    /// The manager asks this through the loader and applies no rule of its own
    /// (dev-docs/ASSET-LOADING.md section 3.2). It describes capacity <em>now</em> and reserves
    /// nothing: asking twice with no load started in between gives the same answer, and the count a
    /// limit is enforced against moves inside <see cref="FetchAsync"/> rather than at the first byte
    /// (section 4.2).
    /// </remarks>
    bool CanLoadNow { get; }

    /// <summary>Subscribes a handler that is told to ask <see cref="CanLoadNow"/> again.</summary>
    /// <param name="handler">The handler to add. It receives the fetch, which the composed loader
    /// re-raises as itself so the documented sender stays the loader.</param>
    /// <returns>A token that removes the handler when it is disposed.</returns>
    /// <remarks>
    /// The notification means "ask again", not "here is your slot". A transport raises it on the
    /// requests whose own capacity opened, from the thread that freed it
    /// (dev-docs/ASSET-LOADING.md section 4.2).
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    IDisposable AddCanLoadNowChangedHandler(Action<object> handler);

    /// <summary>Removes a handler added by <see cref="AddCanLoadNowChangedHandler"/>.</summary>
    /// <param name="handler">The handler to remove. A handler that was never added is ignored.</param>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    void RemoveCanLoadNowChangedHandler(Action<object> handler);

    /// <summary>Starts the request and hands back the bytes it produced, as a stream.</summary>
    /// <param name="cancellationToken">
    /// The caller's token. A transport honours it where it can - an HTTP request is aborted by it -
    /// and the manager does not depend on it being honoured (dev-docs/ASSET-LOADING.md section 3.9).
    /// </param>
    /// <returns>
    /// The bytes, which the caller owns until it disposes the content or detaches the stream from it
    /// (<see cref="AssetContent"/>). The capacity this request consumed is released when the content
    /// stops being the transport's - on disposal or on a detach
    /// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D8).
    /// </returns>
    Task<AssetContent> FetchAsync(CancellationToken cancellationToken);
}
