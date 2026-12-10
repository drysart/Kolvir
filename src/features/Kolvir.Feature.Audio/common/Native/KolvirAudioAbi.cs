using System.Runtime.InteropServices;

namespace Kolvir.Feature.Audio;

/// <summary>
/// The C ABI the Rust render thread exposes, as C# sees it.
/// </summary>
/// <remarks>
/// <para>
/// Every struct here is a <c>#[repr(C)]</c> struct in <c>native/kolvir-audio/src/lib.rs</c> and the
/// field order is the ABI, not a preference. The two sides agree on more than the order: each struct
/// begins with a <c>size</c> field that the engine validates on the way in, so a caller built against
/// a newer header is refused rather than read past the end of its own struct. The crate's own suite
/// pins the same sizes by hand for the other half of that agreement.
/// </para>
/// <para>
/// The import name is <c>kolvir_audio</c> on every platform even though the file is not: the loader
/// probes <c>kolvir_audio.dll</c>, <c>libkolvir_audio.dylib</c> and <c>libkolvir_audio.so</c> from
/// that one name, which is why <see cref="KolvirAudioNative"/> exists rather than a name here that
/// varies by platform.
/// </para>
/// </remarks>
internal static class KolvirAudioAbi
{
    /// <summary>The name every <see cref="DllImportAttribute"/> asks for, without a platform suffix.</summary>
    internal const string Library = "kolvir_audio";

    /// <summary>Parameter indices, matching <c>PARAM_*</c> in the crate.</summary>
    internal const uint ParamFrequency = 0;

    internal const uint ParamGain = 1;

    /// <summary>Which sink the engine renders into.</summary>
    internal const uint DeviceSystem = 0;

    internal const uint DeviceNull = 1;

