using SkiaSharp;

namespace Kolvir;

/// <summary>
/// The platform clipboard contract. Text, HTML and plain controls such as <see cref="TextBox"/>
/// use the legacy text members; rich clients use <see cref="Read"/> and <see cref="Write"/> with a
/// <see cref="ClipboardContent"/> carrying text, HTML, RTF, PNG images, file lists and custom
/// formats together. A host adapter installs a platform implementation into
/// <see cref="Clipboard.Current"/>; when none is installed an in-process implementation is used.
/// </summary>
/// <remarks>
/// The interface's newer members all have default implementations in terms of the legacy text
/// members, so an adapter that only answers text keeps working: it can still be read as content
/// (text and HTML only), written from content that has a text or HTML flavour, and queried for the
/// formats it carries.
/// </remarks>
public interface IClipboard
{
    /// <summary>Returns the current clipboard text, or null when the clipboard holds no text.</summary>
    string? GetText();

    /// <summary>Replaces the clipboard contents. A null or empty value clears it.</summary>
    void SetText(string? text);

    /// <summary>
    /// Returns the HTML fragment on the clipboard, or null when it holds none. Implementations
    /// that only carry text inherit the null default.
    /// </summary>
    string? GetHtml() => null;

    /// <summary>
    /// Replaces the clipboard with <paramref name="text"/> plus, when
    /// <paramref name="html"/> is non-empty, an HTML flavour of the same content so rich
    /// targets paste the formatting. Implementations without HTML support fall back to
    /// <see cref="SetText"/>.
    /// </summary>
    void SetHtml(string? text, string? html) => SetText(text);

    /// <summary>
    /// Reads a snapshot of everything the clipboard currently holds: the standard formats in
    /// <see cref="ClipboardFormats"/> and any application-specific formats the platform exposes.
    /// </summary>
    /// <returns>The clipboard content; <see cref="ClipboardContent.Empty"/> when nothing readable is present.</returns>
    /// <remarks>
    /// Implementations should read the whole snapshot while holding the platform clipboard once, so
    /// a value read at the same moment is internally consistent. The default implementation reads
    /// <see cref="GetText"/> and <see cref="GetHtml"/> for adapters that only implement those.
    /// </remarks>
    ClipboardContent Read()
    {
        var text = GetText();
        var html = GetHtml();
        return text is null && html is null ? ClipboardContent.Empty : ClipboardContent.FromHtml(text, html);
    }

    /// <summary>
    /// Replaces every format on the clipboard with <paramref name="content"/> in one operation.
    /// An empty content clears the clipboard.
    /// </summary>
    /// <param name="content">The content to publish.</param>
    /// <exception cref="ArgumentNullException"><paramref name="content"/> is null.</exception>
    /// <remarks>
    /// The default implementation writes the plain-text and HTML flavours with
    /// <see cref="SetHtml"/> or <see cref="SetText"/>, which is all a text-only adapter can store.
    /// </remarks>
    void Write(ClipboardContent content)
    {
        ArgumentNullException.ThrowIfNull(content);

        var text = content.GetText();
        var html = content.GetHtml();
        if (html is not null)
        {
            SetHtml(text, html);
        }
        else
        {
            SetText(text);
        }
    }

    /// <summary>Returns the canonical identifiers of the formats currently on the clipboard.</summary>
    /// <returns>The available format names, as <see cref="ClipboardFormats.Normalize"/> spells them.</returns>
    IReadOnlyList<string> GetFormats() => Read().Formats;

    /// <summary>Whether the clipboard currently holds <paramref name="format"/>.</summary>
    /// <param name="format">The format identifier to check, with any standard alias accepted.</param>
    /// <returns>True when the format is available.</returns>
    bool Contains(string format) => Read().Contains(format);

    /// <summary>Clears every format from the clipboard.</summary>
    void Clear() => SetText(null);

