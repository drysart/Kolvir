namespace Kolvir.Feature.Audio;

/// <summary>What a context renders through: the managed walk, or a native one.</summary>
/// <remarks>
/// <para>
/// The seam the port turns on. Everything an application touches stays where it is - the public node
/// classes, <see cref="AudioParam"/>'s scheduling verbs, the topology check that throws when two
/// nodes make an illegal cycle - and what changes is which object walks the graph and whose
/// arithmetic produces a quantum. A context holds one for its whole life and never shows it, so
/// nothing an application calls says which side is rendering.
/// </para>
/// <para>
/// Two things belong to this interface rather than to the walk. The command ring is one: a node posts
/// its registration, its edges and its parameter steps into it, and a renderer that does not drain it
/// renders a graph that does not exist. The block is the other: the destination writes interleaved
/// frames into it through <see cref="BlockStart"/>, and every driver hands <see cref="OutputBlock"/>
/// to a sink. Those two are the whole of the contract between a graph and the device, which is why
/// this seam is this small.
/// </para>
/// <para>
/// <b>It is internal on purpose.</b> A renderer is not something an application chooses until a
/// second implementation can render every node and every test pins it sample for sample; until then
/// the only way to be handed one is for a test to inject it, which is how a port proves itself before
/// it is switched on.
/// </para>
/// </remarks>
internal interface IAudioGraphRenderer
{
    /// <summary>The ring nodes post topology and parameter changes into.</summary>
    CommandRing Commands { get; }

    /// <summary>How many nodes the renderer still walks.</summary>
    int NodeCount { get; }

    /// <summary>How many commands were dropped because the ring was full.</summary>
    long DroppedCommands { get; }

    /// <summary>How many nodes have failed while rendering, which is counted once each.</summary>
    long FaultCount { get; }

    /// <summary>The most recent fault, or null while none has happened.</summary>
    string? LastFault { get; }

    /// <summary>How many frames have been rendered, which is the context's clock.</summary>
    long FramesRendered { get; }

    /// <summary>The block as bytes, which is what a driver hands a sink.</summary>
    ReadOnlyMemory<byte> OutputBlock { get; }

    /// <summary>The block's first sample, which is where the destination writes its frames.</summary>
    unsafe float* BlockStart { get; }

    /// <summary>How many frames of the block the next quantum writes into.</summary>
    int BlockOffsetFrames { get; }

    /// <summary>How many channels the block is interleaved by.</summary>
    int Channels { get; }

    /// <summary>
    /// Renders one quantum into the block, applying whatever the ring carried in since the last one.
    /// </summary>
    void RenderQuantum();

    /// <summary>Records that a source reached the end of what it had, so its owner can raise.</summary>
    /// <param name="node">The source that finished.</param>
    void MarkEnded(IEndedNotifier node);

    /// <summary>Releases everything the renderer owns, once nothing can render again.</summary>
    void Release();

    /// <summary>Records a node's failure, which is contained rather than thrown at a caller.</summary>
    /// <param name="message">What went wrong, for <see cref="LastFault"/>.</param>
    void ReportFault(string message);

    /// <summary>Tells the renderer an oscillator's standard waveform changed after it was built.</summary>
    /// <param name="node">The oscillator, whose slot the renderer already knows.</param>
    /// <param name="waveform">Which waveform it now plays.</param>
    /// <remarks>
    /// A node's <em>parameters</em> reach a renderer through <see cref="IAudioParamSink"/>, because
    /// automation is scheduled and clamped and has eight verbs. Everything else a node can be told
    /// after it was built - its waveform, its response, its curve - has no timeline at all, so there is
    /// nothing to schedule and it arrives here instead. The managed walk answers these by doing
    /// nothing: its processor was handed the change directly, and this is the same change said to the
    /// renderer so that a native graph can hear it too.
    /// </remarks>
    void SetOscillatorWaveform(AudioNodeCore node, uint waveform);

    /// <summary>Tells the renderer an oscillator now plays a waveform given as Fourier coefficients.</summary>
    /// <param name="node">The oscillator.</param>
    /// <param name="real">The cosine coefficients.</param>
    /// <param name="imag">The sine coefficients.</param>
    /// <param name="normalize">
    /// Whether the table is scaled to unit energy, which is the wave's own flag rather than a choice here:
    /// a wave built with normalization disabled sounds at the level its coefficients named.
    /// </param>
    void SetPeriodicWave(AudioNodeCore node, ReadOnlySpan<float> real, ReadOnlySpan<float> imag, bool normalize);

    /// <summary>Tells the renderer a filter's response changed after it was built.</summary>
    /// <param name="node">The filter.</param>
    /// <param name="filterType">Which response it now computes.</param>
    void SetFilterType(AudioNodeCore node, uint filterType);

    /// <summary>Tells the renderer a wave shaper's transfer curve changed after it was built.</summary>
    /// <param name="node">The shaper.</param>
    /// <param name="curve">The new curve, from an input of -1 to an input of +1.</param>
    void SetCurve(AudioNodeCore node, ReadOnlySpan<float> curve);

    /// <summary>Tells the renderer a convolver now convolves with a different response.</summary>
    /// <param name="node">The convolver.</param>
    /// <param name="channels">How many planes the response has.</param>
    /// <param name="frames">How many samples are in each plane.</param>
    /// <param name="sampleRate">The rate the response was recorded at.</param>
    /// <param name="samples">The first sample of the first plane, which is unmanaged memory.</param>
    /// <param name="normalize">Whether each channel is scaled to unit energy.</param>
    /// <remarks>
    /// A pointer rather than a span because a response is megabytes and lives in memory the buffer owns:
    /// a span here would be a copy of the whole thing to hand it to something that copies it again.
    /// </remarks>
    void SetImpulse(
        AudioNodeCore node,
        int channels,
        int frames,
        int sampleRate,
        IntPtr samples,
        bool normalize);

    /// <summary>Tells the renderer a convolver gives up its response and passes its input through again.</summary>
    /// <param name="node">The convolver.</param>
    void ClearImpulse(AudioNodeCore node);

    /// <summary>Tells the renderer a source now repeats, or no longer does.</summary>
    /// <param name="node">The source.</param>
    /// <param name="enabled">Whether it repeats.</param>
    void SetLoop(AudioNodeCore node, bool enabled);

    /// <summary>Tells the renderer a source's loop region changed.</summary>
    /// <param name="node">The source.</param>
    /// <param name="start">Where the region begins, in seconds into the buffer.</param>
    /// <param name="end">Where it ends, in seconds; zero means the end of the buffer.</param>
    void SetLoopPoints(AudioNodeCore node, double start, double end);

    /// <summary>Tells the renderer how a node decides its width, after it was built.</summary>
    /// <param name="node">The node.</param>
    /// <param name="mode">How it decides.</param>
    /// <param name="count">The count it names, for the modes that use one.</param>
    /// <remarks>
    /// Three properties on every node, and none of them a parameter: an application can set them after
    /// construction, and a native graph mixing with a different rule is a channel bug nobody would hear
    /// as a bug - a stereo signal folded by the wrong table just sounds a little different.
    /// </remarks>
    void SetChannelCount(AudioNodeCore node, ChannelCountMode mode, int count);

    /// <summary>Tells the renderer how a node mixes what arrives when the widths differ.</summary>
    /// <param name="node">The node.</param>
    /// <param name="interpretation">Speakers or discrete.</param>
    void SetInterpretation(AudioNodeCore node, ChannelInterpretation interpretation);
}
