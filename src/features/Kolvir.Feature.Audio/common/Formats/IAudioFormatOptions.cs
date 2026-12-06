namespace Kolvir.Feature.Audio;

/// <summary>
/// What a caller knows about the bytes that the bytes do not say.
/// </summary>
/// <remarks>
/// <para>
/// <b>A marker with nothing else, on purpose.</b> A format that has no header cannot be recognised, so
/// the caller declares it - and the declaring is the format's own options type, not a flag on this
/// one. The interface exists so a provider can ask "is this mine?" of any options instance without
/// knowing every format's type, and so the options a load carries can grow without changing the
/// signature that carries them.
/// </para>
/// <para>
/// <b>An instance of exactly <see cref="AudioLoadOptions"/> declares nothing.</b> The load's own knobs
/// live there and every format's options derive from it, so the one options object every caller
/// reaches for first must not be read as a declaration of a format nobody implements.
/// </para>
/// </remarks>
public interface IAudioFormatOptions
{
}
