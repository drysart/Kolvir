namespace Kolvir.Feature.Automation;

/// <summary>The one platform half this build has, named where the command can find it.</summary>
/// <remarks>
/// One folder of <c>windows/</c>, <c>macos/</c> and <c>linux/</c> is compiled into any given framework,
/// and each declares this class - so the portable code names <see cref="Current"/> and never has to
/// know which one it got. The naming convention is the contract, and a platform that forgot it fails
/// at compile time on that platform.
/// </remarks>
internal static class PlatformInput
{
    /// <summary>The platform half compiled into this build: <c>SendInput</c> and <c>PrintWindow</c>.</summary>
    public static IPlatformInput Current { get; } = new WindowsPlatformInput();
}
