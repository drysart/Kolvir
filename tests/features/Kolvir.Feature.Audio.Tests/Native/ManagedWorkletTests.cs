using System.Runtime.InteropServices;

namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The C# worklet: that the engine's values arrive per frame, that its samples are editable in place,
/// and that an exception on the render thread costs a sound rather than the process.
/// </summary>
/// <remarks>
/// A C# worklet is the documented limitation rather than the recommendation - it puts the CLR back on
/// the thread holding the device's deadline - but the containment it needs is not optional, and these
/// are the rows that prove it exists. Every test here uses the null device, so none of them needs
/// hardware or a speaker.
/// </remarks>
[TestClass]
public sealed class ManagedWorkletTests
{
    private const uint SampleRate = 48_000;
    private const uint Channels = 2;
    private const uint FramesPerBlock = 128;

    [TestMethod]
    public void TheWorkletCallStructMatchesTheCrate()
    {
        // Pinned by hand on both sides: this file's offsets and the crate's own layout test have to
        // agree, or the engine hands the worklet a block it will read as something else.
        Assert.AreEqual(48, Marshal.SizeOf<KolvirAudioAbi.WorkletCall>());
        Assert.AreEqual(0, (int)Marshal.OffsetOf<KolvirAudioAbi.WorkletCall>(nameof(KolvirAudioAbi.WorkletCall.Size)));
        Assert.AreEqual(16, (int)Marshal.OffsetOf<KolvirAudioAbi.WorkletCall>(nameof(KolvirAudioAbi.WorkletCall.Samples)));
        Assert.AreEqual(24, (int)Marshal.OffsetOf<KolvirAudioAbi.WorkletCall>(nameof(KolvirAudioAbi.WorkletCall.ParamCount)));
        Assert.AreEqual(32, (int)Marshal.OffsetOf<KolvirAudioAbi.WorkletCall>(nameof(KolvirAudioAbi.WorkletCall.ParamValues)));
        Assert.AreEqual(40, (int)Marshal.OffsetOf<KolvirAudioAbi.WorkletCall>(nameof(KolvirAudioAbi.WorkletCall.UserState)));
    }

    [TestMethod]
    public void AManagedWorkletIsCalledWithPerFrameParameterValues()
    {
        KolvirAudioNative.EnsureLoaded();

        using var engine = KolvirAudioEngine.Create(SampleRate, Channels, FramesPerBlock, KolvirAudioAbi.DeviceNull);
        Assert.IsNotNull(engine, "the null device always opens");

        Assert.IsTrue(engine.SetParamRamp(KolvirAudioAbi.ParamGain, 1.0f, 1.0f, 1), "gain is set immediately");
        Assert.IsTrue(engine.SetParamRamp(KolvirAudioAbi.ParamFrequency, 440.0f, 880.0f, FramesPerBlock), "a 128-frame ramp");

        var worklet = new RecordingWorklet();
        engine.InstallWorklet(worklet);
        engine.Start();

        // wall-clock-exempt: the render thread is paced natively and has no clock this side can
        // inject, so waiting is the only way to observe a block. Nothing is asserted about how long
        // one took.
        Thread.Sleep(150);

        engine.Stop();

        var stats = engine.ReadStats();
        Assert.IsTrue(stats.Blocks > 1, $"expected several blocks, got {stats.Blocks}");
        Assert.IsNull(worklet.Fault, "the worklet threw");
        Assert.IsTrue(worklet.Calls > 1, $"the worklet ran on every block after the warm-up, got {worklet.Calls}");
        Assert.AreEqual(0UL, stats.RenderAllocs, "the render thread allocated");

        // The engine resolved the ramp, not the worklet: 440 Hz at the first frame of the ramp and
        // 880 Hz at the last.
        Assert.AreEqual(440.0f, worklet.FirstFrequency, 0.001f, "the value at the first frame");
        Assert.AreEqual(880.0f, worklet.LastFrequency, 0.001f, "the value at the last frame");

        Assert.IsTrue(worklet.FoundSound, "the block the worklet was handed was not silent");
    }

    [TestMethod]
    public void AnExceptionInAManagedWorkletIsContainedAndStopsFurtherCalls()
    {
        KolvirAudioNative.EnsureLoaded();

        using var engine = KolvirAudioEngine.Create(SampleRate, Channels, FramesPerBlock, KolvirAudioAbi.DeviceNull);
        Assert.IsNotNull(engine, "the null device always opens");

        Assert.IsTrue(engine.SetParamRamp(KolvirAudioAbi.ParamGain, 1.0f, 1.0f, 1));

        // Throws on its second Process call: the first is the warm-up, which runs on this thread and
        // is allowed to throw where it can be caught. The second is the render thread, which is the
        // one that would take the process with it.
        var worklet = new ThrowingWorklet();
        engine.InstallWorklet(worklet);
        engine.Start();

        // wall-clock-exempt: as above - the render thread is paced natively and there is no clock to
        // inject into it.
        Thread.Sleep(120);

        var afterThrow = engine.ReadStats();

        // wall-clock-exempt: the second window is the assertion - that the engine went on rendering
        // after the worklet threw, rather than the thread dying with the exception.
        Thread.Sleep(120);

        var later = engine.ReadStats();
        engine.Stop();

        Assert.IsNotNull(worklet.Fault, "the exception the worklet threw was not latched");
        Assert.IsInstanceOfType<InvalidOperationException>(worklet.Fault, "the fault is the exception the worklet threw");

        Assert.AreEqual(1L, worklet.Calls, "the worklet is not called again once it has thrown");

        Assert.IsTrue(
            later.Blocks > afterThrow.Blocks,
            $"the engine kept rendering after the fault: {afterThrow.Blocks} then {later.Blocks}");
    }

    /// <summary>Records what the first real block looked like, ignoring the warm-up call.</summary>
    private sealed class RecordingWorklet : ManagedWorklet
    {
        private int _calls;

        public float FirstFrequency { get; private set; }

        public float LastFrequency { get; private set; }

        public bool FoundSound { get; private set; }

        public override void Process(KolvirWorkletCall call)
        {
            // The first call is the warm-up on the caller's thread, with a scratch block.
            if (++_calls == 1)
            {
                return;
            }

            if (_calls > 2)
            {
                return;
            }

            var frequency = call.Param(0);
            FirstFrequency = frequency[0];
            LastFrequency = frequency[call.Frames - 1];

            for (var index = 0; index < call.Samples.Length; index++)
            {
                if (call.Samples[index] != 0.0f)
                {
                    FoundSound = true;
                    break;
                }
            }
        }
    }

    /// <summary>Throws on the first call that comes from the render thread.</summary>
    private sealed class ThrowingWorklet : ManagedWorklet
    {
        private int _calls;

        public override void Process(KolvirWorkletCall call)
        {
            if (++_calls == 2)
            {
                throw new InvalidOperationException("a worklet that misbehaves");
            }
        }
    }
}
