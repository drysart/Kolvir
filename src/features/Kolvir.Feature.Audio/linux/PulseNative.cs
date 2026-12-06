using System.Runtime.InteropServices;

namespace Kolvir.Feature.Audio;

/// <summary>
/// The libpulse entry points and structures this feature uses, declared by hand.
/// </summary>
/// <remarks>
/// <para>
/// <b>One API, two jobs.</b> Enumeration needs a <c>pa_context</c> on a main loop, and playback needs a
/// <c>pa_stream</c> on the same loop, so the two share the machinery instead of splitting into a
/// simple API for one and an asynchronous API for the other. That is a change from the version that
/// played each voice through <c>pa_simple</c>: the simple API cannot answer "is there room", which is
/// exactly the question a non-blocking sink has to ask, so it can no longer carry a stream.
/// </para>
/// <para>
/// <b>The structures are the first members only.</b> <c>pa_sink_info</c> is a long record of volume,
/// channel map, latency and statistics that this feature has no use for, and every field of it is a
/// chance to get an offset wrong on a 64-bit machine. Name, index, description and sample spec are
/// the first four, so they are the four that are declared.
/// </para>
/// <para>
/// <b>Everything here is optional.</b> <see cref="IsAvailable"/> is checked before any of it is used,
/// because a machine without a sound server, a container without the library and a CI runner are all
/// the normal case: the feature has to report silence with a reason, not throw out of a type
/// initialiser.
/// </para>
/// </remarks>
internal static class PulseNative
{
    /// <summary><c>PA_STREAM_PLAYBACK</c>: a stream that carries audio to a sink.</summary>
    internal const int StreamPlayback = 1;

    /// <summary><c>PA_SAMPLE_S16LE</c>, which the enumeration still sees in a sink's spec.</summary>
    internal const int SampleS16Le = 3;

    /// <summary><c>PA_SAMPLE_FLOAT32LE</c>, which is what the graph produces.</summary>
    internal const int SampleFloat32Le = 5;

    /// <summary><c>PA_CONTEXT_READY</c>: connected, and able to answer questions.</summary>
    internal const int ContextReady = 4;

    /// <summary><c>PA_STREAM_READY</c>: connected, and able to take audio.</summary>
    internal const int StreamReady = 4;

    /// <summary><c>PA_OPERATION_RUNNING</c>: not finished, so the main loop has to keep running.</summary>
    internal const int OperationRunning = 0;

    /// <summary><c>PA_SEEK_RELATIVE</c>: append to what the stream already holds.</summary>
    internal const int SeekRelative = 0;

    /// <summary>
    /// Whether the library this half needs is present, which is the one check that decides between a
    /// real device list and a reason.
    /// </summary>
    internal static bool IsAvailable { get; } = NativeLibrary.TryLoad("libpulse.so.0", out _);

    /// <summary>
    /// Reads a C string out of a PulseAudio structure, tolerating the null the server may leave in any
    /// of its descriptive fields - <c>Marshal.PtrToStringUTF8</c> throws on null.
    /// </summary>
    internal static string String(IntPtr pointer) =>
        pointer == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUTF8(pointer) ?? string.Empty;

    /// <summary>The sample spec PulseAudio describes a sink with.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct SampleSpec
    {
        public int format;
        public uint rate;
        public byte channels;
        public byte padding1;
        public byte padding2;
        public byte padding3;
    }

    /// <summary>The first four members of <c>pa_sink_info</c>: name, index, description, sample spec.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct SinkInfo
    {
        public IntPtr name;
        public uint index;
        public IntPtr description;
        public SampleSpec spec;
    }

    /// <summary>
    /// <c>pa_channel_map</c>: how many channels a stream has, and what each of them is.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>It is the statement <c>pa_sample_spec</c> cannot make.</b> A sample spec says "two
    /// interleaved samples per frame" and no more; a map says that the first is the front left and the
    /// second the front right. A stream opened with a null map leaves that to the server, which is free
    /// to apply its own default remixing on a sink whose layout differs - so the map is built here
    /// rather than left unspecified.
    /// </para>
    /// <para>
    /// <b>The positions are 32-bit because <c>pa_channel_position_t</c> is a C enum.</b> Nothing here
    /// reads them - libpulse writes them - but the size is the ABI's, so they are spelled out rather
    /// than left to a pointer that would be the wrong shape.
    /// </para>
    /// </remarks>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct ChannelMap
    {
        /// <summary>How many channels the map describes.</summary>
        public byte channels;

        /// <summary>The positions, one per channel, which libpulse fills.</summary>
        private fixed int _positions[32];
    }

    /// <summary>The map constructors, which fill a <see cref="ChannelMap"/> for a channel count.</summary>
    internal static class Channel
    {
        /// <summary><c>pa_channel_map_init_mono</c>: one channel, the front centre.</summary>
        [DllImport("libpulse.so.0")]
        internal static extern IntPtr pa_channel_map_init_mono(ref ChannelMap map);

