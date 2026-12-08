using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kolvir.Feature.Audio;

/// <summary>
/// An application's own processing, called by the Rust render thread once per block.
/// </summary>
/// <remarks>
/// <para>
/// This is the C# half of the worklet contract, and it exists to be measured rather than recommended:
/// a worklet written in C# puts the CLR back on the thread that holds the device's deadline, which is
/// the whole thing the Rust thread was moved out of the CLR to avoid.
/// dev-docs/NATIVE-PACKAGING-PLAN.md and the prototype's own probe record what that costs, and a
/// native worklet - <see cref="KolvirAudioAbi.SetWorklet"/> with a function of the application's own
/// - is the path to prefer.
/// </para>
/// <para>
/// The containment here is the part that cannot be optional. An exception escaping an
/// <c>[UnmanagedCallersOnly]</c> method tears the process down, so <see cref="Process"/> is called
/// inside a catch that keeps the exception, stops calling into managed code, and lets the engine go on
/// rendering silence. The alternative is not a failed sound, it is a dead application.
/// </para>
/// </remarks>
public abstract class ManagedWorklet
{
    private Exception? _fault;
    private int _faulted;
    private long _calls;

    /// <summary>The exception the worklet threw, which stops it being called again, or null.</summary>
    internal Exception? Fault => Volatile.Read(ref _fault);

    /// <summary>How many blocks reached <see cref="Process"/>.</summary>
    internal long Calls => Interlocked.Read(ref _calls);

    /// <summary>
    /// The one entry point every managed worklet is called through.
    /// </summary>
    /// <remarks>
    /// Taking the address of an <c>[UnmanagedCallersOnly]</c> method is the only way to reach it: the
    /// C# compiler refuses a direct call, which is what makes it safe for the runtime to hand its
    /// pointer to native code.
    /// </remarks>
    internal static unsafe delegate* unmanaged[Cdecl]<KolvirAudioAbi.WorkletCall*, void> EntryPoint => &Trampoline;

    /// <summary>
    /// Does the work for one block. On the render thread, so the same rules as
    /// <see cref="AudioProcessor.Process"/> apply.
    /// </summary>
    /// <param name="call">The block, valid for the duration of this call.</param>
    public abstract void Process(KolvirWorkletCall call);

    /// <summary>
    /// Runs <see cref="Process"/> once on a scratch block, so its code is compiled before the render
    /// thread needs it.
    /// </summary>
    /// <remarks>
    /// The first call into managed code on a fresh thread pays for JIT and for thread attach, and on a
    /// render thread that is a dropout rather than a delay. This runs the same code the trampoline
    /// will, on the caller's thread, where allocating the scratch buffers is allowed - it cannot run
    /// the trampoline itself, because that method is not callable from managed code.
    /// </remarks>
    internal unsafe void WarmUp(int frames, int channels, int sampleRate)
    {
        var samples = new float[frames * channels];
        var values = new float[frames];

        fixed (float* samplePointer = samples)
        fixed (float* valuePointer = values)
        {
            float** parameters = stackalloc float*[1];
            parameters[0] = valuePointer;

            var call = new KolvirAudioAbi.WorkletCall
            {
                Size = (uint)sizeof(KolvirAudioAbi.WorkletCall),
                Frames = (uint)frames,
                Channels = (uint)channels,
                SampleRate = (uint)sampleRate,
                Samples = samplePointer,
                ParamCount = 1,
                ParamValues = parameters,
                UserState = IntPtr.Zero,
            };

            Process(new KolvirWorkletCall(&call));
        }
    }

    private void Latch(Exception fault)
    {
        Volatile.Write(ref _fault, fault);
        Volatile.Write(ref _faulted, 1);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static unsafe void Trampoline(KolvirAudioAbi.WorkletCall* call)
    {
        ManagedWorklet? target = null;

        try
        {
            if (call is null || call->UserState == IntPtr.Zero)
            {
                return;
            }

            target = GCHandle.FromIntPtr(call->UserState).Target as ManagedWorklet;
            if (target is null || Volatile.Read(ref target._faulted) != 0)
            {
                // Already threw once: the engine keeps rendering, and nothing enters the CLR again.
                return;
            }

            Interlocked.Increment(ref target._calls);
            target.Process(new KolvirWorkletCall(call));
        }
        catch (Exception fault)
        {
            // Nothing may leave this frame: see the class remarks.
            target?.Latch(fault);
        }
    }
}
