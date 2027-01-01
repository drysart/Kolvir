using SkiaSharp;

namespace Kolvir;

/// <summary>
/// Shows an image - a still picture or an animation, which are the same thing here: what it holds is
/// an <see cref="ImageData"/>, and a picture is an animation with a duration of zero.
/// </summary>
/// <remarks>
/// <para>
/// <b>The control never decodes anything.</b> There is no <c>Load</c> and no format handling here: an
/// application resolves <see cref="IImageDataFactory"/> from its services and assigns the
/// result, so a failure is an ordinary exception where the developer called the factory rather than
/// an event raised from a control:
/// </para>
/// <code>
/// var factory = services.GetRequiredService&lt;IImageDataFactory&gt;();
/// image.Source = factory.LoadFromStream(stream);
/// </code>
/// <para>
/// <b>The control never advances the animation either.</b> <see cref="ImageData.Position"/> is
/// computed from a clock, so what is drawn is right whether or not a timer ever runs. The control's
/// timer only repaints, and only when there is something to repaint for: it is scheduled to the next
/// frame boundary rather than to a display rate, and it does not exist while the animation is
/// paused, while the image is still, or while the control is not
/// <see cref="Control.IsDisplayed"/>. That last rule is the one the marquee progress bar set: a
/// control nobody can look at holds no clock. Time still passes for the animation while it is
/// hidden, so showing it again shows the frame the clock says rather than the one it left on.
/// </para>
/// <para>
/// <b>Sizing.</b> The control does not size itself to its source: <see cref="Control.AutoSize"/> is
/// false by default, the same default WinForms' <c>PictureBox</c> has, so the picture is fitted into
/// the bounds the control was given. Give it a size - <see cref="Control.Bounds"/>, <see cref="Control.Width"/>
/// and <see cref="Control.Height"/>, or a dock that fills - and <see cref="SizeMode"/> decides how the
/// picture meets it. An explicit <c>AutoSize = true</c> opts into the other behaviour, where the
/// control takes the source's <see cref="ImageData.NaturalSize"/> and <see cref="SizeMode"/> has no
/// room to act.
/// </para>
/// <para>
/// <b>A control with no size renders nothing.</b> Bounds start at zero, as they do on every control
/// in this library, so a bare <c>new Image { Source = picture }</c> placed free in a panel is a 0x0
/// control. That is deliberate rather than a missing default size: a default here would change panel
/// extents and scroll areas everywhere. Size the control, or ask it to auto-size.
/// </para>
/// <para>
/// <b>Ownership.</b> The control draws the data and never disposes it - the same convention WinForms
/// has for <c>PictureBox.Image</c>, and for the same reason: the same picture is often shown in more
/// than one place, and an image that vanished because one control was closed would be a surprise no
/// amount of documentation fixes. <see cref="ImageData"/> is <see cref="IDisposable"/> and it
/// belongs to whoever created it: assign it, show it, dispose it when the application is done with
/// it. Disposing the control does not dispose the image, and assigning a different image does not
/// dispose the one that was there.
/// </para>
/// </remarks>
public class Image : Control
{
    // A source may ask for the next frame in zero time - a GIF frame with no delay, or a position
    // that lands exactly on a boundary - and a timer with no interval is a busy loop.
    private static readonly TimeSpan MinimumFrameDelay = TimeSpan.FromMilliseconds(1);

    private ImageData? _image;
    private SizeMode _sizeMode = SizeMode.Zoom;
    private Timer? _frameTimer;
    private Action<object>? _sourceChanged;
    private ImageRenderResolution _renderResolution = ImageRenderResolution.Full;
    private SKSize? _maximumRenderSize;
    private ImageResolutionLease? _displayLease;
    private SKColor? _displayLeaseForeColor;
    private bool _acquiringDisplay;
    private SKColor? _acquiringDisplayForeColor;
    private bool _acquiringFull;
    private int _displayGeneration;
    private TimeSpan _idleReleaseTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Creates an image control with no source and no size. Give it bounds - <see cref="Control.Bounds"/>,
    /// <see cref="Control.Width"/> and <see cref="Control.Height"/>, or a dock - or set
    /// <see cref="Control.AutoSize"/> to have it take the size of the picture it is given.
    /// </summary>
    public Image()
    {
    }