        /// <summary><c>pa_channel_map_init_stereo</c>: two channels, front left and front right.</summary>
        [DllImport("libpulse.so.0")]
        internal static extern IntPtr pa_channel_map_init_stereo(ref ChannelMap map);

        /// <summary><c>pa_channel_map_init_extend</c>: the server's own default map for a wider count.</summary>
        /// <param name="map">The map to fill.</param>
        /// <param name="channels">How many channels it should describe.</param>
        /// <param name="initial"><c>PA_CHANNEL_MAP_DEFAULT</c>, which is the ordinary convention.</param>
        [DllImport("libpulse.so.0")]
        internal static extern IntPtr pa_channel_map_init_extend(ref ChannelMap map, uint channels, int initial);
    }

    /// <summary>What a sink list operation calls back with: one sink, or the end of the list.</summary>
    internal delegate void SinkInfoCallback(IntPtr context, IntPtr info, int eol, IntPtr userData);

    internal static class Context
    {
        [DllImport("libpulse.so.0")]
        internal static extern IntPtr pa_mainloop_new();

        [DllImport("libpulse.so.0")]
        internal static extern IntPtr pa_mainloop_get_api(IntPtr mainloop);

        [DllImport("libpulse.so.0")]
        internal static extern int pa_mainloop_iterate(IntPtr mainloop, int block, out int retval);

        /// <summary>
        /// Waits for the main loop's descriptors, with a timeout in microseconds.
        /// </summary>
        /// <remarks>
        /// Split from <c>pa_mainloop_iterate</c> so that the wait can be bounded: a sink that is
        /// waiting for the server has to be able to look at a cancellation token, and an unbounded
        /// poll cannot.
        /// </remarks>
        [DllImport("libpulse.so.0")]
        internal static extern int pa_mainloop_prepare(IntPtr mainloop, int timeoutUsec);

        [DllImport("libpulse.so.0")]
        internal static extern int pa_mainloop_poll(IntPtr mainloop);

        [DllImport("libpulse.so.0")]
        internal static extern int pa_mainloop_dispatch(IntPtr mainloop);

        [DllImport("libpulse.so.0")]
        internal static extern void pa_mainloop_free(IntPtr mainloop);

        [DllImport("libpulse.so.0")]
        internal static extern IntPtr pa_context_new(IntPtr api, string name);

        [DllImport("libpulse.so.0")]
        internal static extern int pa_context_connect(IntPtr context, string? server, int flags, IntPtr spawnApi);

        [DllImport("libpulse.so.0")]
        internal static extern int pa_context_disconnect(IntPtr context);

        [DllImport("libpulse.so.0")]
        internal static extern void pa_context_unref(IntPtr context);

        [DllImport("libpulse.so.0")]
        internal static extern int pa_context_get_state(IntPtr context);

        [DllImport("libpulse.so.0")]
        internal static extern IntPtr pa_context_get_sink_info_list(
            IntPtr context, SinkInfoCallback callback, IntPtr userData);

        [DllImport("libpulse.so.0")]
        internal static extern IntPtr pa_context_get_sink_info_by_name(
            IntPtr context, string name, SinkInfoCallback callback, IntPtr userData);

        [DllImport("libpulse.so.0")]
        internal static extern int pa_operation_get_state(IntPtr operation);

        [DllImport("libpulse.so.0")]
        internal static extern void pa_operation_unref(IntPtr operation);
    }

    internal static class Stream
    {
        [DllImport("libpulse.so.0")]
        internal static extern IntPtr pa_stream_new(
            IntPtr context, string name, ref SampleSpec spec, ref ChannelMap channelMap);

        [DllImport("libpulse.so.0")]
        internal static extern int pa_stream_connect_playback(
            IntPtr stream,
            string? device,
            IntPtr bufferAttr,
            int flags,
            IntPtr volume,
            IntPtr syncStream);

        [DllImport("libpulse.so.0")]
        internal static extern int pa_stream_get_state(IntPtr stream);

        /// <summary>How many bytes the server will take right now, which is the question the sink asks.</summary>
        [DllImport("libpulse.so.0")]
        internal static extern nuint pa_stream_writable_size(IntPtr stream);

        [DllImport("libpulse.so.0")]
        internal static extern int pa_stream_write(
            IntPtr stream,
            IntPtr data,
            nuint bytes,
            IntPtr freeCallback,
            long offset,
            int seekMode);

        [DllImport("libpulse.so.0")]
        internal static extern int pa_stream_cork(IntPtr stream, int cork, IntPtr callback, IntPtr userData);

        [DllImport("libpulse.so.0")]
        internal static extern int pa_stream_disconnect(IntPtr stream);

        [DllImport("libpulse.so.0")]
        internal static extern void pa_stream_unref(IntPtr stream);

        [DllImport("libpulse.so.0")]
        internal static extern int pa_stream_get_latency(IntPtr stream, out long microseconds, out int negative);
    }
}