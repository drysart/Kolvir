using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kolvir.Feature.Audio;

namespace Kolvir.Audio.Probe;

/// <summary>
/// The C ABI, as the C# side sees it. Every struct here must match the `#[repr(C)]` one in
/// `src/lib.rs`; the engine validates `size` on the way in, so a mismatch shows up as a rejected
/// call rather than as corrupted audio.
/// </summary>
internal static unsafe class NativeAudio
{
    public const uint ParamFrequency = 0;
    public const uint ParamGain = 1;
    public const uint DeviceSystem = 0;
    public const uint DeviceNull = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct EngineOptions
    {
        public uint Size;
        public uint SampleRate;
        public uint Channels;
        public uint FramesPerBlock;
        public uint Device;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ParamRamp
    {
        public uint Size;
        public uint Param;
        public float Start;
        public float End;
        public uint Frames;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Stats
    {
        public uint Size;
        public uint Running;
        public ulong Blocks;
        public ulong Frames;
        public ulong WorkletCalls;
        public ulong RenderAllocs;
        public ulong MaxRenderNs;
        public ulong Overruns;
        public ulong DeviceLatencyUs;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct WorkletCall
    {
        public uint Size;
        public uint Frames;
        public uint Channels;
        public uint SampleRate;
        public float* Samples;
        public uint ParamCount;
        public float** ParamValues;
        public IntPtr UserState;
    }

    private const string Library = "kolvir_audio";

    public static void Load(string path)
    {
        var handle = NativeLibrary.Load(path);
        NativeLibrary.SetDllImportResolver(typeof(NativeAudio).Assembly, (name, _, _) =>
            name == Library ? handle : IntPtr.Zero);
    }

    [DllImport(Library, EntryPoint = "kolvir_audio_abi_version")]
    public static extern uint AbiVersion();

    [DllImport(Library, EntryPoint = "kolvir_engine_create")]
    public static extern IntPtr Create(EngineOptions* options);

    [DllImport(Library, EntryPoint = "kolvir_engine_destroy")]
    public static extern void Destroy(IntPtr engine);

    [DllImport(Library, EntryPoint = "kolvir_engine_start")]
    public static extern int Start(IntPtr engine);

    [DllImport(Library, EntryPoint = "kolvir_engine_stop")]
    public static extern void Stop(IntPtr engine);

    [DllImport(Library, EntryPoint = "kolvir_engine_set_param_ramp")]
    public static extern int SetParamRamp(IntPtr engine, ParamRamp* ramp);

    [DllImport(Library, EntryPoint = "kolvir_engine_stats")]
    public static extern int ReadStats(IntPtr engine, Stats* stats);

    [DllImport(Library, EntryPoint = "kolvir_engine_last_error")]
    public static extern byte* LastError(IntPtr engine);

    [DllImport(Library, EntryPoint = "kolvir_engine_set_worklet")]
    public static extern unsafe int SetWorklet(IntPtr engine, delegate* unmanaged[Cdecl]<WorkletCall*, void> process, IntPtr userState);
}

/// <summary>
/// A managed worklet reached without a <see cref="System.Runtime.InteropServices.GCHandle"/>: one
/// static entry point, no user state, no lookup per call. The shipping binding resolves the worklet
/// through a handle on every block, and this exists to say whether that lookup is what a payload of
/// GC pressure collides with - if this arm stalls as badly, the cost is entering managed code at all.
/// </summary>
internal static unsafe class StaticNoopWorklet
{
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static void Process(NativeAudio.WorkletCall* call)
    {
        var samples = new Span<float>(call->Samples, (int)(call->Frames * call->Channels));
        samples.Clear();
    }
}

/// <summary>
/// A background thread that forces gen2 collections and allocates in between them: the shape of a
/// busy application thread. The render thread of a real app lives beside exactly this.
/// </summary>
internal sealed class Storm : IDisposable
{
    private volatile bool _stop;
    private readonly Thread _thread;
    private long _collections;

    public long Collections => Interlocked.Read(ref _collections);

    public Storm()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "gc storm" };
        _thread.Start();
    }

    private void Loop()
    {
        while (!_stop)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            Interlocked.Increment(ref _collections);

            var churn = new byte[64 * 1024];
            churn[0] = 1;
            GC.KeepAlive(churn);
        }
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join(5_000);
    }
}

