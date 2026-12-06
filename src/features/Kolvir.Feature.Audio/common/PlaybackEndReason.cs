namespace Kolvir.Feature.Audio;

/// <summary>
/// Why a voice stopped making sound, which is the question a caller could not ask before.
/// </summary>
/// <remarks>
/// <para>
/// Read from <see cref="Voice.EndReason"/>, which is null until the voice ends. A player uses it to
/// tell "the track finished, play the next one" from "the decoder failed, show an error" from "the
/// application stopped it" - three things a single finished notification could not distinguish.
/// </para>
/// <para>
/// <b><see cref="Stopped"/> never reaches a finished handler.</b> A stop raises nothing at all,
/// because the caller who stopped already knows; it is a value for anything reading state after the
/// fact. A lost device is not an end reason either: a voice that lost its output did not finish.
/// </para>
/// </remarks>
public enum PlaybackEndReason
{
    /// <summary>A decoded clip reached the end of its buffer.</summary>
    Completed,

    /// <summary>
    /// A streamed clip's decoder reported the end of its input, after the buffered audio played out.
    /// </summary>
    StreamEnded,

    /// <summary>The decoder threw mid-playback, and <see cref="Voice.Failure"/> carries its message.</summary>
    Faulted,

    /// <summary>The application stopped the voice. This value never arrives through a finished handler.</summary>
    Stopped,
}
