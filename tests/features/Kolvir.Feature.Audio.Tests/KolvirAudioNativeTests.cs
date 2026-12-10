using System.IO.Compression;

namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// Finding the Rust render thread's library: the copy beside the executable, and the copy a
/// NativeAOT publish carries inside itself.
/// </summary>
/// <remarks>
/// <para>
/// The extraction is the one part of the publish that no ordinary test run exercises, because a
/// build and a test run both leave the library beside the executable and the embedded branch is
/// then never taken. These cases drive that branch directly, and they check the three things that
/// go wrong in practice: a decompression that writes the wrong bytes, a second process that finds a
/// half-written file, and a failed extraction that leaves one behind for the next start to load.
/// </para>
/// <para>
/// Each case extracts into a directory of its own under the temp path, so nothing here depends on -
/// or writes to - the per-user cache a published application uses.
/// </para>
/// </remarks>
[TestClass]
public sealed class KolvirAudioNativeTests
{
    [TestMethod]
    public void AnEmbeddedArchiveBecomesTheLibraryFile()
    {
        // The bytes are arbitrary on purpose: what is under test is that the archive is decompressed
        // into the file name the resolver will ask for, not that the contents are a working library.
        byte[] library = [.. Enumerable.Range(1, 4096).Select(value => (byte)value)];

        var directory = NewDirectory();

        var path = KolvirAudioNative.ExtractTo(Archive(library), directory);

        Assert.AreEqual(
            Path.Combine(directory, KolvirAudioNative.FileName),
            path,
            "the extracted file is the name the imports ask for, in the directory it was given");

        CollectionAssert.AreEqual(library, File.ReadAllBytes(path), "the archive came out byte for byte");
    }

    [TestMethod]
    public void ASecondStartReusesTheCopyThatIsAlreadyThere()
    {
        // Two processes starting at once is the case this protects, so the rule is that an existing
        // file wins: replacing it would mean deleting a library a live process may already have
        // loaded, and writing it in place would let a second process read a half-written one.
        var directory = NewDirectory();
        var path = KolvirAudioNative.ExtractTo(Archive([1, 2, 3, 4]), directory);

        KolvirAudioNative.ExtractTo(Archive([9, 9, 9, 9]), directory);

        CollectionAssert.AreEqual(
            new byte[] { 1, 2, 3, 4 },
            File.ReadAllBytes(path),
            "the first extraction is still the one on disk");
    }

    [TestMethod]
    public void AFailedExtractionLeavesNothingBehind()
    {
        // A corrupt archive is a real case: a truncated download or a mismatched build. It must throw
        // rather than leave a partial file that the next start would happily load.
        var directory = NewDirectory();

        Assert.ThrowsExactly<InvalidDataException>(
            () => KolvirAudioNative.ExtractTo(new MemoryStream([0, 1, 2, 3, 4, 5, 6, 7]), directory));

        Assert.IsFalse(
            File.Exists(Path.Combine(directory, KolvirAudioNative.FileName)),
            "no library file was left behind");

        Assert.AreEqual(
            0,
            Directory.GetFiles(directory, "*.tmp").Length,
            "and no temporary file was left behind either");
    }

    [TestMethod]
    public void AnOrdinaryBuildFindsTheLibraryBesideTheExecutable()
    {
        // The path that runs in every test, every debug session and every non-AOT publish. The build
        // assets put the library there, so a change to the embedded branch must not disturb it.
        var path = KolvirAudioNative.Locate();

        Assert.AreEqual(
            Path.Combine(AppContext.BaseDirectory, KolvirAudioNative.FileName),
            path,
            "the copy beside the executable is found first");
    }

    private static Stream Archive(byte[] contents)
    {
        var compressed = new MemoryStream();

        using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(contents);
        }

        compressed.Position = 0;
        return compressed;
    }

    private static string NewDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "kolvir-audio-native-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
