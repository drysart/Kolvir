using System.Runtime.InteropServices;

namespace Kolvir.Feature.Audio;

/// <summary>
/// The macOS half: output devices from the HAL, and one continuous <c>AudioQueue</c> per context.
/// </summary>
/// <remarks>
/// <para>
/// <b>AudioQueue rather than <c>AVAudioEngine</c>.</b> The engine picks its own output - the system
/// default, always - so a feature that lets an application choose a device cannot be built on it.
/// <c>AudioQueue</c> takes a device through <c>kAudioQueueProperty_CurrentDevice</c>, and it needs no
/// run loop to run, so it is a queue this half starts and stops rather than an object graph to host.
/// </para>
/// <para>
/// The cost is that the two identifiers are different things: the HAL names a device with an
/// <c>AudioDeviceID</c>, and AudioQueue wants the device's UID string. Both are read here, and only the
/// UID is ever handed to a queue.
/// </para>
/// </remarks>
internal sealed class CoreAudioPlatform : IPlatformAudio
{
    /// <inheritdoc/>
    public string Path => "CoreAudio";

    /// <inheritdoc/>
    public string EmptyReason => "no output device";

    /// <inheritdoc/>
    public IReadOnlyList<PlatformDevice> Enumerate()
    {
        var defaultId = DefaultOutput();
        var devices = new List<PlatformDevice>();

        foreach (var id in DeviceIds())
        {
            // A device with no output streams - a microphone, an aggregate with nothing downstream -
            // is not somewhere this feature can play.
            if (!HasOutputStream(id))
            {
                continue;
            }

            var uid = StringProperty(id, CoreAudioNative.PropertyDeviceUid, CoreAudioNative.ScopeGlobal);

            if (string.IsNullOrEmpty(uid))
            {
                continue;
            }

            var name = StringProperty(id, CoreAudioNative.PropertyName, CoreAudioNative.ScopeGlobal);

            devices.Add(new PlatformDevice(
                uid,
                string.IsNullOrEmpty(name) ? uid : name,
                IsDefault: id == defaultId));
        }

        // A machine with no console default - a headless Mac, a session mid-switch - still has devices,
        // and the first is a better answer than none.
        if (devices.Count > 0 && !devices.Exists(device => device.IsDefault))
        {
            devices[0] = devices[0] with { IsDefault = true };
        }

        return devices;
    }

