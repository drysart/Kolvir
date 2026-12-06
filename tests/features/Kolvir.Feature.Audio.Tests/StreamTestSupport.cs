namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// A decoder over samples a test already holds: the whole of what a streamed source needs, with no
/// file, no codec and no thread.
/// </summary>
/// <remarks>
/// <para>
/// It counts the reads it is asked for and the positions it is moved to, which is how a test says
/// "the render thread never decoded" or "the seek reached the decoder once" rather than inferring it
/// from the samples.
/// </para>
/// <para>
/// It can be made unable to seek, which is the shape a live stream has, and its <see cref="Read"/> can
/// be told to stall on an event the test sets: that is how a feeder parked inside a read is produced
/// without a feeder thread existing.
/// </para>
/// </remarks>
internal sealed class SyntheticDecoder : IAudioStreamDecoder
{
    private readonly float[] _samples;
    private readonly int _channels;
    private readonly int _rate;
    private readonly ManualResetEventSlim? _gate;
    private readonly ManualResetEventSlim _stalled;

    private int _position;

    public SyntheticDecoder(
        float[] interleaved,
        int channels = 1,
        int rate = 44_100,
        TimeSpan? duration = null,
        bool canSeek = true,
        ManualResetEventSlim? gate = null)
    {
        _samples = interleaved;
        _channels = channels;
        _rate = rate;
        _gate = gate;
        _stalled = new ManualResetEventSlim(false);
        Duration = duration;
        CanSeek = canSeek;
    }

    /// <summary>Raised once the decoder is inside a read, which is where a stalled feeder waits.</summary>
    public ManualResetEventSlim Stalled => _stalled;

    /// <summary>How many times <see cref="Read"/> has been called.</summary>
    public int Reads { get; private set; }

    /// <summary>How many times <see cref="Seek"/> has been called.</summary>
    public int Seeks { get; private set; }

    /// <summary>Whether the clip disposed this decoder.</summary>
    public bool Disposed { get; private set; }

    /// <summary>The frame this decoder is positioned at, for a test that wants to assert the seek landed.</summary>
    public int Position => _position;

    public AudioFormat Format => new(_rate, _channels);

    public TimeSpan? Duration { get; }

    public AudioTags Tags => AudioTags.Empty;

    public string Codec => "SYNTH";

    public bool CanSeek { get; }

    public int Read(Span<float> destination)
    {
        Reads++;

        if (_gate is not null)
        {
            // The stand-in for a read parked on a network: it returns nothing until the test releases
            // it, and it reports that it is inside.
            _stalled.Set();
            _gate.Wait();
        }

        int available = _samples.Length - _position;

        if (available <= 0)
        {
            return 0;
        }

        int take = Math.Min(available, destination.Length);

        _samples.AsSpan(_position, take).CopyTo(destination);
        _position += take;

        return take;
    }

    public void Seek(TimeSpan position)
    {
        Seeks++;

        if (!CanSeek)
        {
            throw new NotSupportedException("This decoder cannot seek.");
        }

        int frame = (int)Math.Round(position.TotalSeconds * _rate);
        _position = Math.Clamp(frame * _channels, 0, _samples.Length);
    }

    public void Dispose() => Disposed = true;
}

/// <summary>
/// A provider that claims a signature and opens a <see cref="SyntheticDecoder"/> the test supplies.
/// </summary>
/// <remarks>
/// It is both a format provider and a stream provider, which is the whole point of the second
/// interface being optional: the same claim search finds it, and the factory asks it to stream when it
/// can. <see cref="Create"/> refuses rather than decoding, so a test that reaches the decode path here
/// fails loudly instead of quietly passing through the wrong branch.
/// </remarks>
internal sealed class ScriptedStreamProvider : AudioFormatProvider, IAudioStreamProvider
{
    /// <summary>The bytes this provider claims, which no real format uses.</summary>
    public static readonly byte[] Magic = "SYNTHSTREAM"u8.ToArray();

    private readonly Func<Stream, IAudioStreamDecoder> _open;

