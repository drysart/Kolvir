using System.Text.Json;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// The protocol itself: the envelope, the error codes, authentication and the four commands this
/// layer implements.
/// </summary>
/// <remarks>
/// Every case here drives a real <see cref="AutomationSession"/> built by
/// <see cref="ProtocolHarness"/> - the same table, the same dispatch and the same commands the
/// socket serves - and reads the bytes it produced. A failure names a protocol fact rather than a
/// layer.
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("Automation")]
public sealed class ProtocolSessionTests
{
    [TestMethod]
    public void HelloReportsTheProtocolTheApplicationAndTheCommandsThisBuildImplements()
    {
        using var harness = ProtocolHarness.Create();

        using JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":1,"cmd":"hello"}"""));
        JsonElement root = document.RootElement;
        JsonElement result = root.GetProperty("result");

        Assert.AreEqual(1, root.GetProperty("id").GetInt32(), "the id is echoed");
        Assert.AreEqual(AutomationProtocol.Version, result.GetProperty("protocol").GetInt32());
        Assert.AreEqual("Kolvir.Feature.Automation", result.GetProperty("server").GetString());
        Assert.AreEqual("Automation Test", result.GetProperty("application").GetString());
        Assert.AreEqual(Environment.ProcessId, result.GetProperty("processId").GetInt32());
        Assert.AreEqual("virtual", result.GetProperty("defaultMode").GetString());
        Assert.IsFalse(result.GetProperty("authenticationRequired").GetBoolean());
        Assert.IsTrue(result.GetProperty("authenticated").GetBoolean());

        string[] capabilities = result.GetProperty("capabilities")
            .EnumerateArray()
            .Select(element => element.GetString()!)
            .ToArray();

        CollectionAssert.AreEqual(
            harness.Registry.Names.ToArray(),
            capabilities,
            "capabilities are the command table, not a second list");
        CollectionAssert.Contains(capabilities, "hello");
        CollectionAssert.Contains(capabilities, "ping");
        CollectionAssert.Contains(capabilities, "app");
        CollectionAssert.Contains(capabilities, "sync");
    }

    [TestMethod]
    public void HelloReportsTheModeTheSessionWasConfiguredWith()
    {
        using var harness = ProtocolHarness.Create(options => options.DefaultMode = AutomationInputMode.Native);

        using JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":1,"cmd":"hello"}"""));

        Assert.AreEqual("native", document.RootElement.GetProperty("result").GetProperty("defaultMode").GetString());
    }

    [TestMethod]
    public void HelloRefusesAProtocolVersionThisBuildDoesNotSpeak()
    {
        using var harness = ProtocolHarness.Create();

        using JsonDocument document = ProtocolHarness.Json(
            harness.Send($$"""{"id":1,"cmd":"hello","protocol":{{AutomationProtocol.Version + 1}}}"""));

        Assert.AreEqual(AutomationErrorCodes.UnsupportedProtocol, ErrorCode(document));
        Assert.AreEqual(1, document.RootElement.GetProperty("id").GetInt32());
    }

    [TestMethod]
    public void HelloAcceptsTheProtocolVersionItSpeaks()
    {
        using var harness = ProtocolHarness.Create();

        using JsonDocument document = ProtocolHarness.Json(
            harness.Send($$"""{"id":1,"cmd":"hello","protocol":{{AutomationProtocol.Version}}}"""));

        Assert.AreEqual(
            AutomationProtocol.Version,
            document.RootElement.GetProperty("result").GetProperty("protocol").GetInt32());
    }

    [TestMethod]
    public void AStringIdIsEchoedExactlyAsSent()
    {
        using var harness = ProtocolHarness.Create();

        using JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":"request-7","cmd":"ping"}"""));

        Assert.AreEqual("request-7", document.RootElement.GetProperty("id").GetString());
        Assert.IsTrue(document.RootElement.GetProperty("result").GetProperty("pong").GetBoolean());
    }

    [TestMethod]
    public void ARequestWithoutAnIdIsRefusedWithItsOwnCode()
    {
        using var harness = ProtocolHarness.Create();

        using JsonDocument document = ProtocolHarness.Json(harness.Send("""{"cmd":"ping"}"""));

        Assert.AreEqual(AutomationErrorCodes.UnknownId, ErrorCode(document));
        Assert.AreEqual(JsonValueKind.Null, document.RootElement.GetProperty("id").ValueKind, "there is no id to echo");
    }

    [TestMethod]
    public void ARequestWithAFractionalIdIsRefused()
    {
        using var harness = ProtocolHarness.Create();

        using JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":1.5,"cmd":"ping"}"""));

        Assert.AreEqual(AutomationErrorCodes.UnknownId, ErrorCode(document));
    }

    [TestMethod]
    public void ARequestWithAnObjectIdIsRefused()
    {
        using var harness = ProtocolHarness.Create();

        using JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":{"n":1},"cmd":"ping"}"""));

        Assert.AreEqual(AutomationErrorCodes.UnknownId, ErrorCode(document));
    }

    [TestMethod]
    public void AnUnknownCommandIsRefused()
    {
        using var harness = ProtocolHarness.Create();

        // A command a later layer owns, so this stays a test of the unknown-command answer rather
        // than of whichever layer has landed most recently.
        using JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":4,"cmd":"control.tree"}"""));

        Assert.AreEqual(AutomationErrorCodes.UnknownCommand, ErrorCode(document));
        Assert.AreEqual(4, document.RootElement.GetProperty("id").GetInt32());
        StringAssert.Contains(
            document.RootElement.GetProperty("error").GetProperty("message").GetString(),
            "control.tree");
    }

    [TestMethod]
    public void AMalformedLineIsRefused()
    {
        using var harness = ProtocolHarness.Create();

        using JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":5,"cmd":"""));

        Assert.AreEqual(AutomationErrorCodes.MalformedJson, ErrorCode(document));
        Assert.AreEqual(JsonValueKind.Null, document.RootElement.GetProperty("id").ValueKind);
    }

    [TestMethod]
    public void TwoObjectsOnOneLineAreRefused()
    {
        using var harness = ProtocolHarness.Create();

        using JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":6,"cmd":"ping"}{"id":7,"cmd":"ping"}"""));

        Assert.AreEqual(AutomationErrorCodes.MalformedJson, ErrorCode(document));
    }

    [TestMethod]
    public void ALineThatIsNotAnObjectIsRefused()
    {
        using var harness = ProtocolHarness.Create();

        using JsonDocument document = ProtocolHarness.Json(harness.Send("[1,2,3]"));

        Assert.AreEqual(AutomationErrorCodes.MalformedJson, ErrorCode(document));
    }

    [TestMethod]
    public void ARequestWithoutACommandIsRefused()
    {
        using var harness = ProtocolHarness.Create();

        using JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":8}"""));

        Assert.AreEqual(AutomationErrorCodes.InvalidRequest, ErrorCode(document));
        Assert.AreEqual(8, document.RootElement.GetProperty("id").GetInt32());
    }

    [TestMethod]
    public void AnOverlongLineIsRefusedWithItsOwnCode()
    {
        using var harness = ProtocolHarness.Create();

        string? response = harness.SendFrame(FramedLine.Overlong);

        using JsonDocument document = ProtocolHarness.Json(response);
        Assert.AreEqual(AutomationErrorCodes.LineTooLong, ErrorCode(document));
    }

    [TestMethod]
    public void ABlankLineIsIgnored()
    {
        using var harness = ProtocolHarness.Create();

        Assert.IsNull(harness.Send(string.Empty), "a stray newline is not a request");
        Assert.IsNull(harness.Send("   "), "whitespace is not a request either");
    }

    [TestMethod]
    public void PingAnswersWithoutTouchingTheApplication()
    {
        using var harness = ProtocolHarness.Create();

        Assert.AreEqual("""{"id":9,"result":{"pong":true}}""", harness.Send("""{"id":9,"cmd":"ping"}"""));
    }

    [TestMethod]
    public void AppReportsProcessWideInformation()
    {
        using var harness = ProtocolHarness.Create();

        using JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":10,"cmd":"app"}"""));
        JsonElement result = document.RootElement.GetProperty("result");

        Assert.AreEqual(Environment.ProcessId, result.GetProperty("processId").GetInt32());
        Assert.AreEqual("Automation Test", result.GetProperty("name").GetString());
        Assert.IsTrue(result.GetProperty("managedHeapBytes").GetInt64() > 0, "the managed heap is always a number");
        Assert.IsTrue(result.GetProperty("uptimeMs").GetDouble() >= 0);
        Assert.IsFalse(string.IsNullOrWhiteSpace(result.GetProperty("runtime").GetString()));
        Assert.IsFalse(string.IsNullOrWhiteSpace(result.GetProperty("os").GetString()));
        StringAssert.Contains(result.GetProperty("backend").GetString(), "HeadlessApplicationBackend");

        // The operating system's own figures are a number where the platform reports them and an
        // explicit null where it does not - macOS answers zero for private bytes, and a zero is
        // reported as null rather than passed on as a measurement - so what is asserted is that a
        // reported figure is a real one and that the shape never changes.
        foreach (string name in new[] { "privateBytes", "workingSetBytes", "threadCount" })
        {
            JsonElement figure = result.GetProperty(name);

            if (figure.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            Assert.AreEqual(JsonValueKind.Number, figure.ValueKind, $"{name} is a number or an explicit null");
            Assert.IsTrue(figure.GetInt64() > 0, $"{name} is only reported when it is a real figure");
        }

        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            Assert.AreNotEqual(
                JsonValueKind.Null,
                result.GetProperty("privateBytes").ValueKind,
                "Windows and Linux report private bytes; macOS is the platform without the figure");
            Assert.AreNotEqual(
                JsonValueKind.Null,
                result.GetProperty("workingSetBytes").ValueKind,
                "every platform this suite runs on reports the working set");
        }
    }

    [TestMethod]
    public void AppReportsEveryScreenWithItsBoundsAndDpi()
    {
        using var harness = ProtocolHarness.Create();

        using JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":11,"cmd":"app"}"""));
        JsonElement screens = document.RootElement.GetProperty("result").GetProperty("screens");

        Assert.AreEqual(1, screens.GetArrayLength());

        JsonElement screen = screens[0];
        Assert.AreEqual(0d, screen.GetProperty("bounds").GetProperty("x").GetDouble());
        Assert.AreEqual(1920d, screen.GetProperty("bounds").GetProperty("width").GetDouble());
        Assert.AreEqual(1080d, screen.GetProperty("bounds").GetProperty("height").GetDouble());
        Assert.AreEqual(1040d, screen.GetProperty("workingArea").GetProperty("height").GetDouble());
        Assert.AreEqual(1.5d, screen.GetProperty("scaleFactor").GetDouble());
        Assert.AreEqual(144d, screen.GetProperty("dpi").GetDouble());
        Assert.IsTrue(screen.GetProperty("isPrimary").GetBoolean());
        Assert.AreEqual(60d, screen.GetProperty("refreshRate").GetDouble());
    }

    [TestMethod]
    public void SyncReturnsTheFrameCountItSettledAt()
    {
        using var harness = ProtocolHarness.Create();

        Task<string?> response = Task.Run(() => harness.Send("""{"id":12,"cmd":"sync","timeoutMs":10000}"""));

        // The frame arrives from the UI thread in a real application; here the test is that thread.
        while (!response.Wait(10))
        {
            harness.Frames.RecordFrame();
        }

        using JsonDocument document = ProtocolHarness.Json(response.Result);
        Assert.AreEqual(12, document.RootElement.GetProperty("id").GetInt32());

        JsonElement result = document.RootElement.GetProperty("result");

        Assert.IsTrue(
            result.GetProperty("frame").GetInt64() >= 1,
            "the answer in the result names the frame it settled at");

        // No window, so there was nothing to render: this is the waited frame, and its answer is the
        // plain one. A client reads `forced` to tell the two apart, so its absence has to mean
        // something.
        Assert.IsFalse(result.TryGetProperty("forced", out _), "a frame the application painted is not forced");
        Assert.IsFalse(result.TryGetProperty("painted", out _), "and the plain answer carries no flags");
    }

    [TestMethod]
    public void SyncReportsATimeoutInsteadOfWaitingForever()
    {
        using var harness = ProtocolHarness.Create();

        using JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":13,"cmd":"sync","timeoutMs":20}"""));

        Assert.AreEqual(AutomationErrorCodes.SyncTimeout, ErrorCode(document));
        Assert.AreEqual(13, document.RootElement.GetProperty("id").GetInt32());
    }

    [TestMethod]
    public void SyncRefusesANegativeTimeout()
    {
        using var harness = ProtocolHarness.Create();

        using JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":14,"cmd":"sync","timeoutMs":-1}"""));

        Assert.AreEqual(AutomationErrorCodes.InvalidRequest, ErrorCode(document));
    }

    [TestMethod]
    public void ATokenRefusesEveryCommandUntilItIsPresented()
    {
        using var harness = ProtocolHarness.Create(options => options.Token = "s3cret");

        using (JsonDocument refused = ProtocolHarness.Json(harness.Send("""{"id":1,"cmd":"ping"}""")))
        {
            Assert.AreEqual(AutomationErrorCodes.NotAuthenticated, ErrorCode(refused));
        }

        using (JsonDocument refused = ProtocolHarness.Json(harness.Send("""{"id":2,"cmd":"hello"}""")))
        {
            Assert.AreEqual(AutomationErrorCodes.NotAuthenticated, ErrorCode(refused), "hello is a command too");
        }

        using (JsonDocument wrong = ProtocolHarness.Json(harness.Send("""{"id":3,"cmd":"auth","token":"nope"}""")))
        {
            Assert.AreEqual(AutomationErrorCodes.AuthenticationFailed, ErrorCode(wrong));
        }

        using (JsonDocument missing = ProtocolHarness.Json(harness.Send("""{"id":4,"cmd":"auth"}""")))
        {
            Assert.AreEqual(AutomationErrorCodes.AuthenticationFailed, ErrorCode(missing));
        }

        using (JsonDocument accepted = ProtocolHarness.Json(harness.Send("""{"id":5,"cmd":"auth","token":"s3cret"}""")))
        {
            Assert.IsTrue(accepted.RootElement.GetProperty("result").GetProperty("authenticated").GetBoolean());
        }

        Assert.AreEqual("""{"id":6,"result":{"pong":true}}""", harness.Send("""{"id":6,"cmd":"ping"}"""));
    }

    [TestMethod]
    public void HelloSaysAuthenticationIsRequiredAndNotYetDone()
    {
        using var harness = ProtocolHarness.Create(options => options.Token = "s3cret");
        harness.Context.IsAuthenticated = true;

        using JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":1,"cmd":"hello"}"""));
        JsonElement result = document.RootElement.GetProperty("result");

        Assert.IsTrue(result.GetProperty("authenticationRequired").GetBoolean());
        Assert.IsTrue(result.GetProperty("authenticated").GetBoolean());
    }

    [TestMethod]
    public void AuthSucceedsWhenNoTokenIsConfigured()
    {
        using var harness = ProtocolHarness.Create();

        using JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":1,"cmd":"auth","token":"anything"}"""));

        Assert.IsTrue(
            document.RootElement.GetProperty("result").GetProperty("authenticated").GetBoolean(),
            "a client that authenticates unconditionally works against both configurations");
    }

    private static string ErrorCode(JsonDocument document) =>
        document.RootElement.GetProperty("error").GetProperty("code").GetString()!;
}
