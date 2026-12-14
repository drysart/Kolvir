namespace Kolvir.Feature.Audio.Tests;

#if DEBUG
/// <summary>Tests the native renderer's tolerance for transient managed allocations.</summary>
[TestClass]
public sealed class RenderAllocationGuardTests
{
    [TestMethod]
    public void OneAllocatingQuantumFollowedByCleanQuantaIsNotReported()
    {
        var guard = new RenderAllocationGuard();

        Assert.IsNull(guard.Record(12, "a node"));
        Assert.IsNull(guard.Record(0, "a node"));
        Assert.IsNull(guard.Record(0, "a node"));
        Assert.IsNull(guard.Record(0, "a node"));
    }

    [TestMethod]
    public void ACleanQuantumResetsTheAllocationStreak()
    {
        var guard = new RenderAllocationGuard();

        Assert.IsNull(guard.Record(12, "a node"));
        Assert.IsNull(guard.Record(0, "a node"));
        Assert.IsNull(guard.Record(24, "a node"));
    }

    [TestMethod]
    public void ThreeConsecutiveAllocatingQuantaReportTheWhereAndBothAmounts()
    {
        var guard = new RenderAllocationGuard();

        Assert.IsNull(guard.Record(12, "the application's TestProcessor processor"));
        Assert.IsNull(guard.Record(24, "the application's TestProcessor processor"));

        string? message = guard.Record(36, "the application's TestProcessor processor");

        Assert.IsNotNull(message);
        StringAssert.Contains(message, "36 byte(s)");
        StringAssert.Contains(message, "after 24 in the one before it");
        StringAssert.Contains(message, "in the application's TestProcessor processor");
        StringAssert.Contains(message, "A node renders from memory the graph owns");
    }
}
#endif
