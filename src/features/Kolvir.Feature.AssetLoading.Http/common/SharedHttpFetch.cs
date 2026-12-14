using System.Runtime.ExceptionServices;

namespace Kolvir.Feature.AssetLoading.Http;

/// <summary>
/// One network body shared by every consumer that joins while it is still arriving.
/// </summary>
/// <remarks>
/// <para>
/// The body is pumped once, on a pool thread, through a <see cref="TimeoutStream"/> of its own. With
/// the disk cache opted in, it is appended to the cache entry's temp file and flushed so every reader
/// can follow the growing file at its own position; without it, it grows in an in-memory buffer. A
/// disk failure in the middle of the pump falls back to a memory tail, so the load still succeeds.
/// Every consumer gets its own forward-only reader starting at position zero, so a decoder that joins
/// late can still read the bytes it missed.
/// </para>
/// <para>
/// The network request is ref-counted by the consumers attached to it. One consumer leaving leaves the
/// pump running for the others; the last one cancelling (or disposing its reader) aborts the request and
/// closes the body. The transport slot is owned by the shared fetch rather than by any consumer and is
/// released when the pump reaches the end of the body, fails, or is aborted.
/// </para>
/// </remarks>
internal sealed class SharedHttpFetch
{
    private const int ChunkSize = 16 * 1024;
    private const int PumpBufferSize = 16 * 1024;

    private readonly string _uri;
    private readonly Action _finished;
    private readonly CancellationTokenSource _abort = new();
    private readonly object _sync = new();
    private readonly List<Consumer> _consumers = [];
    private readonly List<byte[]> _chunks = [];

    private TimeoutStream? _body;
    private CancellationTokenSource? _linked;
    private TaskCompletionSource _currentSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _length;
    private int _lastChunkLength;
    private long _memoryStart;
    private long _fileLength;
    private string? _filePath;
    private CacheWriteSession? _cacheSession;
    private bool _fileMode;
    private bool _diskFailed;
    private State _state = State.Running;
    private Exception? _failure;
    private bool _finishedOnce;
    private volatile bool _aborted;

    /// <summary>Creates an in-flight shared fetch for one URI.</summary>
    /// <param name="uri">The canonical URI, kept for failure messages.</param>
    /// <param name="finished">Runs once when the body pump ends, to remove the entry and release the
    /// transport slot.</param>
    public SharedHttpFetch(string uri, Action finished)
    {
        _uri = uri;
        _finished = finished;
    }

    /// <summary>The outcome of trying to join an in-flight shared fetch.</summary>
    internal enum JoinOutcome
    {
        /// <summary>The consumer joined and received its own reader.</summary>
        Joined,

        /// <summary>The fetch was no longer running; the caller should start its own.</summary>
        NotRunning,

        /// <summary>The consumer's token was already cancelled.</summary>
        Canceled,
    }

    /// <summary>The token the request and pump are aborted with when the last consumer leaves.</summary>
    public CancellationToken AbortToken => _abort.Token;

    /// <summary>True once the last consumer has aborted this fetch.</summary>
    public bool IsAborted => _aborted;

