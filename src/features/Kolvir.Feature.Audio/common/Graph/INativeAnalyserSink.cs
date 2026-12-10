namespace Kolvir.Feature.Audio;

/// <summary>
/// What an analyser asks of a native graph: the transform it keeps, and the readings an application takes
/// from it.
/// </summary>
/// <remarks>
/// <para>
/// An analyser is the one node whose output an application reads rather than hears. The managed node keeps
/// a ring of recent frames and a transform over them, and computes a spectrum on every read - so a native
/// graph that kept its own would leave every meter reading silence. This is the surface that says which
/// one to read, and it is a separate interface for the same reason the stream's is: only one node needs it,
/// and a renderer that cannot analyse should not have to answer for a transform it does not have.
/// </para>
/// <para>
/// The reads take a span and copy into it, like the node's own, because a caller's buffer is what it has.
/// </para>
/// </remarks>
internal interface INativeAnalyserSink
{
    /// <summary>Changes how many samples the transform looks at.</summary>
    /// <param name="node">The analyser's core.</param>
    /// <param name="size">A power of two from 32 to 32768.</param>
    void SetSize(AudioNodeCore node, int size);

    /// <summary>Changes how much of the previous spectrum carries into the next read.</summary>
    /// <param name="node">The analyser's core.</param>
    /// <param name="smoothing">From 0 to 1.</param>
    void SetSmoothing(AudioNodeCore node, double smoothing);

    /// <summary>Changes the levels a byte read maps to zero and to 255.</summary>
    /// <param name="node">The analyser's core.</param>
    /// <param name="min">The level that maps to zero.</param>
    /// <param name="max">The level that maps to 255.</param>
    void SetDecibels(AudioNodeCore node, double min, double max);

    /// <summary>Copies the most recent frames, unscaled.</summary>
    /// <param name="node">The analyser's core.</param>
    /// <param name="destination">The buffer to fill, at least as long as the transform.</param>
    void ReadTimeDomain(AudioNodeCore node, Span<float> destination);

    /// <summary>Copies the most recent frames as bytes, centred on 128.</summary>
    /// <param name="node">The analyser's core.</param>
    /// <param name="destination">The buffer to fill, at least as long as the transform.</param>
    void ReadByteTimeDomain(AudioNodeCore node, Span<byte> destination);

    /// <summary>Computes the spectrum and copies it in decibels.</summary>
    /// <param name="node">The analyser's core.</param>
    /// <param name="destination">The buffer to fill, at least as long as half the transform.</param>
    void ReadFrequencyData(AudioNodeCore node, Span<float> destination);

    /// <summary>Computes the spectrum and copies it scaled between the two levels.</summary>
    /// <param name="node">The analyser's core.</param>
    /// <param name="destination">The buffer to fill, at least as long as half the transform.</param>
    void ReadByteFrequencyData(AudioNodeCore node, Span<byte> destination);
}
