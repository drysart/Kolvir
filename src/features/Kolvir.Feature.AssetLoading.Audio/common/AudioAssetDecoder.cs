using Kolvir.Feature.Audio;

namespace Kolvir.Feature.AssetLoading.Audio;

/// <summary>
/// Turns a fetch's bytes into the <see cref="AudioClip"/> an application starts.
/// </summary>
/// <remarks>
/// <para>
/// <b>Detaches if and only if the clip streams.</b> <c>OpenAsync</c> returns a buffered clip for a
/// format that cannot stream, having read the stream to the end and closed it; detaching there would
/// leak the stream, because a buffered clip owns nothing. <see cref="AudioClip.IsStreamed"/> is the
/// audio package's own answer to which happened, so this asks rather than guesses
/// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D10).
/// </para>
/// <para>
/// <b><c>LeaveOpen</c> is always false on the asset path, and it is not surfaced to applications.</b>
/// <c>LeaveOpen</c> exists so a caller that supplied a stream can keep it after the clip. An
/// asset-loaded clip's stream was created by the framework from a response the application never saw,
/// so <c>LeaveOpen = true</c> there would keep the response and the connection open with no reference
/// an application could close - a leak with a friendly name. The clip disposes the stream, and
/// disposing the stream disposes the response.
/// </para>
/// <para>
/// <b>A failure closes what was opened.</b> If <c>OpenAsync</c> throws, the content still owns the
/// stream and the loader disposes it. If it returns a clip and the detach somehow fails - it cannot,
/// nothing else detaches this content - the clip owns nothing yet and the loader closes the response,
/// which is why the failure path has to dispose the clip rather than leave it holding a decoder.
/// </para>
/// </remarks>
internal sealed class AudioAssetDecoder : IAssetDecoder<AudioClip>
{
    private readonly IAudioEngine _audio;

    /// <summary>Makes the decoder over the application's audio engine.</summary>
    /// <param name="audio">The engine whose format list decides what the bytes are, and which the clip
    /// plays through.</param>
    /// <exception cref="ArgumentNullException"><paramref name="audio"/> is null.</exception>
    public AudioAssetDecoder(IAudioEngine audio)
    {
        ArgumentNullException.ThrowIfNull(audio);

        _audio = audio;
    }

    /// <inheritdoc/>
    public async Task<AudioClip> DecodeAsync(AssetContent content, CancellationToken cancellationToken)
    {
        AudioClip clip = await _audio.OpenAsync(
            content.Stream,
            new AudioLoadOptions { LeaveOpen = false },
            cancellationToken);

        if (!clip.IsStreamed)
        {
            // Buffered: the open read the stream to the end and closed it, so there is nothing left to
            // hand over and the loader's using has a closed stream to dispose.
            return clip;
        }

        if (!content.TryDetach(out _))
        {
            // Nothing else detaches this content, so this is a bug in this class rather than a state.
            clip.Dispose();

            throw new InvalidOperationException(
                "The content was already detached, so the streamed clip has nothing to read.");
        }

        return clip;
    }
}