    /// <summary>
    /// Adds a handler that runs when <see cref="Source"/> is assigned a different value.
    /// </summary>
    /// <param name="handler">The handler, which receives the image control.</param>
    /// <returns>A subscription that removes the handler when it is disposed.</returns>
    /// <remarks>
    /// <para>
    /// Raised at the end of the assignment, after the frame timer, the layout and the repaint have
    /// been updated, so a handler that reads <see cref="Source"/> or the control's layout sees the
    /// image the notification is about.
    /// </para>
    /// <para>
    /// Assigning the value already held raises nothing, because the setter returns early when the
    /// reference has not changed. Assigning null raises it, like any other change.
    /// </para>
    /// <para>
    /// The handler runs inside the assignment and may assign <see cref="Source"/> itself, which
    /// re-enters the setter and raises this notification again, so the control must not be assumed
    /// quiescent. An exception it throws propagates to whatever assigned the source, exactly as every
    /// other handler pair on <see cref="Control"/> does.
    /// </para>
    /// <para>
    /// This is an assignment notification, not a frame notification: an animation advancing raises
    /// <see cref="ImageData"/>'s own change notification, which the control consumes internally to
    /// drive its timer. The contents of an <see cref="ImageData"/> changing does not raise this.
    /// </para>
    /// </remarks>
    public IDisposable AddSourceChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _sourceChanged += handler;
        return new HandlerToken<Action<object>>(RemoveSourceChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddSourceChangedHandler"/> added.</summary>
    public void RemoveSourceChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _sourceChanged -= handler;
    }

    /// <summary>
    /// What the control shows. The control does not take ownership: it draws this and does not
    /// dispose it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Setting it replaces whatever was there without disposing the old data, and the timer follows
    /// the new data: an animation already playing starts ticking, and a still picture stops the timer
    /// at once. The caller disposes what the caller created - see the ownership note on this class.
    /// </para>
    /// <para>
    /// An assignment that changes the value raises <see cref="AddSourceChangedHandler"/> at the end,
    /// which is what lets an application that owns the source tell its own assignment from the
    /// control's internal use of the same property.
    /// </para>
    /// </remarks>
    public ImageData? Source
    {
        get => _image;
        set
        {
            if (ReferenceEquals(_image, value))
            {
                return;
            }

            ReleaseImage();
            _image = value;

            if (_image is not null)
            {
                _image.Changed += OnImageChanged;
            }

            UpdateTimer();
            RequestLayout();
            PerformLayout();
            Invalidate();

            _sourceChanged?.Invoke(this);
        }
    }

    /// <summary>
    /// Asks the current source to release its decoded pixels, for an application or a residency
    /// policy driving the release by hand.
    /// </summary>
    /// <returns>True when decoded pixels were released.</returns>
    /// <remarks>
    /// <para>
    /// This does nothing to a one-shot source or one that is not decoded. In
    /// <see cref="ImageRenderResolution.DisplaySize"/> mode a full-resolution display lease pins the
    /// pixels; this drops that lease first, so the source can let them go. A small display copy is
    /// left alone and keeps drawing.
    /// </para>
    /// <para>
    /// The next paint in <see cref="ImageRenderResolution.Full"/> mode - or when the source is next
    /// displayed - obtains the pixels again if the source is reloadable.
    /// </para>
    /// </remarks>
    public bool ReleaseResidency()
    {
        if (_image is not { CanReload: true, Residency: ImageResidency.Decoded } image)
        {
            return false;
        }

        if (_displayLease is { IsFullResolution: true })
        {
            ResetDisplayLease();
        }

        return image.ReleaseDecodedPixels();
    }