/// <summary>
/// A managed render thread of the same shape as <c>RealtimeDriver</c>: a block period, a per-frame
/// DSP loop, and one delegate call per block standing in for <c>AudioWorkletNode</c>. Not the
/// shipping engine, but the same amount of CLR involvement on the thread that holds the deadline.
/// </summary>
internal sealed class ManagedStandIn
{
    private readonly int _channels;
    private readonly int _frames;
    private readonly int _sampleRate;
    private readonly Action<float[], int> _worklet;
    private readonly float[] _buffer;
    private double _phase;

    public long MaxBlockNs { get; private set; }
    public long Blocks { get; private set; }
    public long Overruns { get; private set; }
    public long BlockBudgetNs { get; }

    public ManagedStandIn(int sampleRate, int channels, int frames)
    {
        _sampleRate = sampleRate;
        _channels = channels;
        _frames = frames;
        _buffer = new float[frames * channels];
        _worklet = Process;
        BlockBudgetNs = frames * 1_000_000_000L / sampleRate;
    }

    private void Process(float[] samples, int frames)
    {
        var count = frames * _channels;
        for (var index = 0; index < count; index++)
        {
            samples[index] *= 0.5f;
        }
    }

    public void Run(TimeSpan duration)
    {
        var end = Stopwatch.GetTimestamp() + (long)(duration.TotalSeconds * Stopwatch.Frequency);

        while (Stopwatch.GetTimestamp() < end)
        {
            var started = Stopwatch.GetTimestamp();

            for (var frame = 0; frame < _frames; frame++)
            {
                var sample = (float)Math.Sin(_phase * Math.Tau);
                _phase += 440.0 / _sampleRate;
                if (_phase >= 1.0)
                {
                    _phase -= 1.0;
                }

                var baseIndex = frame * _channels;
                for (var channel = 0; channel < _channels; channel++)
                {
                    _buffer[baseIndex + channel] = sample;
                }
            }

            _worklet(_buffer, _frames);

            var elapsedNs = (Stopwatch.GetTimestamp() - started) * 1_000_000_000L / Stopwatch.Frequency;
            Blocks++;
            if (elapsedNs > MaxBlockNs)
            {
                MaxBlockNs = elapsedNs;
            }

            if (elapsedNs > BlockBudgetNs)
            {
                Overruns++;
            }

            var remainingNs = BlockBudgetNs - elapsedNs;
            if (remainingNs > 0)
            {
                Thread.Sleep(TimeSpan.FromTicks(remainingNs / 100));
            }
        }
    }
}

internal readonly record struct ArmResult(string Arm, long Blocks, long MaxBlockNs, long Overruns, long RenderAllocs, long Collections)
{
    public static ArmResult Failed(string arm) => new(arm, 0, 0, 0, 0, 0);
}

/// <summary>
/// The application's own processing inside the graph: the one node whose code the engine does not
/// own, standing in for a real worklet's DSP.
/// </summary>
internal sealed class ProbeDsp : AudioProcessor
{
    public override TimeSpan TailTime => TimeSpan.Zero;

    public override void Process(in AudioQuantum quantum)
    {
        var output = quantum.GetOutput(0, 0);
        var input = quantum.GetInput(0, 0);

        for (var index = 0; index < output.Length; index++)
        {
            output[index] = MathF.Tanh(input[index]);
        }
    }
}

/// <summary>
/// The smallest possible thing a managed render thread can be asked to do: fill the block with
/// silence, through the same trampoline the graph would arrive through. It exists to separate the
/// cost of entering the CLR from the cost of the graph.
/// </summary>
internal sealed class NoopWorklet : ManagedWorklet
{
    public override void Process(KolvirWorkletCall call) => call.Samples.Clear();
}

