using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// What the backend registers when the container is built: a frame manager when the compositor can
/// pace it, and nothing when it cannot.
/// </summary>
/// <remarks>
/// D10's first failure row is the whole reason this is a registration-time question. <c>DwmFlush</c>
/// returns immediately when composition is off, so a worker looping on it free-runs; the answer is
/// not a manager that delivers nothing but no manager at all, because the scheduler already falls
/// back to its timer when the window scope has none (D18). A missing export is the same answer for
/// the same reason. Both are checked against a <see cref="ServiceCollection"/>, so neither needs a
/// display.
/// </remarks>
[TestClass]
[TestCategory("Platform.Win32")]
public sealed class Win32FrameServiceRegistrationTests
{
    [TestMethod]
    public void AComposingDesktopRegistersAFrameManagerPerWindow()
    {
        var services = Register(new FakeWin32FrameInterop());

        Assert.IsTrue(
            services.Any(descriptor => descriptor.ServiceType == typeof(IFrameRequestManager)),
            "a window can ask its scope for the compositor's frames");

        Assert.AreEqual(
            ServiceLifetime.Scoped,
            services.Single(descriptor => descriptor.ServiceType == typeof(IFrameRequestManager)).Lifetime,
            "the manager is per window; only the thread is per application");

        Assert.IsTrue(
            services.Any(descriptor => descriptor.ServiceType == typeof(Win32FrameClock)),
            "the frame thread is the application's one singleton");
    }

    [TestMethod]
    public void CompositionOffRegistersNoManagerSoTheTimerDrivesEveryWindow()
    {
        var services = Register(new FakeWin32FrameInterop { IsCompositionEnabled = false });

        Assert.IsFalse(
            services.Any(descriptor => descriptor.ServiceType == typeof(IFrameRequestManager)),
            "a DwmFlush that returns immediately is not a clock");

        Assert.IsFalse(
            services.Any(descriptor => descriptor.ServiceType == typeof(Win32FrameClock)),
            "and no thread is registered for one either");
    }

    [TestMethod]
    public void AMissingDwmFlushRegistersNoManager()
    {
        var services = Register(new FakeWin32FrameInterop { IsFlushAvailable = false });

        Assert.IsFalse(
            services.Any(descriptor => descriptor.ServiceType == typeof(IFrameRequestManager)),
            "an interop that would throw on the frame thread is declined before the thread exists");
    }

    private static IServiceCollection Register(IWin32FrameInterop interop)
    {
        var services = new ServiceCollection();

        new Win32ApplicationBackend { FrameInterop = interop }.RegisterServices(services);

        return services;
    }
}
