using SkiaSharp;
using Kolvir.Undo;

namespace Kolvir;

/// <summary>
/// What an <see cref="Image"/> shows: a timeline over an <see cref="IImageDataSource"/>,
/// which a still picture is the degenerate case of.
/// </summary>
/// <remarks>
/// <para>
/// <b>The position is computed, never accumulated.</b> <see cref="Play"/> records an anchor - a
/// position and the timestamp it was taken at - and every read of <see cref="Position"/> is that
/// anchor plus the time that has passed since. Nothing advances on a timer, so a paused application,
/// a hidden control or an animation in an app with no message loop still has the right frame when
/// something finally asks for it: time spent hidden counts, and showing the control again shows the
/// frame the clock says, not the one it left on.
/// </para>
/// <para>
/// <b>Paused means frozen.</b> <see cref="Position"/> moves only while <see cref="IsPlaying"/> is
/// true, and <see cref="Pause"/> stores the position it froze at. <see cref="Seek"/> re-anchors, so
/// seeking during playback does not jump when the clock that was already running catches up.
/// </para>
/// <para>
/// <b>The position is a position within one pass, not a stopwatch.</b> It is always in
/// <c>[0, Duration)</c>: wrapped when <see cref="Loop"/> is true, and stopped at the last frame of
/// the pass when it is false. Playback rate is fixed at 1.0x in this version; the arithmetic lives
/// in <see cref="Advance"/> so that a rate is one multiplication rather than a rewrite.
/// </para>
/// <para>
/// <b>A still image has no timeline.</b> A source with a <see cref="Duration"/> of zero never plays:
/// <see cref="Position"/> stays at zero, <see cref="Play"/>, <see cref="Pause"/> and
/// <see cref="Seek"/> do nothing rather than throwing, and the control that holds it never starts a
/// timer for it.
/// </para>
/// <para>
/// The clock is <see cref="UndoClock.Current"/>, the same seam undo timing and every timer in
/// the library read, so a test moves one clock and no second notion of time exists.
/// </para>
/// </remarks>
public sealed class ImageData : IDisposable
{
    private IImageDataSource? _source;
    private readonly SKSize _naturalSize;
    private readonly TimeSpan _duration;
    private readonly bool _sourceLoops;
    private IImageDataRetriever? _retriever;
    private EncodedBytesImageDataRetriever? _encodedRetriever;
    private byte[]? _encodedBytes;
    private ImageResidency _residency = ImageResidency.Decoded;
    private int _fullLeases;
    private Task? _rehydrating;
    private CancellationTokenSource? _rehydrateCancellation;
    private readonly List<ImageMaterialization> _displays = [];
    private readonly Dictionary<DisplayKey, DisplayBuild> _displayBuilds = new();
    private Action<object>? _residencyChanged;
    private TimeSpan _position;
    private TimeSpan _anchorPosition;
    private long _anchorTimestamp;
    private bool _playing;
    private bool _disposed;
    private bool _loop;

    /// <summary>Takes ownership of a source and starts on its first picture.</summary>
    /// <param name="source">The timeline to play. It is disposed with this object.</param>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is null.</exception>
    public ImageData(IImageDataSource source)
    {
        ArgumentNullException.ThrowIfNull(source);

        _source = source;
        _naturalSize = source.NaturalSize;
        _duration = source.Duration;
        _sourceLoops = source.Loops;
        _loop = source.Loops;
    }

    /// <summary>
    /// Wraps one picture as a still image, which is what "show this picture" is for a control that
    /// plays a timeline.
    /// </summary>
    /// <param name="picture">The picture to show.</param>
    /// <param name="disposePictureWithData">
    /// True to dispose the picture with this object. False leaves it to whoever made it, which is
    /// what a picture shared between two controls needs.
    /// </param>
    /// <returns>The data to assign to <see cref="Image.Source"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="picture"/> is null.</exception>
    public static ImageData FromPicture(SKPicture picture, bool disposePictureWithData = false) =>
        new(new PictureImageDataSource(picture, disposePictureWithData));

