using SkiaSharp;
using Kolvir;
using Kolvir.Feature.DragDrop;

namespace Kolvir.Feature.DragDrop.Tests;

/// <summary>
/// The lazy half of <see cref="DataObject"/>: a platform source is asked what it offers without
/// being read, each representation is fetched at most once, and a failing source reads as absent.
/// </summary>
[TestClass]
[TestCategory("Feature")]
[TestCategory("DragDrop")]
public sealed class DataObjectLazyTests
{
    private sealed class FakeSource : IDataObjectSource
    {
        private readonly Dictionary<DataFormat, Func<object?>> _readers;

        public FakeSource(params (DataFormat Format, Func<object?> Read)[] entries)
        {
            _readers = [];
            foreach (var (format, read) in entries)
            {
                _readers[format] = read;
            }
        }

        public List<DataFormat> Reads { get; } = [];

        public bool Disposed { get; private set; }

        public int DisposeCount { get; private set; }

        public IReadOnlyCollection<DataFormat> Formats => [.. _readers.Keys];

        public object? Read(DataFormat format)
        {
            Reads.Add(format);
            return _readers.TryGetValue(format, out var read) ? read() : null;
        }

        public void Dispose()
        {
            Disposed = true;
            DisposeCount++;
        }
    }

    [TestMethod]
    public void AskingWhatIsOfferedDoesNotReadAnything()
    {
        var source = new FakeSource(
            (DataFormats.Text, () => "hello"),
            (DataFormats.Html, () => "<img src=\"https://example.com/ref.png\">"));
        var data = DataObject.FromSource(source);

        Assert.AreEqual(2, data.Formats.Count);
        Assert.IsTrue(data.Contains(DataFormats.Text));
        Assert.IsTrue(data.Contains(DataFormats.Html));
        Assert.IsFalse(data.Contains(DataFormats.ImagePng));
        Assert.AreEqual(0, source.Reads.Count, "querying formats must not call the source");
    }

    [TestMethod]
    public void EachRepresentationIsReadOnceAndCached()
    {
        var source = new FakeSource((DataFormats.Text, () => "hello"));
        var data = DataObject.FromSource(source);

        Assert.AreEqual("hello", data.GetText());
        Assert.AreEqual("hello", data.GetText());
        Assert.AreEqual("hello", data.GetData(DataFormats.Text));

        CollectionAssert.AreEqual(new[] { DataFormats.Text }, source.Reads.ToArray());
    }

    [TestMethod]
    public void AFailedReadIsCachedRatherThanRetried()
    {
        var source = new FakeSource((DataFormats.Text, () => (object?)null));
        var data = DataObject.FromSource(source);

        Assert.IsNull(data.GetText());
        Assert.IsNull(data.GetText());

        Assert.AreEqual(1, source.Reads.Count, "a source that refused once is not asked again");
        Assert.IsTrue(data.Contains(DataFormats.Text), "the advertised format stays listed");
    }

    [TestMethod]
    public void AThrowingSourceReadsAsAbsent()
    {
        var source = new FakeSource((DataFormats.Text, () => throw new InvalidOperationException("broken source")));
        var data = DataObject.FromSource(source);

        Assert.IsNull(data.GetText());
        Assert.IsTrue(data.Contains(DataFormats.Text));
    }

    [TestMethod]
    public void AValueSetLocallyWinsOverTheSource()
    {
        var source = new FakeSource((DataFormats.Text, () => "from source"));
        var data = DataObject.FromSource(source);

        data.SetText("from application");

        Assert.AreEqual("from application", data.GetText());
        Assert.AreEqual(0, source.Reads.Count);
    }

    [TestMethod]
    public void ReleasingADataObjectDisposesItsSourceOnce()
    {
        var source = new FakeSource((DataFormats.Text, () => "hello"));
        var data = DataObject.FromSource(source);
        Assert.AreEqual("hello", data.GetText());

        data.Release();
        data.Release();

        Assert.IsTrue(source.Disposed);
        Assert.AreEqual(1, source.DisposeCount);
    }

    [TestMethod]
    public void ReleasingStopsFurtherSourceReads()
    {
        var source = new FakeSource(
            (DataFormats.Text, () => "hello"),
            (DataFormats.Html, () => "<b>later</b>"));
        var data = DataObject.FromSource(source);

        data.Release();

        Assert.IsNull(data.GetText());
        Assert.IsNull(data.GetHtml());
        Assert.AreEqual(0, source.Reads.Count);
    }

    [TestMethod]
    public void RtfAndImageAccessorsRoundTrip()
    {
        var data = new DataObject();
        data.SetRtf(@"{\rtf1 hello}");

        Assert.AreEqual(@"{\rtf1 hello}", data.GetRtf());
        Assert.IsTrue(data.Contains(DataFormats.Rtf));

        using var bitmap = new SKBitmap(2, 2);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        var png = encoded!.ToArray();

        data.SetImagePng(png);
        CollectionAssert.AreEqual(png, data.GetImagePng());
        using var decoded = data.GetImage();
        Assert.IsNotNull(decoded);
        Assert.AreEqual(2, decoded!.Width);
    }

    [TestMethod]
    public void UriListAndFilePromisesAreTypedViews()
    {
        var data = DataObject.FromUris(["https://example.com/a.png", "", "file:///C:/x.png"]);

        CollectionAssert.AreEqual(
            new[] { "https://example.com/a.png", "file:///C:/x.png" },
            data.GetUris());
        Assert.IsTrue(data.Contains(DataFormats.UriList));

        data.SetData(DataFormats.FilePromise, new[]
        {
            new DroppedFile("promised.png", length: 12, mediaType: "image/png", openRead: () => new MemoryStream([1, 2, 3])),
        });

        var files = data.GetFilesOrPromises();
        Assert.AreEqual(1, files.Count);
        Assert.IsTrue(files[0].IsVirtual);
        Assert.AreEqual(12, files[0].Length);
        using var stream = files[0].OpenRead();
        Assert.AreEqual(3, stream.Length);
    }

    [TestMethod]
    public void RealFilesAreDescribedByPathWhenNoPromisesExist()
    {
        var data = DataObject.FromFiles(["C:/one.txt"]);

        var files = data.GetFilesOrPromises();

        Assert.AreEqual(1, files.Count);
        Assert.IsFalse(files[0].IsVirtual);
        Assert.AreEqual("C:/one.txt", files[0].LocalPath);
        Assert.AreEqual("one.txt", files[0].Name);
    }
}
