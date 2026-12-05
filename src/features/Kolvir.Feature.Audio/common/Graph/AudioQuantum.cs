namespace Kolvir.Feature.Audio;

/// <summary>
/// One render quantum as a node sees it: the planes it reads and the planes it writes.
/// </summary>
/// <remarks>
/// <para>
/// The renderer hands a node its inputs <b>already summed across every connection and already
/// mixed to the node's channel count</b>, and its outputs <b>already zeroed</b>. A node therefore
/// never learns how many things feed it, never adds anything itself, and never has to clear its own
/// output - which is what makes fan-in free and fan-out safe.
/// </para>
/// <para>
/// Every plane is 128 frames of <see cref="float"/>, in native memory, borrowed for the duration of
/// the call. A node must not keep one: the planes are reused by the next quantum as soon as the
/// render walk moves on. They are the reason the whole graph is allocation-free.
/// </para>
/// <para>
/// Values are permitted outside [-1, 1] until the destination, which is the only place that clamps.
/// A gain of 2 followed by a gain of 0.5 is unity, and clamping in between would make it a
/// distortion rather than an attenuation.
/// </para>
/// </remarks>
public readonly unsafe ref struct AudioQuantum
{
    private readonly float** _inputPlanes;
    private readonly float** _outputPlanes;
    private readonly int* _inputChannels;
    private readonly int* _outputChannels;
    private readonly int _inputCount;
    private readonly int _outputCount;
    private readonly int _frames;

    /// <summary>
    /// Wraps one quantum of one node's planes. The renderer is the only caller.
    /// </summary>
    /// <param name="frames">Frames in this quantum: always 128.</param>
    /// <param name="inputCount">How many input ports the node has.</param>
    /// <param name="outputCount">How many output ports the node has.</param>
    /// <param name="inputPlanes">The input plane pointers, port-major and channel-minor.</param>
    /// <param name="outputPlanes">The output plane pointers, the same layout.</param>
    /// <param name="inputChannels">The channel count of each input port.</param>
    /// <param name="outputChannels">The channel count of each output port.</param>
    internal AudioQuantum(
        int frames,
        int inputCount,
        int outputCount,
        float** inputPlanes,
        float** outputPlanes,
        int* inputChannels,
        int* outputChannels)
    {
        _frames = frames;
        _inputCount = inputCount;
        _outputCount = outputCount;
        _inputPlanes = inputPlanes;
        _outputPlanes = outputPlanes;
        _inputChannels = inputChannels;
        _outputChannels = outputChannels;
    }

    /// <summary>Frames in this quantum.</summary>
    public int Frames => _frames;

    /// <summary>How many input ports the node has.</summary>
    public int InputCount => _inputCount;

    /// <summary>How many output ports the node has.</summary>
    public int OutputCount => _outputCount;

    /// <summary>The channel count of one input port, after the renderer's mixing.</summary>
    /// <param name="input">The input port, from 0.</param>
    public int GetInputChannelCount(int input) => _inputChannels[Check(input, _inputCount)];

    /// <summary>The channel count of one output port.</summary>
    /// <param name="output">The output port, from 0.</param>
    public int GetOutputChannelCount(int output) => _outputChannels[Check(output, _outputCount)];

    /// <summary>One input plane: what arrived on this port and channel, already summed.</summary>
    /// <param name="input">The input port, from 0.</param>
    /// <param name="channel">The channel, from 0, below <see cref="GetInputChannelCount"/>.</param>
    public ReadOnlySpan<float> GetInput(int input, int channel)
    {
        Check(input, _inputCount);

        if ((uint)channel >= (uint)_inputChannels[input])
        {
            throw new ArgumentOutOfRangeException(
                nameof(channel),
                channel,
                $"The input {input} has {_inputChannels[input]} channel(s).");
        }

        return new ReadOnlySpan<float>(
            _inputPlanes[(input * AudioGraphConstants.MaxChannelsPerPort) + channel],
            _frames);
    }

    /// <summary>One output plane, zeroed and waiting to be written.</summary>
    /// <param name="output">The output port, from 0.</param>
    /// <param name="channel">The channel, from 0, below <see cref="GetOutputChannelCount"/>.</param>
    public Span<float> GetOutput(int output, int channel)
    {
        Check(output, _outputCount);

        if ((uint)channel >= (uint)_outputChannels[output])
        {
            throw new ArgumentOutOfRangeException(
                nameof(channel),
                channel,
                $"The output {output} has {_outputChannels[output]} channel(s).");
        }

        return new Span<float>(
            _outputPlanes[(output * AudioGraphConstants.MaxChannelsPerPort) + channel],
            _frames);
    }

    private static int Check(int port, int count) =>
        (uint)port < (uint)count
            ? port
            : throw new ArgumentOutOfRangeException(
                nameof(port),
                port,
                $"The node has {count} port(s) of that kind.");
}
