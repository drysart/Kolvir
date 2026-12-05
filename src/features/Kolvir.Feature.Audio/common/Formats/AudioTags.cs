namespace Kolvir.Feature.Audio;

/// <summary>
/// What a file says about itself: title, artist, album and the rest, and the cover art it carries.
/// </summary>
/// <remarks>
/// <para>
/// <b>Never null, possibly empty.</b> A provider fills what its format can express and leaves the rest
/// unset, so a caller reads <c>clip.Tags.Title ?? "untitled"</c> without asking whether there were any
/// tags at all; <see cref="Empty"/> is the answer for a file with none.
/// </para>
/// <para>
/// It is a class with init-only properties rather than a record struct because most of its members are
/// null for most files, and a struct would carry all of them by value for the few that are not.
/// </para>
/// <para>
/// <b>Nothing writes tags.</b> Reading is the feature; editing is a different package.
/// </para>
/// </remarks>
public sealed class AudioTags
{
    /// <summary>The tags of a file that declares none, which is never null and has no members set.</summary>
    public static AudioTags Empty { get; } = new();

    /// <summary>The track's title.</summary>
    public string? Title { get; init; }

    /// <summary>The performing artist or artists.</summary>
    public string? Artist { get; init; }

    /// <summary>The album the track belongs to.</summary>
    public string? Album { get; init; }

    /// <summary>The album's artist, when it differs from the track's.</summary>
    public string? AlbumArtist { get; init; }

    /// <summary>The track's number within its album, from 1.</summary>
    public int? TrackNumber { get; init; }

    /// <summary>The disc's number within a multi-disc release, from 1.</summary>
    public int? DiscNumber { get; init; }

    /// <summary>The year the track was released, as the file records it.</summary>
    public int? Year { get; init; }

    /// <summary>The genre, as free text.</summary>
    public string? Genre { get; init; }

    /// <summary>A comment the file carries.</summary>
    public string? Comment { get; init; }

    /// <summary>The composer, when the file names one.</summary>
    public string? Composer { get; init; }

    /// <summary>The cover art, or null when the file carries none.</summary>
    public AudioArtwork? Artwork { get; init; }
}
