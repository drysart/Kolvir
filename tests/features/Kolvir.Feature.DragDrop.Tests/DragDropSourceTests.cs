using System.Buffers.Binary;
using System.Text;
using Kolvir;
using Kolvir.Feature.DragDrop;

namespace Kolvir.Feature.DragDrop.Tests;

/// <summary>
/// The portable half of outbound drags: the explicit DoDragDropAsync contract, session lifetime,
/// callbacks, token registry and shared encoders. The platform adapters are driven by the demo.
/// </summary>
[TestClass]
[TestCategory("Feature")]
[TestCategory("DragDrop")]
public sealed class DragDropSourceTests
{
    private sealed class FakePlatform : IDragDropSourcePlatform
    {
        public DragDropSourceSession? Session { get; private set; }

        public bool Result { get; set; } = true;

        public Exception? Throws { get; set; }

        public int Calls { get; private set; }

        public bool TrySchedule(DragDropSourceSession session)
        {
            Calls++;
            Session = session;
            if (Throws is not null)
            {
                throw Throws;
            }

            return Result;
        }
    }

    private static DragDropSourceOptions NoOptions() => new();

    [TestInitialize]
    public void Initialize() => DragDropSourceManager.ResetForTests();

    [TestCleanup]
    public void Cleanup() => DragDropSourceManager.ResetForTests();

    [TestMethod]
    public async Task AValidCallReturnsPendingUntilThePlatformCompletesIt()
    {
        var platform = new FakePlatform();
        DragDropSourceManager.PlatformOverride = platform;
        var panel = new Panel();
        using var scene = WindowScene.Create(panel);

        DragDropEndedEventArgs? ended = null;
        var options = new DragDropSourceOptions { DragEnded = e => ended = e };

        var task = panel.DoDragDropAsync(
            DataObject.FromText("hello"),
            DragDropEffects.Copy | DragDropEffects.Move,
            options);

        Assert.IsNotNull(platform.Session);
        Assert.AreEqual(1, platform.Calls);
        Assert.IsFalse(task.IsCompleted, "the task stays pending until the native drag ends");

        var session = platform.Session;
        Assert.IsTrue(DragDropSourceRegistry.Contains(session.Token), "the token is registered while the drag is pending");
        Assert.IsTrue(session.TryBeginNativeStart());
        Assert.IsFalse(session.TryBeginNativeStart(), "a native start is claimed only once");

        session.Complete(DragDropEffects.Move, canceled: false);
        Assert.AreEqual(DragDropEffects.Move, await task);
        Assert.IsNotNull(ended);
        Assert.AreEqual(DragDropEffects.Move, ended.Effect);
        Assert.IsFalse(ended.Canceled);
        Assert.IsNull(ended.Error);
        Assert.IsFalse(DragDropSourceRegistry.Contains(session.Token), "the token is removed on completion");
        Assert.IsNull(DragDropSourceManager.Current);
    }

    [TestMethod]
    public async Task TheFinalEffectIsClampedToWhatTheSourceAllows()
    {
        var platform = new FakePlatform();
        DragDropSourceManager.PlatformOverride = platform;
        var panel = new Panel();
        using var scene = WindowScene.Create(panel);

        DragDropEndedEventArgs? ended = null;
        var task = panel.DoDragDropAsync(
            DataObject.FromText("hello"),
            DragDropEffects.Copy,
            new DragDropSourceOptions { DragEnded = e => ended = e });

        platform.Session!.Complete(DragDropEffects.Copy | DragDropEffects.Move, canceled: false);

        Assert.AreEqual(DragDropEffects.Copy, await task);
        Assert.AreEqual(DragDropEffects.Copy, ended!.Effect);
    }

    [TestMethod]
    public async Task CancelingAPendingRequestCompletesWithNoneAndRunsDragEndedOnce()
    {
        var platform = new FakePlatform();
        DragDropSourceManager.PlatformOverride = platform;
        var panel = new Panel();
        using var scene = WindowScene.Create(panel);

        var ended = 0;
        DragDropEndedEventArgs? last = null;
        var task = panel.DoDragDropAsync(
            DataObject.FromText("hello"),
            DragDropEffects.Copy,
            new DragDropSourceOptions
            {
                DragEnded = e =>
                {
                    ended++;
                    last = e;
                },
            });

        platform.Session!.CancelPending();
        platform.Session.Complete(DragDropEffects.Copy, canceled: false);

        Assert.AreEqual(DragDropEffects.None, await task);
        Assert.AreEqual(1, ended, "DragEnded is called exactly once even if the platform reports later");
        Assert.IsTrue(last!.Canceled);
        Assert.IsNull(last.Error);
    }

