using System.Net;
using System.Net.Http;

namespace Kolvir.Feature.AssetLoading.Audio.Tests;

/// <summary>
/// One request the fake transport was handed, kept so a test can answer it and inspect what the
/// transport sent.
/// </summary>
internal sealed class FakeRequest
{
    private readonly TaskCompletionSource<HttpResponseMessage> _response = new();

    /// <summary>Captures the request before the transport disposes it.</summary>
    /// <param name="request">What was sent.</param>
    /// <param name="token">The token the request was sent with.</param>
    public FakeRequest(HttpRequestMessage request, CancellationToken token)
    {
        Uri = request.RequestUri;
        Token = token;

        if (token.IsCancellationRequested)
        {
            _response.TrySetCanceled(token);
        }
        else
        {
            token.Register(static state => ((FakeRequest)state!).Cancel(), this);
        }
    }

    /// <summary>Where the request went.</summary>
    public Uri? Uri { get; }

    /// <summary>The token the request was sent with.</summary>
    public CancellationToken Token { get; }

    /// <summary>The response the transport is waiting for.</summary>
    public Task<HttpResponseMessage> Response => _response.Task;

    /// <summary>Answers the request with a body the test supplies.</summary>
    /// <param name="status">The status code to answer with.</param>
    /// <param name="content">The body. A <see cref="StreamContent"/> disposes the stream it wraps when
    /// the response is disposed, which is what makes "the body was closed" observable.</param>
    public void Respond(HttpStatusCode status, HttpContent content) =>
        _response.TrySetResult(new HttpResponseMessage(status) { Content = content });

    /// <summary>Stops the request the way an aborted connection does.</summary>
    private void Cancel() => _response.TrySetCanceled(Token);
}

/// <summary>
/// The transport every test uses: a message handler that records what it was asked for and answers
/// when the test says so.
/// </summary>
internal sealed class FakeHttpMessageHandler : HttpMessageHandler
{
    private readonly object _sync = new();
    private readonly List<FakeRequest> _requests = [];
    private readonly Dictionary<int, TaskCompletionSource> _countWaiters = [];

    /// <summary>True to answer as soon as the request arrives; false to wait for the test.</summary>
    public bool RespondAutomatically { get; set; } = true;

    /// <summary>The body an automatic answer carries, when <see cref="Body"/> is set.</summary>
    public byte[]? Body { get; set; }

    /// <summary>The requests, in the order they were made.</summary>
    public IReadOnlyList<FakeRequest> Requests
    {
        get
        {
            lock (_sync)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>How many requests were made.</summary>
    public int Count => Requests.Count;

    /// <summary>Completes when the loader has made <paramref name="count"/> requests.</summary>
    /// <param name="count">How many requests to wait for.</param>
    /// <returns>A task the transport completes when the request arrives.</returns>
    /// <remarks>
    /// The send is started on a pool thread rather than issued inline, so a test that answers a request
    /// has to wait for the transport to see it. This is that event, rather than an amount of time that
    /// is usually long enough.
    /// </remarks>
    public Task WaitForCountAsync(int count)
    {
        lock (_sync)
        {
            if (_requests.Count >= count)
            {
                return Task.CompletedTask;
            }

            if (!_countWaiters.TryGetValue(count, out TaskCompletionSource? waiter))
            {
                waiter = new TaskCompletionSource();
                _countWaiters.Add(count, waiter);
            }

            return waiter.Task;
        }
    }

    /// <inheritdoc/>
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var pending = new FakeRequest(request, cancellationToken);

        lock (_sync)
        {
            _requests.Add(pending);

            foreach (int count in _countWaiters.Keys.Where(count => _requests.Count >= count).ToArray())
            {
                _countWaiters[count].TrySetResult();
                _countWaiters.Remove(count);
            }
        }

        if (RespondAutomatically && Body is not null)
        {
            pending.Respond(HttpStatusCode.OK, new ByteArrayContent(Body));
        }
        else if (RespondAutomatically)
        {
            pending.Respond(HttpStatusCode.OK, new ByteArrayContent([]));
        }

        return pending.Response;
    }
}

/// <summary>
/// A response body a test can watch: it counts how many times it was closed and says whether it is
/// still readable.
/// </summary>
/// <remarks>
/// Every ownership rule in this suite is about a stream being closed once, or not at all, and a
/// returned clip would not notice either mistake - so the proof is a stream that does.
/// </remarks>
internal sealed class RecordingStream : Stream
{
    private readonly byte[] _bytes;
    private int _position;

    /// <summary>Wraps bytes as a body that records its own disposal.</summary>
    /// <param name="bytes">What the body contains.</param>
    public RecordingStream(byte[] bytes) => _bytes = bytes;

    /// <summary>How many times this stream was disposed.</summary>
    public int DisposeCount { get; private set; }

    /// <summary>True while nothing has closed it.</summary>
    public bool IsOpen => DisposeCount == 0;

    /// <inheritdoc/>
    public override bool CanRead => IsOpen;

    /// <inheritdoc/>
    public override bool CanSeek => false;

    /// <inheritdoc/>
    public override bool CanWrite => false;

    /// <inheritdoc/>
    public override long Length => throw new NotSupportedException("A recording body is not seekable.");

    /// <inheritdoc/>
    public override long Position
    {
        get => throw new NotSupportedException("A recording body is not seekable.");
        set => throw new NotSupportedException("A recording body is not seekable.");
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(!IsOpen, this);

        int read = Math.Min(count, _bytes.Length - _position);

        Array.Copy(_bytes, _position, buffer, offset, read);
        _position += read;

        return read;
    }

    /// <inheritdoc/>
    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(!IsOpen, this);

        int read = Math.Min(buffer.Length, _bytes.Length - _position);

        _bytes.AsSpan(_position, read).CopyTo(buffer);
        _position += read;

        return read;
    }

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin) =>
        throw new NotSupportedException("A recording body is not seekable.");

    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException("A recording body is read only.");

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("A recording body is read only.");

    /// <inheritdoc/>
    public override void Flush()
    {
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing && IsOpen)
        {
            DisposeCount++;
        }

        base.Dispose(disposing);
    }
}