    /// <summary>True while the body is still arriving and new consumers may join.</summary>
    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _state == State.Running && !_finishedOnce;
            }
        }
    }

    /// <summary>Registers the first consumer, before the response headers are known.</summary>
    /// <param name="token">The consumer's cancellation token.</param>
    /// <param name="consumer">The registered consumer, on success.</param>
    /// <returns>False when the token was already cancelled.</returns>
    public bool TryAddConsumer(CancellationToken token, out Consumer? consumer)
    {
        consumer = null;

        if (token.IsCancellationRequested)
        {
            return false;
        }

        var candidate = new Consumer(this, token);

        lock (_sync)
        {
            if (_state != State.Running || _finishedOnce)
            {
                return false;
            }

            _consumers.Add(candidate);
        }

        CancellationTokenRegistration registration = token.Register(
            static state =>
            {
                var added = (Consumer)state!;
                added.Owner.OnConsumerCancelled(added);
            },
            candidate);

        bool canceled;

        lock (_sync)
        {
            canceled = candidate.IsCanceled || candidate.IsReleased;

            if (!canceled)
            {
                candidate.Registration = registration;
            }
        }

        if (canceled)
        {
            registration.Dispose();

            return false;
        }

        consumer = candidate;

        return true;
    }

    /// <summary>Joins a running shared fetch and gives the consumer a reader starting at zero.</summary>
    /// <param name="token">The consumer's cancellation token.</param>
    /// <param name="reader">The consumer's own stream, on success.</param>
    /// <param name="consumer">The consumer registration, for detach/release.</param>
    /// <returns>Whether the join succeeded, the fetch was gone, or the token was cancelled.</returns>
    public JoinOutcome TryJoin(CancellationToken token, out Stream? reader, out Consumer? consumer)
    {
        reader = null;
        consumer = null;

        if (token.IsCancellationRequested)
        {
            return JoinOutcome.Canceled;
        }

        lock (_sync)
        {
            if (_state != State.Running || _finishedOnce)
            {
                return JoinOutcome.NotRunning;
            }
        }

        if (!TryAddConsumer(token, out Consumer? added))
        {
            lock (_sync)
            {
                return _state == State.Running && !_finishedOnce
                    ? JoinOutcome.Canceled
                    : JoinOutcome.NotRunning;
            }
        }

        consumer = added;
        reader = new Reader(this, added!);

        return JoinOutcome.Joined;
    }

    /// <summary>Makes the consumer-owned stream for an already registered consumer.</summary>
    /// <param name="consumer">The registered consumer.</param>
    /// <returns>A reader starting at position zero.</returns>
    public Stream CreateReader(Consumer consumer) => new Reader(this, consumer);

    /// <summary>Turns this fetch into a file-backed one writing the cache entry's temp body.</summary>
    /// <param name="session">The cache write session that owns the temp file.</param>
    /// <returns>False when the fetch already ended or was already file-backed; the caller should abort
    /// the session.</returns>
    public bool UseFile(CacheWriteSession session)
    {
        lock (_sync)
        {
            if (_state != State.Running || _finishedOnce || _fileMode)
            {
                return false;
            }

            _fileMode = true;
            _memoryStart = long.MaxValue;
            _cacheSession = session;
            _filePath = session.TempBodyPath;

            return true;
        }
    }

    /// <summary>Hands the body and linked request token to the pump and starts it on a pool thread.</summary>
    /// <param name="body">The deadline-owning body stream.</param>
    /// <param name="linked">The send's linked token source, kept alive so cancelling the shared fetch
    /// also cancels the request token observers still hold.</param>
    public void Attach(TimeoutStream body, CancellationTokenSource linked)
    {
        bool start;

        lock (_sync)
        {
            start = _state == State.Running && !_finishedOnce;

            if (start)
            {
                _body = body;
                _linked = linked;
            }
        }

        if (!start)
        {
            try
            {
                body.Dispose();
            }
            catch (Exception)
            {
                // The fetch was already aborted; nothing is waiting on this body.
            }

            try
            {
                linked.Dispose();
            }
            catch (Exception)
            {
                // The fetch was already aborted; the token has no users left.
            }

            Finish(State.Canceled, null);

            return;
        }

        _ = Task.Run(PumpAsync);
    }

    /// <summary>Stops honouring a consumer's cancellation token when its decoder detaches, and stops
    /// the deadline covering the shared body.</summary>
    /// <param name="consumer">The detaching consumer.</param>
    public void DetachConsumer(Consumer consumer)
    {
        CancellationTokenRegistration registration;
        TimeoutStream? body = null;

        lock (_sync)
        {
            if (consumer.IsReleased || consumer.IsDetached)
            {
                return;
            }

            consumer.IsDetached = true;
            registration = consumer.Registration;
            consumer.Registration = default;

            if (!_finishedOnce)
            {
                body = _body;
            }
        }

        registration.Dispose();

        if (body is not null)
        {
            try
            {
                body.Disarm();
            }
            catch (ObjectDisposedException)
            {
                // The body finished while the detach was in flight; there is no deadline left to stop.
            }
        }
    }

    /// <summary>Removes a consumer whose reader was disposed, aborting if it was the last one.</summary>
    /// <param name="consumer">The consumer leaving.</param>
    public void ReleaseConsumer(Consumer consumer)
    {
        CancellationTokenRegistration registration;
        bool abort = false;

        lock (_sync)
        {
            if (consumer.IsReleased)
            {
                return;
            }

            consumer.IsReleased = true;
            registration = consumer.Registration;
            consumer.Registration = default;
            _consumers.Remove(consumer);
            SignalLocked();

            if (_consumers.Count == 0 && _state == State.Running && !_finishedOnce)
            {
                abort = true;
            }
        }

        registration.Dispose();

        if (abort)
        {
            Abort();
        }
    }

    /// <summary>Aborts the shared request and closes its body.</summary>
    public void Abort()
    {
        TimeoutStream? body;
        bool notify = false;

        lock (_sync)
        {
            if (_finishedOnce)
            {
                return;
            }

            _aborted = true;
            body = _body;

            if (_state == State.Running)
            {
                _state = State.Canceled;
                SignalLocked();
                notify = true;
            }
        }

        if (notify)
        {
            try
            {
                _abort.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The fetch already ended and released its token.
            }
        }

        if (body is not null)
        {
            try
            {
                body.Dispose();
            }
            catch (Exception)
            {
                // The body is being torn down because nobody wants it; its failure is not reportable.
            }
        }
    }

    /// <summary>Drops an unattached fetch's consumer registrations and abort source.</summary>
    /// <remarks>
    /// Used when the response turned out not to be shareable, or when the request failed before a
    /// body was attached. It deliberately does not abort or signal: no reader exists for this fetch.
    /// </remarks>
    public void Abandon()
    {
        Consumer[] consumers;
        CacheWriteSession? session;

        lock (_sync)
        {
            _state = State.Canceled;
            consumers = [.. _consumers];
            _consumers.Clear();
            session = _cacheSession;
            _cacheSession = null;

            foreach (Consumer consumer in consumers)
            {
                consumer.IsReleased = true;
            }

            SignalLocked();
        }

        foreach (Consumer consumer in consumers)
        {
            consumer.Registration.Dispose();
        }

        if (session is not null)
        {
            try
            {
                session.Abort();
            }
            catch (Exception)
            {
                // Abandoning an unattached fetch must not turn into a load failure.
            }
        }

        try
        {
            _abort.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Already released.
        }
    }

    /// <summary>Runs when one consumer's cancellation token fires.</summary>
    private void OnConsumerCancelled(Consumer consumer)
    {
        bool abort = false;

        lock (_sync)
        {
            if (consumer.IsCanceled || consumer.IsReleased)
            {
                return;
            }

            consumer.IsCanceled = true;
            _consumers.Remove(consumer);
            SignalLocked();

            if (_consumers.Count == 0 && _state == State.Running && !_finishedOnce)
            {
                abort = true;
            }
        }

        if (abort)
        {
            Abort();
        }
    }

    /// <summary>Reads the body once, appending each piece and broadcasting it to every reader.</summary>
    private async Task PumpAsync()
    {
        TimeoutStream? body;

        lock (_sync)
        {
            body = _body;
        }

        if (body is null)
        {
            Finish(State.Failed, new InvalidOperationException($"No body was attached for '{_uri}'."));

            return;
        }

        byte[] buffer = new byte[PumpBufferSize];

        try
        {
            while (true)
            {
                int read = await body.ReadAsync(buffer.AsMemory(), _abort.Token).ConfigureAwait(false);

                if (read == 0)
                {
                    Finish(State.Completed, null);

                    return;
                }

                Append(buffer.AsSpan(0, read));
            }
        }
        catch (Exception ex) when (_aborted)
        {
            _ = ex;
            Finish(State.Canceled, null);
        }
        catch (Exception ex)
        {
            Finish(State.Failed, ex);
        }
    }

    /// <summary>Appends bytes to the growing file or memory tail and wakes every waiting reader.</summary>
    private void Append(ReadOnlySpan<byte> data)
    {
        lock (_sync)
        {
            if (_state != State.Running)
            {
                return;
            }

            if (_fileMode)
            {
                if (!_diskFailed && _cacheSession is not null && _cacheSession.TryAppend(data))
                {
                    _fileLength += data.Length;
                    _length += data.Length;
                    SignalLocked();

                    return;
                }

                if (!_diskFailed)
                {
                    // A failed disk write turns the rest of the body into the memory tail. Bytes already
                    // served from the file stay there; readers switch to memory at this offset, so the
                    // load continues even though the entry will not be stored.
                    _diskFailed = true;
                    _memoryStart = _length;
                }
            }

            while (!data.IsEmpty)
            {
                if (_chunks.Count == 0 || _lastChunkLength == ChunkSize)
                {
                    _chunks.Add(new byte[ChunkSize]);
                    _lastChunkLength = 0;
                }

                int space = ChunkSize - _lastChunkLength;
                int take = Math.Min(space, data.Length);

                data[..take].CopyTo(_chunks[^1].AsSpan(_lastChunkLength, take));
                _lastChunkLength += take;
                _length += take;
                data = data[take..];
            }

            SignalLocked();
        }
    }

    /// <summary>Copies buffered memory-tail bytes from <paramref name="position"/> into
    /// <paramref name="destination"/>.</summary>
    private void CopyMemoryLocked(long position, Span<byte> destination, int count)
    {
        int remaining = count;
        int destinationOffset = 0;
        long cursor = position - _memoryStart;

        while (remaining > 0)
        {
            int chunkIndex = (int)(cursor / ChunkSize);
            int chunkOffset = (int)(cursor % ChunkSize);
            int chunkLength = chunkIndex == _chunks.Count - 1 ? _lastChunkLength : ChunkSize;
            int take = Math.Min(remaining, chunkLength - chunkOffset);

            _chunks[chunkIndex].AsSpan(chunkOffset, take).CopyTo(destination[destinationOffset..]);
            cursor += take;
            destinationOffset += take;
            remaining -= take;
        }
    }

    /// <summary>Completes the fetch once, waking readers and releasing the transport resources.</summary>
    private void Finish(State state, Exception? failure)
    {
        TimeoutStream? body;
        CancellationTokenSource? linked;
        CacheWriteSession? session;
        long finalLength;
        bool completeCache;
        bool alreadyFinished;

        lock (_sync)
        {
            alreadyFinished = _finishedOnce;

            if (!alreadyFinished)
            {
                _finishedOnce = true;
            }

            body = _body;
            _body = null;
            linked = _linked;
            _linked = null;
            session = _cacheSession;
            _cacheSession = null;
            finalLength = _length;
            completeCache = state == State.Completed && _fileMode && !_diskFailed;
        }

        if (alreadyFinished)
        {
            return;
        }

        if (body is not null)
        {
            try
            {
                body.Dispose();
            }
            catch (Exception)
            {
                // The pump is already over; a close failure has no consumer left to report it to.
            }
        }

        if (linked is not null)
        {
            try
            {
                linked.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // The linked source was already released.
            }
        }

        if (session is not null)
        {
            try
            {
                if (completeCache)
                {
                    session.Complete(finalLength);
                }
                else
                {
                    session.Abort();
                }
            }
            catch (Exception)
            {
                try
                {
                    session.Abort();
                }
                catch (Exception)
                {
                    // Disk cleanup is best-effort; a failed cache write never fails the load.
                }
            }
        }

        try
        {
            _abort.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Already released.
        }

        // The transport slot comes back before readers observe EOF, so a test (or the manager)
        // that sees a completed read also sees the capacity released.
        _finished();

        lock (_sync)
        {
            if (_state == State.Running)
            {
                _state = state;
                _failure = failure;
            }

            SignalLocked();
        }
    }

    /// <summary>Wakes every reader waiting for more bytes or for the fetch to end.</summary>
    private void SignalLocked()
    {
        TaskCompletionSource previous = _currentSignal;
        _currentSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        previous.TrySetResult();
    }

    private enum State
    {
        Running,
        Completed,
        Failed,
        Canceled,
    }

    /// <summary>One consumer's registration with the shared fetch.</summary>
    internal sealed class Consumer
    {
        public Consumer(SharedHttpFetch owner, CancellationToken token)
        {
            Owner = owner;
            Token = token;
        }

        public SharedHttpFetch Owner { get; }

        public CancellationToken Token { get; }

        public CancellationTokenRegistration Registration;

        public bool IsCanceled;

        public bool IsDetached;

        public bool IsReleased;
    }

    /// <summary>One consumer's forward-only reader over the shared body (file and/or memory tail).</summary>
    private sealed class Reader : Stream
    {
        private readonly SharedHttpFetch _owner;
        private readonly Consumer _consumer;
        private readonly FileStream? _file;
        private long _position;
        private int _disposed;

        public Reader(SharedHttpFetch owner, Consumer consumer)
        {
            _owner = owner;
            _consumer = consumer;

            string? path;

            lock (owner._sync)
            {
                path = owner._filePath;
            }

            if (path is not null)
            {
                try
                {
                    _file = new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        PumpBufferSize,
                        FileOptions.Asynchronous);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _file = null;
                }
            }
        }

        public override bool CanRead => Volatile.Read(ref _disposed) == 0;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length
        {
            get
            {
                lock (_owner._sync)
                {
                    if (_owner._state == State.Completed)
                    {
                        return _owner._length;
                    }
                }

                throw new NotSupportedException("A shared response body has no length to ask for here.");
            }
        }

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException("A shared response body is read forwards.");
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);

            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (buffer.IsEmpty)
            {
                return 0;
            }

            _consumer.Token.ThrowIfCancellationRequested();

            while (true)
            {
                int fileCount = 0;
                Task? signal = null;

                lock (_owner._sync)
                {
                    if (_position < _owner._fileLength)
                    {
                        fileCount = (int)Math.Min(buffer.Length, _owner._fileLength - _position);
                    }
                    else if (_position >= _owner._memoryStart && _position < _owner._length)
                    {
                        int memoryCount = (int)Math.Min(buffer.Length, _owner._length - _position);

                        _owner.CopyMemoryLocked(_position, buffer[..memoryCount], memoryCount);
                        _position += memoryCount;

                        return memoryCount;
                    }
                    else
                    {
                        if (_owner._state == State.Completed)
                        {
                            return 0;
                        }

                        if (_owner._state == State.Failed)
                        {
                            ThrowFailure(_owner._failure);
                        }

                        if (_owner._state == State.Canceled)
                        {
                            throw new OperationCanceledException(_consumer.Token);
                        }

                        signal = _owner._currentSignal.Task;
                    }
                }

                if (fileCount > 0)
                {
                    FileStream file = _file
                        ?? throw new IOException("The cached response body file could not be opened.");

                    int read = file.Read(buffer[..fileCount]);

                    if (read == 0)
                    {
                        throw new IOException("The cached response body ended before its recorded length.");
                    }

                    _position += read;

                    return read;
                }

                signal!.GetAwaiter().GetResult();
                _consumer.Token.ThrowIfCancellationRequested();
            }
        }

        public override int ReadByte()
        {
            Span<byte> value = stackalloc byte[1];
            int read = Read(value);

            return read == 0 ? -1 : value[0];
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(buffer);

            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (buffer.IsEmpty)
            {
                return 0;
            }

            while (true)
            {
                _consumer.Token.ThrowIfCancellationRequested();
                cancellationToken.ThrowIfCancellationRequested();

                int fileCount = 0;
                Task? signal = null;

                lock (_owner._sync)
                {
                    if (_position < _owner._fileLength)
                    {
                        fileCount = (int)Math.Min(buffer.Length, _owner._fileLength - _position);
                    }
                    else if (_position >= _owner._memoryStart && _position < _owner._length)
                    {
                        int memoryCount = (int)Math.Min(buffer.Length, _owner._length - _position);

                        _owner.CopyMemoryLocked(_position, buffer.Span[..memoryCount], memoryCount);
                        _position += memoryCount;

                        return memoryCount;
                    }
                    else
                    {
                        if (_owner._state == State.Completed)
                        {
                            return 0;
                        }

                        if (_owner._state == State.Failed)
                        {
                            ThrowFailure(_owner._failure);
                        }

                        if (_owner._state == State.Canceled)
                        {
                            throw new OperationCanceledException(_consumer.Token);
                        }

                        signal = _owner._currentSignal.Task;
                    }
                }

                if (fileCount > 0)
                {
                    FileStream file = _file
                        ?? throw new IOException("The cached response body file could not be opened.");

                    int read = await file.ReadAsync(buffer[..fileCount], cancellationToken).ConfigureAwait(false);

                    if (read == 0)
                    {
                        throw new IOException("The cached response body ended before its recorded length.");
                    }

                    _position += read;

                    return read;
                }

                await signal!.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException("A shared response body is read forwards.");

        public override void SetLength(long value) =>
            throw new NotSupportedException("A shared response body is read only.");

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("A shared response body is read only.");

        public override void Flush()
        {
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try
                {
                    _file?.Dispose();
                }
                catch (Exception)
                {
                    // Closing a reader during teardown cannot produce a useful failure.
                }

                _owner.ReleaseConsumer(_consumer);
            }

            base.Dispose(disposing);
        }

        private static void ThrowFailure(Exception? failure)
        {
            if (failure is not null)
            {
                ExceptionDispatchInfo.Capture(failure).Throw();
            }

            throw new IOException("The shared response body failed.");
        }
    }
}
