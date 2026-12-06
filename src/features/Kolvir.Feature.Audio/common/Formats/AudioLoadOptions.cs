namespace Kolvir.Feature.Audio;

/// <summary>
/// The knobs an open has, and the base of every format's own options.
/// </summary>
/// <remarks>
/// <para>
/// <b>A format's options derive from this, and a bare one is not a declaration.</b> <see
/// cref="LeaveOpen"/> is a property of the open, so a format's options have to carry it; inheriting
/// it is the one arrangement where <c>OpenAsync(stream, new WavOptions { LeaveOpen = true })</c> works
/// without a second parameter. The consequence is a rule <see cref="AudioClipFactory"/> applies:
/// options of exactly this type declare nothing, so the byte test runs and the options are still
/// handed to the provider that claims the bytes.
/// </para>
/// </remarks>
public class AudioLoadOptions : IAudioFormatOptions
{
    /// <summary>
    /// Whether the clip leaves the stream open when it is disposed.
    /// </summary>
    /// <remarks>
    /// An open takes ownership of the stream by default: the clip keeps it for its lifetime and
    /// disposes it, which is also what aborts a read parked on a live source. A caller that supplied
    /// a stream it means to keep sets this, and then holds the only lever that can close it.
    /// </remarks>
    public bool LeaveOpen { get; init; }
}
