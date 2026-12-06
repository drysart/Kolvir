namespace Kolvir.Feature.Audio;

/// <summary>
/// The failure an audio open reports: no provider recognised the stream, the provider that claimed it
/// could not open it, or the options named a format nobody registered.
/// </summary>
/// <remarks>
/// <para>
/// It is thrown from an open, not from a render: the caller asked for the sound, so the caller
/// catches it. "This stream could not be read" and "the WAV decoder refused this stream" are different
/// bug reports, which is why <see cref="ProviderName"/> exists and why the message says which of the
/// two happened.
/// </para>
/// <para>
/// <b>It replaces the reader's own exceptions.</b> A WAV that used to throw
/// <see cref="InvalidDataException"/> or <see cref="NotSupportedException"/> now fails here, with the
/// reader's exception as the inner one, so a caller has one type to catch and still has the detail.
/// </para>
/// </remarks>
public sealed class AudioFormatException : Exception
{
    /// <summary>Creates the failure a provider's open reports.</summary>
    /// <param name="providerName">The provider that claimed the stream, or null or empty when none did.</param>
    /// <param name="inner">What the provider threw, or null when it could not open the stream.</param>
    /// <param name="declaredOptions">
    /// The options type the caller declared, when they declared one. Naming it is what tells "declared
    /// WAV, could not decode" from "recognised these bytes and failed".
    /// </param>
    public AudioFormatException(string providerName, Exception? inner = null, Type? declaredOptions = null)
        : base(BuildMessage(providerName, inner, declaredOptions), inner)
    {
        ProviderName = providerName ?? string.Empty;
        DeclaredOptions = declaredOptions;
    }

    /// <summary>
    /// The failure whose message is already the whole sentence: one of the shapes that has no provider
    /// to name and no inner exception to quote.
    /// </summary>
    /// <remarks>
    /// The unused first parameter is what keeps this constructor out of overload resolution for
    /// callers: <see cref="Shape"/> is private, so nobody outside this class can spell a call that
    /// reaches it.
    /// </remarks>
    private AudioFormatException(Shape finished, string message, Type? declaredOptions = null)
        : base(message)
    {
        _ = finished;
        DeclaredOptions = declaredOptions;
    }

    /// <summary>
    /// The provider that claimed the stream, or an empty string when no provider claimed it.
    /// </summary>
    public string ProviderName { get; } = string.Empty;

    /// <summary>
    /// The options type the caller declared, or null when the load inferred the format from the bytes.
    /// </summary>
    public Type? DeclaredOptions { get; }

    /// <summary>The failure for bytes that no registered provider recognised.</summary>
    public static AudioFormatException Unrecognised() =>
        new(Shape.Finished, "No audio format provider recognised the stream.");

    /// <summary>
    /// The failure for options that arrived with bytes nobody claimed, so nothing was configured.
    /// </summary>
    /// <param name="optionsType">The type the caller passed.</param>
    /// <remarks>
    /// The caller has just said what the bytes are and no registered provider implements that format,
    /// which is a different diagnosis from "nobody recognised these bytes" and must read as one.
    /// </remarks>
    public static AudioFormatException OptionsNotUnderstood(Type optionsType) =>
        new(
            Shape.Finished,
            $"No audio format provider claimed these bytes, so {optionsType.Name} could not be applied: "
            + "no registered provider implements the format those options declare.",
            optionsType);

    /// <summary>
    /// The shapes that carry a finished message rather than a provider name, spelled as a type so that
    /// no outside call can reach the constructor above.
    /// </summary>
    private enum Shape
    {
        Finished,
    }

    private static string BuildMessage(string? providerName, Exception? inner, Type? declaredOptions)
    {
        if (string.IsNullOrEmpty(providerName))
        {
            return inner is null
                ? "No audio format provider recognised the stream."
                : $"No audio format provider could read the stream: {inner.Message}";
        }

        if (inner is null)
        {
            return $"The audio format provider '{providerName}' recognised the stream but could not decode it.";
        }

        return declaredOptions is null
            ? $"The audio format provider '{providerName}' failed to decode the stream: {inner.Message}"
            : $"The audio format provider '{providerName}' could not decode the stream as "
                + $"{declaredOptions.Name}: {inner.Message}";
    }
}
