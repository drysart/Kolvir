using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kolvir.Feature.Audio;

/// <summary>
/// An application's own <see cref="AudioProcessor"/>, hosted by a node in the native graph.
/// </summary>
/// <remarks>
/// <para>
/// This is the port's one callback, and everything about it exists to keep it narrow: the native graph
/// calls a static <c>[UnmanagedCallersOnly]</c> method with a pointer to one quantum, this turns that
/// pointer into the same <see cref="AudioQuantum"/> a managed node would have been given, and the
/// processor runs on the memory the native node is about to read - no copy in either direction.
/// </para>
/// <para>
/// <b>The parameters are the graph's, not this class's.</b> Their values are resolved by the render
/// thread, so each <see cref="AudioParam"/> here is a view over a plane the native graph fills: the
/// planes are attached on the first call, once, and a processor reads <c>QuantumValues</c> exactly as
/// it would on a managed node. Nothing on this side schedules them - the graph does, by index because a
/// native node has no names.
/// </para>
/// <para>
/// <b>The containment is the same as <see cref="ManagedWorklet"/>'s.</b> An exception escaping an
/// <c>[UnmanagedCallersOnly]</c> method tears the process down, so it is caught, latched, and stops the
/// processor being called again - which leaves a node that writes nothing, which is silence.
/// </para>
/// </remarks>
internal sealed unsafe class NativeWorklet : IDisposable
{
    private readonly AudioProcessor _processor;
    private readonly AudioParam[] _parameters;
    private readonly string[] _names;
    private GCHandle _self;
    private Exception? _fault;
    private int _faulted;
    private int _bound;
    private int _disposed;

    /// <summary>Binds one processor and reads what it declares.</summary>
    /// <param name="processor">The application's processor, which this takes ownership of.</param>
    /// <exception cref="ArgumentException">Two descriptors declared one name.</exception>
    internal NativeWorklet(AudioProcessor processor)
    {
        _processor = processor;

        var descriptors = processor.ParameterDescriptors;

        _parameters = new AudioParam[descriptors.Length];
        _names = new string[descriptors.Length];

        for (int i = 0; i < descriptors.Length; i++)
        {
            var descriptor = descriptors[i];

            for (int previous = 0; previous < i; previous++)
            {
                if (string.Equals(_names[previous], descriptor.Name, StringComparison.Ordinal))
                {
                    throw new ArgumentException(
                        $"A processor declared two parameters called '{descriptor.Name}', and a parameter " +
                        "is reached by its name.",
                        nameof(processor));
                }
            }

            _names[i] = descriptor.Name;

            // No context: a native node's parameters are the render thread's to resolve, and this side
            // has no clock to schedule them against. Reading QuantumValues needs neither.
            _parameters[i] = new AudioParam(
                null,
                descriptor.DefaultValue,
                descriptor.MinValue,
                descriptor.MaxValue,
                descriptor.AutomationRate);
        }

        _processor.BindParameters(_parameters);

        _self = GCHandle.Alloc(this);
    }

    /// <summary>The parameters the processor declared, in the order it declared them.</summary>
    internal IReadOnlyList<AudioParam> Parameters => _parameters;

    /// <summary>
    /// The processor that ran most recently on this thread, or null when none did since the quantum began.
    /// </summary>
    /// <remarks>
    /// An allocation the debug guard catches has to be attributable: "the graph allocated" says nothing
    /// about where, and the one node whose code is the application's own is the one worth naming. The
    /// trampoline is the only place that knows, so it leaves the name behind and the renderer clears it
    /// at the start of every quantum.
    /// </remarks>
    [ThreadStatic]
    private static string? _executing;

    /// <summary>The name of the processor that ran last in this quantum, or null.</summary>
    internal static string? Executing => _executing;

    /// <summary>Forgets which processor ran, which the renderer does at the start of a quantum.</summary>
    internal static void BeginQuantum() => _executing = null;

    /// <summary>The state pointer the graph hands back to the trampoline.</summary>
    internal IntPtr State => GCHandle.ToIntPtr(_self);

    /// <summary>The exception the processor threw, which stops it being called again, or null.</summary>
    internal Exception? Fault => Volatile.Read(ref _fault);

    /// <summary>The one entry point every native worklet is called through.</summary>
    internal static delegate* unmanaged[Cdecl]<KolvirAudioAbi.GraphWorkletCall*, void> EntryPoint =>
        &Trampoline;

    /// <summary>The descriptors, as the crate's own struct.</summary>
    internal KolvirAudioAbi.WorkletParam[] Descriptors()
    {
        var descriptors = _processor.ParameterDescriptors;
        var marshalled = new KolvirAudioAbi.WorkletParam[descriptors.Length];

        for (int i = 0; i < descriptors.Length; i++)
        {
            marshalled[i] = new KolvirAudioAbi.WorkletParam
            {
                DefaultValue = descriptors[i].DefaultValue,
                MinValue = descriptors[i].MinValue,
                MaxValue = descriptors[i].MaxValue,
                AutomationRate = descriptors[i].AutomationRate == AudioParamAutomationRate.KRate
                    ? KolvirAudioAbi.AutomationRateK
                    : KolvirAudioAbi.AutomationRateA,
            };
        }

        return marshalled;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_self.IsAllocated)
        {
            _self.Free();
        }

        _processor.Dispose();
    }

    private void Latch(Exception fault)
    {
        Volatile.Write(ref _fault, fault);
        Volatile.Write(ref _faulted, 1);
    }

    /// <summary>
    /// Attaches the native parameter planes, once, on the first call.
    /// </summary>
    /// <remarks>
    /// A parameter's plane is a field of the node the graph built, so it does not move while the graph
    /// lives - which is why this happens once rather than every quantum.
    /// </remarks>
    private void Bind(KolvirAudioAbi.GraphWorkletCall* call)
    {
        if (Volatile.Read(ref _bound) != 0 || call->ParamValues is null)
        {
            return;
        }

        Volatile.Write(ref _bound, 1);

        for (int i = 0; i < _parameters.Length && i < call->ParamCount; i++)
        {
            _parameters[i].AttachValues(call->ParamValues[i]);
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void Trampoline(KolvirAudioAbi.GraphWorkletCall* call)
    {
        NativeWorklet? target = null;

        try
        {
            if (call is null || call->UserState == IntPtr.Zero)
            {
                return;
            }

            target = GCHandle.FromIntPtr(call->UserState).Target as NativeWorklet;

            if (target is null || Volatile.Read(ref target._faulted) != 0)
            {
                // Already threw once: the graph keeps rendering, and nothing enters the CLR again.
                return;
            }

            target.Bind(call);

            // Which node is about to run, for the debug guard's message if it allocates.
            _executing = target._processor.GetType().Name;

            var quantum = new AudioQuantum(
                (int)call->Frames,
                (int)call->InputCount,
                (int)call->OutputCount,
                call->Inputs,
                call->Outputs,
                // At most sixteen channels per port, written by the crate as unsigned counts and read
                // here as the signed ones an AudioQuantum takes.
                (int*)call->InputChannels,
                (int*)call->OutputChannels);

            target._processor.Process(in quantum);
        }
        catch (Exception fault)
        {
            // Nothing may leave this frame: see the class remarks.
            target?.Latch(fault);
        }
    }
}