    /// <summary>
    /// Adds a handler that runs after the clipboard contents change, including changes made by
    /// another application. Subscribers are called on the UI thread where the platform reports
    /// changes there; the argument is the clipboard implementation that changed.
    /// </summary>
    /// <param name="handler">The handler to add.</param>
    /// <returns>A subscription that removes the handler when disposed.</returns>
    /// <remarks>
    /// The default implementation returns a subscription that removes a no-op handler, for adapters
    /// that only implement the text members and never report external changes.
    /// </remarks>
    IDisposable AddChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return new HandlerToken<Action<object>>(RemoveChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddChangedHandler"/> added.</summary>
    /// <param name="handler">The handler to remove.</param>
    void RemoveChangedHandler(Action<object> handler) => ArgumentNullException.ThrowIfNull(handler);
}

/// <summary>
/// Process-wide access point for the system clipboard. The legacy text and HTML methods remain for
/// controls; the rich API is <see cref="Read"/> and <see cref="Write"/> over a
/// <see cref="ClipboardContent"/>.
/// </summary>
/// <remarks>
/// <see cref="Current"/> is process-wide and static by design, matching the platform clipboard
/// itself. Tests replace it with an in-memory or recording implementation and restore it
/// afterwards; <see cref="AddChangedHandler"/> follows whichever implementation is installed.
/// </remarks>
public static class Clipboard
{
    private static readonly object Gate = new();
    private static IClipboard _current = new InMemoryClipboard();
    private static Action<object>? _changed;
    private static IDisposable? _backingSubscription;

    /// <summary>
    /// The clipboard implementation in use. Adapters assign a platform implementation;
    /// assigning null restores the in-memory fallback.
    /// </summary>
    public static IClipboard Current
    {
        get => _current;
        set
        {
            var next = value ?? new InMemoryClipboard();

            lock (Gate)
            {
                if (ReferenceEquals(_current, next))
                {
                    return;
                }

                _backingSubscription?.Dispose();
                _backingSubscription = null;
                _current = next;

                if (_changed is not null)
                {
                    _backingSubscription = _current.AddChangedHandler(OnBackingChanged);
                }
            }
        }
    }

    /// <summary>
    /// Adds a handler that runs when the clipboard contents change, including changes another
    /// application made. The subscription follows <see cref="Current"/>: replacing the
    /// implementation moves it to the new one. The handler's argument is null, matching
    /// <see cref="Theme"/>'s static changed handlers.
    /// </summary>
    /// <param name="handler">The handler to add.</param>
    /// <returns>A subscription that removes the handler when disposed.</returns>
    public static IDisposable AddChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (Gate)
        {
            if (_changed is null)
            {
                _backingSubscription = _current.AddChangedHandler(OnBackingChanged);
            }

            _changed += handler;
        }

        return new HandlerToken<Action<object>>(RemoveChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddChangedHandler"/> added.</summary>
    /// <param name="handler">The handler to remove.</param>
    public static void RemoveChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (Gate)
        {
            _changed -= handler;

            if (_changed is null)
            {
                _backingSubscription?.Dispose();
                _backingSubscription = null;
            }
        }
    }

    /// <summary>Returns the clipboard's text, or null when it holds no text.</summary>
    /// <returns>The text currently on the clipboard, from <see cref="Current"/>.</returns>
    public static string? GetText() => _current.GetText();

    /// <summary>
    /// Replaces the clipboard's contents with <paramref name="text"/>. A null or empty value
    /// clears it, and every other flavour of whatever was there before goes with it.
    /// </summary>
    /// <param name="text">The text to place on the clipboard.</param>
    public static void SetText(string? text) => _current.SetText(text);

    /// <summary>Returns the HTML fragment on the clipboard, or null when there is none.</summary>
    /// <returns>The clipboard's HTML, from <see cref="Current"/>.</returns>
    public static string? GetHtml() => _current.GetHtml();

    /// <summary>
    /// Replaces the clipboard with plain text and, when given, an HTML flavour of it. Controls
    /// that can describe their formatting richer than text use this so a copy carries both.
    /// </summary>
    /// <param name="text">The plain-text flavour.</param>
    /// <param name="html">The HTML fragment, or null for text only.</param>
    public static void SetHtml(string? text, string? html) => _current.SetHtml(text, html);

    /// <summary>Reads a snapshot of every format the clipboard currently holds.</summary>
    /// <returns>The clipboard content, from <see cref="Current"/>.</returns>
    public static ClipboardContent Read() => _current.Read();

    /// <summary>
    /// Replaces every format on the clipboard with <paramref name="content"/>. An empty content
    /// clears the clipboard.
    /// </summary>
    /// <param name="content">The content to publish.</param>
    /// <exception cref="ArgumentNullException"><paramref name="content"/> is null.</exception>
    public static void Write(ClipboardContent content) => _current.Write(content);

    /// <summary>Returns the canonical identifiers of the formats currently on the clipboard.</summary>
    /// <returns>The available format names.</returns>
    public static IReadOnlyList<string> GetFormats() => _current.GetFormats();