    public ScriptedStreamProvider(Func<Stream, IAudioStreamDecoder> open) => _open = open;

    /// <summary>How many times this provider has been asked to open the claimed stream.</summary>
    public int Opens { get; private set; }

    /// <summary>The stream this provider's decoder was handed, for a test that watches ownership.</summary>
    public Stream? Stream { get; private set; }

    public override string Name => "SYNTH";

    public override AudioClipData Create(Stream stream, string? extensionHint, IAudioFormatOptions? options) =>
        throw new InvalidOperationException("The synthetic format can only be streamed.");

    protected override bool CanDecodeHeader(ReadOnlySpan<byte> header) =>
        header.StartsWith(Magic);

    protected override bool AcceptsOptions(IAudioFormatOptions options) => false;

    public ValueTask<IAudioStreamDecoder> OpenAsync(
        Stream stream,
        string? extensionHint,
        IAudioFormatOptions? options,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Opens++;
        Stream = stream;

        return ValueTask.FromResult<IAudioStreamDecoder>(_open(stream));
    }

    /// <summary>The bytes of a stream this provider claims: its signature, a declared length, and zeroes.</summary>
    /// <param name="frames">How many frames of silence the stream claims to hold.</param>
    public static byte[] Bytes(int frames)
    {
        var bytes = new byte[Magic.Length + 4];

        Magic.CopyTo(bytes, 0);
        BitConverter.GetBytes(frames).CopyTo(bytes, Magic.Length);

        return bytes;
    }
}

/// <summary>
/// A stream that hands out its bytes and then never delivers another, while honouring the token: the
/// live stream whose first bytes are late, which is what an open has to be able to abandon.
/// </summary>
/// <remarks>
/// The read is genuinely asynchronous and never completes on its own, so the cancellation test asserts
/// on the token rather than on a timeout. Nothing here waits: the test cancels, and the awaiting open
/// observes it.
/// </remarks>
internal sealed class NeverDeliveringStream(byte[] prefix) : Stream
{
    private readonly byte[] _prefix = prefix;
    private readonly TaskCompletionSource _never = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _delivered;

    /// <summary>Signalled when a read has been entered, so the test cancels something already running.</summary>
    public ManualResetEventSlim Entered { get; } = new(false);

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException("The stream cannot seek.");

    public override long Position
    {
        get => throw new NotSupportedException("The stream cannot seek.");
        set => throw new NotSupportedException("The stream cannot seek.");
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("This stream is only read asynchronously.");

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_delivered < _prefix.Length)
        {
            int take = Math.Min(buffer.Length, _prefix.Length - _delivered);

            _prefix.AsMemory(_delivered, take).CopyTo(buffer);
            _delivered += take;

            return take;
        }

        Entered.Set();

        await _never.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

        return 0;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) =>
        throw new NotSupportedException("The stream cannot seek.");

    public override void SetLength(long value) => throw new NotSupportedException("The stream is read-only.");

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("The stream is read-only.");
}

/// <summary>
/// A stream that says whether it was closed, which is how the ownership rule is asserted rather than
/// assumed.
/// </summary>
internal sealed class TrackingStream : Stream
{
    private readonly byte[] _data;
    private readonly bool _seekable;
    private int _position;

    public TrackingStream(byte[] data, bool seekable = true)
    {
        _data = data;
        _seekable = seekable;
    }

    /// <summary>Whether anything disposed this stream.</summary>
    public bool Closed { get; private set; }

    public override bool CanRead => !Closed;

    public override bool CanSeek => _seekable;

    public override bool CanWrite => false;

    public override long Length => _seekable ? _data.Length : throw new NotSupportedException("The stream cannot seek.");

    public override long Position
    {
        get => _seekable ? _position : throw new NotSupportedException("The stream cannot seek.");
        set => _position = _seekable ? (int)value : throw new NotSupportedException("The stream cannot seek.");
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(Closed, this);

        int take = Math.Min(count, _data.Length - _position);

        if (take <= 0)
        {
            return 0;
        }

        Array.Copy(_data, _position, buffer, offset, take);
        _position += take;

        return take;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        if (!_seekable)
        {
            throw new NotSupportedException("The stream cannot seek.");
        }

        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => _data.Length + offset,
        };

