namespace Kolvir.Feature.Audio;

/// <summary>
/// A pass-through that remembers the last quantum's worth of sound and can be asked what is in it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Its output is its input, sample for sample.</b> A meter that coloured the sound would be a bug in
/// the graph rather than in the meter, so the node copies and does nothing else.
/// </para>
/// <para>
/// <b>The spectrum is computed when it is asked for, on the asking thread.</b> A transform per quantum
/// would be 344 of them a second on the render thread - the one place in the program that must not do
/// real work - and it would be wasted unless something was drawing a meter. Doing it at read time
/// makes the cost proportional to the frame rate of whatever is drawing, and a read that tears across
/// a quantum boundary is permitted by the specification and done by every implementation.
/// </para>
/// <para>
/// The time-domain reads return the most recent <see cref="FftSize"/> frames, down-mixed to mono; the
/// frequency-domain reads return half that many bins, windowed with a Blackman window and scaled to
/// <see cref="MinDecibels"/> and <see cref="MaxDecibels"/>.
/// </para>
/// </remarks>
public sealed class AnalyserNode : IAudioNode, IAudioNodeInternal
{
    private const int MinFftSize = 32;
    private const int MaxFftSize = 32_768;

    private readonly AudioNodeCore _core;

    /// <summary>Creates an analyser with a 2048-point transform.</summary>
    /// <param name="context">The context to render in.</param>
    public AnalyserNode(AudioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfDisposed();

        _core = new AudioNodeCore(
            context,
            nameof(AnalyserNode),
            inputCount: 1,
            outputCount: 1,
            [],
            ChannelCountMode.Max,
            channelCount: 2,
            native: new AnalyserNodeSpec(_fftSize) { Kind = KolvirAudioAbi.NodeAnalyser });
    }

    private int _fftSize = 2048;
    private double _smoothingTimeConstant = 0.8;
    private double _minDecibels = -100;
    private double _maxDecibels = -30;

    /// <summary>
    /// What the native graph offers this analyser's reads.
    /// </summary>
    /// <remarks>
    /// The reads are the reason this exists: a meter is the one part of an audio API whose output is
    /// looked at rather than heard, so a native graph that kept its own ring would leave every meter flat
    /// while the sound was perfect.
    /// </remarks>
    private INativeAnalyserSink Native =>
        _core.AnalyserSink
        ?? throw new InvalidOperationException("This context's renderer does not offer analyser reads.");