/// <summary>
/// The real graph, rendered from the native render thread: a whole block of the graph per worklet
/// call, copied into the block the engine is about to hand the device.
/// </summary>
/// <remarks>
/// This is the arrangement the whole prototype is asking about. The engine's pacing, its thread and
/// its deadline are native; the rendering is the context's graph renderer, so the block still crosses
/// into the CLR once per callback. Whatever the numbers say, they are about that arrangement and no other.
/// </remarks>
internal sealed class GraphWorklet : ManagedWorklet
{
    private readonly IAudioGraphRenderer _renderer;
    private readonly int _quanta;

    public GraphWorklet(IAudioGraphRenderer renderer, int quanta)
    {
        _renderer = renderer;
        _quanta = quanta;
    }

    public override void Process(KolvirWorkletCall call)
    {
        for (var quantum = 0; quantum < _quanta; quantum++)
        {
            _renderer.RenderQuantum();
        }

        var source = _renderer.OutputBlock.Span;
        var destination = MemoryMarshal.AsBytes(call.Samples);

        source[..destination.Length].CopyTo(destination);
    }
}

internal static unsafe class Program
{
    private const int SampleRate = 48_000;
    private const int Channels = 2;
    private const int Frames = 128;

    /// <summary>
    /// One block of the real graph: two 128-frame quanta, which is what a sink is handed. Not the
    /// 128 the stand-in arms use - those measure a thread, these measure the shipping block size.
    /// </summary>
    private const int GraphFrames = AudioGraphConstants.FramesPerQuantum * AudioGraphConstants.QuantaPerBlock;

    private static int Main(string[] args)
    {
        var libraryPath = args.Length > 0
            ? args[0]
            : DefaultLibraryPath();

        if (!File.Exists(libraryPath))
        {
            Console.Error.WriteLine($"no native library at {libraryPath}");
            return 2;
        }

        NativeAudio.Load(libraryPath);

        var abi = NativeAudio.AbiVersion();
        Console.WriteLine($"library          {libraryPath}");
        Console.WriteLine($"abi version      {abi}");
        Console.WriteLine($"struct sizes     options={Marshal.SizeOf<NativeAudio.EngineOptions>()} "
            + $"ramp={Marshal.SizeOf<NativeAudio.ParamRamp>()} stats={Marshal.SizeOf<NativeAudio.Stats>()}");

        if (abi != 1)
        {
            Console.Error.WriteLine("unexpected ABI version");
            return 3;
        }

        var budgetNs = Frames * 1_000_000_000L / SampleRate;
        Console.WriteLine($"block budget     {Frames} frames, {Channels} ch at {SampleRate} Hz = {budgetNs} ns");
        Console.WriteLine($"graph block      {GraphFrames} frames, {Channels} ch at {SampleRate} Hz = {GraphFrames * 1_000_000_000L / SampleRate} ns (two quanta, what a sink is handed)");
        Console.WriteLine();

        var window = TimeSpan.FromSeconds(2);
        var results = new List<ArmResult>();

        // Each arm twice: the first pass of a fresh process pays for cold code and cold pages, and
        // reporting that as the steady-state cost would be wrong in the flattering direction.
        for (var pass = 1; pass <= 2; pass++)
        {
            results.Add(RunNative($"native, calm #{pass}", window, storm: false));
            results.Add(RunNative($"native, storm #{pass}", window, storm: true));
            results.Add(RunManaged($"managed, calm #{pass}", window, storm: false));
            results.Add(RunManaged($"managed, storm #{pass}", window, storm: true));

            // The same graph both times: the shipping renderer, once on a managed driver thread and
            // once called from the native render thread. The difference between these two rows is
            // the whole question.
            results.Add(RunGraphManaged($"graph, calm #{pass}", window, storm: false));
            results.Add(RunGraphManaged($"graph, storm #{pass}", window, storm: true));
            results.Add(RunWorkletRust($"worklet, calm #{pass}", window, storm: false));
            results.Add(RunWorkletRust($"worklet, storm #{pass}", window, storm: true));
            results.Add(RunStaticWorkletRust($"static, calm #{pass}", window, storm: false));
            results.Add(RunStaticWorkletRust($"static, storm #{pass}", window, storm: true));
            results.Add(RunGraphRust($"graph+rust, calm #{pass}", window, storm: false));
            results.Add(RunGraphRust($"graph+rust, storm #{pass}", window, storm: true));
        }

        Console.WriteLine();
        Console.WriteLine($"{"arm",-20}{"blocks",10}{"max block ns",16}{"overruns",11}{"render allocs",15}{"forced GCs",12}");
        foreach (var result in results)
        {
            Console.WriteLine($"{result.Arm,-20}{result.Blocks,10}{result.MaxBlockNs,16}{result.Overruns,11}{result.RenderAllocs,15}{result.Collections,12}");
        }

        return results.Any(static r => r.Blocks == 0) ? 1 : 0;
    }

