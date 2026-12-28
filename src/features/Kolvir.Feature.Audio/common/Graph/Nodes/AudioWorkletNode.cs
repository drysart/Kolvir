namespace Kolvir.Feature.Audio;

/// <summary>
/// The application's own processing, hosted in the graph: a node over an <see cref="AudioProcessor"/>
/// that this library did not write.
/// </summary>
/// <typeparam name="TProcessor">The processor type, which the enqueue members are typed by.</typeparam>
/// <remarks>
/// <para>
/// <b>The constructor takes a func that builds the processor, not a processor.</b> A browser's
/// <c>new AudioWorkletNode(ctx, 'name')</c> has the runtime construct the processor and the caller
/// supply only the recipe; a name registry was the half of that we do not need, and a func is the
/// other half we do. There is no <c>AudioWorklet</c> type, no <c>AddModule</c> and no registry, because
/// the processor is already an ordinary type in the application's own assembly: nothing to fetch,
/// nothing to compile, nothing to name and nothing to resolve. Configuration is the func's object
/// initialiser rather than a name plus a string-keyed bag.
/// </para>
/// <para>
/// <b>The func is called exactly once, on the caller's thread, never on the render thread</b>, and the
/// instance it returns is the one the node renders with. Construction reads
/// <see cref="AudioProcessor.ParameterDescriptors"/> and <see cref="AudioProcessor.TailTime"/> straight
/// off that instance, which is why the descriptors are an instance member. Two nodes built from one
/// func get two processors, which is both the right default and the only possibility - there is no
/// object for a caller to hand to a second node, so sharing is unrepresentable rather than checked.
/// </para>
/// <para>
/// <b>There is no message port, and that is deliberate.</b> A browser's port exists because its
/// worklet has no shared memory: only <c>SharedArrayBuffer</c> and structured cloning. Here the
/// processor is an ordinary object on the same heap as the UI thread, so copying that boundary would
/// buy the illusion of isolation and nothing else. Configuration: <see cref="Enqueue"/>, which runs on
/// the render thread at a quantum boundary. Notification: <c>Application.BeginInvoke</c>, which is how
/// <c>Ended</c> and <c>FramePainted</c> already reach the UI thread. Anything continuously valued
/// belongs on an <see cref="AudioParam"/>, because a parameter is sample-accurate and a command is
/// only as smooth as the boundaries are frequent.
/// </para>
/// <para>
/// <b>What it is not.</b> It is not a sandbox: the processor shares this heap, has no thread of its
/// own and no privilege, and may allocate, lock or loop for ever - an infinite loop stalls the render
/// thread, which is a dropout and not a crash. What it is promised is that it never runs on the UI
/// thread, never sees an interleaved buffer, and always gets exactly 128 frames per call. A processor
/// that throws is silenced and taken out of the graph, like any other node, and the fault is reported
/// once.
/// </para>
/// </remarks>
public sealed class AudioWorkletNode<TProcessor> : IAudioNode, IAudioNodeInternal
    where TProcessor : AudioProcessor
{
    private readonly AudioNodeCore _core;
    private readonly TProcessor _processor;
    private readonly AudioParam[] _parameters;
    private readonly string[] _names;

    /// <summary>Builds the processor and a node to host it.</summary>
    /// <param name="context">The context to render in.</param>
    /// <param name="create">The func that builds the processor, called exactly once.</param>
    /// <param name="numberOfInputs">How many inputs the processor reads, from 0 to 16.</param>
    /// <param name="numberOfOutputs">How many outputs it writes, from 0 to 16.</param>
    /// <exception cref="ArgumentNullException"><paramref name="create"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="create"/> returned null, or declared two parameters with one name.</exception>
    public AudioWorkletNode(
        AudioContext context,
        Func<TProcessor> create,
        int numberOfInputs = 1,
        int numberOfOutputs = 1)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(create);
        context.ThrowIfDisposed();

        _processor = create() ??
            throw new ArgumentException(
                "The func that builds a worklet's processor returned null, so there is nothing to render with.",
                nameof(create));

        var descriptors = _processor.ParameterDescriptors;
        _parameters = new AudioParam[descriptors.Length];
        _names = new string[descriptors.Length];

        for (int i = 0; i < descriptors.Length; i++)
        {
            var descriptor = descriptors[i];

            for (int previous = 0; previous < i; previous++)
            {
                if (string.Equals(_names[previous], descriptor.Name, StringComparison.Ordinal))
                {
                    throw new ArgumentException(
                        $"A processor declared two parameters called '{descriptor.Name}', and a parameter is " +
                        "reached by its name.",
                        nameof(create));
                }
            }

            _names[i] = descriptor.Name;
            _parameters[i] = new AudioParam(
                context,
                descriptor.DefaultValue,
                descriptor.MinValue,
                descriptor.MaxValue,
                descriptor.AutomationRate);
        }

        _processor.BindParameters(_parameters);

        _core = new AudioNodeCore(
            context,
            $"{nameof(AudioWorkletNode<TProcessor>)}<{typeof(TProcessor).Name}>",
            numberOfInputs,
            numberOfOutputs,
            _parameters,
            ChannelCountMode.Max,
            channelCount: 2,
            // A worklet is the one node whose work stays in C#: it is application code, so the crate
            // calls back into this processor rather than reproducing it. Everything else about the
            // node - its ports, its parameters, its edges - is the graph's.
            native: new WorkletNodeSpec(numberOfInputs, numberOfOutputs)
            {
                Kind = KolvirAudioAbi.NodeWorklet,
            },
            processor: _processor);
    }

    /// <summary>The parameters the processor declared, in the order it declared them.</summary>
    public IReadOnlyList<AudioParam> Parameters => _parameters;

    /// <summary>The parameter with one name, for a graph that was configured by name rather than by index.</summary>
    /// <param name="name">The name the descriptor gave it.</param>
    /// <exception cref="ArgumentException">The processor declared no parameter with that name.</exception>
    public AudioParam Parameter(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        for (int i = 0; i < _names.Length; i++)
        {
            if (string.Equals(_names[i], name, StringComparison.Ordinal))
            {
                return _parameters[i];
            }
        }

        throw new ArgumentException(
            $"This processor declared no parameter called '{name}'. It declared {_names.Length}: " +
            $"{( _names.Length == 0 ? "none" : string.Join(", ", _names))}.",
            nameof(name));
    }

    /// <summary>
    /// Queues work for the processor, which the render thread performs at the next quantum boundary.
    /// </summary>
    /// <param name="work">The work, which is given the processor.</param>
    /// <remarks>
    /// The same guarantee <see cref="IAudioNode.Connect"/> gets: a cross-thread entry point runs
    /// <em>between</em> quanta, never during one. This is for configuration - resetting a state, swapping
    /// a table - and not for anything continuously valued, which belongs on a parameter.
    /// </remarks>
    public void Enqueue(Action<TProcessor> work)
    {
        ArgumentNullException.ThrowIfNull(work);

        _core.Context.Renderer.Commands.TryEnqueue(
            GraphCommand.Do(_ => work(_processor), _processor));
    }

    /// <inheritdoc/>
    public AudioContext Context => _core.Context;

    /// <inheritdoc/>
    public int NumberOfInputs => _core.InputCount;

    /// <inheritdoc/>
    public int NumberOfOutputs => _core.OutputCount;

    /// <inheritdoc/>
    public ChannelCountMode ChannelCountMode
    {
        get => _core.ChannelCountMode;
        set => _core.ChannelCountMode = value;
    }

    /// <inheritdoc/>
    public ChannelInterpretation ChannelInterpretation
    {
        get => _core.ChannelInterpretation;
        set => _core.ChannelInterpretation = value;
    }

    /// <inheritdoc/>
    public int ChannelCount
    {
        get => _core.ChannelCount;
        set => _core.ChannelCount = value;
    }

    /// <inheritdoc/>
    AudioNodeCore IAudioNodeInternal.Core => _core;

    /// <inheritdoc/>
    public IAudioNode Connect(IAudioNode destination, int output = 0, int input = 0)
    {
        NodeConnections.Connect(_core, destination, output, input);
        return destination;
    }

    /// <inheritdoc/>
    public void Disconnect() => _core.Disconnect(null);

    /// <inheritdoc/>
    public void Disconnect(IAudioNode destination) => NodeConnections.Disconnect(_core, destination, -1, -1);

    /// <inheritdoc/>
    public void Disconnect(IAudioNode destination, int output) =>
        NodeConnections.Disconnect(_core, destination, output, -1);

    /// <inheritdoc/>
    public void Disconnect(IAudioNode destination, int output, int input) =>
        NodeConnections.Disconnect(_core, destination, output, input);

    /// <inheritdoc/>
    public void Dispose() => _core.Dispose();
}