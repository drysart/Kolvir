namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// Polling helpers, for the handful of facts only another thread can produce.
/// </summary>
/// <remarks>
/// Nothing here is a sleep standing in for a condition: each call polls for the condition a test
/// actually wants and fails with its own message when the deadline passes. That is the difference
/// between a test that is slow on a loaded machine and one that is wrong on one.
/// </remarks>
internal static class Eventually
{
    public static void True(Func<bool> condition, string message, TimeSpan? timeout = null)
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));

        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            Thread.Sleep(20);
        }

        Assert.Fail(message);
    }
}
