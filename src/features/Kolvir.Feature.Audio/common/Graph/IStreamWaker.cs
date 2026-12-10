namespace Kolvir.Feature.Audio;

/// <summary>
/// What a native graph tells a streamed source's feeder: that the quantum made room in its ring.
/// </summary>
/// <remarks>
/// <para>
/// The managed walk signals the feeder from the processor, which runs on the render thread inside the
/// node it belongs to. A native graph renders slots, so the renderer is the one that knows a quantum is
/// over - and it signals after it, through this.
/// </para>
/// <para>
/// It matters twice over. A feeder that is never woken fills the ring once and then waits for the rest of
/// the sound; a feeder that is woken on a condition that is never true spins instead, which is a whole
/// core spent asking a ring that is already full whether it has room.
/// </para>
/// </remarks>
internal interface IStreamWaker
{
    /// <summary>Tells the feeder to look at the ring again, if there is a block's worth of room in it.</summary>
    void WakeIfRoom();
}