    /// <summary>
    /// Runs when something a viewer has to look at changed: play state, position, or the loop
    /// setting a new frame depends on.
    /// </summary>
    internal event Action<ImageData>? Changed;

    /// <summary>How long one pass through the pictures takes; zero for a still image.</summary>
    /// <remarks>
    /// This is cached from the source at construction, so it survives releasing the decoded pixels
    /// and remains available while the image is <see cref="ImageResidency.Encoded"/> or
    /// <see cref="ImageResidency.Detached"/>.
    /// </remarks>
    public TimeSpan Duration => _duration;

    /// <summary>The size the pictures are laid out at, fixed for the source.</summary>
    /// <remarks>
    /// This is cached from the source at construction, so layout never depends on the pixels being
    /// resident. A retrieval that produces a different natural size is refused.
    /// </remarks>
    public SKSize NaturalSize => _naturalSize;

    /// <summary>
    /// Whether playback wraps at the end of a pass or stops on the last frame.
    /// </summary>
    /// <remarks>
    /// It starts from what the format declared - <see cref="IImageDataSource.Loops"/> - and a
    /// later assignment replaces that default entirely. Setting it takes effect at the next wrap for
    /// a playing animation, and immediately for one that has already stopped.
    /// </remarks>
    public bool Loop
    {
        get => _loop;
        set
        {
            if (_loop == value)
            {
                return;
            }

            _loop = value;
            Changed?.Invoke(this);
        }
    }

    /// <summary>
    /// Whether the position is following the clock.
    /// </summary>
    /// <remarks>
    /// Reading it settles a one-shot animation whose end has already passed, exactly as reading
    /// <see cref="Position"/> does, so a viewer that only ever asks "are we playing?" still finds out
    /// that the clock has run out even with no timer running.
    /// </remarks>
    public bool IsPlaying
    {
        get
        {
            _ = Position;
            return _playing;
        }
    }

    /// <summary>
    /// Where playback is within one pass.
    /// </summary>
    /// <remarks>
    /// Always in <c>[0, Duration)</c>: wrapped when <see cref="Loop"/> is true, and stopped on the
    /// last frame of the pass when it is not, so no position ever answers to a frame that does not
    /// exist. Reading it past the end of a non-looping animation is what stops it, so the property
    /// settles the animation rather than reporting a position the source cannot draw.
    /// </remarks>
    public TimeSpan Position
    {
        get
        {
            if (_disposed || !_playing)
            {
                return _position;
            }

            var advanced = Advance();
            if (advanced < Duration)
            {
                return advanced;
            }

            if (_loop)
            {
                return TimeSpan.FromTicks(advanced.Ticks % Duration.Ticks);
            }

            // Reaching the end of a one-shot animation stops it on its last frame. This is the only
            // state change a read makes, and it belongs in a getter because the animation has to be
            // right with no timer running at all.
            _playing = false;
            _position = LastPosition;
            return _position;
        }
    }

    /// <summary>The picture at <see cref="Position"/>, with optional per-call rendering args.</summary>
    /// <param name="args">
    /// Rendering options for this caller, such as a foreground color or target pixel size. A source
    /// that does not support an option ignores it.
    /// </param>
    /// <remarks>
    /// Owned by this object: a viewer draws it and never disposes it. Null once this object is
    /// disposed, or while the image is <see cref="ImageResidency.Encoded"/> or
    /// <see cref="ImageResidency.Detached"/> and has no resident pixels.
    /// </remarks>
    public SKPicture? GetCurrentFrame(RenderImageFrameArgs args = default) =>
        _disposed || _source is null ? null : _source.FrameAt(Position, args);

    /// <summary>What this image currently holds in memory.</summary>
    public ImageResidency Residency => _residency;

