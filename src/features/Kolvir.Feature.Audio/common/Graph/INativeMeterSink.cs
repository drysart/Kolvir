namespace Kolvir.Feature.Audio;

/// <summary>
/// What a node that reports a reading asks of a native graph: the number a meter shows.
/// </summary>
/// <remarks>
/// <para>
/// A compressor's gain reduction is the one part of it that is neither heard nor a parameter: the sound
/// is the compressed signal, and the reduction is what an application draws under it. The managed node
/// keeps that number on its processor, so a native graph that rendered the signal and left the reading
/// alone would show a meter that never moved while the compression was working perfectly.
/// </para>
/// <para>
/// A separate interface for the same reason the stream's and the analyser's are: one node needs it, and
/// a renderer that does not compress should not have to answer for a number it never computes.
/// </para>
/// </remarks>
internal interface INativeMeterSink
{
    /// <summary>The gain reduction one node's compressor is applying, in decibels.</summary>
    /// <param name="node">The compressor's core.</param>
    /// <returns>Zero or negative, which is the reduction and never a boost.</returns>
    float Reduction(AudioNodeCore node);
}
