namespace Kolvir.Feature.Audio;

/// <summary>
/// One parameter an <see cref="AudioProcessor"/> declares, so its node can build the
/// <see cref="AudioParam"/> for it.
/// </summary>
/// <remarks>
/// The specification''s <c>AudioParamDescriptor</c>, with the same four things in it: a name, a default,
/// and a range, plus how often the value is recomputed. The set is read once, at construction, and
/// frozen into parameters that never change afterwards - which is the half of the old rule that
/// matters, now that the descriptors come off an instance.
/// </remarks>
public readonly struct AudioParamDescriptor
{
    /// <summary>Declares one parameter.</summary>
    /// <param name="name">The name it is reached by, which is unique within its node.</param>
    /// <param name="defaultValue">The value before anything is scheduled.</param>
    /// <param name="minValue">The lowest value accepted.</param>
    /// <param name="maxValue">The highest value accepted.</param>
    /// <param name="automationRate">How often the value is recomputed within a quantum.</param>
    public AudioParamDescriptor(
        string name,
        float defaultValue,
        float minValue,
        float maxValue,
        AudioParamAutomationRate automationRate = AudioParamAutomationRate.ARate)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        Name = name;
        DefaultValue = defaultValue;
        MinValue = minValue;
        MaxValue = maxValue;
        AutomationRate = automationRate;
    }

    /// <summary>The name the parameter is reached by.</summary>
    public string Name { get; }

    /// <summary>The value it has before anything is scheduled.</summary>
    public float DefaultValue { get; }

    /// <summary>The lowest value it accepts.</summary>
    public float MinValue { get; }

    /// <summary>The highest value it accepts.</summary>
    public float MaxValue { get; }

    /// <summary>How often the value is recomputed within a quantum.</summary>
    public AudioParamAutomationRate AutomationRate { get; }
}