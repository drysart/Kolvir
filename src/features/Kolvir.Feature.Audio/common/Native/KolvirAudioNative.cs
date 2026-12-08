using System.Reflection;
using System.Runtime.InteropServices;

namespace Kolvir.Feature.Audio;

/// <summary>
/// Finds the Rust render thread's library and points the P/Invoke loader at it, or says precisely
/// why it cannot.
/// </summary>
/// <remarks>
/// <para>
/// The build assets put the library beside the executable (<c>native/kolvir-audio.targets</c>), and
/// this is the code that fails legibly when they did not. A <see cref="DllNotFoundException"/> raised
/// from inside a <see cref="DllImportAttribute"/> on the first sound says only that the library could
/// not be found; this says which file name it wanted, which folders it searched and which host it was
/// looking for.
/// </para>
/// <para>
/// Two locations, in order, because two kinds of build produce them. A build or a test run copies the
/// library next to the executable, and that is the only location a portable build's default probing
/// searches. A RID-specific publish keeps the asset tree under <c>runtimes/&lt;rid&gt;/native/</c>,
/// which the SDK copies but never puts on the search path - measured, and recorded as D4 of
/// <c>dev-docs/NATIVE-PACKAGING-PLAN.md</c> - so it is found by path here and not by name.
/// </para>
/// <para>
/// The resolver is registered against <em>this</em> assembly, because this is where the imports are
/// declared. That is the difference from <c>HarfBuzzNativeLoader</c>, which registers against
/// HarfBuzzSharp's assembly for the same reason. An application that has already registered its own
/// resolver for this assembly keeps it: the one resolver the API allows is not ours to take over, and
/// failing to start because somebody else got there first would be the worst answer. The library is
/// loaded either way.
/// </para>
/// </remarks>
internal static class KolvirAudioNative
{
    private static readonly object Gate = new();

    private static bool _loaded;

    /// <summary>The file the crate produces on this platform, which is cargo's name for it.</summary>
    internal static string FileName { get; } =
        OperatingSystem.IsWindows() ? "kolvir_audio.dll"
        : OperatingSystem.IsMacOS() ? "libkolvir_audio.dylib"
        : "libkolvir_audio.so";

    /// <summary>
    /// Loads the library once, or throws with the reason it could not.
    /// </summary>
    /// <returns>The full path the library was loaded from.</returns>
    /// <exception cref="InvalidOperationException">
    /// No copy of the library was found in either location.
    /// </exception>
    internal static string EnsureLoaded()
    {
        lock (Gate)
        {
            if (_loaded)
            {
                return Locate()!;
            }

            var path = Locate()
                ?? throw new InvalidOperationException(
                    $"The Rust render thread's native library is missing. Expected {FileName} either beside the "
                    + $"executable ({AppContext.BaseDirectory}) or under runtimes/{RuntimeInformation.RuntimeIdentifier}/native/. "
                    + $"The audio feature's build assets build it with cargo for the host; if they did not run, "
                    + $"{FileName} was never produced.");

            RegisterResolver();

            // Load now rather than at the first engine call, so a library that is present but not
            // loadable fails here with its path in hand instead of at the first sound.
            NativeLibrary.Load(path);

            _loaded = true;
            return path;
        }
    }

    /// <summary>
    /// The full path of the library, or null when neither location has it.
    /// </summary>
    internal static string? Locate()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, FileName);
        if (File.Exists(beside))
        {
            return beside;
        }

        var published = Path.Combine(
            AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", FileName);

        return File.Exists(published) ? published : null;
    }

    private static void RegisterResolver()
    {
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(KolvirAudioNative).Assembly, Resolve);
        }
        catch (InvalidOperationException)
        {
            // The one resolver this API allows is already registered, usually by the application
            // itself. It keeps deciding where the library comes from; the load above still happened.
        }
    }

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(name, KolvirAudioAbi.Library, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(name, FileName, StringComparison.OrdinalIgnoreCase))
        {
            // Not ours: zero lets the loader carry on to everything else it would have tried.
            return IntPtr.Zero;
        }

        var path = Locate();
        return path is null ? IntPtr.Zero : NativeLibrary.Load(path);
    }
}
