using System.Runtime.InteropServices;

namespace Kolvir.Feature.Audio;

/// <summary>
/// One engine handle: create it, start it, schedule ramps, read what its thread did, close it.
/// </summary>
/// <remarks>
/// <para>
/// The lifetime rules are the ABI's and this type's only job is to keep them: the handle owns the
/// render thread until it is destroyed, a worklet must not be uninstalled while that thread can still
/// be inside it, and the <see cref="GCHandle"/> that carries a managed worklet across the boundary
/// must outlive every call the engine can make.
/// </para>
/// <para>
/// That is why <see cref="Dispose"/> stops before it uninstalls. A stop joins the render thread, so
/// afterwards no call can be in flight; uninstalling and freeing the handle in the other order would
/// leave the thread resolving a handle that no longer refers to anything.
/// </para>
/// </remarks>
internal sealed unsafe class KolvirAudioEngine : IDisposable
{
    private readonly uint _framesPerBlock;
    private readonly uint _channels;
    private readonly uint _sampleRate;

    private IntPtr _handle;
    private GCHandle _worklet;

    private KolvirAudioEngine(IntPtr handle, uint sampleRate, uint channels, uint framesPerBlock)
    {
        _handle = handle;
        _sampleRate = sampleRate;
        _channels = channels;
        _framesPerBlock = framesPerBlock;
    }

    /// <summary>
    /// Creates an engine, or returns null when the crate refused the options.
    /// </summary>
    /// <param name="sampleRate">The rate to render at.</param>
    /// <param name="channels">Channels per frame.</param>
    /// <param name="framesPerBlock">Frames per callback: 128 is the graph's quantum.</param>
    /// <param name="device">A <c>Device*</c> constant from <see cref="KolvirAudioAbi"/>.</param>
    internal static KolvirAudioEngine? Create(
        uint sampleRate, uint channels, uint framesPerBlock, uint device)
    {
        var options = new KolvirAudioAbi.EngineOptions
        {
            Size = (uint)Marshal.SizeOf<KolvirAudioAbi.EngineOptions>(),
            SampleRate = sampleRate,
            Channels = channels,
            FramesPerBlock = framesPerBlock,
            Device = device,
        };

        var handle = KolvirAudioAbi.Create(ref options);

        return handle == IntPtr.Zero
            ? null
            : new KolvirAudioEngine(handle, sampleRate, channels, framesPerBlock);
    }

    /// <summary>Schedules a per-frame ramp on one parameter.</summary>
    internal bool SetParamRamp(uint param, float start, float end, uint frames)
    {
        var ramp = new KolvirAudioAbi.ParamRamp
        {
            Size = (uint)Marshal.SizeOf<KolvirAudioAbi.ParamRamp>(),
            Param = param,
            Start = start,
            End = end,
            Frames = frames,
        };

        return KolvirAudioAbi.SetParamRamp(_handle, ref ramp) == 0;
    }

    /// <summary>
    /// Installs a managed worklet, warmed up so the render thread does not pay for the first call.
    /// </summary>
    internal void InstallWorklet(ManagedWorklet worklet)
    {
        ArgumentNullException.ThrowIfNull(worklet);

        if (_worklet.IsAllocated)
        {
            throw new InvalidOperationException("this engine already has a worklet installed");
        }

        // On this thread, before the render thread exists, which is the only place an allocation is
        // free: see ManagedWorklet.WarmUp.
        worklet.WarmUp((int)_framesPerBlock, (int)_channels, (int)_sampleRate);

        _worklet = GCHandle.Alloc(worklet);

        if (KolvirAudioAbi.SetWorklet(_handle, ManagedWorklet.EntryPoint, GCHandle.ToIntPtr(_worklet)) != 0)
        {
            _worklet.Free();
            throw new InvalidOperationException("the engine refused the worklet");
        }
    }

    /// <summary>Starts the render thread. Blocks handed to the device from here on.</summary>
    internal void Start()
    {
        if (KolvirAudioAbi.Start(_handle) != 0)
        {
            throw new InvalidOperationException($"the engine did not start: {LastError()}");
        }
    }

    /// <summary>Stops the render thread and waits for it to leave.</summary>
    internal void Stop() => KolvirAudioAbi.Stop(_handle);

    /// <summary>What the render thread has done so far.</summary>
    internal KolvirAudioAbi.Stats ReadStats()
    {
        var stats = new KolvirAudioAbi.Stats { Size = (uint)Marshal.SizeOf<KolvirAudioAbi.Stats>() };
        KolvirAudioAbi.ReadStats(_handle, ref stats);
        return stats;
    }

    /// <summary>The last failure the engine recorded.</summary>
    internal string LastError()
    {
        var pointer = KolvirAudioAbi.LastError(_handle);
        return pointer == IntPtr.Zero ? "<none>" : Marshal.PtrToStringUTF8(pointer) ?? "<none>";
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_handle == IntPtr.Zero)
        {
            return;
        }

        // Stop first: it joins the render thread, and until it has, a call could still be inside the
        // worklet, holding the handle that the next two lines release.
        KolvirAudioAbi.Stop(_handle);

        if (_worklet.IsAllocated)
        {
            KolvirAudioAbi.SetWorklet(_handle, null, IntPtr.Zero);
            _worklet.Free();
        }

        KolvirAudioAbi.Destroy(_handle);
        _handle = IntPtr.Zero;
    }
}