    /// <summary>Whether the clipboard currently holds <paramref name="format"/>.</summary>
    /// <param name="format">The format identifier to check, with standard aliases accepted.</param>
    /// <returns>True when the format is available.</returns>
    public static bool Contains(string format) => _current.Contains(format);

    /// <summary>Clears every format from the clipboard.</summary>
    public static void Clear() => _current.Clear();

    /// <summary>Returns a copy of the bytes stored under <paramref name="format"/>, or null when absent.</summary>
    /// <param name="format">The format identifier to read.</param>
    /// <returns>The stored bytes, or null when the clipboard does not hold that format.</returns>
    public static byte[]? GetData(string format) => _current.Read().GetData(format);

    /// <summary>Returns the string stored under <paramref name="format"/> as UTF-8, or null when absent.</summary>
    /// <param name="format">The format identifier to read.</param>
    /// <returns>The decoded string, or null when the clipboard does not hold that format.</returns>
    public static string? GetString(string format) => _current.Read().GetString(format);

    /// <summary>Returns the RTF document on the clipboard, or null when there is none.</summary>
    /// <returns>The clipboard's RTF, from <see cref="Current"/>.</returns>
    public static string? GetRtf() => _current.Read().GetRtf();

    /// <summary>Returns the PNG bytes of the image on the clipboard, or null when there is none.</summary>
    /// <returns>The image as PNG, from <see cref="Current"/>.</returns>
    public static byte[]? GetImagePng() => _current.Read().GetImagePng();

    /// <summary>
    /// Decodes the clipboard's image into a bitmap. The caller owns and must dispose the returned
    /// bitmap.
    /// </summary>
    /// <returns>The image, or null when the clipboard holds no decodable image.</returns>
    public static SKBitmap? GetImage() => _current.Read().GetImage();

    /// <summary>Replaces the clipboard with a single PNG image.</summary>
    /// <param name="png">The PNG bytes; null or empty clears the clipboard.</param>
    public static void SetImagePng(byte[]? png) => _current.Write(ClipboardContent.FromImagePng(png));

    /// <summary>Replaces the clipboard with a single image encoded as PNG.</summary>
    /// <param name="bitmap">The bitmap to copy; null clears the clipboard.</param>
    public static void SetImage(SKBitmap? bitmap) => _current.Write(ClipboardContent.FromImage(bitmap));

    /// <summary>Returns the file paths on the clipboard, or null when it holds no file list.</summary>
    /// <returns>The local file paths, from <see cref="Current"/>.</returns>
    public static IReadOnlyList<string>? GetFiles() => _current.Read().GetFiles();

    /// <summary>Replaces the clipboard with a file list.</summary>
    /// <param name="paths">The file paths; null or empty clears the clipboard.</param>
    public static void SetFiles(IEnumerable<string>? paths) => _current.Write(ClipboardContent.FromFiles(paths));

    private static void OnBackingChanged(object sender)
    {
        Action<object>? handlers;

        lock (Gate)
        {
            handlers = _changed;
        }

        // A static event has no instance to name as the sender.
        handlers?.Invoke(null!);
    }

    /// <summary>Fallback used when no platform clipboard is installed.</summary>
    private sealed class InMemoryClipboard : IClipboard
    {
        private ClipboardContent _content = ClipboardContent.Empty;
        private Action<object>? _changed;

        public IDisposable AddChangedHandler(Action<object> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            _changed += handler;
            return new HandlerToken<Action<object>>(RemoveChangedHandler, handler);
        }

        public void RemoveChangedHandler(Action<object> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            _changed -= handler;
        }

        public string? GetText() => _content.GetText();

        public void SetText(string? text)
        {
            _content = string.IsNullOrEmpty(text) ? ClipboardContent.Empty : ClipboardContent.FromText(text);
            RaiseChanged();
        }

        public string? GetHtml() => _content.GetHtml();

        public void SetHtml(string? text, string? html)
        {
            _content = ClipboardContent.FromHtml(text, html);
            RaiseChanged();
        }

        public ClipboardContent Read() => _content;

        public void Write(ClipboardContent content)
        {
            ArgumentNullException.ThrowIfNull(content);
            _content = content;
            RaiseChanged();
        }

        public IReadOnlyList<string> GetFormats() => _content.Formats;

        public bool Contains(string format) => _content.Contains(format);

        public void Clear()
        {
            _content = ClipboardContent.Empty;
            RaiseChanged();
        }

        private void RaiseChanged() => _changed?.Invoke(this);
    }
}