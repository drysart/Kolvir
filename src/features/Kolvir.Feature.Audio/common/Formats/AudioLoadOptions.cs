namespace Kolvir.Feature.Audio;

/// <summary>
/// The knobs a load has, and the base of every format's own options.
/// </summary>
/// <remarks>
/// <para>
/// <b>A format's options derive from this, and a bare one is not a declaration.</b> <see
/// cref="LeaveOpen"/> and <see cref="ScanForDuration"/> are properties of the load, so a format's
/// options have to carry them; inheriting them is the one arrangement where
/// <c>Load(stream, new WavOptions { ScanForDuration = false })</c> works without a second parameter.
/// The consequence is a rule <see cref="AudioClipFactory"/> applies: options of exactly this type
/// declare nothing, so the byte test runs and the options are still handed to the provider that
/// claims the bytes.
/// </para>
/// </remarks>
public class AudioLoadOptions : IAudioFormatOptions
{
    /// <summary>
    /// Whether the clip leaves the stream open. Not consulted by <c>Load</c>, which never retains the
    /// stream it reads.
    /// </summary>
    /// <remarks>
    /// A load that decodes a whole clip reads the stream during the call and keeps nothing, so it is
    /// never the one that decides whether the stream is closed. This is the knob for an entry point
    /// that holds the stream for the clip's lifetime, where taking ownership is the default and
    /// opting out is a caller's deliberate choice; no such entry point exists in this version.
    /// </remarks>
    public bool LeaveOpen { get; init; }

    /// <summary>
    /// Whether a format that must walk the file to find its length is allowed to. Defaults to true.
    /// </summary>
    /// <remarks>
    /// A WAV and a raw capture know their frame count from the header or from the byte count, so
    /// neither scans and neither reads this. It is declared here rather than added later because it is
    /// a property of the load, and a compressed format without a frame count in its header is the case
    /// it exists for.
    /// </remarks>
    public bool ScanForDuration { get; init; } = true;
}
