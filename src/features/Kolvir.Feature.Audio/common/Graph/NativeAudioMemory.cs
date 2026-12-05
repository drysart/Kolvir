using System.Runtime.InteropServices;

namespace Kolvir.Feature.Audio;

/// <summary>
/// The allocation the graph's buffers live in: native memory, zeroed, never moved.
/// </summary>
/// <remarks>
/// <para>
/// The graph keeps everything it reads on the render thread out of the managed heap. A garbage
/// collection triggered by an application's allocation stops every thread, so a plane array that
/// the runtime may move is a plane the render thread can be interrupted in the middle of.
/// <c>NativeMemory</c> removes that one cause - it does not remove the pause, which no discipline
/// inside the graph can.
/// </para>
/// <para>
/// It is also what keeps the render path allocation-free: a node is handed a
/// <see cref="Span{T}"/> over memory that already existed, so a quantum costs no allocation at all.
/// </para>
/// </remarks>
internal static unsafe class NativeAudioMemory
{
    /// <summary>
    /// Allocates <paramref name="count"/> elements of native memory, zeroed.
    /// </summary>
    /// <typeparam name="T">An unmanaged element type, in practice <see cref="float"/> or a pointer.</typeparam>
    /// <param name="count">How many elements to allocate. Zero allocates nothing.</param>
    public static T* AllocateZeroed<T>(int count)
        where T : unmanaged
    {
        if (count <= 0)
        {
            return null;
        }

        return (T*)NativeMemory.AllocZeroed((nuint)count, (nuint)sizeof(T));
    }

    /// <summary>
    /// Allocates a table of plane pointers, zeroed.
    /// </summary>
    /// <param name="count">How many pointers the table holds.</param>
    /// <remarks>
    /// A pointer type cannot be a generic argument, so a table of pointers gets its own method
    /// rather than the generic one above.
    /// </remarks>
    public static float** AllocatePointers(int count) =>
        count <= 0 ? null : (float**)NativeMemory.AllocZeroed((nuint)count, (nuint)sizeof(void*));

    /// <summary>
    /// Releases a table of plane pointers and forgets it.
    /// </summary>
    /// <param name="pointers">The table, which is set to null.</param>
    public static void FreePointers(ref float** pointers)
    {
        if (pointers is null)
        {
            return;
        }

        NativeMemory.Free(pointers);
        pointers = null;
    }

    /// <summary>
    /// Releases memory from <see cref="AllocateZeroed{T}"/> and forgets the pointer.
    /// </summary>
    /// <typeparam name="T">The element type it was allocated as.</typeparam>
    /// <param name="pointer">The pointer, which is set to null.</param>
    public static void Free<T>(ref T* pointer)
        where T : unmanaged
    {
        if (pointer is null)
        {
            return;
        }

        NativeMemory.Free(pointer);
        pointer = null;
    }
}