    /// <summary>
    /// Obtains a full-resolution materialisation of the current source, pinning it for as long as
    /// the caller holds the lease.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait for the pixels if they have to be decoded
    /// or fetched again.</param>
    /// <returns>A lease over the full-resolution frames of <see cref="Source"/>.</returns>
    /// <remarks>
    /// This is the "Copy Image" path: it works whether the control is drawing small, drawing from a
    /// downscaled proxy, or currently has no resident pixels at all. While the lease is held the
    /// full-resolution data cannot be trimmed; disposing it drops the pin. The control itself does
    /// not own the resulting pixels beyond the lease.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The control has no <see cref="Source"/>.</exception>
    public Task<ImageResolutionLease> AcquireFullResolutionAsync(CancellationToken cancellationToken = default)
    {
        if (_image is null)
        {
            throw new InvalidOperationException("The control has no Source to acquire.");
        }

        return _image.AcquireFullResolutionAsync(IsDisplayed, cancellationToken);
    }

    /// <summary>
    /// Whether the control draws the source at its own resolution or through a display-resolution
    /// copy sized to the space it draws into. Defaults to <see cref="ImageRenderResolution.Full"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="ImageRenderResolution.DisplaySize"/> is for controls that show an image at a
    /// fraction of its natural size - thumbnails, avatars, list icons. The control asks the source
    /// for frames no larger than the destination in device pixels (including any zoom above the
    /// control and the window's display scale), rebuilds the copy only when the destination grows
    /// past it or shrinks to less than half of it, and draws that copy. If the source is reloadable
    /// the control then asks it to release its full-resolution pixels, so a thumbnail grid never
    /// keeps full bitmaps resident.
    /// </para>
    /// <para>
    /// Turning this on is a promise that a small, possibly resampled copy is acceptable now and
    /// that any future larger display may have to wait for a new copy to be built. The full
    /// resolution is still reachable through <see cref="AcquireFullResolutionAsync"/>.
    /// </para>
    /// </remarks>
    public ImageRenderResolution RenderResolution
    {
        get => _renderResolution;
        set
        {
            if (_renderResolution == value)
            {
                return;
            }

            _renderResolution = value;
            ResetDisplayLease();

            if (value == ImageRenderResolution.Full && _image is not null)
            {
                RequestFullResolution();
            }

            Invalidate();
        }
    }

