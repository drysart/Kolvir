using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// The transport, over a real loopback socket: what a client actually sees.
/// </summary>
/// <remarks>
/// Everything here is a real <see cref="TcpListener"/> on a port the operating system chose and a
/// real socket client, so these are the cases a session test cannot cover: several clients at once,
/// a request split by the network, a line that arrives without its terminator, and what a stop does
/// to a connection that is open at the time.
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("Automation")]
public sealed class SocketTransportTests
{
    [TestMethod]
    public void TheDefaultListenerBindsLoopbackAndNotEveryInterface()
    {
        using var harness = ServerHarness.Start();

        Assert.IsNotNull(harness.Server.Endpoint);
        Assert.IsTrue(
            IPAddress.IsLoopback(harness.Server.Endpoint.Address),
            "the default bind is loopback: binding every interface would make Windows ask the user "
            + "for firewall permission, which in an automated run is a hang rather than a failure");
        Assert.AreEqual(IPAddress.Loopback, harness.Server.Endpoint.Address, "IPv4 loopback is the documented endpoint");
        Assert.IsTrue(harness.Port > 0, "port 0 asks the operating system for a free port, and the answer is reported");
    }

    [TestMethod]
    public void TwoClientsAreServedConcurrently()
    {
        using var harness = ServerHarness.Start();
        using var first = RawAutomationClient.Connect(harness.Port);
        using var second = RawAutomationClient.Connect(harness.Port);

        Assert.AreEqual("""{"id":1,"result":{"pong":true}}""", first.Send("""{"id":1,"cmd":"ping"}"""));
        Assert.AreEqual("""{"id":2,"result":{"pong":true}}""", second.Send("""{"id":2,"cmd":"ping"}"""));
        Assert.AreEqual("""{"id":3,"result":{"pong":true}}""", first.Send("""{"id":3,"cmd":"ping"}"""));

        Assert.AreEqual(2, harness.Log.Count(line => line.Contains("client connected")), "each client is logged");
    }

    [TestMethod]
    public void TwoRequestsInOneWriteAreAnsweredInOrder()
    {
        using var harness = ServerHarness.Start();
        using var client = RawAutomationClient.Connect(harness.Port);

        client.Write("""{"id":1,"cmd":"ping"}""" + "\n" + """{"id":2,"cmd":"ping"}""" + "\n");

        Assert.AreEqual("""{"id":1,"result":{"pong":true}}""", client.Receive());
        Assert.AreEqual("""{"id":2,"result":{"pong":true}}""", client.Receive());
    }

    [TestMethod]
    public void ARequestWithoutItsTerminatorIsNotAnswered()
    {
        using var harness = ServerHarness.Start();
        using var client = RawAutomationClient.Connect(harness.Port);

        client.Write("""{"id":1,"cmd":"ping"}""");

        Assert.IsNull(
            client.Receive(TimeSpan.FromMilliseconds(300)),
            "a line is a request only once its newline has arrived");

        client.Write("\n");

        Assert.AreEqual("""{"id":1,"result":{"pong":true}}""", client.Receive());
    }

    [TestMethod]
    public void AMalformedLineIsAnsweredAndTheConnectionKeepsServing()
    {
        using var harness = ServerHarness.Start();
        using var client = RawAutomationClient.Connect(harness.Port);

        using (JsonDocument document = ProtocolHarness.Json(client.Send("this is not json")))
        {
            Assert.AreEqual(AutomationErrorCodes.MalformedJson, ErrorCode(document));
        }

        Assert.AreEqual(
            """{"id":2,"result":{"pong":true}}""",
            client.Send("""{"id":2,"cmd":"ping"}"""),
            "one bad line does not cost the client its connection");
    }