    private static ArmResult RunNative(string arm, TimeSpan window, bool storm)
    {
        var options = new NativeAudio.EngineOptions
        {
            Size = (uint)Marshal.SizeOf<NativeAudio.EngineOptions>(),
            SampleRate = SampleRate,
            Channels = Channels,
            FramesPerBlock = Frames,
            Device = NativeAudio.DeviceNull,
        };

        var engine = NativeAudio.Create(&options);
        if (engine == IntPtr.Zero)
        {
            Console.Error.WriteLine($"{arm}: the engine rejected its options");
            return ArmResult.Failed(arm);
        }

        try
        {
            var gain = new NativeAudio.ParamRamp
            {
                Size = (uint)Marshal.SizeOf<NativeAudio.ParamRamp>(),
                Param = NativeAudio.ParamGain,
                Start = 1.0f,
                End = 1.0f,
                Frames = 1,
            };

            if (NativeAudio.SetParamRamp(engine, &gain) != 0)
            {
                Console.Error.WriteLine($"{arm}: the engine rejected the gain ramp");
                return ArmResult.Failed(arm);
            }

            var started = NativeAudio.Start(engine);
            if (started != 0)
            {
                Console.Error.WriteLine($"{arm}: start failed with {started}: {LastError(engine)}");
                return ArmResult.Failed(arm);
            }

            var collections = 0L;
            if (storm)
            {
                var gcs = new Storm();
                Thread.Sleep(window);
                collections = gcs.Collections;
                gcs.Dispose();
            }
            else
            {
                Thread.Sleep(window);
            }

            NativeAudio.Stop(engine);

            var stats = new NativeAudio.Stats { Size = (uint)Marshal.SizeOf<NativeAudio.Stats>() };
            if (NativeAudio.ReadStats(engine, &stats) != 0)
            {
                Console.Error.WriteLine($"{arm}: the engine rejected the stats struct");
                return ArmResult.Failed(arm);
            }

            return new ArmResult(arm, (long)stats.Blocks, (long)stats.MaxRenderNs, (long)stats.Overruns, (long)stats.RenderAllocs, collections);
        }
        finally
        {
            NativeAudio.Destroy(engine);
        }
    }

    private static ArmResult RunManaged(string arm, TimeSpan window, bool storm)
    {
        var standIn = new ManagedStandIn(SampleRate, Channels, Frames);
        var collections = 0L;

        if (storm)
        {
            var gcs = new Storm();
            standIn.Run(window);
            collections = gcs.Collections;
            gcs.Dispose();
        }
        else
        {
            standIn.Run(window);
        }

        return new ArmResult(arm, standIn.Blocks, standIn.MaxBlockNs, standIn.Overruns, 0, collections);
    }

