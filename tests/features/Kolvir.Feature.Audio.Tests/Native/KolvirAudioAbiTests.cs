using System.Runtime.InteropServices;

namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The seam between this assembly and the Rust render thread: that the two agree on the ABI, that a
/// bad caller is refused rather than trusted, and that the render thread does its work without
/// touching the managed heap.
/// </summary>
/// <remarks>
/// These are the rows `dev-docs/NATIVE-PACKAGING-PLAN.md` calls the first ones that would catch a
/// broken delivery: they run under `dotnet test`, which is a portable build with no runtime
/// identifier, and a portable build is exactly the one that copies a native asset and then cannot
/// find it. So the library has to be beside the test host for any of this to pass, and that is a
/// property of the build rather than of the test.
/// </remarks>
[TestClass]
public sealed class KolvirAudioAbiTests
{
    [TestMethod]
    public void TheCrateSpeaksTheAbiVersionThisAssemblyWasBuiltAgainst()
    {
        KolvirAudioNative.EnsureLoaded();

        Assert.AreEqual(1u, KolvirAudioAbi.Version(), "the ABI version the crate reports");
    }

    [TestMethod]
    public void AnOptionsStructThatIsTooSmallIsRefused()
    {
        KolvirAudioNative.EnsureLoaded();

        // The size field is the whole defence against a caller built against an older header: the
        // engine must refuse it rather than read past the end of what the caller actually has.
        var undersized = new KolvirAudioAbi.EngineOptions { Size = sizeof(uint) };

        Assert.AreEqual(
            IntPtr.Zero,
            KolvirAudioAbi.Create(ref undersized),
            "an options struct that claims only its size field must not produce an engine");
    }

    [TestMethod]
    public void TheRenderThreadRunsBlocksWithoutAllocating()
    {
        KolvirAudioNative.EnsureLoaded();

        var options = new KolvirAudioAbi.EngineOptions
        {
            Size = (uint)Marshal.SizeOf<KolvirAudioAbi.EngineOptions>(),
            SampleRate = 48_000,
            Channels = 2,
            FramesPerBlock = 128,
            Device = KolvirAudioAbi.DeviceNull,
        };

        var engine = KolvirAudioAbi.Create(ref options);
        Assert.AreNotEqual(IntPtr.Zero, engine, "the null device needs no hardware, so it must always open");

        try
        {
            var gain = new KolvirAudioAbi.ParamRamp
            {
                Size = (uint)Marshal.SizeOf<KolvirAudioAbi.ParamRamp>(),
                Param = KolvirAudioAbi.ParamGain,
                Start = 1.0f,
                End = 1.0f,
                Frames = 1,
            };

            Assert.AreEqual(0, KolvirAudioAbi.SetParamRamp(engine, ref gain), "a ramp on a real parameter is accepted");
            Assert.AreEqual(0, KolvirAudioAbi.Start(engine), "the null sink starts");

            // wall-clock-exempt: the render thread is paced by the native sink against real time and
            // has no clock this side can inject into it, so waiting is the only way to observe a block.
            // What is asserted is that the thread ran at all and did not allocate - not how long any
            // block took, which is the number the prototype's own probe measures.
            Thread.Sleep(150);

            KolvirAudioAbi.Stop(engine);

            var stats = new KolvirAudioAbi.Stats { Size = (uint)Marshal.SizeOf<KolvirAudioAbi.Stats>() };
            Assert.AreEqual(0, KolvirAudioAbi.ReadStats(engine, ref stats), "the stats struct is accepted");

            Assert.IsTrue(
                stats.Blocks > 1,
                $"expected several blocks in 150 ms at 128 frames and 48 kHz, got {stats.Blocks}");

            Assert.AreEqual(
                0UL,
                stats.RenderAllocs,
                "the render thread allocated, which is the one thing it may never do");

            Assert.AreEqual(0UL, stats.WorkletCalls, "no worklet is installed, so none may be called");
        }
        finally
        {
            KolvirAudioAbi.Destroy(engine);
        }
    }

    [TestMethod]
    public void ARampOnAParameterThatDoesNotExistIsRefused()
    {
        KolvirAudioNative.EnsureLoaded();

        var options = new KolvirAudioAbi.EngineOptions
        {
            Size = (uint)Marshal.SizeOf<KolvirAudioAbi.EngineOptions>(),
            SampleRate = 48_000,
            Channels = 2,
            FramesPerBlock = 128,
            Device = KolvirAudioAbi.DeviceNull,
        };

        var engine = KolvirAudioAbi.Create(ref options);
        Assert.AreNotEqual(IntPtr.Zero, engine);

        try
        {
            var ramp = new KolvirAudioAbi.ParamRamp
            {
                Size = (uint)Marshal.SizeOf<KolvirAudioAbi.ParamRamp>(),
                Param = 99,
                Start = 0.0f,
                End = 1.0f,
                Frames = 1,
            };

            Assert.AreEqual(-1, KolvirAudioAbi.SetParamRamp(engine, ref ramp), "an out-of-range parameter is refused");
        }
        finally
        {
            KolvirAudioAbi.Destroy(engine);
        }
    }

    [TestMethod]
    public void TheNativeFilterTypeNumbersAreTheManagedEnumsValues()
    {
        // An enum's declaration order is not an ABI, so the crate numbers the responses explicitly.
        // That only works while the two lists are kept in step, and this is what keeps them in step:
        // reordering either one without the other changes where a filter's response lands, silently.
        KolvirAudioNative.EnsureLoaded();

        Assert.AreEqual(KolvirAudioAbi.FilterLowpass, (uint)BiquadFilterType.Lowpass);
        Assert.AreEqual(KolvirAudioAbi.FilterHighpass, (uint)BiquadFilterType.Highpass);
        Assert.AreEqual(KolvirAudioAbi.FilterBandpass, (uint)BiquadFilterType.Bandpass);
        Assert.AreEqual(KolvirAudioAbi.FilterLowshelf, (uint)BiquadFilterType.Lowshelf);
        Assert.AreEqual(KolvirAudioAbi.FilterHighshelf, (uint)BiquadFilterType.Highshelf);
        Assert.AreEqual(KolvirAudioAbi.FilterPeaking, (uint)BiquadFilterType.Peaking);
        Assert.AreEqual(KolvirAudioAbi.FilterNotch, (uint)BiquadFilterType.Notch);
        Assert.AreEqual(KolvirAudioAbi.FilterAllpass, (uint)BiquadFilterType.Allpass);
    }

    [TestMethod]
    public void TheWorkletCallStructIsTheSizeTheCratePinned()
    {
        // The crate pins the same two numbers by hand. A worklet reads its planes through the first of
        // these structs, so a layout that drifted would not fail - it would read the wrong field and
        // write the wrong memory, which is why both sides assert the size rather than recompute it.
        KolvirAudioNative.EnsureLoaded();

        Assert.AreEqual(80, Marshal.SizeOf<KolvirAudioAbi.GraphWorkletCall>());
        Assert.AreEqual(16, Marshal.SizeOf<KolvirAudioAbi.WorkletParam>());
    }
}
