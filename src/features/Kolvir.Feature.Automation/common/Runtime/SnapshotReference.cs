namespace Kolvir.Feature.Automation;

/// <summary>The process figures that do not change while the process runs.</summary>
/// <remarks>
/// One field, read once at type load, and only ever used as the fallback for a platform that will
/// not report the process's own start time. It is not a clock and nothing is scheduled off it.
/// </remarks>
internal static class SnapshotReference
{
    /// <summary><see cref="Environment.TickCount64"/> when this assembly first reported something.</summary>
    internal static readonly long ProcessTicks = Environment.TickCount64;
}