    /// <summary>
    /// A representative graph: four filtered oscillators into a gain, an application worklet and the
    /// destination. Both graph arms render this same one, so the only difference between them is
    /// which thread does the rendering.
    /// </summary>
    private static (AudioContext Context, RealtimeDriver Driver) BuildGraph()
    {
        RealtimeDriver? driver = null;

        var context = new AudioContext(
            new AudioContextOptions { SampleRate = SampleRate, ChannelCount = Channels },
            created => driver = new RealtimeDriver(
                created,
                manual: true,
                () => new NullSink(created.SampleRate, created.ChannelCount, paced: false)));

        var mix = new GainNode(context);
        mix.Gain.Value = 0.25f;

        for (var voice = 0; voice < 4; voice++)
        {
            var oscillator = new OscillatorNode(context);
            oscillator.Frequency.Value = 110f * (voice + 1);
            oscillator.Start();

            var filter = new BiquadFilterNode(context);
            filter.Frequency.Value = 1200f;
            filter.Q.Value = 0.7f;

            oscillator.Connect(filter).Connect(mix);
        }

        var application = new AudioWorkletNode<ProbeDsp>(context, static () => new ProbeDsp());
        mix.Connect(application).Connect(context.Destination);

        // The first resume is what builds the renderer and drains the commands the connections
        // queued; both arms start from a graph that is already live.
        context.ResumeAsync().GetAwaiter().GetResult();

        return (context, driver!);
    }

    /// <summary>
    /// The shipping path: the real driver, rendering the real graph, on a thread of its own, paced at
    /// the block cadence a device would impose. The render is measured on its own, so the pacing wait
    /// is not in the number.
    /// </summary>
    /// <remarks>
    /// The pacing is a spin rather than a sleep because Windows rounds a sleep up to its 15.6 ms timer
    /// granularity, which would make this arm produce 128 samples of a cadence no device has while the
    /// native arm produced 375 of the real one. A busy wait for the remainder of a 5.33 ms block, on a
    /// thread that has nothing else to do, is the cheaper inaccuracy.
    /// </remarks>
    private static ArmResult RunGraphManaged(string arm, TimeSpan window, bool storm)
    {
        var (context, driver) = BuildGraph();

        try
        {
            var blockBudgetNs = GraphFrames * 1_000_000_000L / SampleRate;
            var ticksPerBlock = Stopwatch.Frequency * (long)GraphFrames / SampleRate;
            long blocks = 0, max = 0, overruns = 0;

            var gcs = storm ? new Storm() : null;
            var end = Stopwatch.GetTimestamp() + (long)(window.TotalSeconds * Stopwatch.Frequency);
            var deadline = Stopwatch.GetTimestamp();

            while (deadline < end)
            {
                var started = Stopwatch.GetTimestamp();
                driver.RenderBlock();
                var elapsed = (Stopwatch.GetTimestamp() - started) * 1_000_000_000L / Stopwatch.Frequency;

                blocks++;
                if (elapsed > max)
                {
                    max = elapsed;
                }

                if (elapsed > blockBudgetNs)
                {
                    overruns++;
                }

                deadline += ticksPerBlock;

                while (Stopwatch.GetTimestamp() < deadline)
                {
                    Thread.SpinWait(64);
                }
            }

            var collections = gcs?.Collections ?? 0;
            gcs?.Dispose();

            return new ArmResult(arm, blocks, max, overruns, 0, collections);
        }
        finally
        {
            context.Dispose();
        }
    }

    /// <summary>
    /// The arrangement this prototype exists to price: the native engine owns the thread, the pacing
    /// and the deadline, and calls the managed graph once per block to fill it. The engine's own
    /// stats report the block it measured, so this is the number a device would see.
    /// </summary>
    private static ArmResult RunGraphRust(string arm, TimeSpan window, bool storm)
    {
        var (context, _) = BuildGraph();

        try
        {
            using var engine = KolvirAudioEngine.Create(SampleRate, Channels, GraphFrames, KolvirAudioAbi.DeviceNull);

            if (engine is null)
            {
                Console.Error.WriteLine($"{arm}: the engine rejected its options");
                return ArmResult.Failed(arm);
            }

            engine.InstallWorklet(new GraphWorklet(context.Renderer, AudioGraphConstants.QuantaPerBlock));
            engine.Start();

            var gcs = storm ? new Storm() : null;
            Thread.Sleep(window);
            engine.Stop();

            var collections = gcs?.Collections ?? 0;
            gcs?.Dispose();

            var stats = engine.ReadStats();

            return new ArmResult(arm, (long)stats.Blocks, (long)stats.MaxRenderNs, (long)stats.Overruns, (long)stats.RenderAllocs, collections);
        }
        finally
        {
            context.Dispose();
        }
    }

