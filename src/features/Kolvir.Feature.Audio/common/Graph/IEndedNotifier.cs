namespace Kolvir.Feature.Audio;

/// <summary>A node whose processing can finish, and whose handler must run after the render quantum.</summary>
/// <remarks>
/// The renderer raises these once the quantum has been rendered, because a handler is application code
/// and the render region is the one place it must not run: the allocation guard measures that region,
/// and a handler that posted to the UI thread would fail it for a reason that is not a bug.
/// </remarks>
internal interface IEndedNotifier
{
    /// <summary>Delivers the end to whatever is listening, on the render thread but outside the quantum.</summary>
    void RaiseEnded();
}
