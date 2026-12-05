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
    /// <summary>How long each poll waits between two looks at the condition.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(20);

    public static void True(Func<bool> condition, string message, TimeSpan? timeout = null)
    {
        // The deadline is the cancellation source's and the pause between polls is a wait on that
        // source's handle, so the timeout is a hang guard rather than a threshold: a slow runner
        // makes this wait longer and changes nothing about the answer.
        using var timeoutSource = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));

        while (!timeoutSource.IsCancellationRequested)
        {
            if (condition())
            {
                return;
            }

            timeoutSource.Token.WaitHandle.WaitOne(PollInterval);
        }

        Assert.Fail(message);
    }
}
