namespace Kolvir.Feature.Audio;

/// <summary>
/// The cover art a file carries, as the encoded bytes it carries them in.
/// </summary>
/// <remarks>
/// <para>
/// <b>Bytes, not an image.</b> A JPEG or PNG in an ID3v2 <c>APIC</c> frame is already an encoded image,
/// so the audio package carries it and hands it on: <c>IImageDataFactory.LoadFromBytes(artwork.Data.Span)</c>
/// turns it into something a control draws. The audio package therefore gains no image dependency, and
/// the one format sniffer the library already has is reused rather than a second one being written
/// badly beside it.
/// </para>
/// <para>
/// The bytes are exactly what the file contains, undecoded and unre-encoded, so a caller that wants a
/// thumbnail decodes it once itself, outside any callback.
/// </para>
/// </remarks>
public sealed class AudioArtwork
{
    /// <summary>Creates artwork from the encoded bytes a file carries.</summary>
    /// <param name="mimeType">
    /// The media type the file declares, such as <c>image/jpeg</c> or <c>image/png</c>. Never empty:
    /// a cover with no type cannot be decoded by anything downstream.
    /// </param>
    /// <param name="data">The encoded image bytes, exactly as the file holds them.</param>
    /// <param name="pictureType">
    /// The picture type the file declares, from ID3v2's list: 0 is "other" and 3 is "front cover". Zero
    /// when the format has no such field.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="mimeType"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="mimeType"/> is empty or whitespace.</exception>
    public AudioArtwork(string mimeType, ReadOnlyMemory<byte> data, int pictureType = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mimeType);

        MimeType = mimeType;
        Data = data;
        PictureType = pictureType;
    }

    /// <summary>The media type the file declares for the image, such as <c>image/jpeg</c>.</summary>
    public string MimeType { get; }

    /// <summary>The encoded image, exactly as the file holds it.</summary>
    public ReadOnlyMemory<byte> Data { get; }

    /// <summary>The picture type, from ID3v2's list: 3 is a front cover. Zero when unstated.</summary>
    public int PictureType { get; }
}
