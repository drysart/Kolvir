using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// The gate a window's frame request manager asks before it queues or delivers a frame: D10's
/// <c>IsIconic</c> beside <c>DWMWA_CLOAKED</c>, and the handle a recreation replaces.
/// </summary>
/// <remarks>
/// The gate is the half of "a minimised window stops" this backend answers itself, which is what
/// makes it testable here: the question is the two DWM answers, and the fake supplies them. That a
/// GTK4 or AppKit window really stops is the hardware pass; that this one refuses to deliver when
/// the compositor says the window is not showing is this test.
/// </remarks>
[TestClass]
[TestCategory("Platform.Win32")]
public sealed class Win32FrameGateTests
{
    [TestMethod]
    public void AGateWithNoHandleIsClosed()
    {
        var gate = new Win32FrameGate(new FakeWin32FrameInterop());

        Assert.IsFalse(gate.IsOpen, "a window that does not exist yet cannot show a frame");
    }

    [TestMethod]
    public void AWindowThatIsNeitherMinimisedNorCloakedIsOpen()
    {
        var interop = new FakeWin32FrameInterop();
        var gate = new Win32FrameGate(interop);
        var hwnd = new IntPtr(0x1234);

        gate.Rebind(hwnd);

        Assert.IsTrue(gate.IsOpen);
        Assert.AreEqual(hwnd, interop.LastGateHandle, "the gate asked about the handle it holds");
    }

    [TestMethod]
    public void AMinimisedWindowIsClosed()
    {
        var interop = new FakeWin32FrameInterop { Minimized = true };
        var gate = new Win32FrameGate(interop);

        gate.Rebind(new IntPtr(0x1234));

        Assert.IsFalse(gate.IsOpen, "IsIconic is one of the two questions");
    }

    [TestMethod]
    public void ACloakedWindowIsClosed()
    {
        var interop = new FakeWin32FrameInterop { Cloaked = true };
        var gate = new Win32FrameGate(interop);

        gate.Rebind(new IntPtr(0x1234));

        Assert.IsFalse(gate.IsOpen, "a window on another virtual desktop is not delivered to");
    }

    [TestMethod]
    public void ARestoredWindowIsOpenAgainWithoutBeingReattached()
    {
        var interop = new FakeWin32FrameInterop { Minimized = true };
        var gate = new Win32FrameGate(interop);

        gate.Rebind(new IntPtr(0x1234));

        Assert.IsFalse(gate.IsOpen);

        interop.Minimized = false;

        Assert.IsTrue(gate.IsOpen, "the answer is recomputed, never cached");
    }

    [TestMethod]
    public void ARecreatedWindowIsAskedAboutItsNewHandle()
    {
        var interop = new FakeWin32FrameInterop();
        var gate = new Win32FrameGate(interop);
        var replacement = new IntPtr(0x2222);

        gate.Rebind(new IntPtr(0x1111));
        Assert.IsTrue(gate.IsOpen);

        // What the manager does on WindowPhase.NativeWindowRecreated.
        gate.Rebind(replacement);

        Assert.IsTrue(gate.IsOpen);
        Assert.AreEqual(replacement, interop.LastGateHandle, "the old handle is not asked about again");
    }

    [TestMethod]
    public void AClosedWindowIsClosed()
    {
        var interop = new FakeWin32FrameInterop();
        var gate = new Win32FrameGate(interop);

        gate.Rebind(new IntPtr(0x1234));
        gate.Forget();

        Assert.IsFalse(gate.IsOpen);
    }
}