    [TestMethod]
    public void AnOversizedLineIsAnsweredAndTheConnectionKeepsServing()
    {
        using var harness = ServerHarness.Start();
        using var client = RawAutomationClient.Connect(harness.Port);

        client.Write(new string('x', AutomationProtocol.MaxLineLength + 1) + "\n");

        using (JsonDocument document = ProtocolHarness.Json(client.Receive()))
        {
            Assert.AreEqual(AutomationErrorCodes.LineTooLong, ErrorCode(document));
        }

        Assert.AreEqual(
            """{"id":2,"result":{"pong":true}}""",
            client.Send("""{"id":2,"cmd":"ping"}"""),
            "the connection resynchronises on the next line");
    }

    [TestMethod]
    public void AConfiguredTokenIsEnforcedOverTheWire()
    {
        using var harness = ServerHarness.Start(options => options.Token = "s3cret");
        using var client = RawAutomationClient.Connect(harness.Port);

        using (JsonDocument document = ProtocolHarness.Json(client.Send("""{"id":1,"cmd":"ping"}""")))
        {
            Assert.AreEqual(AutomationErrorCodes.NotAuthenticated, ErrorCode(document));
        }

        Assert.AreEqual(
            """{"id":2,"result":{"authenticated":true}}""",
            client.Send("""{"id":2,"cmd":"auth","token":"s3cret"}"""));
        Assert.AreEqual("""{"id":3,"result":{"pong":true}}""", client.Send("""{"id":3,"cmd":"ping"}"""));
    }

    [TestMethod]
    public void TheServerLogsItsStartEveryConnectionAndItsStop()
    {
        using var harness = ServerHarness.Start();

        using (RawAutomationClient client = RawAutomationClient.Connect(harness.Port))
        {
            client.Send("""{"id":1,"cmd":"ping"}""");
            Eventually.True(
                () => harness.Log.Any(line => line.Contains("client connected")),
                "a connection is logged with its remote endpoint");
        }

        Eventually.True(
            () => harness.Log.Any(line => line.Contains("client disconnected")),
            "a disconnect is logged with its remote endpoint");

        harness.Server.Dispose();

        Eventually.True(
            () => harness.Log.Any(line => line.Contains("automation: stopped")),
            "the server logs its stop");
        Assert.IsTrue(
            harness.Log.Any(line => line.Contains($"listening on 127.0.0.1:{harness.Port}")),
            "the start line names the endpoint it bound");
    }

    [TestMethod]
    public void StoppingClosesTheOpenConnectionsAndRefusesNewOnes()
    {
        using var harness = ServerHarness.Start();
        using var client = RawAutomationClient.Connect(harness.Port);

        Assert.AreEqual("""{"id":1,"result":{"pong":true}}""", client.Send("""{"id":1,"cmd":"ping"}"""));

        harness.Server.Dispose();

        Assert.IsTrue(
            client.IsClosed(TimeSpan.FromSeconds(5)),
            "a client that was connected when the server stopped is closed rather than left waiting");

        Assert.ThrowsExactly<SocketException>(
            () => RawAutomationClient.Connect(harness.Port),
            "nothing is accepting on the port once the server has stopped");
    }

    [TestMethod]
    public void AFailureOfOneClientDoesNotStopTheServer()
    {
        using var harness = ServerHarness.Start();
        using var first = RawAutomationClient.Connect(harness.Port);

        // A client that connects, sends a malformed line and disappears without reading the answer.
        using (RawAutomationClient abandoned = RawAutomationClient.Connect(harness.Port))
        {
            abandoned.Write("{\"id\":");
        }

        using var second = RawAutomationClient.Connect(harness.Port);

        Assert.AreEqual("""{"id":1,"result":{"pong":true}}""", second.Send("""{"id":1,"cmd":"ping"}"""));
        Assert.AreEqual("""{"id":2,"result":{"pong":true}}""", first.Send("""{"id":2,"cmd":"ping"}"""));
    }

    private static string ErrorCode(JsonDocument document) =>
        document.RootElement.GetProperty("error").GetProperty("code").GetString()!;
}