    [TestMethod]
    public async Task APlatformThatCannotStartFaultsTheTaskAndRemovesTheToken()
    {
        var platform = new FakePlatform { Result = false };
        DragDropSourceManager.PlatformOverride = platform;
        var panel = new Panel();
        using var scene = WindowScene.Create(panel);

        DragDropEndedEventArgs? ended = null;
        var task = panel.DoDragDropAsync(
            DataObject.FromText("hello"),
            DragDropEffects.Copy,
            new DragDropSourceOptions { DragEnded = e => ended = e });

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await task);
        Assert.IsNotNull(ended);
        Assert.IsNotNull(ended.Error);
        Assert.IsTrue(ended.Canceled);
        Assert.IsFalse(DragDropSourceRegistry.Contains(platform.Session!.Token));
        Assert.IsNull(DragDropSourceManager.Current);
    }

    [TestMethod]
    public async Task APlatformThatThrowsWhileSchedulingFaultsTheTaskAndCleansUp()
    {
        var failure = new InvalidOperationException("platform exploded");
        var platform = new FakePlatform { Throws = failure };
        DragDropSourceManager.PlatformOverride = platform;
        var panel = new Panel();
        using var scene = WindowScene.Create(panel);

        DragDropEndedEventArgs? ended = null;
        var task = panel.DoDragDropAsync(
            DataObject.FromText("x"),
            DragDropEffects.Copy,
            new DragDropSourceOptions { DragEnded = e => ended = e });

        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await task);
        Assert.AreSame(failure, thrown);
        Assert.IsNotNull(ended);
        Assert.AreSame(failure, ended.Error);
        Assert.IsTrue(ended.Canceled);
        Assert.AreEqual(DragDropEffects.None, ended.Effect);
        Assert.IsFalse(DragDropSourceRegistry.Contains(platform.Session!.Token));
        Assert.IsNull(DragDropSourceManager.Current);
    }

    [TestMethod]
    public async Task ASecondRequestOnTheSameThreadIsRejectedWhileOneIsPending()
    {
        var platform = new FakePlatform();
        DragDropSourceManager.PlatformOverride = platform;
        var panel = new Panel();
        using var scene = WindowScene.Create(panel);

        var first = panel.DoDragDropAsync(DataObject.FromText("one"), DragDropEffects.Copy);
        var second = panel.DoDragDropAsync(DataObject.FromText("two"), DragDropEffects.Copy);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await second);
        Assert.IsNotNull(platform.Session);
        Assert.IsFalse(first.IsCompleted);

        platform.Session.CancelPending();
        Assert.AreEqual(DragDropEffects.None, await first);
    }

    [TestMethod]
    public void InvalidArgumentsFailBeforeASessionIsCreated()
    {
        var platform = new FakePlatform();
        DragDropSourceManager.PlatformOverride = platform;
        var panel = new Panel();
        using var scene = WindowScene.Create(panel);

        Assert.ThrowsExactly<ArgumentNullException>(
            () => panel.DoDragDropAsync(null!, DragDropEffects.Copy));
        Assert.ThrowsExactly<ArgumentNullException>(
            () => ((Control)null!).DoDragDropAsync(DataObject.FromText("x"), DragDropEffects.Copy));
        Assert.ThrowsExactly<ArgumentException>(
            () => panel.DoDragDropAsync(new DataObject(), DragDropEffects.Copy));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => panel.DoDragDropAsync(DataObject.FromText("x"), DragDropEffects.None));

        Assert.AreEqual(0, platform.Calls);
        Assert.IsNull(DragDropSourceManager.Current);
    }

    [TestMethod]
    public async Task ADetachedControlFaultsTheReturnedTask()
    {
        DragDropSourceManager.PlatformOverride = new FakePlatform();

        var panel = new Panel();
        var task = panel.DoDragDropAsync(DataObject.FromText("x"), DragDropEffects.Copy);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await task);
    }

    [TestMethod]
    public async Task ClosingAWindowCancelsItsPendingRequest()
    {
        var platform = new FakePlatform();
        DragDropSourceManager.PlatformOverride = platform;
        var panel = new Panel();
        using var scene = WindowScene.Create(panel);

        var ended = 0;
        var task = panel.DoDragDropAsync(
            DataObject.FromText("x"),
            DragDropEffects.Copy,
            new DragDropSourceOptions { DragEnded = _ => ended++ });

        new DragDropWindowHook().OnPhase(WindowPhase.Closing, scene.Window);

        Assert.AreEqual(DragDropEffects.None, await task);
        Assert.AreEqual(1, ended);
        Assert.IsNull(DragDropSourceManager.Current);
    }

    [TestMethod]
    public async Task AnActiveRequestIsNotCanceledByWindowClose()
    {
        var platform = new FakePlatform();
        DragDropSourceManager.PlatformOverride = platform;
        var panel = new Panel();
        using var scene = WindowScene.Create(panel);

        var task = panel.DoDragDropAsync(DataObject.FromText("x"), DragDropEffects.Copy);
        platform.Session!.TryBeginNativeStart();

        new DragDropWindowHook().OnPhase(WindowPhase.Closing, scene.Window);

        Assert.IsFalse(task.IsCompleted, "an active native drag is allowed to finish");
        platform.Session.Complete(DragDropEffects.Copy, canceled: false);
        Assert.AreEqual(DragDropEffects.Copy, await task);
    }

    [TestMethod]
    public async Task CallbacksAreSnapshottedAndFeedbackIsClamped()
    {
        var platform = new FakePlatform();
        DragDropSourceManager.PlatformOverride = platform;
        var panel = new Panel();
        using var scene = WindowScene.Create(panel);

        var calls = new List<string>();
        var options = new DragDropSourceOptions
        {
            QueryContinueDrag = e =>
            {
                calls.Add("query");
                return DragDropAction.Cancel;
            },
            GiveFeedback = e => calls.Add($"feedback:{e.Effect}"),
        };

        var task = panel.DoDragDropAsync(
            DataObject.FromText("x"),
            DragDropEffects.Copy,
            options);
        options.QueryContinueDrag = _ => DragDropAction.Continue;
        options.GiveFeedback = _ => calls.Add("replaced");

        var session = platform.Session!;
        Assert.AreEqual(DragDropAction.Cancel, session.QueryContinueDrag(false, Modifiers.None, DragDropEffects.Copy));
        session.GiveFeedback(DragDropEffects.Move, null, Modifiers.None);

        Assert.AreEqual("query", calls[0]);
        Assert.AreEqual("feedback:None", calls[1], "Move is clamped away when only Copy is allowed");

        session.CancelPending();
        await task;
    }

    [TestMethod]
    public void TokenRegistryResolvesOnlyActiveTokens()
    {
        var data = DataObject.FromText("payload");
        var token = DragDropSourceRegistry.Register(data);

        Assert.IsTrue(DragDropSourceRegistry.TryResolve(token, out var resolved));
        Assert.AreSame(data, resolved);
        Assert.IsFalse(DragDropSourceRegistry.TryResolve("missing", out resolved));
        Assert.IsNull(resolved);

        DragDropSourceRegistry.Unregister(token);
        Assert.IsFalse(DragDropSourceRegistry.TryResolve(token, out _));
    }

    [TestMethod]
    public void Utf16TextIsTerminatedWithOneNull()
    {
        var bytes = DragSourceEncoders.EncodeUtf16Z("Hi");
        Assert.AreEqual("Hi\0", Encoding.Unicode.GetString(bytes));
        Assert.AreEqual(0, bytes[^1]);
        Assert.AreEqual(0, bytes[^2]);
    }

    [TestMethod]
    public void Utf8TextAndHtmlAreTerminatedAndEnvelopePreserved()
    {
        var text = DragSourceEncoders.EncodeUtf8Z("héllo");
        Assert.AreEqual("héllo", Encoding.UTF8.GetString(text).TrimEnd('\0'));
        Assert.AreEqual(0, text[^1]);

        var html = DragSourceEncoders.EncodeCfHtml("<b>bold</b>");
        Assert.AreEqual("<b>bold</b>", DragDataConversions.HtmlFragment(html));
        Assert.AreEqual(0, html[^1]);
    }

    [TestMethod]
    public void UriListUsesCrLfLines()
    {
        var bytes = DragSourceEncoders.EncodeUriList(["https://example.com/a", "file:///tmp/b"]);
        Assert.AreEqual(
            "https://example.com/a\r\nfile:///tmp/b\r\n",
            Encoding.UTF8.GetString(bytes));
    }

    [TestMethod]
    public void DropFilesHasTheWideDropFilesLayout()
    {
        var bytes = DragSourceEncoders.EncodeDropFiles(["C:\\a.txt", "C:\\b.txt"]);

        Assert.AreEqual(20u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4)));
        Assert.AreEqual(1, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16, 4)));
        Assert.AreEqual("C:\\a.txt\0C:\\b.txt\0\0", Encoding.Unicode.GetString(bytes.AsSpan(20)));
    }

    [TestMethod]
    public void EmptyDropFilesProducesAnEmptyPayload()
    {
        Assert.AreEqual(0, DragSourceEncoders.EncodeDropFiles([]).Length);
    }

    [TestMethod]
    public void PreferredDropEffectMapsAllFlags()
    {
        Assert.AreEqual(0u, DragSourceEncoders.PreferredDropEffect(DragDropEffects.None));
        Assert.AreEqual(1u, DragSourceEncoders.PreferredDropEffect(DragDropEffects.Copy));
        Assert.AreEqual(2u, DragSourceEncoders.PreferredDropEffect(DragDropEffects.Move));
        Assert.AreEqual(4u, DragSourceEncoders.PreferredDropEffect(DragDropEffects.Link));
        Assert.AreEqual(
            7u,
            DragSourceEncoders.PreferredDropEffect(
                DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link));
    }
}