    /// <summary>
    /// An optional cap on the size <see cref="RenderResolution"/> of
    /// <see cref="ImageRenderResolution.DisplaySize"/> renders for, in device-independent pixels.
    /// </summary>
    /// <remarks>
    /// Null - the default - means the copy tracks the control's destination size. A cap is for an
    /// image that is drawn in a large surface but never needs more sharpness than this, such as a
    /// backdrop behind other controls.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">A width or height is not positive.</exception>
    public SKSize? MaximumRenderSize
    {
        get => _maximumRenderSize;
        set
        {
            if (value is { } size && (size.Width <= 0f || size.Height <= 0f))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The maximum render size must be positive.");
            }

            if (Nullable.Equals(_maximumRenderSize, value))
            {
                return;
            }

            _maximumRenderSize = value;
            ResetDisplayLease();
            Invalidate();
        }
    }

    /// <summary>
    /// How long the control may stay not displayed before it asks a reloadable source to release
    /// its decoded pixels. Defaults to 30 seconds; <see cref="System.Threading.Timeout.InfiniteTimeSpan"/>
    /// disables the automatic release.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This applies only to a source that reports <see cref="ImageData.CanReload"/>: a one-shot
    /// image is never trimmed, because releasing its pixels would lose the image. The control does
    /// not dispose or own the source; it asks a source that advertised itself as safe to release.
    /// </para>
    /// <para>
    /// In <see cref="ImageRenderResolution.DisplaySize"/> mode a small display copy may stay
    /// resident while the full-resolution pixels go; on returning to view the image is already
    /// drawn and re-materialising the full resolution is not needed. In
    /// <see cref="ImageRenderResolution.Full"/> mode the pixels are obtained again when the control
    /// is next displayed.
    /// </para>
    /// <para>
    /// The idle wait shares the control's one timer with the animation frame timer; a control that
    /// is displayed is never on the idle wait, and a hidden control holds no animation clock.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative or zero and is not
    /// <see cref="System.Threading.Timeout.InfiniteTimeSpan"/>.</exception>
    public TimeSpan IdleReleaseTimeout
    {
        get => _idleReleaseTimeout;
        set
        {
            if (value != Timeout.InfiniteTimeSpan && value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The idle release timeout must be positive or infinite.");
            }

            if (_idleReleaseTimeout == value)
            {
                return;
            }

            _idleReleaseTimeout = value;
            UpdateTimer();
        }
    }

    /// <summary>
    /// How the picture is fitted into the content area. Defaults to <see cref="SizeMode.Zoom"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="SizeMode.Normal"/> and <see cref="SizeMode.CenterImage"/> draw at the picture's
    /// own size, while <see cref="SizeMode.StretchImage"/> and <see cref="SizeMode.Zoom"/> use the
    /// room available. Whatever the mode, the picture is placed in the content area according to
    /// <see cref="ImageAlign"/>.
    /// </para>
    /// <para>
    /// The mode only has room to act while the control's size comes from somewhere other than the
    /// picture. On a control sized to its source - <see cref="Control.AutoSize"/> with no explicit
    /// bounds - the content area is exactly the picture's size, so <see cref="SizeMode.Zoom"/> and
    /// <see cref="SizeMode.StretchImage"/> are indistinguishable, and a stretched picture is only
    /// stretched in the literal sense of filling a box it already fits.
    /// </para>
    /// </remarks>
    public SizeMode SizeMode
    {
        get => _sizeMode;
        set
        {
            if (_sizeMode == value)
            {
                return;
            }

            _sizeMode = value;
            Invalidate();
        }
    }

    /// <summary>
    /// Where the picture sits inside the content area when it is smaller than it. Defaults to
    /// <see cref="ContentAlignment.MiddleCenter"/>. Ignored by <see cref="SizeMode.StretchImage"/>,
    /// which takes the whole area.
    /// </summary>
    public ContentAlignment ImageAlign { get; set; } = ContentAlignment.MiddleCenter;

    /// <summary>
    /// The solid colour an image with no <see cref="Source"/> shows: a literal
    /// <see cref="SKColor"/>, a palette <see cref="ThemeColor"/> role, or
    /// <see cref="PropertyValue.Inherited"/> for no placeholder at all.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The property reports what was assigned, not what is painted. Read
    /// <see cref="EffectivePlaceholderColor"/> for the colour the surface is filled with. Nothing is
    /// assigned by default, and that means no placeholder: the background the image sits on shows
    /// through, which is what a nullable property meant before this became a union.
    /// </para>
    /// <para>
    /// A role is resolved when it is read, so a palette swap recolours a live image.
    /// </para>
    /// </remarks>
    public Union<SKColor, ThemeColor, InheritedValue> PlaceholderColor { get; set; } = PropertyValue.Inherited;

    /// <summary>
    /// The colour an image with no source is filled with: the assignment, else
    /// <see cref="SKColors.Transparent"/> for nothing.
    /// </summary>
    /// <remarks>
    /// A literal colour is returned as it is and a role is resolved through
    /// <see cref="Theme.ColorOf"/> on every read, so a palette swap is a repaint rather than a
    /// rebuild. Transparent means there is no placeholder, and nothing is filled.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// <see cref="PlaceholderColor"/> was assigned <c>default</c>, so it holds no case.
    /// </exception>
    public SKColor EffectivePlaceholderColor
    {
        get
        {
            PlaceholderColor.ThrowIfUnspecified();

            if (PlaceholderColor.TryGetValue<SKColor>(out var literal))
            {
                return literal;
            }

            return PlaceholderColor.TryGetValue<ThemeColor>(out var role)
                ? Theme.ColorOf(role)
                : SKColors.Transparent;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// The picture's natural size is reported only while <see cref="Control.AutoSize"/> is on, which is
    /// the only case where the picture can decide the control's size. With it off the control already
    /// has a size, and <see cref="SizeMode"/> resolves the picture into that size - <see cref="SizeMode.Zoom"/>
    /// and <see cref="SizeMode.StretchImage"/> scale into it, <see cref="SizeMode.Normal"/> and
    /// <see cref="SizeMode.CenterImage"/> draw at natural size and clip. There is therefore no mode in
    /// which the picture is a reason for the control to be larger, and reporting one would leak the
    /// source's dimensions out of a control that cannot act on them: a container that mixes measurement
    /// with bounds - an AutoSize table track takes <c>max(measurement, bounds)</c> - would inflate
    /// around a picture the control is visibly not showing at that size.
    /// </para>
    /// <para>
    /// Nothing varies with the picture while <see cref="Control.AutoSize"/> is off, so
    /// <see cref="Control.Measure"/> answers the same for a thumbnail-sized source and a huge one.
    /// <see cref="Control.MinimumSize"/> and <see cref="Control.MaximumSize"/> still apply, because
    /// <see cref="Control.Measure"/> clamps whatever this returns.
    /// </para>
    /// <para>
    /// The answer is the source's own size, never the current frame's, so an animation whose frames
    /// differ by a pixel does not re-lay-out the window on every frame.
    /// </para>
    /// </remarks>
    protected override SKSize MeasureContent(SKSize availableSize)
    {
        // A source's own size, never the current frame's: an animation whose frames differ by a pixel
        // would otherwise re-lay-out the window on every frame. It is only a reason to be that size
        // while the control is allowed to size itself.
        return !AutoSize || _image is null ? SKSize.Empty : _image.NaturalSize;
    }

    /// <summary>
    /// Fills the background with <see cref="EffectivePlaceholderColor"/> while there is no
    /// <see cref="Source"/>, and leaves the background to the base class once there is one.
    /// </summary>
    /// <param name="canvas">Canvas to paint into, in this control's client space.</param>
    /// <param name="rect">The area to paint.</param>
    protected override void OnPaintBackground(SKCanvas canvas, SKRect rect)
    {
        base.OnPaintBackground(canvas, rect);

        if (_image is null)
        {
            var placeholder = EffectivePlaceholderColor;
            if (placeholder.Alpha != 0)
            {
                Painter.Fill(canvas, rect, placeholder, Border.Corners);
            }
        }
    }

    /// <summary>
    /// Draws the source's current frame, fitted into the content area as <see cref="Image.SizeMode"/>
    /// and <see cref="ImageAlign"/> ask. Also re-arms the frame timer, so a frame that is only painted
    /// while the control is on screen keeps its countdown aimed at the next frame boundary.
    /// </summary>
    /// <param name="canvas">Canvas to paint into, in this control's client space.</param>
    /// <param name="rect">The area to paint.</param>
    protected override void OnPaint(SKCanvas canvas, SKRect rect)
    {
        // A host may paint a tree it never showed, which is a frame rather than the user seeing it:
        // the check here is what keeps the timer honest in that case too.
        UpdateTimer();

        if (_image is not { } image)
        {
            return;
        }

        var content = Geometry.Deflate(rect, Padding);
        if (content.Width <= 0f || content.Height <= 0f)
        {
            return;
        }

        var natural = image.NaturalSize;
        if (natural.Width <= 0f || natural.Height <= 0f)
        {
            return;
        }

        var destination = ComputeDestination(content, natural.Width, natural.Height, _sizeMode, ImageAlign);
        if (destination.Width <= 0f || destination.Height <= 0f)
        {
            return;
        }

        if (_renderResolution == ImageRenderResolution.DisplaySize)
        {
            EnsureDisplayLease(destination, natural, EffectiveForeColor);
        }
        else
        {
            if (_displayLease is not null)
            {
                ResetDisplayLease();
            }

            if (image.Residency != ImageResidency.Decoded)
            {
                RequestFullResolution();
            }
        }

        var frameArgs = new RenderImageFrameArgs { ForeColor = EffectiveForeColor };

        // Prefer the display copy when there is one, so a control drawing a thumbnail does not
        // touch (or need) the full-resolution frames. The proxy keeps each source frame's bounds,
        // so the same destination transform lays both out identically.
        SKPicture? frame = _displayLease?.FrameAt(image.Position, frameArgs)
            ?? image.GetCurrentFrame(frameArgs);
        if (frame is null)
        {
            // No resident pixels yet - for example while a reloadable source is being obtained
            // again. The placeholder colour is what a control with nothing to draw shows.
            var placeholder = EffectivePlaceholderColor;
            if (placeholder.Alpha != 0)
            {
                Painter.Fill(canvas, content, placeholder, Border.Corners);
            }

            return;
        }

        var bounds = frame.CullRect;
        canvas.Save();
        canvas.Translate(destination.Left, destination.Top);
        canvas.Scale(destination.Width / natural.Width, destination.Height / natural.Height);
        canvas.Translate(-bounds.Left, -bounds.Top);
        canvas.DrawPicture(frame);
        canvas.Restore();
    }

    /// <summary>
    /// Starts or stops the frame timer for the new displayed state, so a control nobody can look at
    /// holds no clock. A control that becomes displayed again asks for a repaint rather than resuming
    /// where it left off: the position comes from the clock, so the next paint shows the frame time
    /// has reached.
    /// </summary>
    protected override void OnDisplayedChanged()
    {
        base.OnDisplayedChanged();

        if (IsDisplayed)
        {
            // Showing the control again does not resume from where it left: the position is
            // computed from the clock, so the paint after this one shows the frame time has
            // reached. If the pixels were released while it was away, ask for them back in Full
            // mode; in DisplaySize mode a kept display copy paints straight away and the next
            // paint rebuilds one that was dropped.
            if (_renderResolution == ImageRenderResolution.Full
                && _image is not null
                && _image.Residency != ImageResidency.Decoded)
            {
                RequestFullResolution();
            }
            else if (_renderResolution == ImageRenderResolution.DisplaySize)
            {
                Invalidate();
            }
        }

        UpdateTimer();
        Invalidate();
    }

    /// <summary>The display materialisation the control currently holds, if any. Internal for tests
    /// and diagnostics; applications read pixels through <see cref="AcquireFullResolutionAsync"/>.</summary>
    internal ImageResolutionLease? DisplayLease => _displayLease;

    private static SKRect ComputeDestination(SKRect content, float pictureWidth, float pictureHeight, SizeMode sizeMode, ContentAlignment alignment)
    {
        if (pictureWidth <= 0f || pictureHeight <= 0f)
        {
            return SKRect.Empty;
        }

        var natural = new SKSize(pictureWidth, pictureHeight);

        return sizeMode switch
        {
            SizeMode.StretchImage => content,
            SizeMode.CenterImage => Geometry.Align(natural, content, alignment),
            SizeMode.Zoom => Geometry.Align(ScaleToFit(natural, content.Size), content, alignment),
            _ => Geometry.Align(natural, content, alignment),
        };
    }

    private static SKSize ScaleToFit(SKSize source, SKSize bounds)
    {
        if (source.Width <= 0f || source.Height <= 0f)
        {
            return SKSize.Empty;
        }

        float scale = MathF.Min(bounds.Width / source.Width, bounds.Height / source.Height);
        return new SKSize(source.Width * scale, source.Height * scale);
    }

    /// <summary>
    /// Runs the control's one timer, or stops it: while displayed it waits for the next animation
    /// frame; while hidden it counts down <see cref="IdleReleaseTimeout"/> instead.
    /// </summary>
    /// <remarks>
    /// <see cref="Control.IsDisplayed"/> and an <see cref="Application"/> are what make the
    /// decision, the same rule the marquee progress bar follows: a control that is hidden, sits under
    /// a hidden container, has been taken off its host or lives in a window that was never shown or
    /// has closed has nothing to repaint for, and a tick with no application to deliver it would run
    /// on a pool thread. Paused and still animations have no next frame at all; a hidden one-shot
    /// image has no pixels to release because it cannot be obtained again.
    /// </remarks>
    private void UpdateTimer()
    {
        // No application means no message loop to deliver a tick; a timer firing on a pool thread
        // must not touch the control tree.
        if (Application.Current is null)
        {
            StopFrames();
            return;
        }

        if (IsDisplayed)
        {
            if (_image is { IsPlaying: true } data && data.Duration > TimeSpan.Zero)
            {
                var position = data.Position;

                // The display copy is a complete timeline of its own: when the full pixels have
                // been released, its timing is still the animation's timing.
                TimeSpan? untilNext = _displayLease is { } lease
                    ? lease.TimeUntilNextFrame(position)
                    : data.TimeUntilNextFrame(position);

                if (untilNext is { } wait)
                {
                    // The countdown is aimed at the boundary from the position just read, every
                    // time this runs - on a tick and on every repaint. Leaving a running countdown
                    // alone because it was already pointing at the same boundary was the mistake:
                    // the timer's own period is what it was last armed with, which is a fraction of
                    // a millisecond short of a frame whenever the arm happened inside the window,
                    // so the error accumulates until a tick lands just before a boundary. That tick
                    // repaints the frame about to be replaced, the boundary repaint follows a
                    // millisecond later, and the frame it belonged to is on screen for a millisecond
                    // - which is what a dropped frame looks like. Re-aiming costs a timer restart
                    // and cannot drift, because the fire time is always the boundary rather than
                    // the boundary plus an error.
                    StartTimer(wait > MinimumFrameDelay ? wait : MinimumFrameDelay);
                    return;
                }
            }

            StopFrames();
            return;
        }

        // Hidden: a control nobody can look at holds no animation clock. Its one clock may instead
        // count down the idle release, and only for a source that can be obtained again.
        if (_image is { CanReload: true, Residency: ImageResidency.Decoded }
            && _idleReleaseTimeout != Timeout.InfiniteTimeSpan)
        {
            StartTimer(_idleReleaseTimeout);
            return;
        }

        StopFrames();
    }

    private void StartTimer(TimeSpan interval)
    {
        if (_frameTimer is null)
        {
            _frameTimer = CreateTimer(interval, OnFrameTick);
        }
        else
        {
            _frameTimer.Interval = interval;
        }

        // Start restarts the countdown from now, which is what makes the fire time the boundary
        // rather than the boundary plus whatever error the last arm left behind.
        _frameTimer.Start();
    }

    private void StopFrames()
    {
        _frameTimer?.Stop();
    }

    private void OnFrameTick(object sender)
    {
        // The control tree belongs to the caller, so this timer can outlive the application. Once
        // that happens Timer ticks inline on a pool thread, which must not touch the UI.
        if (Application.Current is null)
        {
            StopFrames();
            return;
        }

        if (!IsDisplayed)
        {
            ReleaseForIdle();
            StopFrames();
            return;
        }

        // The tick is only a repaint: the frame it shows comes from the clock, and the next wait
        // comes from the source.
        UpdateTimer();
        Invalidate();
    }

    /// <summary>Asks a reloadable source to release its decoded pixels after the idle wait.</summary>
    private void ReleaseForIdle() => _ = ReleaseResidency();

    private void OnImageChanged(ImageData data)
    {
        UpdateTimer();
        Invalidate();
    }

    /// <summary>
    /// Starts a display-size acquire when the control has no copy or the current one no longer
    /// suits the destination, using a little headroom so small layout changes do not rebuild.
    /// </summary>
    private void EnsureDisplayLease(SKRect destination, SKSize natural, SKColor foreColor)
    {
        if (_image is not { } image)
        {
            return;
        }

        SKSize logical = destination.Size;

        if (_maximumRenderSize is { } maximum)
        {
            logical = new SKSize(
                MathF.Min(logical.Width, maximum.Width),
                MathF.Min(logical.Height, maximum.Height));
        }

        float scale = EffectiveScaleMultiplier * (Window?.ScaleFactor ?? 1f);
        if (scale <= 0f)
        {
            scale = 1f;
        }

        var desired = new SKSize(logical.Width * scale, logical.Height * scale);
        if (desired.Width <= 0f || desired.Height <= 0f)
        {
            return;
        }

        if (_displayLease is { } current)
        {
            if (!Nullable.Equals(_displayLeaseForeColor, foreColor))
            {
                ResetDisplayLease();
            }
            else
            {
                SKSize have = current.PixelSize;
                bool tooSmall = desired.Width > have.Width + 0.5f || desired.Height > have.Height + 0.5f;
                bool tooLarge = have.Width > desired.Width * 2f && have.Height > desired.Height * 2f;

                if (!tooSmall && !tooLarge)
                {
                    return;
                }
            }
        }

        if (_acquiringDisplay)
        {
            if (Nullable.Equals(_acquiringDisplayForeColor, foreColor))
            {
                return;
            }

            _displayGeneration++;
            _acquiringDisplay = false;
        }

        // A quarter of headroom, and whole pixels. A request as large as the image comes back as
        // the full-resolution materialisation, which AcquireDisplayAsync already handles.
        const float Headroom = 1.25f;
        var requested = new SKSize(
            MathF.Min(natural.Width, MathF.Max(1f, MathF.Ceiling(desired.Width * Headroom))),
            MathF.Min(natural.Height, MathF.Max(1f, MathF.Ceiling(desired.Height * Headroom))));

        _acquiringDisplay = true;
        _acquiringDisplayForeColor = foreColor;
        int generation = _displayGeneration;
        _ = AcquireDisplayLeaseAsync(image, requested, foreColor, generation);
    }

    private async Task AcquireDisplayLeaseAsync(ImageData image, SKSize requested, SKColor foreColor, int generation)
    {
        ImageResolutionLease? lease = null;

        try
        {
            lease = await image.AcquireDisplayAsync(
                requested,
                IsDisplayed,
                new RenderImageFrameArgs { ForeColor = foreColor }).ConfigureAwait(true);
        }
        catch (Exception)
        {
            lease = null;
        }

        if (generation != _displayGeneration
            || !ReferenceEquals(_image, image)
            || _renderResolution != ImageRenderResolution.DisplaySize)
        {
            lease?.Dispose();
            return;
        }

        if (!Nullable.Equals(EffectiveForeColor, foreColor))
        {
            lease?.Dispose();
            _acquiringDisplay = false;
            _acquiringDisplayForeColor = null;
            Invalidate();
            return;
        }

        _acquiringDisplay = false;
        _acquiringDisplayForeColor = null;

        if (lease is null)
        {
            return;
        }

        ImageResolutionLease? previous = _displayLease;
        _displayLease = lease;
        _displayLeaseForeColor = foreColor;
        previous?.Dispose();

        // The display copy is now what is drawn; a reloadable source can let its full-resolution
        // pixels go. A one-shot source refuses this and keeps them, as it must.
        if (!lease.IsFullResolution
            && image.Residency == ImageResidency.Decoded
            && image.CanReload)
        {
            image.ReleaseDecodedPixels();
        }

        Invalidate();
    }

    /// <summary>
    /// Asks the source to materialise its full-resolution pixels again, for when the control is in
    /// <see cref="ImageRenderResolution.Full"/> mode and the image is encoded or detached.
    /// </summary>
    private void RequestFullResolution()
    {
        if (_image is not { } image || _acquiringFull)
        {
            return;
        }

        _acquiringFull = true;
        _ = AcquireFullResolutionAsyncCore(image, _displayGeneration);
    }

    private async Task AcquireFullResolutionAsyncCore(ImageData image, int generation)
    {
        ImageResolutionLease? lease = null;

        try
        {
            lease = await image.AcquireFullResolutionAsync(IsDisplayed).ConfigureAwait(true);
        }
        catch (Exception)
        {
            lease = null;
        }

        if (generation != _displayGeneration || !ReferenceEquals(_image, image))
        {
            lease?.Dispose();
            return;
        }

        _acquiringFull = false;

        if (lease is null)
        {
            return;
        }

        // The pixels are resident in the image now; the lease was only the trigger to materialise
        // them, so it is released immediately rather than pinning them for the control's lifetime.
        lease.Dispose();
        Invalidate();
    }

    private void ResetDisplayLease()
    {
        _displayGeneration++;
        _acquiringDisplay = false;
        _acquiringDisplayForeColor = null;
        _acquiringFull = false;

        ImageResolutionLease? lease = _displayLease;
        _displayLease = null;
        _displayLeaseForeColor = null;
        lease?.Dispose();
    }

    private void ReleaseImage()
    {
        // The data belongs to whoever assigned it, so this only stops listening to it.
        _image?.Changed -= OnImageChanged;
        _image = null;
        ResetDisplayLease();
        StopFrames();
    }

    /// <summary>
    /// Stops listening to the source and disposes the frame timer. The source itself is left alone:
    /// it belongs to whoever assigned it.
    /// </summary>
    /// <param name="disposing">True when the control is being disposed rather than finalized.</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ReleaseImage();
            _frameTimer?.Dispose();
            _frameTimer = null;
        }

        base.Dispose(disposing);
    }
}
