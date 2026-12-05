namespace Kolvir.Feature.Audio;

/// <summary>
/// How often a parameter's value is recomputed while a quantum is rendered.
/// </summary>
public enum AudioParamAutomationRate
{
    /// <summary>
    /// A value per frame: an automated gain can change 128 times in a quantum. When the timeline
    /// produces the same value at both ends of a quantum the node is told it is constant and reads
    /// one number, so an unautomated parameter costs nothing extra.
    /// </summary>
    ARate,

    /// <summary>
    /// One value per quantum, taken at its start. An event inside the quantum takes effect at the
    /// next one.
    /// </summary>
    KRate,
}
