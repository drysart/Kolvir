using System.Diagnostics.CodeAnalysis;

namespace Kolvir.Feature.AssetLoading.Tests;

/// <summary>A transport that claims a URI prefix, or every URI, and counts what it was asked.</summary>
internal sealed class StubAssetTransport : IAssetTransport
{
    private readonly string? _claims;

    /// <summary>Creates a transport that claims one prefix, or every URI when none is given.</summary>
    /// <param name="claims">The only prefix it answers for, or null to answer for every URI.</param>
    public StubAssetTransport(string? claims = null) => _claims = claims;

    /// <summary>How many fetches this transport has vended.</summary>
    public int CreateCount { get; private set; }

    /// <summary>The URIs it was asked about, in order.</summary>
    public List<string> Asked { get; } = [];

    /// <summary>The fetches it vended, in order, so a test can drive one by hand.</summary>
    public List<StubAssetFetch> Fetches { get; } = [];

    /// <summary>The fetch for the last request, or null when none was made.</summary>
    public StubAssetFetch? Last => Fetches.Count == 0 ? null : Fetches[^1];

    /// <inheritdoc/>
    public bool TryCreateFetch(string uri, [NotNullWhen(true)] out IAssetFetch? fetch)
    {
        Asked.Add(uri);

        if (_claims is not null && !uri.StartsWith(_claims, StringComparison.Ordinal))
        {
            fetch = null;

            return false;
        }

        var created = new StubAssetFetch();
        Fetches.Add(created);
        CreateCount++;
        fetch = created;

        return true;
    }
}

/// <summary>A transport that claims nothing, which is an application with no transport registered.
/// </summary>
internal sealed class RefusingAssetTransport : IAssetTransport
{
    /// <inheritdoc/>
    public bool TryCreateFetch(string uri, [NotNullWhen(true)] out IAssetFetch? fetch)
    {
        fetch = null;

        return false;
    }
}

/// <summary>
/// One fetch a <see cref="StubAssetTransport"/> vended: the test's to gate, to count, and to answer.
/// </summary>
/// <remarks>
/// It is where the composed handle's forwarded members are observed: a test raises
/// <see cref="RaiseCanLoadNowChanged"/> here and asserts that the handler it subscribed on the loader
/// fires, with the loader as the sender.
/// </remarks>
internal sealed class StubAssetFetch : IAssetFetch
{
    /// <summary>How many handler pairs are subscribed; the composed loader's is the only one.</summary>
    public List<Action<object>> Handlers { get; } = [];

    /// <summary>How many times the loader asked this fetch to start.</summary>
    public int FetchCount { get; private set; }

    /// <summary>The token the last fetch was handed.</summary>
    public CancellationToken Token { get; private set; }

    /// <summary>What a fetch produces, when a test drives the composed handle to completion.</summary>
    public Func<AssetContent>? Content { get; set; }

    /// <inheritdoc/>
    public bool CanLoadNow { get; set; } = true;

    /// <inheritdoc/>
    public IDisposable AddCanLoadNowChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Handlers.Add(handler);

        return new StubHandlerToken(() => Handlers.Remove(handler));
    }

    /// <inheritdoc/>
    public void RemoveCanLoadNowChangedHandler(Action<object> handler) => Handlers.Remove(handler);

    /// <inheritdoc/>
    public Task<AssetContent> FetchAsync(CancellationToken cancellationToken)
    {
        FetchCount++;
        Token = cancellationToken;

        return Task.FromResult(Content is null
            ? throw new InvalidOperationException("The test did not say what this fetch produces.")
            : Content());
    }

    /// <summary>Opens or closes the gate and tells the loader, which forwards to its own handlers.
    /// </summary>
    /// <param name="canLoadNow">The new answer.</param>
    public void SetCanLoadNow(bool canLoadNow)
    {
        CanLoadNow = canLoadNow;

        foreach (Action<object> handler in Handlers.ToArray())
        {
            handler(this);
        }
    }

    /// <summary>Raises the availability notification without changing the answer.</summary>
    public void RaiseCanLoadNowChanged()
    {
        foreach (Action<object> handler in Handlers.ToArray())
        {
            handler(this);
        }
    }
}

/// <summary>A decoder for one result type, counting what it was asked to decode.</summary>
/// <typeparam name="TResult">What it produces.</typeparam>
internal sealed class StubAssetDecoder<TResult> : IAssetDecoder<TResult>
{
    /// <summary>How many contents this decoder was handed.</summary>
    public int DecodeCount { get; private set; }

    /// <summary>The content it was last handed, so a test can read the bytes it carried.</summary>
    public AssetContent? Last { get; private set; }

    /// <summary>What a decode produces. A test that drives the composed handle sets this.</summary>
    public Func<AssetContent, TResult>? OnDecode { get; set; }

    /// <inheritdoc/>
    public Task<TResult> DecodeAsync(AssetContent content, CancellationToken cancellationToken)
    {
        DecodeCount++;
        Last = content;

        return Task.FromResult(OnDecode is null
            ? default!
            : OnDecode(content));
    }
}

/// <summary>A token that removes a handler once, for the stub fetch's own handler pair.</summary>
internal sealed class StubHandlerToken : IDisposable
{
    private readonly Action _remove;
    private int _disposed;

    /// <summary>Makes a token over a removal.</summary>
    /// <param name="remove">What disposing it does.</param>
    public StubHandlerToken(Action remove) => _remove = remove;

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _remove();
        }
    }
}
