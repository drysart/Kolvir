namespace Kolvir.Feature.Audio;

/// <summary>
/// Mixes one connection's planes into the planes a node's input port has already summed.
/// </summary>
/// <remarks>
/// <para>
/// Mixing happens here rather than in a node, which is why a fan-in sum needs no help from the nodes
/// it feeds: by the time a node runs, its input is one set of planes at the node's channel count
/// and there is nothing left to know.
/// </para>
/// <para>
/// <see cref="ChannelInterpretation.Speakers"/> follows the specification's table, and the
/// coefficients are encoded verbatim rather than derived: they are the values a listener's ear has
/// already been tuned to in every browser, and a down-mix that subtly displaces the centre is worse
/// than one that is merely conventional. A channel count the table does not name falls back to
/// discrete mixing, which is what the specification says to do as well.
/// </para>
/// </remarks>
internal static unsafe class ChannelMixer
{
    /// <summary>Clears a port's planes.</summary>
    /// <param name="planes">The first plane of the port.</param>
    /// <param name="channels">How many planes the port has.</param>
    /// <param name="frames">How long each plane is.</param>
    public static void Clear(float* planes, int channels, int frames)
    {
        for (int channel = 0; channel < channels; channel++)
        {
            new Span<float>(planes + (channel * frames), frames).Clear();
        }
    }

    /// <summary>Adds one connection's output into a node's input.</summary>
    /// <param name="source">The first plane of the source port.</param>
    /// <param name="sourceChannels">How many channels the source has.</param>
    /// <param name="target">The first plane of the destination port.</param>
    /// <param name="targetChannels">How many channels the destination port has.</param>
    /// <param name="frames">Frames in the quantum.</param>
    /// <param name="interpretation">How to mix when the counts differ.</param>
    public static void Add(
        float* source,
        int sourceChannels,
        float* target,
        int targetChannels,
        int frames,
        ChannelInterpretation interpretation)
    {
        if (sourceChannels == targetChannels)
        {
            for (int channel = 0; channel < sourceChannels; channel++)
            {
                AddPlane(target + (channel * frames), source + (channel * frames), frames, 1f);
            }

            return;
        }

        if (interpretation == ChannelInterpretation.Discrete)
        {
            AddDiscrete(source, sourceChannels, target, targetChannels, frames);
            return;
        }

        switch (sourceChannels, targetChannels)
        {
            // Up-mixing: a mono or stereo signal spread across more channels.
            case (1, 2):
                AddPlane(target, source, frames, 1f);
                AddPlane(target + frames, source, frames, 1f);
                break;

            case (1, 4):
                AddPlane(target, source, frames, 1f);
                AddPlane(target + frames, source, frames, 1f);
                break;

            case (1, 6):
                // Mono becomes the centre channel: duplicating it into left and right as well would
                // be 3 dB louder than the source, and the specification puts it in C alone.
                AddPlane(target + (2 * frames), source, frames, 1f);
                break;

            case (2, 4):
                AddPlane(target, source, frames, 1f);
                AddPlane(target + frames, source + frames, frames, 1f);
                break;

            case (2, 6):
                AddPlane(target, source, frames, 1f);
                AddPlane(target + frames, source + frames, frames, 1f);
                break;

            case (4, 6):
                AddPlane(target, source, frames, 1f);
                AddPlane(target + frames, source + frames, frames, 1f);
                AddPlane(target + (4 * frames), source + (2 * frames), frames, 1f);
                AddPlane(target + (5 * frames), source + (3 * frames), frames, 1f);
                break;

            // Down-mixing: the specification's table, coefficient for coefficient.
            case (2, 1):
                AddPair(target, source, source + frames, frames, 0.5f);
                break;

            case (4, 1):
                AddQuadToMono(target, source, frames);
                break;

            case (6, 1):
                AddSixToMono(target, source, frames);
                break;

            case (4, 2):
                AddPair(target, source, source + (2 * frames), frames, 0.5f);
                AddPair(target + frames, source + frames, source + (3 * frames), frames, 0.5f);
                break;

            case (6, 2):
                AddSixToStereo(target, source, frames);
                break;

            case (6, 4):
                AddSixToQuad(target, source, frames);
                break;

            default:
                AddDiscrete(source, sourceChannels, target, targetChannels, frames);
                break;
        }
    }

    private static void AddDiscrete(
        float* source,
        int sourceChannels,
        float* target,
        int targetChannels,
        int frames)
    {
        int channels = Math.Min(sourceChannels, targetChannels);

        for (int channel = 0; channel < channels; channel++)
        {
            AddPlane(target + (channel * frames), source + (channel * frames), frames, 1f);
        }
    }

    private static void AddPlane(float* target, float* source, int frames, float gain)
    {
        for (int i = 0; i < frames; i++)
        {
            target[i] += source[i] * gain;
        }
    }

    private static void AddPair(float* target, float* first, float* second, int frames, float gain)
    {
        for (int i = 0; i < frames; i++)
        {
            target[i] += (first[i] + second[i]) * gain;
        }
    }

    private static void AddQuadToMono(float* target, float* source, int frames)
    {
        int f = frames;
        float* left = source;
        float* right = source + f;
        float* surroundLeft = source + (2 * f);
        float* surroundRight = source + (3 * f);

        for (int i = 0; i < frames; i++)
        {
            target[i] += 0.25f * (left[i] + right[i] + surroundLeft[i] + surroundRight[i]);
        }
    }

    private static void AddSixToMono(float* target, float* source, int frames)
    {
        int f = frames;
        float* left = source;
        float* right = source + f;
        float* centre = source + (2 * f);
        float* surroundLeft = source + (4 * f);
        float* surroundRight = source + (5 * f);
        float side = 0.70710678f;

        for (int i = 0; i < frames; i++)
        {
            target[i] += (side * (left[i] + right[i])) + centre[i] + (0.5f * (surroundLeft[i] + surroundRight[i]));
        }
    }

    private static void AddSixToStereo(float* target, float* source, int frames)
    {
        int f = frames;
        float* left = source;
        float* right = source + f;
        float* centre = source + (2 * f);
        float* surroundLeft = source + (4 * f);
        float* surroundRight = source + (5 * f);
        float side = 0.70710678f;

        for (int i = 0; i < frames; i++)
        {
            target[i] += left[i] + (side * (centre[i] + surroundLeft[i]));
            target[f + i] += right[i] + (side * (centre[i] + surroundRight[i]));
        }
    }

    private static void AddSixToQuad(float* target, float* source, int frames)
    {
        int f = frames;
        float* left = source;
        float* right = source + f;
        float* centre = source + (2 * f);
        float* surroundLeft = source + (4 * f);
        float* surroundRight = source + (5 * f);
        float side = 0.70710678f;

        for (int i = 0; i < frames; i++)
        {
            target[i] += left[i] + (side * centre[i]);
            target[f + i] += right[i] + (side * centre[i]);
            target[(2 * f) + i] += surroundLeft[i];
            target[(3 * f) + i] += surroundRight[i];
        }
    }
}