    /// <summary>
    /// Whether the image can be obtained again after its pixels are released. False for a one-shot
    /// image, which is never trimmed automatically.
    /// </summary>
    public bool CanReload =>
        !_disposed
        && ((_encodedBytes is not null && _encodedRetriever is not null)
            || (_retriever is not null && CanRetrieve(_retriever)));

    /// <summary>Approximate bytes of decoded pixels resident right now, or 0 when not decoded.</summary>
    /// <remarks>
    /// A source implementing <see cref="IImageDataSourceMemory"/> reports its own figure - how an
    /// animated image accounts for every frame. Any other source is estimated as one frame at its
    /// natural size, four bytes per pixel. This is a budgeting estimate, not an allocation counter.
    /// </remarks>
    public long DecodedByteSize
    {
        get
        {
            if (_disposed || _residency != ImageResidency.Decoded || _source is null)
            {
                return 0;
            }

            if (_source is IImageDataSourceMemory memory)
            {
                return memory.DecodedByteSize;
            }

            return (long)Math.Ceiling(Math.Max(0f, _naturalSize.Width))
                * (long)Math.Ceiling(Math.Max(0f, _naturalSize.Height))
                * 4L;
        }
    }

    /// <summary>Approximate bytes of retained encoded data, or 0 when none is retained.</summary>
    public long EncodedByteSize => _encodedBytes?.LongLength ?? 0;

    /// <summary>Makes a decoded image reloadable by attaching a recipe for obtaining it again.</summary>
    /// <param name="retriever">The recipe.</param>
    /// <remarks>
    /// <para>
    /// An application or a feature that loaded the image through its own path - an asset loader
    /// with a URI, a store with its own cache - attaches its retriever here. This is what tells the
    /// residency policy that the pixels are safe to release: an image with no retriever reports
    /// <see cref="CanReload"/> false and is never trimmed.
    /// </para>
    /// <para>
    /// It may be attached only once, and not while a rehydrate is in flight. It does not change the
    /// current residency: a decoded image stays decoded until a trim releases its pixels.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="retriever"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">This image is disposed.</exception>
    /// <exception cref="InvalidOperationException">The image already has a recipe or a rehydrate in
    /// progress.</exception>
    public void AttachRetriever(IImageDataRetriever retriever)
    {
        ArgumentNullException.ThrowIfNull(retriever);
        ConfigureReloading(retriever, null, null);
    }

    /// <summary>
    /// Drops the decoded frames, keeping the image reloadable through its encoded data or its
    /// retriever.
    /// </summary>
    /// <returns>True when decoded pixels were released; false when the image is not decoded, is
    /// one-shot, or a full-resolution lease is pinning the pixels.</returns>
    /// <remarks>
    /// After a successful release the residency is <see cref="ImageResidency.Encoded"/> when encoded
    /// bytes are retained, otherwise <see cref="ImageResidency.Detached"/>.
    /// <see cref="NaturalSize"/>, <see cref="Duration"/> and playback state survive; only
    /// <see cref="GetCurrentFrame"/> returns null until the pixels are acquired again.
    /// </remarks>
    public bool ReleaseDecodedPixels()
    {
        if (_disposed || _residency != ImageResidency.Decoded || _source is null || _rehydrating is not null)
        {
            return false;
        }

        if (_fullLeases > 0 || !CanReload)
        {
            return false;
        }

        _source.Dispose();
        _source = null;
        _residency = _encodedBytes is not null && _encodedRetriever is not null
            ? ImageResidency.Encoded
            : ImageResidency.Detached;

        Changed?.Invoke(this);
        RaiseResidencyChanged();

        return true;
    }

