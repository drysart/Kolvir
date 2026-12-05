namespace Kolvir.Feature.Audio;

/// <summary>What the UI thread is asking the render thread to do between quanta.</summary>
internal enum GraphCommandKind
{
    /// <summary>A node exists and may appear in a render order.</summary>
    Register,

    /// <summary>Make one edge.</summary>
    Connect,

    /// <summary>Remove one edge.</summary>
    Disconnect,

    /// <summary>A node is gone and its memory may be released.</summary>
    Retire,

    /// <summary>Run a delegate against a node's processor.</summary>
    Work,
}

/// <summary>
/// One thing the render thread must do at the next quantum boundary: change an edge, or run work
/// against a processor.
/// </summary>
/// <remarks>
/// Two payload kinds and one queue, because two queues would be two mechanisms for the same job.
/// A topology command is "now", and a work command is "as soon as there is a gap between quanta".
/// </remarks>
internal readonly struct GraphCommand
{
    private GraphCommand(
        GraphCommandKind kind,
        AudioNodeCore? node,
        AudioNodeCore? other,
        int output,
        int input,
        Action<object>? work,
        object? target)
    {
        Kind = kind;
        Node = node;
        Other = other;
        Output = output;
        Input = input;
        Work = work;
        Target = target;
    }

    public GraphCommandKind Kind { get; }

    public AudioNodeCore? Node { get; }

    public AudioNodeCore? Other { get; }

    public int Output { get; }

    public int Input { get; }

    public Action<object>? Work { get; }

    public object? Target { get; }

    public static GraphCommand Register(AudioNodeCore node) =>
        new(GraphCommandKind.Register, node, null, 0, 0, null, null);

    public static GraphCommand Connect(AudioNodeCore source, AudioNodeCore destination, int output, int input) =>
        new(GraphCommandKind.Connect, source, destination, output, input, null, null);

    public static GraphCommand Disconnect(AudioNodeCore source, AudioNodeCore destination, int output, int input) =>
        new(GraphCommandKind.Disconnect, source, destination, output, input, null, null);

    public static GraphCommand Retire(AudioNodeCore node) =>
        new(GraphCommandKind.Retire, node, null, 0, 0, null, null);

    public static GraphCommand Do(Action<object> work, object target) =>
        new(GraphCommandKind.Work, null, null, 0, 0, work, target);
}

/// <summary>
/// The one queue between the UI thread and the render thread: single producer, single consumer,
/// fixed size, and it drops rather than blocks.
/// </summary>
/// <remarks>
/// <para>
/// A render thread with no room to block must not block and must not throw, so a full queue drops
/// the newest command and counts it. The count is public on the context because a dropped topology
/// command is a missing edge and a dropped work command is work that never happened - both
/// application bugs that would otherwise be silent.
/// </para>
/// <para>
/// The render thread drains until the queue is empty but stops after a fixed number per quantum, so
/// a UI thread adding edges in a loop cannot starve the renderer; whatever is left waits for the
/// next quantum. The graph a listener hears is therefore always one that existed in full.
/// </para>
/// </remarks>
internal sealed class CommandRing
{
    /// <summary>How many commands fit before the newest is dropped.</summary>
    public const int Capacity = 256;

    /// <summary>The most commands one quantum applies.</summary>
    public const int DrainLimit = 64;

    private readonly GraphCommand[] _entries = new GraphCommand[Capacity];
    private int _head;
    private int _tail;
    private long _dropped;

    /// <summary>How many commands have been dropped for want of room.</summary>
    public long DroppedCount => Interlocked.Read(ref _dropped);

    /// <summary>Queues one command. Called on the UI thread only.</summary>
    /// <param name="command">The command to queue.</param>
    /// <returns>True when it was queued, false when it was dropped.</returns>
    public bool TryEnqueue(in GraphCommand command)
    {
        int tail = Volatile.Read(ref _tail);
        int next = (tail + 1) % Capacity;

        if (next == Volatile.Read(ref _head))
        {
            Interlocked.Increment(ref _dropped);
            return false;
        }

        _entries[tail] = command;
        Volatile.Write(ref _tail, next);
        return true;
    }

    /// <summary>Takes the oldest command. Called on the render thread only.</summary>
    /// <param name="command">The command, when there was one.</param>
    /// <returns>True when a command was taken.</returns>
    public bool TryDequeue(out GraphCommand command)
    {
        int head = Volatile.Read(ref _head);

        if (head == Volatile.Read(ref _tail))
        {
            command = default;
            return false;
        }

        command = _entries[head];
        _entries[head] = default;
        Volatile.Write(ref _head, (head + 1) % Capacity);
        return true;
    }
}
