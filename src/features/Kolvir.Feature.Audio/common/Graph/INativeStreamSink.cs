namespace Kolvir.Feature.Audio;

/// <summary>
/// What a streamed source asks of a native graph: its ring, and what the walk has done with it.
/// </summary>
/// <remarks>
/// <para>
/// A stream is the one node whose state lives on both sides of a thread boundary, so it is the one node
/// that needs more than a description and a parameter sink. Its feeder - a decoder thread in C# - fills a
/// ring; the walk drains it. On this crate the ring and the flags are the crate's, so a source that renders
/// natively has to drive them rather than its own, and this is that surface: the calls a feeder makes and
/// the readings it reports to an application.
/// </para>
/// <para>
/// It is a separate interface rather than more members on <see cref="IAudioGraphRenderer"/> because only one
/// node needs it, and a renderer that cannot stream should not have to answer seventeen questions about a
/// ring it does not have. <see cref="AudioNodeCore.StreamSink"/> is how a source finds it, and it is null
/// under a renderer that walks the managed nodes - in which case the feeder fills its own ring, which is
/// what it always did.
/// </para>
/// </remarks>
internal interface INativeStreamSink
{
    /// <summary>How many frames the ring would take right now.</summary>
    /// <param name="node">The source's core.</param>
    /// <returns>The frames that fit, which is the bound on reading ahead.</returns>
    long FreeFrames(AudioNodeCore node);

    /// <summary>How many frames the ring holds in all.</summary>
    /// <param name="node">The source's core.</param>
    long CapacityFrames(AudioNodeCore node);

    /// <summary>Appends interleaved frames, as many as fit, and counts them against the pass.</summary>
    /// <param name="node">The source's core.</param>
    /// <param name="samples">Interleaved frames, from the first one.</param>
    /// <param name="frames">How many frames to take from the front of <paramref name="samples"/>.</param>
    /// <returns>How many frames were taken; fewer than offered means the ring was full.</returns>
    int Write(AudioNodeCore node, float[] samples, int frames);

    /// <summary>Pauses the stream without ending it, or resumes one that is paused.</summary>
    /// <param name="node">The source's core.</param>
    /// <param name="paused">Whether to pause.</param>
    bool SetPaused(AudioNodeCore node, bool paused);

    /// <summary>Asks the stream to move to a frame of its own timeline.</summary>
    /// <param name="node">The source's core.</param>
    /// <param name="frame">The target frame.</param>
    bool Seek(AudioNodeCore node, long frame);

    /// <summary>Reports that the caller has refilled from the seek's target, which renumbers the ring.</summary>
    /// <param name="node">The source's core.</param>
    /// <param name="frame">The target the seek named.</param>
    bool FinishSeek(AudioNodeCore node, long frame);

    /// <summary>Whether a looping stream's whole pass has been fed, so the caller should wrap it.</summary>
    /// <param name="node">The source's core.</param>
    bool WantsWrap(AudioNodeCore node);

    /// <summary>Records that the caller has seeked back to the start: a pass of its own, counted.</summary>
    /// <param name="node">The source's core.</param>
    void Wrapped(AudioNodeCore node);

    /// <summary>Marks the input as spent, which is how a pass that ran dry ends.</summary>
    /// <param name="node">The source's core.</param>
    void MarkInputEnded(AudioNodeCore node);

    /// <summary>Records that the decoder failed, which ends the sound with a reason.</summary>
    /// <param name="node">The source's core.</param>
    void Fault(AudioNodeCore node);

    /// <summary>How many frames the walk has played, which is the position in the source's timeline.</summary>
    /// <param name="node">The source's core.</param>
    long FramesPlayed(AudioNodeCore node);

    /// <summary>How many quanta played silence for want of frames.</summary>
    /// <param name="node">The source's core.</param>
    long Underruns(AudioNodeCore node);

    /// <summary>How many times the caller has wrapped the stream.</summary>
    /// <param name="node">The source's core.</param>
    long Wraps(AudioNodeCore node);

    /// <summary>Whether the last quantum played silence for want of frames.</summary>
    /// <param name="node">The source's core.</param>
    bool Buffering(AudioNodeCore node);
}
