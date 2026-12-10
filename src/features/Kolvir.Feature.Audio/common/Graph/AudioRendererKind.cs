namespace Kolvir.Feature.Audio;

/// <summary>Which renderer a context draws its frames through.</summary>
/// <remarks>
/// A context is rendered one way for its whole life, so this is a statement about a context rather than a
/// setting: what it answers is "which arithmetic produced the sound I am hearing", which is the one thing
/// about a port that a listener cannot tell and an application may want to show.
/// </remarks>
public enum AudioRendererKind
{
    /// <summary>The managed walk over the graph's processors, which is what the library has always done.</summary>
    Managed,

    /// <summary>The native graph, which renders every quantum in the Rust crate behind the same API.</summary>
    Native,
}