    /// <summary>The number of samples the analyser looks at, 32 to 32768 and a power of two.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The size is out of range or not a power of two.</exception>
    public int FftSize
    {
        get => _fftSize;
        set
        {
            if (value < MinFftSize || value > MaxFftSize || (value & (value - 1)) != 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    $"An FftSize is a power of two between {MinFftSize} and {MaxFftSize}.");
            }

            if (value == _fftSize)
            {
                return;
            }

            _fftSize = value;
            Native.SetSize(_core, value);
        }
    }

    /// <summary>How many bins the frequency reads produce, which is half of <see cref="FftSize"/>.</summary>
    public int FrequencyBinCount => _fftSize / 2;

    /// <summary>How much of the previous spectrum carries into the next read, from 0 to 1.</summary>
    public double SmoothingTimeConstant
    {
        get => _smoothingTimeConstant;
        set
        {
            _smoothingTimeConstant = Math.Clamp(value, 0, 1);
            Native.SetSmoothing(_core, _smoothingTimeConstant);
        }
    }

    /// <summary>The level a byte read maps to zero.</summary>
    public double MinDecibels
    {
        get => _minDecibels;
        set
        {
            _minDecibels = value;
            Native.SetDecibels(_core, _minDecibels, _maxDecibels);
        }
    }

    /// <summary>The level a byte read maps to 255.</summary>
    public double MaxDecibels
    {
        get => _maxDecibels;
        set
        {
            _maxDecibels = value;
            Native.SetDecibels(_core, _minDecibels, _maxDecibels);
        }
    }

    /// <summary>Copies the most recent frames, unscaled, into <paramref name="destination"/>.</summary>
    /// <param name="destination">The array to fill, which must hold at least <see cref="FftSize"/> frames.</param>
    public void GetFloatTimeDomainData(Span<float> destination)
    {
        Check(destination);
        Native.ReadTimeDomain(_core, destination);
    }

    /// <summary>Copies the most recent frames as bytes, centred on 128.</summary>
    /// <param name="destination">The array to fill, which must hold at least <see cref="FftSize"/> frames.</param>
    public void GetByteTimeDomainData(Span<byte> destination)
    {
        Check(destination);
        Native.ReadByteTimeDomain(_core, destination);
    }

    /// <summary>Computes the spectrum and copies it in decibels.</summary>
    /// <param name="destination">The array to fill, which must hold at least <see cref="FrequencyBinCount"/> values.</param>
    public void GetFloatFrequencyData(Span<float> destination)
    {
        CheckBins(destination);
        Native.ReadFrequencyData(_core, destination);
    }

    /// <summary>Computes the spectrum and copies it scaled between <see cref="MinDecibels"/> and <see cref="MaxDecibels"/>.</summary>
    /// <param name="destination">The array to fill, which must hold at least <see cref="FrequencyBinCount"/> values.</param>
    public void GetByteFrequencyData(Span<byte> destination)
    {
        CheckBins(destination);
        Native.ReadByteFrequencyData(_core, destination);
    }

    /// <inheritdoc/>
    public AudioContext Context => _core.Context;

    /// <inheritdoc/>
    public int NumberOfInputs => _core.InputCount;

    /// <inheritdoc/>
    public int NumberOfOutputs => _core.OutputCount;

    /// <inheritdoc/>
    public ChannelCountMode ChannelCountMode
    {
        get => _core.ChannelCountMode;
        set => _core.ChannelCountMode = value;
    }

    /// <inheritdoc/>
    public ChannelInterpretation ChannelInterpretation
    {
        get => _core.ChannelInterpretation;
        set => _core.ChannelInterpretation = value;
    }

    /// <inheritdoc/>
    public int ChannelCount
    {
        get => _core.ChannelCount;
        set => _core.ChannelCount = value;
    }

    /// <inheritdoc/>
    AudioNodeCore IAudioNodeInternal.Core => _core;

    /// <inheritdoc/>
    public IAudioNode Connect(IAudioNode destination, int output = 0, int input = 0)
    {
        NodeConnections.Connect(_core, destination, output, input);
        return destination;
    }

    /// <inheritdoc/>
    public void Disconnect() => _core.Disconnect(null);

    /// <inheritdoc/>
    public void Disconnect(IAudioNode destination) => NodeConnections.Disconnect(_core, destination, -1, -1);

    /// <inheritdoc/>
    public void Disconnect(IAudioNode destination, int output) =>
        NodeConnections.Disconnect(_core, destination, output, -1);

    /// <inheritdoc/>
    public void Disconnect(IAudioNode destination, int output, int input) =>
        NodeConnections.Disconnect(_core, destination, output, input);

    /// <inheritdoc/>
    public void Dispose() => _core.Dispose();

    private void Check(Span<float> destination)
    {
        if (destination.Length < _fftSize)
        {
            throw new ArgumentException(
                "A time-domain read fills FftSize samples and this array is shorter.",
                nameof(destination));
        }
    }

    private void CheckBins(Span<float> destination)
    {
        if (destination.Length < FrequencyBinCount)
        {
            throw new ArgumentException(
                "A frequency read fills FrequencyBinCount values and this array is shorter.",
                nameof(destination));
        }
    }

    private void CheckBins(Span<byte> destination)
    {
        if (destination.Length < FrequencyBinCount)
        {
            throw new ArgumentException(
                "A frequency read fills FrequencyBinCount bytes and this array is shorter.",
                nameof(destination));
        }
    }

    private void Check(Span<byte> destination)
    {
        if (destination.Length < _fftSize)
        {
            throw new ArgumentException(
                "A time-domain read fills FftSize bytes and this array is shorter.",
                nameof(destination));
        }
    }
}