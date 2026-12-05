using System.Runtime.InteropServices;
using Vortice.Multimedia;
using Vortice.XAudio2;

namespace Kolvir.Feature.Audio;

/// <summary>
/// The Windows half: endpoints from MMDevice, and one continuous XAudio2 stream per context.
/// </summary>
/// <remarks>
/// <para>
/// XAudio2 is what turns a block into sound here. The graph mixes, resamples and schedules; the
/// platform's job is to take interleaved float blocks and play them in order, which is a source voice
/// and a ring of three submitted buffers.
/// </para>
/// <para>
/// <b>XAudio2 is probed before it is used.</b> It ships with Windows, so in practice this is a check
/// that passes on every machine that has a version of Windows this feature supports - but the wrapper
/// throws from a static constructor when the DLL is missing, and a type initialiser exploding is not
/// the failure mode a machine without audio should produce. The probe is the same one the Linux half
/// makes of <c>libpulse</c>.
/// </para>
/// </remarks>
internal sealed class XAudio2Platform : IPlatformAudio
{
    private static readonly bool Available = NativeLibrary.TryLoad("xaudio2_9.dll", out _);

    /// <summary>The rate the Windows half answers with, because XAudio2 will not say.</summary>
    private const int AssumedRate = 48_000;

    /// <inheritdoc/>
    public string Path => Available ? "XAudio2" : "audio (XAudio2 is not installed)";

    /// <inheritdoc/>
    public string EmptyReason => Available ? "no output device" : "XAudio2 is not installed";

    /// <inheritdoc/>
    public IReadOnlyList<PlatformDevice> Enumerate() => Available ? MmDevice.Enumerate() : [];

    /// <inheritdoc/>
    public int PreferredSampleRate(PlatformDevice device) => AssumedRate;

    /// <inheritdoc/>
    public IPlatformSink OpenSink(PlatformDevice device, int sampleRate, int channels) =>
        Available
            ? new XAudio2Sink(device, sampleRate, channels)
            : new FailedSink("XAudio2 is not installed");
}

/// <summary>
/// One continuous stream: an XAudio2 engine, a mastering voice for the device, a source voice carrying
/// float blocks, and a ring of three buffers.
/// </summary>
/// <remarks>
/// <para>
/// <b>Three buffers, and the ring is the whole pacing mechanism.</b> A buffer is submitted only when
/// one of the three has finished playing, so the graph is never more than three blocks ahead of the
/// device and never behind it - and <see cref="TryWrite"/> answers "is one free" without waiting for
/// anything.
/// </para>
/// <para>
/// The buffers are unmanaged memory this sink owns, filled by a straight copy: XAudio2 reads them on
/// its own thread, and the graph's own block is reused for the next quantum the moment the copy is
/// done, so the two cannot share one.
/// </para>
/// </remarks>
internal sealed class XAudio2Sink : IPlatformSink
{
    /// <summary>How many blocks may be in flight: one being filled, one queued, one playing.</summary>
    private const int Slots = 3;

    private readonly object _gate = new();
    private readonly IntPtr[] _memory = new IntPtr[Slots];
    private readonly Vortice.XAudio2.AudioBuffer[] _buffers = new Vortice.XAudio2.AudioBuffer[Slots];

    private IXAudio2? _engine;
    private IXAudio2MasteringVoice? _mastering;
    private IXAudio2SourceVoice? _voice;
    private TaskCompletionSource? _pending;
    private string? _failure;
    private int _head;
    private int _tail;
    private int _blockBytes;
    private bool _disposed;

    /// <summary>Opens the engine, the mastering voice and the source voice, or records why not.</summary>
    /// <param name="device">The endpoint to play on.</param>
    /// <param name="sampleRate">The rate the blocks arrive at.</param>
    /// <param name="channels">How many interleaved channels each frame has.</param>
    public XAudio2Sink(PlatformDevice device, int sampleRate, int channels)
    {
        _blockBytes = AudioGraphConstants.QuantaPerBlock * AudioGraphConstants.FramesPerQuantum *
            channels * sizeof(float);

        try
        {
            _engine = XAudio2.XAudio2Create(registerCallback: false);

            // The mastering voice is created at the context's own format, so the source voice and its
            // output agree and XAudio2 resamples once, to the device.
            _mastering = _engine.CreateMasteringVoice((uint)channels, (uint)sampleRate, deviceId: device.Id);
            _engine.StartEngine();

            var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
            _voice = _engine.CreateSourceVoice(format, enableCallbackEvents: true);
            _voice.BufferEnd += OnBufferEnd;
            _voice.VoiceError += OnVoiceError;

            for (int slot = 0; slot < Slots; slot++)
            {
                _memory[slot] = Marshal.AllocHGlobal(_blockBytes);
                _buffers[slot] = new Vortice.XAudio2.AudioBuffer(_memory[slot], (uint)_blockBytes, BufferFlags.None);
            }
        }
        catch (Exception error)
        {
            Volatile.Write(ref _failure, $"XAudio2 could not open a stream: {error.Message}");
            Release();
        }
    }