    /// <inheritdoc/>
    public int PreferredSampleRate(PlatformDevice device)
    {
        // The UID is what a queue takes, so the device has to be found again by it to ask the HAL a
        // question about it.
        foreach (var id in DeviceIds())
        {
            if (StringProperty(id, CoreAudioNative.PropertyDeviceUid, CoreAudioNative.ScopeGlobal) != device.Id)
            {
                continue;
            }

            var address = CoreAudioNative.Address(CoreAudioNative.PropertyNominalSampleRate, CoreAudioNative.ScopeOutput);
            uint size = sizeof(double);
            var value = Marshal.AllocHGlobal((int)size);

            try
            {
                if (CoreAudioNative.Hal.AudioObjectGetPropertyData(
                        id, ref address, 0u, IntPtr.Zero, ref size, value) == 0)
                {
                    var rate = (int)Math.Round(Marshal.PtrToStructure<double>(value));

                    if (rate >= 3_000 && rate <= 384_000)
                    {
                        return rate;
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(value);
            }

            break;
        }

        return 44_100;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Null, and deliberately: an <c>AudioQueue</c> is opened with the format the graph produces and the
    /// HAL converts it to the device's layout, so a queue never states the device's own width. A
    /// two-channel <c>AudioStreamBasicDescription</c> is Core Audio's stereo pair by convention.
    /// </remarks>
    public ChannelLayout? Channels(PlatformDevice device) => null;

    /// <inheritdoc/>
    /// <remarks>
    /// <paramref name="layout"/> is ignored for the reason <see cref="Channels"/> gives.
    /// </remarks>
    public IPlatformSink OpenSink(PlatformDevice device, int sampleRate, int channels, ChannelLayout? layout) =>
        new AudioQueueSink(device, sampleRate, channels);

    /// <summary>Every object the HAL knows about, including the ones that are not output devices.</summary>
    private static uint[] DeviceIds()
    {
        if (!TryRead(CoreAudioNative.SystemObject, CoreAudioNative.PropertyDevices, CoreAudioNative.ScopeGlobal, out byte[] data))
        {
            return [];
        }

        var ids = new uint[data.Length / sizeof(uint)];
        Buffer.BlockCopy(data, 0, ids, 0, data.Length);

        return ids;
    }

    /// <summary>The console's default output, or zero when the HAL has no opinion.</summary>
    private static uint DefaultOutput()
    {
        var address = CoreAudioNative.Address(CoreAudioNative.PropertyDefaultOutput, CoreAudioNative.ScopeGlobal);
        uint size = sizeof(uint);
        var value = Marshal.AllocHGlobal((int)size);

        try
        {
            return CoreAudioNative.Hal.AudioObjectGetPropertyData(
                CoreAudioNative.SystemObject, ref address, 0u, IntPtr.Zero, ref size, value) == 0
                ? (uint)Marshal.ReadInt32(value)
                : 0u;
        }
        finally
        {
            Marshal.FreeHGlobal(value);
        }
    }

    /// <summary>Whether a device has at least one output stream, which is what makes it playable.</summary>
    private static bool HasOutputStream(uint device)
    {
        if (!TryRead(device, CoreAudioNative.PropertyStreamConfiguration, CoreAudioNative.ScopeOutput, out byte[] data) ||
            data.Length < sizeof(uint))
        {
            return false;
        }

        uint count = BitConverter.ToUInt32(data, 0);

        for (int i = 0; i < count && (i + 1) * 12 <= data.Length; i++)
        {
            if (BitConverter.ToUInt32(data, (i * 12) + 4) > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Reads a string property and releases the reference the HAL handed over.</summary>
    private static string StringProperty(uint device, uint selector, uint scope)
    {
        var address = CoreAudioNative.Address(selector, scope);
        uint size = (uint)IntPtr.Size;
        var pointer = Marshal.AllocHGlobal(IntPtr.Size);

        try
        {
            if (CoreAudioNative.Hal.AudioObjectGetPropertyData(
                    device, ref address, 0, IntPtr.Zero, ref size, pointer) != 0)
            {
                return string.Empty;
            }

            return CoreAudioNative.TakeString(Marshal.ReadIntPtr(pointer));
        }
        finally
        {
            Marshal.FreeHGlobal(pointer);
        }
    }

    /// <summary>Reads a property into a byte array, which is how the HAL returns everything.</summary>
    private static bool TryRead(uint objectId, uint selector, uint scope, out byte[] data)
    {
        data = [];
        var address = CoreAudioNative.Address(selector, scope);

        if (CoreAudioNative.Hal.AudioObjectGetPropertyDataSize(
                objectId, ref address, 0, IntPtr.Zero, out uint size) != 0 || size == 0)
        {
            return false;
        }

        var buffer = new byte[size];
        var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);

        try
        {
            if (CoreAudioNative.Hal.AudioObjectGetPropertyData(
                    objectId, ref address, 0, IntPtr.Zero, ref size, handle.AddrOfPinnedObject()) != 0)
            {
                return false;
            }

            data = buffer;
            return true;
        }
        finally
        {
            handle.Free();
        }
    }
}

/// <summary>
/// One continuous stream: an <c>AudioQueue</c> of float blocks, aimed at one device.
/// </summary>
/// <remarks>
/// <para>
/// <b>The buffers are the queue's, and the free list is ours.</b> Three buffers are allocated once;
/// the queue hands one back through the completion callback when it has played, which is the only
/// moment it is safe to fill it again. <see cref="TryWrite"/> takes one from that free list and
/// answers false when there is none, so nothing here ever waits.
/// </para>
/// <para>
/// The queue carries its own converter, so the device's rate is CoreAudio's problem once the queue is
/// opened at the context's rate - which is the same arrangement the graph had before the port, with
/// the clip replaced by a block.
/// </para>
/// </remarks>
internal sealed unsafe class AudioQueueSink : IPlatformSink
{
    /// <summary>How many blocks may be in flight.</summary>
    private const int Slots = 3;

    private readonly object _gate = new();

    // Rooted for the life of the sink: the queue calls this from its own thread, and a collected
    // delegate here is a crash inside CoreAudio.
    private readonly CoreAudioNative.QueueCallback _bufferDone;

    private readonly IntPtr[] _buffers = new IntPtr[Slots];
    private readonly int[] _next = new int[Slots];
    private readonly int _blockBytes;

    private IntPtr _queue;
    private TaskCompletionSource? _pending;
    private string? _failure;
    private int _freeHead = -1;
    private bool _disposed;

    /// <summary>Builds the queue, aims it at the device and allocates the ring.</summary>
    /// <param name="device">The device to play on.</param>
    /// <param name="sampleRate">The rate the blocks arrive at.</param>
    /// <param name="channels">How many interleaved channels each frame has.</param>
    public AudioQueueSink(PlatformDevice device, int sampleRate, int channels)
    {
        _bufferDone = OnBufferDone;
        _blockBytes = AudioGraphConstants.QuantaPerBlock * AudioGraphConstants.FramesPerQuantum *
            channels * sizeof(float);

        var format = new CoreAudioNative.StreamFormat
        {
            sampleRate = sampleRate,
            formatId = CoreAudioNative.FormatLinearPcm,
            formatFlags = CoreAudioNative.FormatFloatPacked,
            bytesPerPacket = (uint)(channels * sizeof(float)),
            framesPerPacket = 1,
            bytesPerFrame = (uint)(channels * sizeof(float)),
            channelsPerFrame = (uint)channels,
            bitsPerChannel = 32,
        };

        try
        {
            int status = CoreAudioNative.Queue.AudioQueueNewOutput(
                ref format, _bufferDone, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out _queue);

            if (status != 0)
            {
                Volatile.Write(ref _failure, $"AudioQueueNewOutput failed ({status}).");
                return;
            }

            Aim(device.Id);

            for (int slot = 0; slot < Slots; slot++)
            {
                if (CoreAudioNative.Queue.AudioQueueAllocateBuffer(_queue, (uint)_blockBytes, out IntPtr buffer) != 0 ||
                    buffer == IntPtr.Zero)
                {
                    Volatile.Write(ref _failure, "AudioQueueAllocateBuffer failed.");
                    Release();
                    return;
                }

                _buffers[slot] = buffer;
                _next[slot] = slot == 0 ? -1 : slot - 1;
            }

            _freeHead = Slots - 1;
        }
        catch (Exception error)
        {
            Volatile.Write(ref _failure, $"AudioQueue could not open a stream: {error.Message}");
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
            if (_disposed || _queue == IntPtr.Zero)
            {
                return;
            }
        }

        CoreAudioNative.Queue.AudioQueueStart(_queue, IntPtr.Zero);
    }

    /// <inheritdoc/>
    public bool TryWrite(ReadOnlyMemory<byte> block)
    {
        if (_queue == IntPtr.Zero || Failure is not null)
        {
            return false;
        }

        var source = block.Span;

        if (source.Length != _blockBytes)
        {
            return false;
        }

        int slot = Pop();

        if (slot < 0)
        {
            return false;
        }

        var buffer = _buffers[slot];
        var header = Marshal.PtrToStructure<CoreAudioNative.QueueBuffer>(buffer);

        source.CopyTo(new Span<byte>((void*)header.audioData, _blockBytes));
        header.audioDataByteSize = (uint)_blockBytes;
        Marshal.StructureToPtr(header, buffer, false);

        if (CoreAudioNative.Queue.AudioQueueEnqueueBuffer(_queue, buffer, 0, IntPtr.Zero) != 0)
        {
            Push(slot);
            Volatile.Write(ref _failure, "AudioQueueEnqueueBuffer failed.");
            CompletePending();
            return false;
        }

        return true;
    }

    /// <inheritdoc/>
    public ValueTask WriteAsync(ReadOnlyMemory<byte> block, CancellationToken cancellationToken)
    {
        WriteSlow(block, cancellationToken);

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public void Stop()
    {
        if (_queue == IntPtr.Zero)
        {
            return;
        }

        CoreAudioNative.Queue.AudioQueueStop(_queue, true);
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

    /// <remarks>
    /// The wait is taken on the calling thread rather than by an awaiting continuation: a completion
    /// posted to a pool thread would move the graph off the render thread, which is the one thing that
    /// thread exists to prevent. A cancelled wait returns rather than throwing, because a context that
    /// is closing is not an error a sink should report.
    /// </remarks>
    private void WriteSlow(ReadOnlyMemory<byte> block, CancellationToken cancellationToken)
    {
        while (!TryWrite(block))
        {
            if (Failure is not null || _disposed)
            {
                return;
            }

            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _pending, pending);

            try
            {
                pending.Task.WaitAsync(cancellationToken).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>A buffer has been played out, so it is free to be filled again.</summary>
    /// <remarks>
    /// Called on AudioToolbox's thread, which is why it only touches the free list and the pending
    /// completion - both of which are the render thread's own hand-off points.
    /// </remarks>
    private void OnBufferDone(IntPtr userData, IntPtr queue, IntPtr buffer)
    {
        for (int slot = 0; slot < Slots; slot++)
        {
            if (_buffers[slot] == buffer)
            {
                Push(slot);
                break;
            }
        }

        CompletePending();
    }

    private int Pop()
    {
        while (true)
        {
            int head = Volatile.Read(ref _freeHead);

            if (head < 0)
            {
                return -1;
            }

            if (Interlocked.CompareExchange(ref _freeHead, _next[head], head) == head)
            {
                return head;
            }
        }
    }

    private void Push(int slot)
    {
        while (true)
        {
            int head = Volatile.Read(ref _freeHead);
            _next[slot] = head;

            if (Interlocked.CompareExchange(ref _freeHead, slot, head) == head)
            {
                return;
            }
        }
    }

    private void CompletePending()
    {
        var pending = Interlocked.Exchange(ref _pending, null);
        pending?.TrySetResult();
    }

    /// <summary>
    /// Points the queue at the device it was opened for.
    /// </summary>
    /// <remarks>
    /// <c>kAudioQueueProperty_CurrentDevice</c> takes a pointer <i>to</i> a <c>CFStringRef</c>, not the
    /// reference itself - handing it the reference is a segfault inside AudioToolbox rather than an
    /// error code, which is worth remembering before changing this.
    /// </remarks>
    private void Aim(string uid)
    {
        var name = CoreAudioNative.CreateString(uid);
        var holder = Marshal.AllocHGlobal(IntPtr.Size);

        try
        {
            Marshal.WriteIntPtr(holder, name);

            if (CoreAudioNative.Queue.AudioQueueSetProperty(
                    _queue, CoreAudioNative.QueuePropertyCurrentDevice, holder, IntPtr.Size) != 0)
            {
                // Not fatal: a queue that could not be aimed plays on the system default, which is
                // worse than silence only when the user chose a device, and better than no sound.
            }
        }
        finally
        {
            Marshal.FreeHGlobal(holder);
            CoreAudioNative.CoreFoundation.CFRelease(name);
        }
    }

    private void Release()
    {
        var queue = _queue;
        _queue = IntPtr.Zero;

        if (queue != IntPtr.Zero)
        {
            // Disposing the queue releases the buffers it allocated, which is why they are not freed
            // here: the queue owns them until it is gone.
            CoreAudioNative.Queue.AudioQueueDispose(queue, true);
        }
    }
}