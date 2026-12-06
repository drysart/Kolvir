namespace Kolvir.Feature.Audio;

/// <summary>
/// The base every provider in this library derives, so that the two shapes of the claim cannot drift
/// apart.
/// </summary>
/// <remarks>
/// <para>
/// A provider is asked about a stream in one of two modes: with no options it is the <b>byte test</b>
/// - is this mine? - and with options it is a <b>declaration</b> - the caller has said what the bytes
/// are. <see cref="CanDecode"/> composes the two, and the composition is <c>?:</c> and never
/// <c>&amp;&amp;</c>.
/// </para>
/// <para>
/// <b>That is the load-bearing detail.</b> A headerless format answers false to the byte test by
/// necessity: if it answered true it would claim every file nothing else recognised, so an
/// unregistered compressed file would decode as noise instead of reporting that nobody recognised the
/// bytes. The byte test and the option test answer <i>different questions</i>, and the format that
/// needs the second is precisely the one that must fail the first. Requiring both would make the only
/// case options exist for unreachable.
/// </para>
/// <para>
/// <see cref="AcceptsOptions"/> is <b>abstract</b>, so a provider that never thought about options does
/// not compile rather than silently never being selected. The composed <see cref="CanDecode"/> is
/// <b>not virtual</b> - which is how C# spells "cannot be overridden"; <c>sealed</c> applies to an
/// override, not to a base member - so a provider cannot reach around the rule.
/// </para>
/// </remarks>
public abstract class AudioFormatProvider : IAudioFormatProvider
{
    /// <inheritdoc />
    public abstract string Name { get; }

    /// <inheritdoc />
    public virtual int Priority => 0;

    /// <inheritdoc />
    /// <remarks>
    /// With no options this asks <see cref="CanDecodeHeader"/>; with options it asks
    /// <see cref="AcceptsOptions"/> and nothing else. It is deliberately not virtual: a provider that
    /// re-derived the rule would be a provider that can get it wrong.
    /// </remarks>
    public bool CanDecode(ReadOnlySpan<byte> header, IAudioFormatOptions? options) =>
        options is null ? CanDecodeHeader(header) : AcceptsOptions(options);

    /// <summary>Whether the start of the stream is this format's, asked when the caller declared nothing.</summary>
    /// <param name="header">Up to 512 bytes from the start of the stream, possibly fewer at its end.</param>
    /// <returns>True when the bytes are this format's.</returns>
    protected abstract bool CanDecodeHeader(ReadOnlySpan<byte> header);

    /// <summary>Whether this provider understands what the caller declared.</summary>
    /// <param name="options">The caller's options, which this provider casts rather than re-tests.</param>
    /// <returns>True when the declaration names this format.</returns>
    /// <remarks>
    /// Abstract rather than virtual on purpose: every provider must state what it accepts, and a
    /// provider with no options of its own cannot compile without saying so.
    /// </remarks>
    protected abstract bool AcceptsOptions(IAudioFormatOptions options);

    /// <inheritdoc />
    public abstract ValueTask<IAudioStreamDecoder> OpenAsync(
        Stream stream,
        string? extensionHint,
        IAudioFormatOptions? options,
        CancellationToken cancellationToken);
}