    /// <summary>
    /// Drops the retained encoded bytes, moving an <see cref="ImageResidency.Encoded"/> image to
    /// <see cref="ImageResidency.Detached"/> when another recipe remains.
    /// </summary>
    /// <returns>True when encoded bytes were dropped. False when none were retained, when the image
    /// is disposed, or when dropping them would leave an unloaded image with no way back.</returns>
    /// <remarks>
    /// While the image is decoded, dropping the retained bytes is allowed and simply makes it
    /// one-shot from then on. Once the pixels are gone, dropping the bytes is refused unless a
    /// separate retriever (a path, a URI, a caller's recipe) can still obtain the image.
    /// </remarks>
    public bool ReleaseEncodedData()
    {
        if (_disposed || _encodedBytes is null || _rehydrating is not null)
        {
            return false;
        }

        if (_residency != ImageResidency.Decoded && (_retriever is null || !CanRetrieve(_retriever)))
        {
            return false;
        }

        _encodedBytes = null;
        _encodedRetriever = null;

        if (_residency == ImageResidency.Encoded)
        {
            _residency = ImageResidency.Detached;
        }

        RaiseResidencyChanged();

        return true;
    }

    /// <summary>
    /// Obtains full-resolution frames and pins them while the lease lives, decoding or retrieving
    /// them again when they are not resident.
    /// </summary>
    /// <param name="cancellationToken">Cancels this caller's wait; a rehydrate already in progress
    /// for other callers is not cancelled.</param>
    /// <returns>A lease over the full-resolution materialisation.</returns>
    /// <exception cref="ObjectDisposedException">This image is disposed.</exception>
    /// <exception cref="OperationCanceledException">The wait was cancelled.</exception>
    /// <remarks>
    /// Concurrent acquires share one rehydrate. A retrieval that fails, or that produces a different
    /// natural size or timeline, leaves the image in its current residency and faults this task.
    /// </remarks>
    public Task<ImageResolutionLease> AcquireFullResolutionAsync(CancellationToken cancellationToken = default) =>
        AcquireFullResolutionAsync(isVisible: false, cancellationToken);

