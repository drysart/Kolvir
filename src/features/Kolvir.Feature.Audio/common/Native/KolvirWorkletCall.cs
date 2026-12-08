namespace Kolvir.Feature.Audio;

/// <summary>
/// One block, as a managed worklet sees it: interleaved samples to edit in place, and the value each
/// parameter holds at each frame.
/// </summary>
/// <remarks>
/// <para>
/// The parameter values came from the engine, which ran the ramp arithmetic per frame, so reading
/// <c>Param(0)[frame]</c> gives the sample-accurate value without a worklet reimplementing an
/// interpolation. That is the whole reason the engine resolves them rather than handing over a
/// start and an end.
/// </para>
/// <para>
/// The spans are views over native memory owned by the engine and are valid for the duration of
/// <see cref="ManagedWorklet.Process"/>. Keeping one past the call would read a block the engine has
/// already reused.
/// </para>
/// </remarks>
public readonly unsafe ref struct KolvirWorkletCall
{
    private readonly KolvirAudioAbi.WorkletCall* _call;

    internal KolvirWorkletCall(KolvirAudioAbi.WorkletCall* call) => _call = call;

    /// <summary>Frames in this block, which is a whole number of 128-frame quanta.</summary>
    public int Frames => (int)_call->Frames;

    /// <summary>Channels per frame; the samples are interleaved across them.</summary>
    public int Channels => (int)_call->Channels;

    /// <summary>The rate the engine is rendering at, so a worklet can express time in seconds.</summary>
    public int SampleRate => (int)_call->SampleRate;

    /// <summary>The interleaved samples, <see cref="Frames"/> times <see cref="Channels"/> of them.</summary>
    public Span<float> Samples => new(_call->Samples, checked(Frames * Channels));

    /// <summary>How many parameters the engine has values for.</summary>
    public int ParamCount => (int)_call->ParamCount;

    /// <summary>The value of one parameter at each frame.</summary>
    /// <param name="index">The parameter index.</param>
    public ReadOnlySpan<float> Param(int index)
    {
        if (index < 0 || index >= ParamCount)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        return new ReadOnlySpan<float>(_call->ParamValues[index], Frames);
    }
}
