using System.Net;
using Kolvir.Backend.Headless;
using SkiaSharp;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// The options, and the two decisions this feature refuses to make quietly: where it listens and
/// whether a client has to authenticate.
/// </summary>
[TestClass]
[TestCategory("Feature")]
[TestCategory("Automation")]
public sealed class AutomationOptionsTests
{
    [TestMethod]
    public void TheDefaultsAreLoopbackWithNoToken()
    {
        var options = new AutomationOptions(4711);

        Assert.AreEqual(AutomationOptions.LoopbackAddress, options.BindAddress);
        Assert.AreEqual("127.0.0.1", options.BindAddress);
        Assert.IsFalse(options.AllowRemote);
        Assert.IsNull(options.Token);
        Assert.AreEqual(AutomationInputMode.Virtual, options.DefaultMode);
        Assert.AreEqual(TimeSpan.FromSeconds(5), options.SyncTimeout);
    }

    [TestMethod]
    public void APortOutsideTheRangeIsRefused()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new AutomationOptions(-1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new AutomationOptions(65536));
    }

    [TestMethod]
    public void ANonLoopbackBindIsRefusedWithoutTheRemoteFlag()
    {
        using var application = new Application(new HeadlessApplicationBackend());

        var options = new AutomationOptions(0) { BindAddress = "0.0.0.0" };

        var refused = Assert.ThrowsExactly<InvalidOperationException>(
            () => AutomationServer.Attach(application, options));

        StringAssert.Contains(refused.Message, "AllowRemote", "the message names the decision that is missing");
    }

    [TestMethod]
    public void ANonLoopbackBindIsAcceptedWithTheRemoteFlag()
    {
        // Resolved, not bound. Resolving is the decision this test is about, and binding it would put
        // a server on every interface for the length of the run: Windows raises its firewall prompt for
        // exactly that, so the assertion would also cost whoever runs the suite a consent dialog for a
        // service that exists for a few milliseconds.
        var options = new AutomationOptions(0) { BindAddress = "0.0.0.0", AllowRemote = true };

        IPEndPoint endpoint = options.CreateEndpoint();

        Assert.AreEqual(IPAddress.Any, endpoint.Address, "the flag is what lets the request through");
    }

    [TestMethod]
    public void AnAddressThatIsNotALiteralIsRefused()
    {
        using var application = new Application(new HeadlessApplicationBackend());

        var options = new AutomationOptions(0) { BindAddress = "example.invalid" };

        var refused = Assert.ThrowsExactly<InvalidOperationException>(
            () => AutomationServer.Attach(application, options));

        StringAssert.Contains(refused.Message, "example.invalid");
    }

    [TestMethod]
    public void LocalhostIsTheLoopbackAddress()
    {
        using var application = new Application(new HeadlessApplicationBackend());

        var options = new AutomationOptions(0) { BindAddress = "localhost" };
        using AutomationServer server = AutomationServer.Attach(application, options);

        Assert.AreEqual(IPAddress.Loopback, server.Endpoint!.Address);
    }

    [TestMethod]
    public void AFramePaintedByAWindowReachesTheClockSyncWaitsOn()
    {
        using var application = new Application(new HeadlessApplicationBackend());
        using AutomationServer server = AutomationServer.Attach(
            application,
            new AutomationOptions(0) { Log = _ => { } });

        long beforePaint = -1;
        long afterPaint = -1;

        var window = new Window("Automation", new Panel()) { ClientSize = new SKSize(200f, 100f) };

        window.AddShownHandler(_ =>
        {
            beforePaint = server.Frames.Count;

            var info = new SKImageInfo(200, 100, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info);
            window.Host.Paint(surface.Canvas);

            afterPaint = server.Frames.Count;
        });

        window.Show();
        application.Run();

        Assert.AreEqual(0, beforePaint, "nothing has been painted before the test paints");
        Assert.AreEqual(1, afterPaint, "the frame the window painted is the frame sync counts");
    }
}
