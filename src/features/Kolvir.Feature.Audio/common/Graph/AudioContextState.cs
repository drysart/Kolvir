namespace Kolvir.Feature.Audio;

/// <summary>
/// What a context is doing: whether it is rendering, and whether it can ever render again.
/// </summary>
public enum AudioContextState
{
    /// <summary>
    /// The context exists and renders nothing. <see cref="AudioContext.CurrentTime"/> does not
    /// advance. Every context starts here, which is what makes constructing one cheap.
    /// </summary>
    Suspended,

    /// <summary>
    /// The context is rendering. <see cref="AudioContext.CurrentTime"/> advances, which is the
    /// whole meaning of the state: a thread existing is not it, and a device with no sound is not
    /// a reason to leave it.
    /// </summary>
    Running,

    /// <summary>
    /// The context has been closed and is unusable. Every later call on it, and on every node that
    /// belongs to it, throws <see cref="ObjectDisposedException"/>.
    /// </summary>
    Closed,
}