    /// <summary>
    /// Obtains full-resolution frames and pins them while the lease lives, decoding or retrieving
    /// them again when they are not resident.
    /// </summary>
    /// <param name="isVisible">Whether the requesting control is on screen, passed on to a retriever
    /// that may care about fetch priority.</param>
    /// <param name="cancellationToken">Cancels this caller's wait; a rehydrate already in progress
    /// for other callers is not cancelled.</param>
    /// <returns>A lease over the full-resolution materialisation.</returns>
    /// <exception cref="ObjectDisposedException">This image is disposed.</exception>
    /// <exception cref="OperationCanceledException">The wait was cancelled.</exception>
    public async Task<ImageResolutionLease> AcquireFullResolutionAsync(bool isVisible, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_residency != ImageResidency.Decoded)
        {
            if (_rehydrating is null)
            {
                _rehydrateCancellation = new CancellationTokenSource();
                _rehydrating = RehydrateAsync(ImageRetrievalReason.FullResolution, null, isVisible, _rehydrateCancellation.Token);
            }

            await _rehydrating.WaitAsync(cancellationToken).ConfigureAwait(true);
        }

        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_source is null)
        {
            throw new InvalidOperationException("The image could not be materialised.");
        }

        _fullLeases++;

        return new ImageResolutionLease(this, _source, _naturalSize, isFullResolution: true);
    }

    /// <summary>
    /// Obtains frames for display no larger than <paramref name="maximumPixelSize"/> and pins that
    /// materialisation while the lease lives.
    /// </summary>
    /// <param name="maximumPixelSize">The largest pixel size the caller will draw at.</param>
    /// <param name="isVisible">Whether the requesting control is on screen, passed on to a
    /// retriever that may care about priority.</param>
    /// <param name="args">
    /// Per-call rendering options. The foreground color is part of the materialisation's cache key
    /// so controls sharing one image can show different colors; a source that can render at a
    /// requested size receives the resolved target size.
    /// </param>
    /// <param name="cancellationToken">Cancels this caller's wait; a build already in progress for
    /// other callers is not cancelled.</param>
    /// <returns>
    /// A lease over a display materialisation, or over the full-resolution materialisation when the
    /// image is already no larger than requested.
    /// </returns>
    /// <remarks>
    /// <para>
    /// When a downscaled copy is produced from an image whose full pixels are not resident, the
    /// logical image stays <see cref="ImageResidency.Encoded"/> or
    /// <see cref="ImageResidency.Detached"/>: decoding happens for the proxy, and its full
    /// resolution pixels are not kept. The returned lease is the only thing that keeps the proxy
    /// alive; when the last lease on one is disposed, its pixels are dropped.
    /// </para>
    /// <para>
    /// Concurrent acquires of the same size and foreground color share one build. A build that
    /// fails leaves the image as it was. A control that always resizes should use the hysteresis
    /// the <see cref="Image"/> control applies rather than calling this for every pixel of a drag.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumPixelSize"/> is not
    /// positive.</exception>
    /// <exception cref="ObjectDisposedException">This image is disposed.</exception>
    /// <exception cref="OperationCanceledException">The wait was cancelled.</exception>
    public async Task<ImageResolutionLease> AcquireDisplayAsync(
        SKSize maximumPixelSize,
        bool isVisible,
        RenderImageFrameArgs args = default,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (maximumPixelSize.Width <= 0f || maximumPixelSize.Height <= 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumPixelSize), maximumPixelSize, "The requested size must be positive.");
        }

        if (_naturalSize.Width <= 0f || _naturalSize.Height <= 0f)
        {
            return await AcquireFullResolutionAsync(cancellationToken).ConfigureAwait(true);
        }

        float scale = MathF.Min(
            1f,
            MathF.Min(
                maximumPixelSize.Width / _naturalSize.Width,
                maximumPixelSize.Height / _naturalSize.Height));

        if (scale >= 1f)
        {
            return await AcquireFullResolutionAsync(cancellationToken).ConfigureAwait(true);
        }

        var target = new SKSize(
            MathF.Max(1f, MathF.Ceiling(_naturalSize.Width * scale)),
            MathF.Max(1f, MathF.Ceiling(_naturalSize.Height * scale)));

        if (target.Width >= _naturalSize.Width && target.Height >= _naturalSize.Height)
        {
            return await AcquireFullResolutionAsync(cancellationToken).ConfigureAwait(true);
        }

        ImageMaterialization? existing = FindDisplay(target, args.ForeColor);
        if (existing is not null)
        {
            existing.Pin();
            return new ImageResolutionLease(this, existing);
        }

        var key = new DisplayKey(target, args.ForeColor);
        if (!_displayBuilds.TryGetValue(key, out DisplayBuild? build))
        {
            build = new DisplayBuild { Task = BuildDisplayAsync(target, isVisible, args) };
            _displayBuilds[key] = build;
        }

        build.Waiters++;

        try
        {
            ImageMaterialization materialization = await build.Task.WaitAsync(cancellationToken).ConfigureAwait(true);

            if (_disposed || !_displays.Contains(materialization))
            {
                throw new ObjectDisposedException(nameof(ImageData));
            }

            materialization.Pin();
            return new ImageResolutionLease(this, materialization);
        }
        finally
        {
            build.Waiters--;

            if (build.Waiters == 0)
            {
                _displayBuilds.Remove(key);

                if (build.Task.IsCompletedSuccessfully)
                {
                    ImageMaterialization materialization = build.Task.Result;

                    if (materialization.Pins == 0)
                    {
                        _displays.Remove(materialization);
                        materialization.Dispose();
                    }
                }
            }
        }
    }

    /// <summary>Adds a handler that runs when the residency or reloadability changes.</summary>
    /// <param name="handler">The handler, which receives this image.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    /// <remarks>
    /// Raised after the state has changed, and after a rehydrate has committed its pixels. A handler
    /// runs inside whatever changed the state and may acquire, release or dispose the image; an
    /// exception it throws propagates to that caller.
    /// </remarks>
    public IDisposable AddResidencyChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _residencyChanged += handler;
        return new HandlerToken<Action<object>>(RemoveResidencyChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddResidencyChangedHandler"/> added.</summary>
    /// <param name="handler">The handler to remove.</param>
    public void RemoveResidencyChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _residencyChanged -= handler;
    }

    /// <summary>Starts, or resumes from where <see cref="Pause"/> stopped.</summary>
    /// <remarks>
    /// Playing at the end of a one-shot animation restarts it from the beginning, because there is
    /// nowhere else for it to go. Calling it while already playing does nothing. A still image never
    /// plays, so for one this is a no-op.
    /// </remarks>
    public void Play()
    {
        if (_disposed || _playing || Duration <= TimeSpan.Zero)
        {
            return;
        }

        if (_position >= LastPosition)
        {
            _position = TimeSpan.Zero;
        }

        Anchor(_position);
        _playing = true;
        Changed?.Invoke(this);
    }

    /// <summary>Stops the clock where it is; <see cref="Play"/> continues from there.</summary>
    /// <remarks>A still image has no clock, so for one this is a no-op.</remarks>
    public void Pause()
    {
        if (_disposed || !_playing)
        {
            return;
        }

        _position = Position;
        _playing = false;
        Changed?.Invoke(this);
    }

    /// <summary>Moves to <paramref name="position"/> and keeps playing from there.</summary>
    /// <param name="position">
    /// The position to move to, clamped into the pass: a negative value seeks to the first frame and
    /// one at or past the end seeks to the last.
    /// </param>
    /// <remarks>
    /// Seeking while playing re-anchors the clock, so playback continues from the new position
    /// instead of jumping back to where the previous anchor would have been by now. A still image
    /// has nowhere to seek to, so for one this is a no-op.
    /// </remarks>
    public void Seek(TimeSpan position)
    {
        if (_disposed || Duration <= TimeSpan.Zero)
        {
            return;
        }

        _position = position < TimeSpan.Zero ? TimeSpan.Zero
            : position > LastPosition ? LastPosition
            : position;

        if (_playing)
        {
            Anchor(_position);
        }

        Changed?.Invoke(this);
    }

    /// <summary>
    /// How long until the picture changes at <paramref name="position"/>; null when nothing will.
    /// </summary>
    /// <param name="position">The position to ask about, normally <see cref="Position"/>.</param>
    /// <remarks>
    /// The control uses this to schedule its repaint timer to the next frame boundary rather than to
    /// a fixed frame rate, so an animation with four frames a second wakes four times a second. It is
    /// public for the same reason: anything else driving an animation - a test, a host with its own
    /// frame loop - needs the same number, and reading it here is one answer instead of two.
    /// </remarks>
    public TimeSpan? TimeUntilNextFrame(TimeSpan position) =>
        _disposed || _source is null || Duration <= TimeSpan.Zero ? null : _source.TimeUntilNextFrame(position);

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _playing = false;
        Changed = null;
        _residencyChanged = null;

        CancellationTokenSource? cancellation = _rehydrateCancellation;
        _rehydrateCancellation = null;
        cancellation?.Cancel();

        _source?.Dispose();
        _source = null;
        _retriever = null;
        _encodedRetriever = null;
        _encodedBytes = null;

        foreach (ImageMaterialization materialization in _displays)
        {
            materialization.Dispose();
        }

        _displays.Clear();
    }

    /// <summary>True once this object has been disposed.</summary>
    internal bool IsDisposed => _disposed;

    /// <summary>How many display materialisations are currently held by leases. Internal for tests
    /// and budgeting.</summary>
    internal int DisplayMaterializationCount => _displays.Count;

    /// <summary>The loop declaration the source itself reported, kept across rehydrates.</summary>
    internal bool SourceLoops => _sourceLoops;

    /// <summary>Gives the image a recipe and, optionally, retained encoded bytes, as one operation.</summary>
    /// <param name="retriever">The recipe for the detached level, or null when only bytes exist.</param>
    /// <param name="encodedBytes">The retained encoded bytes, or null.</param>
    /// <param name="encodedRetriever">The recipe for decoding those bytes, or null.</param>
    internal void ConfigureReloading(
        IImageDataRetriever? retriever,
        byte[]? encodedBytes,
        EncodedBytesImageDataRetriever? encodedRetriever)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_rehydrating is not null)
        {
            throw new InvalidOperationException("The image is currently being materialised.");
        }

        if (_retriever is not null || _encodedRetriever is not null || _encodedBytes is not null)
        {
            throw new InvalidOperationException("The image already has a recipe for obtaining itself again.");
        }

        _retriever = retriever;
        _encodedBytes = encodedBytes;
        _encodedRetriever = encodedBytes is null ? null : encodedRetriever;

        if (retriever is not null || _encodedRetriever is not null)
        {
            RaiseResidencyChanged();
        }
    }

    /// <summary>Takes the source out of another image, leaving that image disposed and empty.</summary>
    /// <returns>The source, which the caller now owns.</returns>
    internal IImageDataSource TakeSource()
    {
        IImageDataSource source = _source
            ?? throw new InvalidOperationException("The retrieved image has no source.");

        _source = null;
        _disposed = true;
        _retriever = null;
        _encodedRetriever = null;
        _encodedBytes = null;
        Changed = null;
        _residencyChanged = null;

        foreach (ImageMaterialization materialization in _displays)
        {
            materialization.Dispose();
        }

        _displays.Clear();

        return source;
    }

    /// <summary>One in-flight display build, shared by every caller asking for the same size and color.</summary>
    private sealed class DisplayBuild
    {
        internal required Task<ImageMaterialization> Task { get; init; }

        internal int Waiters { get; set; }
    }

    private readonly record struct DisplayKey(SKSize Size, SKColor? ForeColor);

    /// <summary>Called by a lease being disposed.</summary>
    /// <param name="wasFullResolution">True when the disposed lease was a full-resolution one.</param>
    internal void ReleaseLease(bool wasFullResolution)
    {
        if (wasFullResolution && _fullLeases > 0)
        {
            _fullLeases--;
        }
    }

    private static bool CanRetrieve(IImageDataRetriever retriever)
    {
        try
        {
            return retriever.CanRetrieve;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A retriever that cannot answer has not said the image is safe to drop.
            return false;
        }
    }

    private Task RehydrateAsync(
        ImageRetrievalReason reason,
        SKSize? desiredSize,
        bool isVisible,
        CancellationToken cancellationToken)
    {
        var context = new ImageRetrievalContext
        {
            Reason = reason,
            DesiredSize = desiredSize,
            IsVisible = isVisible,
        };

        return RehydrateCoreAsync(context, cancellationToken);
    }

    private async Task RehydrateCoreAsync(ImageRetrievalContext context, CancellationToken cancellationToken)
    {
        try
        {
            IImageDataSource source = await RetrieveSourceAsync(context, cancellationToken).ConfigureAwait(true);

            if (_disposed)
            {
                source.Dispose();
                throw new ObjectDisposedException(nameof(ImageData));
            }

            _source = source;
            _residency = ImageResidency.Decoded;

            Changed?.Invoke(this);
            RaiseResidencyChanged();
        }
        finally
        {
            _rehydrating = null;
            CancellationTokenSource? cancellation = _rehydrateCancellation;
            _rehydrateCancellation = null;
            cancellation?.Dispose();
        }
    }

    /// <summary>Runs the image's recipe and hands back the source it produced, validated against
    /// this image's fixed metadata.</summary>
    private async Task<IImageDataSource> RetrieveSourceAsync(ImageRetrievalContext context, CancellationToken cancellationToken)
    {
        IImageDataRetriever? retriever = _encodedBytes is not null ? _encodedRetriever : _retriever;

        if (retriever is null || !CanRetrieve(retriever))
        {
            throw new InvalidOperationException("The image has no way to obtain its pixels again.");
        }

        ImageData retrieved;

        try
        {
            retrieved = await retriever.RetrieveAsync(context, cancellationToken).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            throw new InvalidOperationException("The image could not be obtained again.", ex);
        }

        ArgumentNullException.ThrowIfNull(retrieved);

        if (!Matches(retrieved))
        {
            retrieved.Dispose();
            throw new InvalidOperationException(
                "The image retrieved does not match the original's natural size, duration or loop declaration.");
        }

        return retrieved.TakeSource();
    }

    /// <summary>Builds one display materialisation, from the resident full source when there is one
    /// and otherwise by retrieving the image again.</summary>
    private async Task<ImageMaterialization> BuildDisplayAsync(SKSize target, bool isVisible, RenderImageFrameArgs args)
    {
        IImageDataSource? fullSource = null;
        IImageDataSource? retrievedSource = null;
        bool pinnedFull = false;

        try
        {
            if (_source is not null)
            {
                // Pin the full materialisation for the length of the build so a concurrent trim
                // cannot dispose the frames this is reading.
                _fullLeases++;
                pinnedFull = true;
                fullSource = _source;
            }
            else
            {
                var context = new ImageRetrievalContext
                {
                    Reason = ImageRetrievalReason.Display,
                    DesiredSize = target,
                    IsVisible = isVisible,
                };

                retrievedSource = await RetrieveSourceAsync(context, CancellationToken.None).ConfigureAwait(true);
            }

            IImageDataSource source = fullSource ?? retrievedSource!;
            IImageDataSource proxy = await Task.Run(
                () => ProxyImageDataSource.Build(source, _naturalSize, target, args)).ConfigureAwait(true);

            if (_disposed)
            {
                proxy.Dispose();
                throw new ObjectDisposedException(nameof(ImageData));
            }

            var materialization = new ImageMaterialization(proxy, target, args.ForeColor);
            _displays.Add(materialization);

            return materialization;
        }
        finally
        {
            if (pinnedFull)
            {
                _fullLeases--;
            }

            retrievedSource?.Dispose();
        }
    }

    private ImageMaterialization? FindDisplay(SKSize target, SKColor? foreColor)
    {
        foreach (ImageMaterialization materialization in _displays)
        {
            if (materialization.PixelSize.Equals(target)
                && Nullable.Equals(materialization.ForeColor, foreColor))
            {
                return materialization;
            }
        }

        return null;
    }

    /// <summary>Called by a display lease being disposed: drops the materialisation when the last
    /// pin on it is gone.</summary>
    internal void ReleaseDisplayLease(ImageMaterialization materialization)
    {
        if (_disposed)
        {
            return;
        }

        if (materialization.Unpin() && _displays.Remove(materialization))
        {
            materialization.Dispose();
        }
    }

    private bool Matches(ImageData other) =>
        other.NaturalSize.Equals(_naturalSize)
        && other.Duration == _duration
        && other.SourceLoops == _sourceLoops;

    private void RaiseResidencyChanged() => _residencyChanged?.Invoke(this);

    /// <summary>
    /// The last position inside the pass: one tick short of the duration, which is where a
    /// non-looping animation stops and where a seek past the end lands.
    /// </summary>
    private TimeSpan LastPosition => TimeSpan.FromTicks(Duration.Ticks - 1);

    /// <summary>
    /// The position the clock has reached since the anchor. The only place playback rate would
    /// multiply, which is why it is a method rather than an expression at each use.
    /// </summary>
    private TimeSpan Advance() => _anchorPosition + UndoClock.Current.GetElapsedTime(_anchorTimestamp);

    private void Anchor(TimeSpan position)
    {
        _anchorPosition = position;
        _anchorTimestamp = UndoClock.Current.GetTimestamp();
    }
}
