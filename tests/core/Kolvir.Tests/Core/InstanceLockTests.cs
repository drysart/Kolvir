using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// A release of the single-instance claim does not take the process down with it.
/// </summary>
/// <remarks>
/// <para>
/// The listener that carries a later launch's arguments waits on a named pipe on its own thread,
/// and releasing the claim closes that pipe to end the wait. Windows reports the closed wait as
/// <see cref="ObjectDisposedException"/>; Unix reports <see cref="System.Net.Sockets.SocketException"/>
/// with ECANCELED, which is not an <see cref="IOException"/> and was not in the filter. It escaped
/// the thread, and an exception escaping a background thread terminates the process.
/// </para>
/// <para>
/// On macOS and Linux every release therefore aborted - a quit, a second launch giving up, and a
/// startup that failed for its own reasons. The last is what made a launch failure look like a
/// crash before any window appeared: the abort on the listener thread beat the real exception on
/// its way out of <c>Main</c>, so the trace that explained the failure never printed.
/// </para>
/// <para>
/// A test cannot assert an abort from inside the process it destroys, so the claim is taken again
/// afterwards: the process can only answer that if the release left it alive.
/// </para>
/// </remarks>
[TestClass]
public sealed class InstanceLockTests : HeadlessTestBase
{
    /// <summary>Releasing a claim whose listener is parked in the wait leaves the process running.</summary>
    /// <remarks>
    /// The listener is a background thread with no handshake to wait on, so a short pause is the
    /// only way to be sure it is parked in the wait - the state that used to abort - rather than
    /// still starting up, where a release finds no server to close.
    /// </remarks>
    [TestMethod]
    public void ReleasingTheClaimWhileTheListenerWaitsLeavesTheProcessRunning()
    {
        string key = "kolvir-" + Guid.NewGuid().ToString("N")[..8];

        for (int take = 1; take <= 5; take++)
        {
            InstanceLock? claim = InstanceLock.Acquire(key, []);
            Assert.IsNotNull(claim, $"take {take}: an unused key is claimable");

            // wall-clock-exempt: the listener has no observable handshake, so parking it in the
            // wait takes a moment; what is asserted is survival, not elapsed time.
            Thread.Sleep(50);

            claim!.Dispose();
        }

        using InstanceLock? last = InstanceLock.Acquire(key, []);
        Assert.IsNotNull(last, "the key is still claimable once every claim has been released");
    }

    /// <summary>A key the platform cannot build a pipe name for still leaves a running application.</summary>
    /// <remarks>
    /// The pipe name carries the temporary directory in front of it, and a Unix domain socket path
    /// is capped at 104 bytes. A key long enough to pass that cap made the listener throw while
    /// creating the pipe - on its own thread, where the throw ended the process. The launch that
    /// cannot be forwarded to is the only thing that should be lost.
    /// </remarks>
    [TestMethod]
    public void AKeyTooLongForThePipePathLeavesTheProcessRunning()
    {
        // Long enough to overrun the socket path once the temporary directory is in front of it,
        // short enough that the mutex - which has a far larger limit - is still taken.
        string key = "kolvir-" + new string('k', 60);

        using InstanceLock? claim = InstanceLock.Acquire(key, []);

        Assert.IsNotNull(claim, "the claim is the mutex, so it is taken even when the pipe cannot be");
    }
}