    /// <inheritdoc/>
    public string? Failure => Volatile.Read(ref _failure);

    /// <inheritdoc/>
    public TimeSpan? OutputLatency => null;

    /// <inheritdoc/>
    public void Start()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
        }

        _voice?.Start();
    }

    /// <inheritdoc/>
    public unsafe bool TryWrite(ReadOnlyMemory<byte> block)
    {
        var voice = _voice;

        if (voice is null || Failure is not null)
        {
            return false;
        }

        int tail = Volatile.Read(ref _tail);
        int head = Volatile.Read(ref _head);

        // One buffer being filled, one queued and one playing: a fourth would be a block the device
        // has no room for, and waiting for it here is exactly what this design refuses to do.
        if (tail - head >= Slots)
        {
            return false;
        }

        var source = block.Span;

        if (source.Length != _blockBytes)
        {
            return false;
        }

        int slot = tail % Slots;
        source.CopyTo(new Span<byte>((void*)_memory[slot], _blockBytes));
        try
        {
            voice.SubmitSourceBuffer(_buffers[slot]);
        }
        catch (Exception error)
        {
            Volatile.Write(ref _failure, $"XAudio2 refused a buffer: {error.Message}");
            CompletePending();
            return false;
        }

        Volatile.Write(ref _tail, tail + 1);
        return true;
    }

    /// <inheritdoc/>
    public ValueTask WriteAsync(ReadOnlyMemory<byte> block, CancellationToken cancellationToken) =>
        new(WriteSlowAsync(block, cancellationToken));

    /// <inheritdoc/>
    public void Stop()
    {
        var voice = _voice;

        if (voice is null)
        {
            return;
        }

        try
        {
            voice.Stop();
            voice.FlushSourceBuffers();
        }
        catch (Exception)
        {
            // A device that has gone is not a condition a close should propagate.
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        CompletePending();
        Release();
    }

    private async Task WriteSlowAsync(ReadOnlyMemory<byte> block, CancellationToken cancellationToken)
    {
        while (!TryWrite(block))
        {
            if (Failure is not null || _disposed)
            {
                return;
            }

            await WaitForRoomAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private Task WaitForRoomAsync(CancellationToken cancellationToken)
    {
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _pending, pending);

        return pending.Task.WaitAsync(cancellationToken);
    }

    /// <summary>One submitted buffer has played out, so its slot is free again.</summary>
    private void OnBufferEnd(IntPtr context)
    {
        Volatile.Write(ref _head, Volatile.Read(ref _head) + 1);
        CompletePending();
    }

    /// <summary>The engine or the device failed, which is reported rather than thrown.</summary>
    private void OnVoiceError(IXAudio2SourceVoice.VoiceErrorArgs args)
    {
        Volatile.Write(ref _failure, $"XAudio2 reported a voice error: {args}");
        CompletePending();
    }

    private void CompletePending()
    {
        var pending = Interlocked.Exchange(ref _pending, null);
        pending?.TrySetResult();
    }

    private void Release()
    {
        var voice = _voice;
        var mastering = _mastering;
        var engine = _engine;

        _voice = null;
        _mastering = null;
        _engine = null;

        if (voice is not null)
        {
            voice.BufferEnd -= OnBufferEnd;
            voice.VoiceError -= OnVoiceError;

            try
            {
                voice.Stop();
            }
            catch (Exception)
            {
                // Nothing to do about a voice that has already stopped.
            }

            voice.Dispose();
        }

        for (int slot = 0; slot < Slots; slot++)
        {
            _buffers[slot]?.Dispose();

            if (_memory[slot] != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_memory[slot]);
                _memory[slot] = IntPtr.Zero;
            }
        }

        mastering?.Dispose();
        engine?.Dispose();
    }
}