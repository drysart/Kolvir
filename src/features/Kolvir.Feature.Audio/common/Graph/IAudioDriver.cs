namespace Kolvir.Feature.Audio;

/// <summary>
/// What asks a context to render: a device, a thread, a loop, or nothing at all.
/// </summary>
/// <remarks>
/// The renderer is the same for all of them, which is the point: a node that renders in a realtime
/// context and not in an offline one would be two implementations of one node. What a driver adds
/// is pacing and a place for the samples to go, and it is the only part that differs.
/// </remarks>
internal interface IAudioDriver : IDisposable
{
    /// <summary>The one-line diagnostic for what this context renders into.</summary>
    string Path { get; }

    /// <summary>How much delay the context adds before a sample is heard.</summary>
    TimeSpan BaseLatency { get; }

    /// <summary>The output latency, measured where it can be and estimated where it cannot.</summary>
    AudioLatency OutputLatency { get; }

    /// <summary>Starts rendering, completing when the context is actually running.</summary>
    /// <param name="context">The context being transitioned.</param>
    Task ResumeAsync(AudioContext context);

    /// <summary>Stops rendering without closing anything.</summary>
    /// <param name="context">The context being transitioned.</param>
    Task SuspendAsync(AudioContext context);

    /// <summary>Ends rendering for good, completing once nothing can render again.</summary>
    /// <param name="context">The context being transitioned.</param>
    Task CloseAsync(AudioContext context);
}