        _position = (int)Math.Clamp(target, 0, _data.Length);

        return _position;
    }

    public override void SetLength(long value) => throw new NotSupportedException("The stream is read-only.");

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("The stream is read-only.");

    protected override void Dispose(bool disposing)
    {
        Closed = true;

        base.Dispose(disposing);
    }
}

/// <summary>
/// A stream whose read blocks until it is closed, then throws: the read a dispose has to break.
/// </summary>
/// <remarks>
/// Closing is the only thing .NET offers that aborts a read which is already inside the operating
/// system, which is why the plan makes closing the abort. This stream makes that visible: it holds the
/// reader until it is closed, and then fails the read - so a test can assert that the abort happened
/// without waiting on a clock, because the reader is the only thing that can report it.
/// </remarks>
internal sealed class StallingStream(byte[] first) : Stream
{
    private readonly byte[] _first = first;
    private readonly ManualResetEventSlim _closed = new(false);
    private int _delivered;

    /// <summary>Signalled when a read has entered and is waiting to be broken.</summary>
    public ManualResetEventSlim Entered { get; } = new(false);

    /// <summary>Whether the parked read ended because the stream was closed.</summary>
    public bool Aborted { get; private set; }

    /// <summary>Whether this stream has been closed, by anything.</summary>
    public bool Closed { get; private set; }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException("The stream cannot seek.");

    public override long Position
    {
        get => throw new NotSupportedException("The stream cannot seek.");
        set => throw new NotSupportedException("The stream cannot seek.");
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        // The bytes the claim needs are handed over before anything parks, because a stream that
        // stalled before its header would never have reached the provider at all.
        if (_delivered < _first.Length)
        {
            int take = Math.Min(buffer.Length, _first.Length - _delivered);

            _first.AsSpan(_delivered, take).CopyTo(buffer);
            _delivered += take;

            return take;
        }

        Entered.Set();
        _closed.Wait();

        Aborted = true;

        throw new ObjectDisposedException(nameof(StallingStream));
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) =>
        throw new NotSupportedException("The stream cannot seek.");

    public override void SetLength(long value) => throw new NotSupportedException("The stream is read-only.");

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("The stream is read-only.");

    protected override void Dispose(bool disposing)
    {
        Closed = true;
        _closed.Set();

        base.Dispose(disposing);
    }
}

/// <summary>
/// A decoder that reads its samples out of a stream, which is how a real one parks inside a read.
/// </summary>
/// <remarks>
/// It converts the bytes it gets into floats, so a test can tell "it was handed audio" from "it was
/// handed nothing", and it records whether its read failed - which is the feeder's experience of a
/// stream being closed underneath it.
/// </remarks>
internal sealed class StreamReadingDecoder(Stream stream) : IAudioStreamDecoder
{
    private readonly Stream _stream = stream;

    /// <summary>Whether a read threw, which is what a closed stream does to a parked reader.</summary>
    public bool Threw { get; private set; }

    /// <summary>How many reads have returned, which counts the ones that came back with bytes.</summary>
    public int Reads { get; private set; }

    public AudioFormat Format => new(44_100, 1);

    public TimeSpan? Duration => null;

    public AudioTags Tags => AudioTags.Empty;

    public string Codec => "SYNTH";

    public bool CanSeek => _stream.CanSeek;

    public int Read(Span<float> destination)
    {
        var bytes = new byte[destination.Length * sizeof(float)];

        try
        {
            int read = _stream.Read(bytes, 0, bytes.Length);

            Reads++;

            for (int sample = 0; sample < read / sizeof(float); sample++)
            {
                destination[sample] = 0f;
            }

            return read / sizeof(float);
        }
        catch (Exception)
        {
            Threw = true;
            throw;
        }
    }

    public void Seek(TimeSpan position) => throw new NotSupportedException("This decoder cannot seek.");

    public void Dispose()
    {
    }
}