    /// <summary>
    /// The native thread with a managed worklet and no graph behind it: one CLR entry per block and
    /// nothing else. Between this arm and the one above it, the difference is the graph; between this
    /// arm and the native one, the difference is the CLR.
    /// </summary>
    private static ArmResult RunWorkletRust(string arm, TimeSpan window, bool storm)
    {
        using var engine = KolvirAudioEngine.Create(SampleRate, Channels, GraphFrames, KolvirAudioAbi.DeviceNull);

        if (engine is null)
        {
            Console.Error.WriteLine($"{arm}: the engine rejected its options");
            return ArmResult.Failed(arm);
        }

        engine.InstallWorklet(new NoopWorklet());
        engine.Start();

        var gcs = storm ? new Storm() : null;
        Thread.Sleep(window);
        engine.Stop();

        var collections = gcs?.Collections ?? 0;
        gcs?.Dispose();

        var stats = engine.ReadStats();

        return new ArmResult(arm, (long)stats.Blocks, (long)stats.MaxRenderNs, (long)stats.Overruns, (long)stats.RenderAllocs, collections);
    }

    private static unsafe ArmResult RunStaticWorkletRust(string arm, TimeSpan window, bool storm)
    {
        var options = new NativeAudio.EngineOptions
        {
            Size = (uint)Marshal.SizeOf<NativeAudio.EngineOptions>(),
            SampleRate = SampleRate,
            Channels = Channels,
            FramesPerBlock = GraphFrames,
            Device = NativeAudio.DeviceNull,
        };

        var engine = NativeAudio.Create(&options);
        if (engine == IntPtr.Zero)
        {
            Console.Error.WriteLine($"{arm}: the engine rejected its options");
            return ArmResult.Failed(arm);
        }

        try
        {
            if (NativeAudio.SetWorklet(engine, &StaticNoopWorklet.Process, IntPtr.Zero) != 0)
            {
                Console.Error.WriteLine($"{arm}: the engine refused the worklet");
                return ArmResult.Failed(arm);
            }

            if (NativeAudio.Start(engine) != 0)
            {
                Console.Error.WriteLine($"{arm}: start failed: {LastError(engine)}");
                return ArmResult.Failed(arm);
            }

            var gcs = storm ? new Storm() : null;
            Thread.Sleep(window);
            NativeAudio.Stop(engine);

            var collections = gcs?.Collections ?? 0;
            gcs?.Dispose();

            var stats = new NativeAudio.Stats { Size = (uint)Marshal.SizeOf<NativeAudio.Stats>() };
            if (NativeAudio.ReadStats(engine, &stats) != 0)
            {
                Console.Error.WriteLine($"{arm}: the engine rejected the stats struct");
                return ArmResult.Failed(arm);
            }

            return new ArmResult(arm, (long)stats.Blocks, (long)stats.MaxRenderNs, (long)stats.Overruns, (long)stats.RenderAllocs, collections);
        }
        finally
        {
            NativeAudio.Destroy(engine);
        }
    }

    private static string DefaultLibraryPath()
    {
        // cargo names the artifact per platform, and the feature's build assets copy that name beside
        // this executable. Looking for all three keeps the probe runnable wherever it was built.
        string[] names = ["kolvir_audio.dll", "libkolvir_audio.dylib", "libkolvir_audio.so"];

        foreach (var name in names)
        {
            var candidate = Path.Combine(AppContext.BaseDirectory, name);

            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(AppContext.BaseDirectory, names[0]);
    }

    private static string LastError(IntPtr engine)
    {
        var pointer = NativeAudio.LastError(engine);
        return pointer is null ? "<none>" : Marshal.PtrToStringUTF8((IntPtr)pointer) ?? "<none>";
    }
}
