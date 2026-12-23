using Kolvir.Feature.InView;

namespace Kolvir.Feature.AssetLoading;

/// <summary>
/// The recipe behind a <c>SourceUri</c> image: ask the asset loader for the same URI again.
/// </summary>
/// <remarks>
/// <para>
/// This is the cooperation the residency model needs with asset loading: the control integration
/// knows the URI, the loader provider and the manager, so it can attach this retriever to the
/// <see cref="ImageData"/> it produces. The image is then reloadable even though the decoder that
/// built it produced self-contained pixels and no bytes are retained.
/// </para>
/// <para>
/// Retrieval submits a fresh load through the same provider and manager, at
/// <see cref="AssetLoadPriority.Visible"/> while the control is in view and
/// <see cref="AssetLoadPriority.Background"/> otherwise. With the HTTP disk cache this is usually
/// a local disk read and a decode; without it, it is a network request, which is still the right
/// answer for an image that has been off screen long enough to be released.
/// </para>
/// <para>
/// The retriever reports failure through its callback before rethrowing, so the control integration
/// can move to <see cref="ImageSourceLoadState.Failed"/> with <c>SourceLoadError</c> populated -
/// the same surface as a failed initial load.
/// </para>
/// </remarks>
internal sealed class ImageUriRetriever : IImageDataRetriever
{
    private readonly IAssetLoaderProvider _provider;
    private readonly IAssetLoadManager _manager;
    private readonly string _uri;
    private readonly Image _image;
    private readonly Action<Exception> _failed;

    internal ImageUriRetriever(
        IAssetLoaderProvider provider,
        IAssetLoadManager manager,
        string uri,
        Image image,
        Action<Exception> failed)
    {
        _provider = provider;
        _manager = manager;
        _uri = uri;
        _image = image;
        _failed = failed;
    }

    public bool CanRetrieve => true;

    public async ValueTask<ImageData> RetrieveAsync(ImageRetrievalContext context, CancellationToken cancellationToken)
    {
        if (!_provider.TryCreateAssetLoader<ImageData>(_uri, out IAssetLoader<ImageData>? loader))
        {
            var unsupported = new NotSupportedException(
                $"Nothing registered can load '{_uri}' as {nameof(ImageData)}.");

            _failed(unsupported);
            throw unsupported;
        }

        // The image is being brought back to a control that is showing or about to show it; that
        // is the same visibility the initial load was prioritised by.
        loader.Priority = context.IsVisible || _image.EffectiveInView
            ? AssetLoadPriority.Visible
            : AssetLoadPriority.Background;

        try
        {
            return await _manager.LoadAsync(loader, onStarted: null, cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _failed(error);
            throw;
        }
    }
}
