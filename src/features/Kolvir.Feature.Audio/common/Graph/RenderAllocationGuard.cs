namespace Kolvir.Feature.Audio;

/// <summary>Holds native render allocation measurements until they persist across several quanta.</summary>
/// <remarks>
/// <para>
/// A transient runtime cost is not evidence that a node allocates on every quantum. In CI,
/// <c>NativeAudioGraphTests.ALoopingStreamWrapsTheSameOnBothSides</c> saw a one-off 6600-byte
/// allocation on Windows after warm-up, consistent with re-JIT or type resolution on the render
/// thread. Requiring three consecutive allocating quanta filters that noise while catching a
/// persistent node allocation within about 9 ms.
/// </para>
/// </remarks>
internal sealed class RenderAllocationGuard
{
    private const int RequiredConsecutiveAllocations = 3;

    private int _consecutiveAllocatingQuanta;
    private long _previousQuantumAllocatedBytes;

    /// <summary>Records one guarded quantum and returns a diagnostic when allocation persists.</summary>
    /// <param name="allocatedBytes">The number of managed bytes allocated during this quantum.</param>
    /// <param name="where">The processor or node to name if the allocation streak reaches its limit.</param>
    /// <returns>The failure message when the threshold is reached; otherwise, <see langword="null"/>.</returns>
    internal string? Record(long allocatedBytes, string where)
    {
        long previousQuantumAllocatedBytes = _previousQuantumAllocatedBytes;
        _previousQuantumAllocatedBytes = allocatedBytes;

        if (allocatedBytes == 0)
        {
            _consecutiveAllocatingQuanta = 0;
            return null;
        }

        _consecutiveAllocatingQuanta++;

        if (_consecutiveAllocatingQuanta != RequiredConsecutiveAllocations)
        {
            return null;
        }

        return $"The graph allocated {allocatedBytes} byte(s) while rendering a quantum, after "
            + $"{previousQuantumAllocatedBytes} in the one before it, in {where}. A node renders from "
            + "memory the graph owns: an allocation here is a click on a loaded machine and an invisible "
            + "one on a quiet one.";
    }
}
