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

    /// <summary>
    /// Releases the engine, the voices and the buffers, in the only order that cannot call into a
    /// callback that has already been struck off.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>What goes wrong, exactly.</b> Vortice's source-voice <c>DisposeCore</c> disposes its SharpGen
    /// callback shadow and <em>then</em> releases the native voice - the order is visible in the
    /// wrapper's IL. XAudio2 reports every buffer it takes back to that callback, so releasing anything
    /// that still holds a submitted buffer calls a vtable SharpGen has already marked dead, and
    /// <c>ToCallback</c> throws <c>"Shadow ... is dead"</c>. The window cannot be closed from here:
    /// the shadow is a private object the wrapper owns, and neither <c>CreateSourceVoice</c> overload
    /// accepts a caller-supplied callback.
    /// </para>
    /// <para>
    /// <b>So the teardown is made quiet instead.</b> The engine is stopped first, so no processing pass
    /// can deliver a callback in the middle of the sequence; the voice is stopped and its buffers are
    /// flushed while the shadow is still alive; the queue is then observed empty, so the release has
    /// nothing left to report. <see cref="Drain"/> is bounded, because a wedged device must not hang a
    /// close.
    /// </para>
    /// <para>
    /// <b>Unmanaged memory is freed last.</b> A submitted buffer belongs to XAudio2 until the voice
    /// carrying it is gone, so the block memory is released after the engine rather than before it.
    /// </para>
    /// <para>
    /// <b>Nothing here throws.</b> A device that has gone is not a condition a close should propagate,
    /// and this used to be called from <c>Task.Run</c> inside a close, so an exception escaped to the
    /// thread pool's dispatch loop instead of to anyone who could act on it.
    /// <see cref="OnBufferEnd"/> and <see cref="OnVoiceError"/> are already harmless if one of them
    /// runs during this: they write a field, complete a task, and touch no native state.
    /// </para>
    /// </remarks>
    private void Release()
    {
        var voice = _voice;
        var mastering = _mastering;
        var engine = _engine;

        _voice = null;
        _mastering = null;
        _engine = null;

        // Halting the engine is what makes the rest of the sequence able to complete a callback
        // without processing more audio; it is also the last moment XAudio2 is allowed to run.
        Guard(() => engine?.StopEngine());

        if (voice is not null)
        {
            voice.BufferEnd -= OnBufferEnd;
            voice.VoiceError -= OnVoiceError;

            Guard(() =>
            {
                voice.Stop();
                voice.FlushSourceBuffers();
            });

            Drain(voice);

            Guard(voice.Dispose);
        }

        Guard(() => mastering?.Dispose());
        Guard(() => engine?.Dispose());

        for (int slot = 0; slot < Slots; slot++)
        {
            _buffers[slot]?.Dispose();

            if (_memory[slot] != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_memory[slot]);
                _memory[slot] = IntPtr.Zero;
            }
        }
    }

    /// <summary>
    /// Spins, briefly, until the voice reports no queued buffer, so its release has nothing to report.
    /// </summary>
    /// <remarks>
    /// Bounded and short on purpose: a device that is already gone will not answer, and a close that
    /// waits for one is worse than a close that gives up on it.
    /// </remarks>
    private static void Drain(IXAudio2SourceVoice voice)
    {
        for (int attempt = 0; attempt < 64; attempt++)
        {
            try
            {
                if (voice.State.BuffersQueued == 0)
                {
                    return;
                }
            }
            catch (Exception)
            {
                // A voice that will not report its state is not going to report an empty queue either.
                return;
            }

            Thread.SpinWait(1 << Math.Min(attempt, 10));
        }
    }

    /// <summary>Runs one native teardown step, and lets a device that has gone be gone.</summary>
    private static void Guard(Action step)
    {
        try
        {
            step();
        }
        catch (Exception)
        {
            // Teardown reports nothing and throws nothing; see the remarks on Release.
        }
    }
}