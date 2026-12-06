namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// A provider a test can make claim, refuse, or fail on cue, so the factory's rules are exercised
/// against a list whose answers are known exactly.
/// </summary>
/// <remarks>
/// It derives from <see cref="AudioFormatProvider"/> rather than implementing the interface, because
/// that is the route a package author takes and the one whose composition the factory has to honour.
/// It counts the questions it is asked, which is how a test says "the second provider was never
/// consulted" instead of inferring it from the outcome.
/// </remarks>
internal sealed class ScriptedFormatProvider : AudioFormatProvider
{
    private readonly string _name;
    private readonly int _priority;
    private readonly bool _claims;
    private readonly bool _throwsWhileClaiming;
    private readonly bool _throwsWhileDecoding;

    public ScriptedFormatProvider(
        string name,
        bool claims,
        int priority = 0,
        bool throwsWhileClaiming = false,
        bool throwsWhileDecoding = false)
    {
        _name = name;
        _claims = claims;
        _priority = priority;
        _throwsWhileClaiming = throwsWhileClaiming;
        _throwsWhileDecoding = throwsWhileDecoding;
    }

    /// <summary>How many times this provider has been asked whether it claims a stream.</summary>
    public int Claims { get; private set; }

    /// <summary>How many times this provider has been asked to open a stream.</summary>
    public int Decodes { get; private set; }

    public override string Name => _name;

    public override int Priority => _priority;

    public override ValueTask<IAudioStreamDecoder> OpenAsync(
        Stream stream,
        string? extensionHint,
        IAudioFormatOptions? options,
        CancellationToken cancellationToken)
    {
        Decodes++;

        if (_throwsWhileDecoding)
        {
            throw new InvalidDataException($"'{_name}' cannot decode this stream.");
        }

        throw new InvalidOperationException($"'{_name}' was not expected to be asked to open a stream.");
    }

    protected override bool CanDecodeHeader(ReadOnlySpan<byte> header) => Answer();

    protected override bool AcceptsOptions(IAudioFormatOptions options) => Answer();

    private bool Answer()
    {
        Claims++;

        if (_throwsWhileClaiming)
        {
            throw new InvalidOperationException($"'{_name}' has a bug in its claim test.");
        }

        return _claims;
    }
}
