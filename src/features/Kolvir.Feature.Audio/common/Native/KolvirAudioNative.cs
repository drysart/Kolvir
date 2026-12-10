using System.IO.Compression;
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
/// Two locations on disk, in order, because two shapes of build produce them. A RID-specific build
/// flattens the library next to the executable, and the build assets copy it there in this
/// repository as well. A portable build of a package reference keeps the asset tree under
/// <c>runtimes/&lt;rid&gt;/native/</c> instead, which the runtime never probes, so it is found by path
/// here and not by name - both shapes measured, and recorded as D4 of
/// <c>dev-docs/NATIVE-PACKAGING-PLAN.md</c>.
/// </para>
/// <para>
/// A third location exists for the build that has no directory of its own to search. A NativeAOT
/// publish is one native executable and a single-file publish is one managed archive, and neither
/// carries a loose library beside it: the build assets compress it into the application's assembly
/// instead, and this extracts that archive into a per-user cache and loads it from there. The same
/// three-cornered arrangement Skia and HarfBuzz use, and for the same reason - one file is the whole
/// premise of the publish, so the native has to travel inside it.
/// </para>
/// <para>
/// The resource belongs to the <em>application</em>, not to this assembly, because the copy the build
/// embedded is the one built for the host. This is why the archive is looked for in the entry assembly
/// first and only then here: a class library has nothing to embed in.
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

    /// <summary>The copy extracted out of an embedded archive, once one has been found.</summary>
    private static string? _extracted;

    /// <summary>The file the crate produces on this platform, which is cargo's name for it.</summary>
    internal static string FileName { get; } =
        OperatingSystem.IsWindows() ? "kolvir_audio.dll"
        : OperatingSystem.IsMacOS() ? "libkolvir_audio.dylib"
        : "libkolvir_audio.so";

    /// <summary>The logical name the build assets embed the compressed library under.</summary>
    internal static string EmbeddedResourceName => $"Kolvir.Feature.Audio.Native.{FileName}.gz";

    /// <summary>
    /// Loads the library once, or throws with the reason it could not.
    /// </summary>
    /// <returns>The full path the library was loaded from.</returns>
    /// <exception cref="InvalidOperationException">
    /// No copy of the library was found in any location.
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
                    $"The Rust render thread's native library is missing. Expected {FileName} beside the "
                    + $"executable ({AppContext.BaseDirectory}), under "
                    + $"runtimes/{RuntimeInformation.RuntimeIdentifier}/native/, or embedded in the "
                    + $"application assembly as {EmbeddedResourceName}. The audio feature's build assets "
                    + $"build it with cargo for the host and fold it into a NativeAOT publish; if they did "
                    + $"not run, {FileName} was never produced.");

            RegisterResolver();

            // Load now rather than at the first engine call, so a library that is present but not
            // loadable fails here with its path in hand instead of at the first sound.
            NativeLibrary.Load(path);

            _loaded = true;
            return path;
        }
    }

    /// <summary>
    /// The full path of the library, or null when no location has it.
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

        if (File.Exists(published))
        {
            return published;
        }

        // Remembered, because the resolver below is called per import and an archive that is not there
        // should not be asked for on every one of them.
        return _extracted ??= ExtractEmbedded(Assembly.GetEntryAssembly());
    }

    /// <summary>
    /// Extracts the library out of an assembly that carries it, or null when none does.
    /// </summary>
    /// <param name="application">The application's assembly, which is the one a publish embeds in.</param>
    /// <returns>The path of the extracted copy, or null.</returns>
    internal static string? ExtractEmbedded(Assembly? application)
    {
        foreach (var assembly in Candidates(application))
        {
            using var archive = assembly.GetManifestResourceStream(EmbeddedResourceName);

            if (archive is null)
            {
                continue;
            }

            // A per-user cache rather than the executable's folder: the application may live somewhere
            // it cannot write, and two builds of different sizes want different copies of this file.
            return ExtractTo(
                archive,
                Path.Combine(CacheRoot, $"{Version(assembly)}-{archive.Length:x}"));
        }

        return null;
    }

    /// <summary>The assemblies an embedded library could be in, most likely first.</summary>
    private static IEnumerable<Assembly> Candidates(Assembly? application)
    {
        if (application is { } found)
        {
            yield return found;
        }

        var own = typeof(KolvirAudioNative).Assembly;

        if (!ReferenceEquals(application, own))
        {
            yield return own;
        }
    }

    /// <summary>Decompresses an archive into <paramref name="directory"/>, or returns the copy already there.</summary>
    /// <param name="archive">The compressed library.</param>
    /// <param name="directory">The directory the extracted file belongs in.</param>
    /// <returns>The full path of the extracted file.</returns>
    internal static string ExtractTo(Stream archive, string directory)
    {
        var path = Path.Combine(directory, FileName);

        if (File.Exists(path))
        {
            return path;
        }

        Directory.CreateDirectory(directory);

        // Written to a unique temporary file first, so a second process starting at the same moment
        // never sees a half-written library - the same arrangement SkiaNativeLoader uses.
        var temporary = $"{path}.{Environment.ProcessId:x}.tmp";

        try
        {
            using (var file = File.Create(temporary))
            using (var gzip = new GZipStream(archive, CompressionMode.Decompress))
            {
                gzip.CopyTo(file);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }

        return path;
    }

    /// <summary>Where an extracted copy lives, under the same per-user folder the Skia loader uses.</summary>
    private static string CacheRoot =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kolvir",
            "native",
            "audio");

    private static string Version(Assembly assembly) => assembly.GetName().Version?.ToString() ?? "0";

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