    [StructLayout(LayoutKind.Sequential)]
    internal struct EngineOptions
    {
        public uint Size;
        public uint SampleRate;
        public uint Channels;
        public uint FramesPerBlock;
        public uint Device;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ParamRamp
    {
        public uint Size;
        public uint Param;
        public float Start;
        public float End;
        public uint Frames;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Stats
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

    /// <summary>
    /// What a worklet is handed for one block: the interleaved samples to edit in place, and the
    /// value every parameter holds at each frame.
    /// </summary>
    /// <remarks>
    /// The parameter values are the engine's, not the caller's: it runs the ramp arithmetic per frame
    /// and hands over the result, which is what makes automation sample-accurate without a worklet
    /// reimplementing a ramp. The pointers are valid for the duration of the call and no longer.
    /// </remarks>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct WorkletCall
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

    [DllImport(Library, EntryPoint = "kolvir_audio_abi_version", ExactSpelling = true)]
    internal static extern uint Version();

    [DllImport(Library, EntryPoint = "kolvir_engine_create", ExactSpelling = true)]
    internal static extern IntPtr Create(ref EngineOptions options);

    [DllImport(Library, EntryPoint = "kolvir_engine_destroy", ExactSpelling = true)]
    internal static extern void Destroy(IntPtr engine);

    [DllImport(Library, EntryPoint = "kolvir_engine_start", ExactSpelling = true)]
    internal static extern int Start(IntPtr engine);

    [DllImport(Library, EntryPoint = "kolvir_engine_stop", ExactSpelling = true)]
    internal static extern void Stop(IntPtr engine);

    [DllImport(Library, EntryPoint = "kolvir_engine_set_param_ramp", ExactSpelling = true)]
    internal static extern int SetParamRamp(IntPtr engine, ref ParamRamp ramp);

    [DllImport(Library, EntryPoint = "kolvir_engine_stats", ExactSpelling = true)]
    internal static extern int ReadStats(IntPtr engine, ref Stats stats);

    /// <summary>Installs the worklet, or uninstalls it when <paramref name="process"/> is null.</summary>
    [DllImport(Library, EntryPoint = "kolvir_engine_set_worklet", ExactSpelling = true)]
    internal static extern unsafe int SetWorklet(
        IntPtr engine,
        delegate* unmanaged[Cdecl]<WorkletCall*, void> process,
        IntPtr userState);

    [DllImport(Library, EntryPoint = "kolvir_engine_last_error", ExactSpelling = true)]
    internal static extern IntPtr LastError(IntPtr engine);

    // The graph, which is slice S0 of dev-docs/NATIVE-AUDIO-PORT-SCOPE.md: the walk, the port planes,
    // the parameter resolution, and two of the eighteen nodes. Nodes are named by index rather than by
    // pointer because a graph's node list grows, and a pointer into it would be a stale copy after the
    // first add - an index is also what an edge is, so the two spellings agree.

    /// <summary>Which node to add, matching <c>KOLVIR_NODE_*</c> in the crate.</summary>
    internal const uint NodeGain = 0;

    internal const uint NodeConstant = 1;

    internal const uint NodeBiquad = 2;

    internal const uint NodeSplitter = 3;

    internal const uint NodeMerger = 4;

    internal const uint NodePanner = 5;

    /// <summary>A delay line whose length is a construction argument rather than a constant.</summary>
    internal const uint NodeDelay = 6;

    /// <summary>A filter whose coefficients arrive with the node rather than in a command.</summary>
    internal const uint NodeIir = 7;

    /// <summary>A transfer curve the caller may replace while the graph runs.</summary>
    internal const uint NodeWaveShaper = 8;

    /// <summary>Five k-rate parameters and an algorithm that is ours rather than the specification's.</summary>
    internal const uint NodeCompressor = 9;

    /// <summary>No input, a buffer that arrives with the node, and a clock.</summary>
    internal const uint NodeBufferSource = 10;

    /// <summary>No input, band-limited tables the caller chooses, and the same clock.</summary>
    internal const uint NodeOscillator = 11;

    /// <summary>One input, one output, and an impulse response that arrives with the node.</summary>
    internal const uint NodeConvolver = 12;

    /// <summary>One input, one output, and a ring a caller reads between quanta.</summary>
    internal const uint NodeAnalyser = 13;

    /// <summary>The application's own processing, called back with its own ports and parameters.</summary>
    internal const uint NodeWorklet = 14;

    /// <summary>No input, and a ring the caller refills from a decoder on another thread.</summary>
    internal const uint NodeStreamSource = 15;

    /// <summary>A parameter recomputed for every frame, which is the sample-accurate one.</summary>
    internal const uint AutomationRateA = 0;

    /// <summary>A parameter recomputed once a quantum.</summary>
    internal const uint AutomationRateK = 1;

    /// <summary>The smallest transform an analyser accepts, as the crate's own bound.</summary>
    internal const uint AnalyserMinFftSize = 32;

    /// <summary>The largest, which is also the most frames its ring keeps.</summary>
    internal const uint AnalyserMaxFftSize = 32768;

    /// <summary>
    /// The four standard waveforms, by the managed <see cref="OscillatorType"/>'s own values. That
    /// they agree is asserted by a test rather than assumed, because an enum's order is not an ABI.
    /// </summary>
    internal const uint WaveSine = 0;

    internal const uint WaveSquare = 1;

    internal const uint WaveSawtooth = 2;

    internal const uint WaveTriangle = 3;

    /// <summary>How a node decides its own width, matching <c>ChannelCountMode</c> in the crate.</summary>
    internal const uint ChannelModeMax = 0;

    internal const uint ChannelModeClampedMax = 1;

    internal const uint ChannelModeExplicit = 2;

    /// <summary>How a node mixes widths that differ, matching <c>Interpretation</c> in the crate.</summary>
    internal const uint InterpretationSpeakers = 0;

    internal const uint InterpretationDiscrete = 1;

    /// <summary>The destination's index in every graph.</summary>
    internal const int GraphDestination = 0;

    /// <summary>Both ported nodes' only parameter: gain, and offset.</summary>
    internal const uint NodeParam = 0;

    /// <summary>The biquad's parameters, in the order its node declares them.</summary>
    internal const uint FilterFrequency = 0;

    internal const uint FilterDetune = 1;

    internal const uint FilterQ = 2;

    internal const uint FilterGain = 3;

    /// <summary>
    /// The eight responses, by the managed <see cref="BiquadFilterType"/>'s own values. That they agree
    /// is asserted by a test rather than assumed, because an enum's order is not an ABI.
    /// </summary>
    internal const uint FilterLowpass = 0;

    internal const uint FilterHighpass = 1;

    internal const uint FilterBandpass = 2;

    internal const uint FilterLowshelf = 3;

    internal const uint FilterHighshelf = 4;

    internal const uint FilterPeaking = 5;

    internal const uint FilterNotch = 6;

    internal const uint FilterAllpass = 7;

    [StructLayout(LayoutKind.Sequential)]
    internal struct GraphOptions
    {
        public uint Size;
        public uint SampleRate;
        public uint Channels;

        /// <summary>How many nodes the graph may ever hold. Zero asks the crate for its default.</summary>
        public uint NodeCapacity;
    }

    /// <summary>What a processor declared about one of its parameters, as the crate copies it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct WorkletParam
    {
        public float DefaultValue;
        public float MinValue;
        public float MaxValue;

        /// <summary>Zero for <see cref="AutomationRateA"/>, one for <see cref="AutomationRateK"/>.</summary>
        public uint AutomationRate;
    }

    /// <summary>
    /// One quantum as a worklet sees it: `kolvir_graph_worklet_call_v1` in the crate.
    /// </summary>
    /// <remarks>
    /// The plane pointers are the node's own arena, port-major and channel-minor with
    /// <see cref="AudioGraphConstants.MaxChannelsPerPort"/> planes per port, which is exactly the
    /// layout <see cref="AudioQuantum"/> indexes - so a managed processor is handed the same view of a
    /// native node that it is handed of a managed one.
    /// </remarks>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct GraphWorkletCall
    {
        public uint Size;
        public uint Frames;
        public uint SampleRate;
        public uint InputCount;
        public uint OutputCount;
        public float** Inputs;
        public float** Outputs;
        public uint* InputChannels;
        public uint* OutputChannels;
        public uint ParamCount;
        public float** ParamValues;
        public IntPtr UserState;
    }

    [DllImport(Library, EntryPoint = "kolvir_graph_create", ExactSpelling = true)]
    internal static extern IntPtr CreateGraph(ref GraphOptions options);

    [DllImport(Library, EntryPoint = "kolvir_graph_destroy", ExactSpelling = true)]
    internal static extern void DestroyGraph(IntPtr graph);

    /// <summary>
    /// The application thread's half of the graph: everything that changes it takes this, and only
    /// rendering takes the graph. The two are separate allocations in the crate, which is what makes
    /// mutating a graph that is rendering sound rather than a race.
    /// </summary>
    [DllImport(Library, EntryPoint = "kolvir_graph_control", ExactSpelling = true)]
    internal static extern IntPtr GraphControl(IntPtr graph);

    [DllImport(Library, EntryPoint = "kolvir_graph_add_node", ExactSpelling = true)]
    internal static extern int AddNode(IntPtr control, uint kind, uint width, float maxDelay);

    [DllImport(Library, EntryPoint = "kolvir_graph_add_iir", ExactSpelling = true)]
    internal static extern int AddIir(
        IntPtr control,
        double[] feedforward,
        uint feedforwardCount,
        double[] feedback,
        uint feedbackCount);

    [DllImport(Library, EntryPoint = "kolvir_node_set_curve", ExactSpelling = true)]
    internal static extern int SetCurve(IntPtr control, int node, float[] curve, uint length);

    [DllImport(Library, EntryPoint = "kolvir_graph_add_buffer_source", ExactSpelling = true)]
    internal static extern int AddBufferSource(
        IntPtr control,
        uint channels,
        uint frames,
        uint sampleRate,
        float[] samples);

    [DllImport(Library, EntryPoint = "kolvir_graph_add_oscillator", ExactSpelling = true)]
    internal static extern int AddOscillator(IntPtr control, uint waveform);

    [DllImport(Library, EntryPoint = "kolvir_graph_add_convolver", ExactSpelling = true)]
    internal static extern int AddConvolver(
        IntPtr control,
        uint channels,
        uint frames,
        uint sampleRate,
        float[] samples,
        uint normalize);

    [DllImport(Library, EntryPoint = "kolvir_node_set_impulse", ExactSpelling = true)]
    internal static extern int SetImpulse(
        IntPtr control,
        int node,
        uint channels,
        uint frames,
        uint sampleRate,
        float[] samples,
        uint normalize);

    [DllImport(Library, EntryPoint = "kolvir_node_clear_impulse", ExactSpelling = true)]
    internal static extern int ClearImpulse(IntPtr control, int node);

    [DllImport(Library, EntryPoint = "kolvir_node_set_oscillator_wave", ExactSpelling = true)]
    internal static extern int SetOscillatorWave(IntPtr control, int node, uint waveform);

    [DllImport(Library, EntryPoint = "kolvir_node_set_periodic_wave", ExactSpelling = true)]
    internal static extern int SetPeriodicWave(
        IntPtr control,
        int node,
        float[] real,
        float[] imag,
        uint length,
        uint normalize);

    [DllImport(Library, EntryPoint = "kolvir_graph_add_analyser", ExactSpelling = true)]
    internal static extern int AddAnalyser(IntPtr control, uint size);

    [DllImport(Library, EntryPoint = "kolvir_node_set_analyser_size", ExactSpelling = true)]
    internal static extern int SetAnalyserSize(IntPtr control, int node, uint size);

    [DllImport(Library, EntryPoint = "kolvir_node_set_analyser_smoothing", ExactSpelling = true)]
    internal static extern int SetAnalyserSmoothing(IntPtr control, int node, double smoothing);

    [DllImport(Library, EntryPoint = "kolvir_node_set_analyser_decibels", ExactSpelling = true)]
    internal static extern int SetAnalyserDecibels(IntPtr control, int node, double min, double max);

    [DllImport(Library, EntryPoint = "kolvir_node_analyser_time_domain", ExactSpelling = true)]
    internal static extern int AnalyserTimeDomain(IntPtr graph, int node, float[] destination, uint length);

    [DllImport(Library, EntryPoint = "kolvir_node_analyser_byte_time_domain", ExactSpelling = true)]
    internal static extern int AnalyserByteTimeDomain(IntPtr graph, int node, byte[] destination, uint length);

    [DllImport(Library, EntryPoint = "kolvir_node_analyser_frequency_data", ExactSpelling = true)]
    internal static extern int AnalyserFrequencyData(IntPtr graph, int node, float[] destination, uint length);

    [DllImport(Library, EntryPoint = "kolvir_node_analyser_byte_frequency_data", ExactSpelling = true)]
    internal static extern int AnalyserByteFrequencyData(IntPtr graph, int node, byte[] destination, uint length);

    [DllImport(Library, EntryPoint = "kolvir_graph_add_worklet", ExactSpelling = true)]
    internal static extern unsafe int AddWorklet(
        IntPtr control,
        delegate* unmanaged[Cdecl]<GraphWorkletCall*, void> process,
        IntPtr userState,
        uint inputPorts,
        uint outputPorts,
        uint paramCount,
        WorkletParam[] parameters);

    [DllImport(Library, EntryPoint = "kolvir_graph_add_stream_source", ExactSpelling = true)]
    internal static extern int AddStreamSource(
        IntPtr control,
        uint channels,
        uint sourceRate,
        long loopFrames,
        uint looping);

    [DllImport(Library, EntryPoint = "kolvir_node_stream_write", ExactSpelling = true)]
    internal static extern int StreamWrite(IntPtr graph, int node, float[] samples, uint frames);

    [DllImport(Library, EntryPoint = "kolvir_node_stream_free_frames", ExactSpelling = true)]
    internal static extern long StreamFreeFrames(IntPtr graph, int node);

    [DllImport(Library, EntryPoint = "kolvir_node_stream_available_frames", ExactSpelling = true)]
    internal static extern long StreamAvailableFrames(IntPtr graph, int node);

    [DllImport(Library, EntryPoint = "kolvir_node_stream_capacity_frames", ExactSpelling = true)]
    internal static extern long StreamCapacityFrames(IntPtr graph, int node);

    [DllImport(Library, EntryPoint = "kolvir_node_stream_start", ExactSpelling = true)]
    internal static extern int StreamStart(IntPtr graph, int node, double when);

    [DllImport(Library, EntryPoint = "kolvir_node_stream_stop", ExactSpelling = true)]
    internal static extern int StreamStop(IntPtr graph, int node, double when);

    [DllImport(Library, EntryPoint = "kolvir_node_stream_resume", ExactSpelling = true)]
    internal static extern int StreamResume(IntPtr graph, int node);

    [DllImport(Library, EntryPoint = "kolvir_node_stream_set_paused", ExactSpelling = true)]
    internal static extern int StreamSetPaused(IntPtr graph, int node, uint paused);

    [DllImport(Library, EntryPoint = "kolvir_node_stream_set_loop", ExactSpelling = true)]
    internal static extern int StreamSetLoop(IntPtr graph, int node, uint looping);

    [DllImport(Library, EntryPoint = "kolvir_node_stream_seek", ExactSpelling = true)]
    internal static extern int StreamSeek(IntPtr graph, int node, long frame);

    [DllImport(Library, EntryPoint = "kolvir_node_stream_finish_seek", ExactSpelling = true)]
    internal static extern int StreamFinishSeek(IntPtr graph, int node, long frame);

    [DllImport(Library, EntryPoint = "kolvir_node_stream_mark_input_ended", ExactSpelling = true)]
    internal static extern int StreamMarkInputEnded(IntPtr graph, int node);

    [DllImport(Library, EntryPoint = "kolvir_node_stream_fault", ExactSpelling = true)]
    internal static extern int StreamFault(IntPtr graph, int node);

    [DllImport(Library, EntryPoint = "kolvir_node_stream_wrapped", ExactSpelling = true)]
    internal static extern int StreamWrapped(IntPtr graph, int node);

    [DllImport(Library, EntryPoint = "kolvir_node_stream_wants_wrap", ExactSpelling = true)]
    internal static extern int StreamWantsWrap(IntPtr graph, int node);

    [DllImport(Library, EntryPoint = "kolvir_node_stream_frames_played", ExactSpelling = true)]
    internal static extern long StreamFramesPlayed(IntPtr graph, int node);

    [DllImport(Library, EntryPoint = "kolvir_node_stream_underruns", ExactSpelling = true)]
    internal static extern long StreamUnderruns(IntPtr graph, int node);

    [DllImport(Library, EntryPoint = "kolvir_node_stream_wraps", ExactSpelling = true)]
    internal static extern long StreamWraps(IntPtr graph, int node);

    [DllImport(Library, EntryPoint = "kolvir_node_stream_buffering", ExactSpelling = true)]
    internal static extern int StreamBuffering(IntPtr graph, int node);

    [DllImport(Library, EntryPoint = "kolvir_graph_retire_node", ExactSpelling = true)]
    internal static extern int RetireNode(IntPtr control, int node);

    [DllImport(Library, EntryPoint = "kolvir_node_start_source", ExactSpelling = true)]
    internal static extern int StartSource(IntPtr control, int node, double when, double offset, double duration);

    [DllImport(Library, EntryPoint = "kolvir_node_stop_source", ExactSpelling = true)]
    internal static extern int StopSource(IntPtr control, int node, double when);

    [DllImport(Library, EntryPoint = "kolvir_node_set_loop", ExactSpelling = true)]
    internal static extern int SetLoop(IntPtr control, int node, uint enabled);

    [DllImport(Library, EntryPoint = "kolvir_node_set_loop_points", ExactSpelling = true)]
    internal static extern int SetLoopPoints(IntPtr control, int node, double start, double end);

    [DllImport(Library, EntryPoint = "kolvir_graph_ended", ExactSpelling = true)]
    internal static extern ulong Ended(IntPtr graph);

    [DllImport(Library, EntryPoint = "kolvir_node_take_ended", ExactSpelling = true)]
    internal static extern int TakeEnded(IntPtr graph, int node);

    [DllImport(Library, EntryPoint = "kolvir_node_reduction", ExactSpelling = true)]
    internal static extern float Reduction(IntPtr graph, int node);

    [DllImport(Library, EntryPoint = "kolvir_node_iir_faulted", ExactSpelling = true)]
    internal static extern uint IirFaulted(IntPtr graph, int node);

    [DllImport(Library, EntryPoint = "kolvir_wavetable_table_size", ExactSpelling = true)]
    internal static extern uint WaveTableSize();

    [DllImport(Library, EntryPoint = "kolvir_wavetable_bands", ExactSpelling = true)]
    internal static extern uint WaveTableBands();

    [DllImport(Library, EntryPoint = "kolvir_wavetable_create", ExactSpelling = true)]
    internal static extern IntPtr WaveTableCreate(uint sampleRate, uint waveform);

    [DllImport(Library, EntryPoint = "kolvir_wavetable_destroy", ExactSpelling = true)]
    internal static extern void WaveTableDestroy(IntPtr bank);

    [DllImport(Library, EntryPoint = "kolvir_wavetable_highest", ExactSpelling = true)]
    internal static extern int WaveTableHighest(IntPtr bank);

    [DllImport(Library, EntryPoint = "kolvir_wavetable_table", ExactSpelling = true)]
    internal static extern IntPtr WaveTable(IntPtr bank, uint band);

    [DllImport(Library, EntryPoint = "kolvir_wavetable_band_for", ExactSpelling = true)]
    internal static extern int WaveTableBandFor(IntPtr bank, double frequency);

    [DllImport(Library, EntryPoint = "kolvir_wavetable_read", ExactSpelling = true)]
    internal static extern float WaveTableRead(IntPtr bank, int band, double phase);

    [DllImport(Library, EntryPoint = "kolvir_fft_create", ExactSpelling = true)]
    internal static extern IntPtr FftCreate(uint size);

    [DllImport(Library, EntryPoint = "kolvir_fft_destroy", ExactSpelling = true)]
    internal static extern void FftDestroy(IntPtr fft);

    [DllImport(Library, EntryPoint = "kolvir_fft_size", ExactSpelling = true)]
    internal static extern uint FftSize(IntPtr fft);

    [DllImport(Library, EntryPoint = "kolvir_fft_forward", ExactSpelling = true)]
    internal static extern int FftForward(IntPtr fft, float[] real, float[] imaginary, uint size);

    [DllImport(Library, EntryPoint = "kolvir_fft_inverse", ExactSpelling = true)]
    internal static extern int FftInverse(IntPtr fft, float[] real, float[] imaginary, uint size);

    [DllImport(Library, EntryPoint = "kolvir_graph_connect", ExactSpelling = true)]
    internal static extern int ConnectNodes(
        IntPtr control,
        int source,
        int sourcePort,
        int destination,
        int destinationPort);

    [DllImport(Library, EntryPoint = "kolvir_graph_disconnect", ExactSpelling = true)]
    internal static extern int DisconnectNodes(
        IntPtr control,
        int source,
        int sourcePort,
        int destination,
        int destinationPort);

    [DllImport(Library, EntryPoint = "kolvir_node_set_channel_count", ExactSpelling = true)]
    internal static extern int SetChannelCount(IntPtr control, int node, uint mode, uint count);

    [DllImport(Library, EntryPoint = "kolvir_node_set_interpretation", ExactSpelling = true)]
    internal static extern int SetInterpretation(IntPtr control, int node, uint interpretation);

    [DllImport(Library, EntryPoint = "kolvir_node_set_value", ExactSpelling = true)]
    internal static extern int SetParamValue(IntPtr control, int node, uint param, float value);

    [DllImport(Library, EntryPoint = "kolvir_node_set_value_at_time", ExactSpelling = true)]
    internal static extern int SetParamValueAtTime(IntPtr control, int node, uint param, float value, double time);

    [DllImport(Library, EntryPoint = "kolvir_node_linear_ramp_to_value_at_time", ExactSpelling = true)]
    internal static extern int RampParamToValueAtTime(IntPtr control, int node, uint param, float value, double time);

    [DllImport(Library, EntryPoint = "kolvir_node_set_target_at_time", ExactSpelling = true)]
    internal static extern int ParamSetTargetAtTime(
        IntPtr control,
        int node,
        uint param,
        float value,
        double time,
        double timeConstant);

    [DllImport(Library, EntryPoint = "kolvir_node_exponential_ramp_to_value_at_time", ExactSpelling = true)]
    internal static extern int ExponentialRampParamToValueAtTime(
        IntPtr control,
        int node,
        uint param,
        float value,
        double time);

    [DllImport(Library, EntryPoint = "kolvir_node_cancel_scheduled_values", ExactSpelling = true)]
    internal static extern int CancelParamValues(IntPtr control, int node, uint param, double time);

    [DllImport(Library, EntryPoint = "kolvir_node_cancel_and_hold", ExactSpelling = true)]
    internal static extern int CancelParamAndHold(IntPtr control, int node, uint param, double time);

    [DllImport(Library, EntryPoint = "kolvir_node_set_value_curve", ExactSpelling = true)]
    internal static extern unsafe int ParamSetValueCurve(
        IntPtr control,
        int node,
        uint param,
        float* samples,
        uint count,
        double time,
        double duration);

    [DllImport(Library, EntryPoint = "kolvir_graph_render", ExactSpelling = true)]
    internal static extern unsafe int RenderGraph(IntPtr graph, float* output, uint frames);

    [DllImport(Library, EntryPoint = "kolvir_graph_channels", ExactSpelling = true)]
    internal static extern uint GraphChannelCount(IntPtr graph);

    [DllImport(Library, EntryPoint = "kolvir_node_set_filter_type", ExactSpelling = true)]
    internal static extern int SetFilterType(IntPtr control, int node, uint filterType);

    /// <summary>Commands the queue refused because it was full. A topology command dropped is a missing edge.</summary>
    [DllImport(Library, EntryPoint = "kolvir_graph_dropped_commands", ExactSpelling = true)]
    internal static extern ulong DroppedCommands(IntPtr control);

    /// <summary>Commands waiting for the next quantum boundary.</summary>
    [DllImport(Library, EntryPoint = "kolvir_graph_pending_commands", ExactSpelling = true)]
    internal static extern uint PendingCommands(IntPtr control);

    /// <summary>Commands the render thread could not apply, such as one naming a node that is gone.</summary>
    [DllImport(Library, EntryPoint = "kolvir_graph_refused_commands", ExactSpelling = true)]
    internal static extern ulong RefusedCommands(IntPtr graph);
}
