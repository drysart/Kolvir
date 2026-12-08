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
}
