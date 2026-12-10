using System.Globalization;
using Kolvir.Feature.AnimatedGif;
using Kolvir.Feature.AnimatedWebp;
using Kolvir.Feature.Audio;
using Kolvir.Feature.Svg;
using XDock = Kolvir.DockStyle;

namespace Kolvir.Demo;

/// <summary>
/// The Audio page: the devices the machine offers and the voices they play.
/// </summary>
internal sealed class AudioPage : DemoPage
{
    /// <summary>Builds the page, once, for the life of the window.</summary>
    /// <param name="shell">The window the page is shown in.</param>
    public AudioPage(DemoUi shell) : base(shell) => Initialize(Build());

    /// <summary>The page's readout: the device list, what is playing and how far in it is.</summary>
    private Label? _audioReadout;

    /// <summary>
    /// The caption that says which renderer is producing the sound.
    /// </summary>
    /// <remarks>
    /// A context is rendered one way for its whole life, so this only ever changes from "what a context
    /// built now would use" to "what this context does" - once, when the first voice opens a context.
    /// </remarks>
    private Label? _audioRenderer;

    /// <summary>The Audio page's device picker, whose selected index reads into <see cref="_audioDeviceList"/>.</summary>
    private ComboBox? _audioDevices;

    /// <summary>The devices the picker's rows stand for, in the order they were added.</summary>
    private List<AudioDeviceInfo> _audioDeviceList = [];

    /// <summary>The voice the page last started, which is what its readout follows.</summary>
    private Voice? _audioVoice;

    /// <summary>The cover art of the clip that is playing, which a streamed file brings with it.</summary>
    private Image? _audioCover;

    /// <summary>The scrubber, which is only enabled while the voice can seek.</summary>
    private TrackBar? _audioScrub;

    /// <summary>The loop box, which every button reads when its sound starts and a playing voice follows.</summary>
    private CheckBox? _audioLoop;

    /// <summary>Whether the page is moving the scrubber itself, so a programmatic move is not a seek.</summary>
    private bool _audioScrubbing;
    private TimeSpan? _audioPending;

    /// <summary>The clip the page loaded last, kept because a clip is a resource the page must release.</summary>
    private AudioClip? _audioClip;

    /// <summary>
    /// The timer that refreshes the audio readout while a voice plays.
    /// </summary>
    /// <remarks>
    /// Only while something is playing: a position that is not moving has nothing to report, and a
    /// page that keeps a timer running to say so would be a page that keeps the loop awake.
    /// </remarks>
    private Timer? _audioPositionTimer;

    /// <summary>
    /// What the last failed action said, or null when nothing has failed.
    /// </summary>
    /// <remarks>
    /// Held rather than written straight into the readout, because the readout is refreshed every 50
    /// ms while a voice plays and would overwrite a message within one tick. Cleared by the next thing
    /// that plays, so an error is as persistent as the click that caused it and no longer.
    /// </remarks>
    private string? _audioStatus;

    private Voice? AudioVoice => _audioVoice is { IsFinished: false, IsLost: false } ? _audioVoice : null;

    /// <summary>
    /// Whether the box is ticked: what the next sound starts with, and what a playing one is set to.
    /// </summary>
    /// <remarks>
    /// The box is the state, not a copy of it: <see cref="Play"/> reads it when it starts a voice, and
    /// <see cref="OnLoopToggled"/> pushes it onto the voice already playing. A voice that has finished
    /// keeps whatever it had, which is why ticking the box cannot restart one.
    /// </remarks>
    private bool LoopRequested => _audioLoop?.Checked ?? false;

    /// <summary>
    /// What the page says when a clip cannot loop.
    /// </summary>
    /// <remarks>
    /// One sentence, used by both routes that can hit the refusal - starting a voice with the box
    /// ticked and ticking it over a voice that is already playing - so the page says it once.
    /// </remarks>
    private const string CannotLoop = "This clip cannot loop: its stream does not support seeking.";

    /// <summary>
    /// Reads the device list once there is a window to ask through: the page is built before there is
    /// an application to ask, and the list is a live reading of what the machine offers.
    /// </summary>
    /// <param name="window">The window the sample is displayed in.</param>
    internal override void OnWindowAttached(Window window) => RefreshAudioDevices();


    /// <summary>
    /// The Audio page: pick an output, play a generated sound on it, and watch the position the voice
    /// reports while it plays.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The page exists to make three things visible that no test can. Which devices this machine
    /// offers and which one is the default, because that list comes from a live sound server. Whether
    /// a sound is actually heard, since a working call and an audible one are different claims. And
    /// what the position does while it plays, which is the promise an application builds a progress
    /// bar or a synchronised animation on.
    /// </para>
    /// <para>
    /// The two buttons on the second row are the compressed formats: one streams a committed 440 Hz
    /// MPEG file out of the assembly, and one asks for a file and streams whatever is chosen. Neither
    /// decodes into a buffer first, so both are what an application playing a track rather than a
    /// sound effect looks like.
    /// </para>
    /// </remarks>
    private Panel Build()
    {
        var card = Card();
        card.Controls.Add(Heading("Audio"));

        // Which arithmetic is producing the sound. It is the one thing about the port a listener cannot
        // hear, and the reason this is a caption rather than a line in the readout: it is a fact about the
        // context, not about what happens to be playing.
        _audioRenderer = Caption(AudioRendererText());
        card.Controls.Add(_audioRenderer);

        card.Controls.Add(Caption("Output device"));
        card.Controls.Add(CreateAudioDevicePicker());

        var buttons = Row(34f);
        buttons.Controls.Add(AudioButton("Click", () => RunAudioAction(() => PlayAudio(DemoAudio.Click(), LoopRequested))));
        buttons.Controls.Add(AudioButton("Tone", () => RunAudioAction(() => PlayAudio(DemoAudio.Tone(), LoopRequested))));
        buttons.Controls.Add(AudioButton("Sweep", () => RunAudioAction(() => PlayAudio(DemoAudio.Sweep(), LoopRequested))));

        // The box sits with the three sounds it governs, rather than on a row of its own: ticking it
        // and pressing Click is one gesture, and the row already has the height for it.
        var loop = new CheckBox("Loop")
        {
            Dock = XDock.Left,
            AutoSize = true,
            Margin = new Thickness(0f, 0f, 12f, 0f),
        };
        loop.AddCheckedChangedHandler(_ => OnLoopToggled());
        _audioLoop = loop;
        buttons.Controls.Add(loop);

        buttons.Controls.Add(AudioButton("Loop sweep", () => RunAudioAction(() => PlayAudio(DemoAudio.Sweep(), loop: true))));
        buttons.Controls.Add(AudioButton("Pause", () => AudioVoice?.Pause()));
        buttons.Controls.Add(AudioButton("Resume", () => AudioVoice?.Resume()));
        buttons.Controls.Add(AudioButton("Stop", () => AudioVoice?.Stop()));
        buttons.Controls.Add(AudioButton("Refresh devices", RefreshAudioDevices));
        card.Controls.Add(buttons);

        var player = Row(34f);
        player.Controls.Add(AudioButton("MP3 (streamed)", () => RunAudioAction(PlayMp3Async)));
        player.Controls.Add(AudioButton("Open audio file\u2026", () => RunAudioAction(PlayPickedFileAsync)));
        player.Controls.Add(AudioButton("Back 5 s", () => SeekBy(-5)));
        player.Controls.Add(AudioButton("Forward 5 s", () => SeekBy(5)));
        card.Controls.Add(player);

        var cover = new Image
        {
            AutoSize = false,
            SizeMode = SizeMode.Zoom,
            ImageAlign = ContentAlignment.MiddleCenter,
            Border = SimpleBorder.Rounded(6f),
            Height = 96f,
            Width = 96f,
            Margin = new Thickness(0f, 0f, 0f, 10f),
        };
        _audioCover = cover;
        card.Controls.Add(cover);

        var scrub = new TrackBar
        {
            Minimum = 0f,
            Maximum = 1000f,
            Value = 0f,
            SmallChange = 10f,
            LargeChange = 100f,
            TickFrequency = 100f,
            Dock = XDock.Top,
            Height = 28f,
            Margin = new Thickness(0f, 0f, 0f, 10f),
        };

        scrub.AddValueChangedHandler(_ => OnScrub());
        scrub.AddDragEndedHandler(_ => OnScrubEnded());
        _audioScrub = scrub;
        card.Controls.Add(scrub);

        var readout = new Label(string.Empty)
        {
            Dock = XDock.Top,
            AutoSize = false,
            Height = 64f,
            WrapText = true,
            Font = Theme.CaptionFont,
            ForeColor = ThemeColor.MutedForeground,
            Margin = new Thickness(0f, 0f, 0f, 10f),
        };
        _audioReadout = readout;
        card.Controls.Add(readout);

        card.Controls.Add(new Label(
            "Every engine has a device, even one with no sound card: when there is nothing to play " +
            "through the list ends with \u201cNo audio device\u201d, which counts down in real time and " +
            "reports the end of the sound without producing a sample. A loop wraps at the start of " +
            "the stream, with enough decoded audio in hand to cover the seek, so the junction is " +
            "gapless. The box applies to the voice already playing as well as to the next sound - but " +
            "a voice that has finished cannot be restarted by ticking it. The position is what the " +
            "source handed the graph, which is why a stalled feeder " +
            "freezes it, and why pausing freezes it. Open audio file... streams the file you choose " +
            "without decoding it first, so the scrubber, the buffering readout and the cover art " +
            "are all the stream path showing its work - and a file no provider claims says so in " +
            "the line above instead of doing nothing.")
        {
            Dock = XDock.Top,
            AutoSize = false,
            Height = 108f,
            WrapText = true,
            Font = Theme.CaptionFont,
            ForeColor = ThemeColor.MutedForeground,
        });

        RefreshAudioDevices();

        return card;
    }

    /// <summary>A button that sits beside the ones before it, on the Audio page's row.</summary>
    private Button AudioButton(string text, Action action)
    {
        var button = new Button(text)
        {
            Dock = XDock.Left,
            AutoSize = true,
            Style = ButtonStyle.Secondary,
            Margin = new Thickness(0f, 0f, 8f, 0f),
        };
        button.AddClickHandler(_ => action());
        return button;
    }

    /// <summary>Builds the device picker and keeps its rows in step with <see cref="_audioDeviceList"/>.</summary>
    private ComboBox CreateAudioDevicePicker()
    {
        var picker = new ComboBox
        {
            Dock = XDock.Top,
            Height = 32f,
            EmptyText = "Audio is not enabled for this application",
            Margin = new Thickness(0f, 0f, 0f, 12f),
        };

        picker.AddSelectedIndexChangedHandler(_ => RefreshAudioReadout());
        _audioDevices = picker;

        return picker;
    }

    /// <summary>Says which renderer is producing the sound, from the context when there is one.</summary>
    /// <remarks>
    /// Before anything has played there is no context, so the answer is what a context built now would
    /// use - which is the same switch, read the same way, so the caption cannot claim one thing and the
    /// engine do another.
    /// </remarks>
    private void UpdateAudioRendererLabel()
    {
        if (_audioRenderer is not { } label)
        {
            return;
        }

        string text = AudioRendererText();

        if (label.Text != text)
        {
            label.Text = text;
        }
    }

    /// <summary>What the renderer caption says.</summary>
    /// <returns>The sentence the caption shows.</returns>
    private string AudioRendererText()
    {
        AudioRendererKind kind = AudioContext.CurrentRendererKind;

        if (Shell.AudioEngine is { } engine && engine.HasContext())
        {
            kind = engine.GetContext().RendererKind;
        }

        if (kind == AudioRendererKind.Native)
        {
            return "Rendering: native (Rust), behind the same C# API";
        }

        // The walk is either the answer to a question the application asked - KOLVIR_AUDIO_NATIVE=0,
        // which is how the two are compared by hand - or the floor under a machine this build has no
        // library for. The second is worth saying out loud, with the loader's own sentence, rather
        // than presenting a fallback as a choice.
        return AudioContext.NativeRendererUnavailableReason is { } reason
            ? $"Rendering: managed (C#), the walk over the graph's processors - the native library could not be loaded: {reason}"
            : "Rendering: managed (C#), the walk over the graph's processors";
    }

    /// <summary>Re-reads the device list, which is what a plug-in or a changed system default needs.</summary>
    private void RefreshAudioDevices()
    {
        if (_audioDevices is null)
        {
            return;
        }

        var previous = SelectedAudioDevice();
        var engine = Shell.AudioEngine;

        _audioDeviceList = [.. engine?.Devices ?? []];
        _audioDevices.Items.Clear();

        foreach (var device in _audioDeviceList)
        {
            _audioDevices.Items.Add(DescribeAudioDevice(device));
        }

        // Hold the choice across a refresh when the device is still there, and fall back to the
        // default when it is not: a device that vanished is the case a refresh exists for.
        int index = previous is null ? -1 : _audioDeviceList.FindIndex(device => device.Id == previous.Id);

        if (index < 0)
        {
            index = engine is null ? -1 : _audioDeviceList.FindIndex(device => device.IsDefault);
        }

        if (index >= 0)
        {
            _audioDevices.SelectedIndex = index;
        }

        UpdateAudioRendererLabel();
        RefreshAudioReadout();
    }

    /// <summary>The device the picker is showing, or null when it is showing none.</summary>
    private AudioDeviceInfo? SelectedAudioDevice()
    {
        int index = _audioDevices?.SelectedIndex ?? -1;

        return index >= 0 && index < _audioDeviceList.Count ? _audioDeviceList[index] : null;
    }

    /// <summary>Opens one generated sound and plays it on the chosen device, replacing whatever was playing.</summary>
    private async Task PlayAudio(byte[] wav, bool loop)
    {
        if (Shell.AudioEngine is not { } engine)
        {
            RefreshAudioReadout();
            return;
        }

        ReleaseCurrent();

        // Every clip streams, so a generated sound goes through the same open a file does.
        var clip = await engine.OpenAsync(new MemoryStream(wav));

        Play(clip, loop);
    }

    /// <summary>
    /// Opens the demonstration's MPEG file without holding it, and plays it.
    /// </summary>
    /// <remarks>
    /// This is the page's whole point after streaming arrived: the clip is decoded as it plays, its
    /// cover came out of a tag that was read before the first sample, and the scrubber moves the
    /// decoder rather than restarting a buffer. The file is a committed 440 Hz tone, so the button is
    /// audible proof that the stream path decodes rather than proof that it does not.
    /// </remarks>
    private async Task PlayMp3Async()
    {
        if (Shell.AudioEngine is not { } engine)
        {
            RefreshAudioReadout();
            return;
        }

        ReleaseCurrent();

        Play(await engine.OpenAsync(new MemoryStream(DemoAudio.Mp3())), LoopRequested);
    }

    /// <summary>
    /// Asks for an audio file and streams the one the user picks.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The dialog is modal, so nothing is captured across it.</b>
    /// <see cref="IDialogService.OpenFile"/> re-enters the platform loop and returns only when the user
    /// has finished with it, which means the page can be shown, hidden, resized or closed while the
    /// call is on the stack. Everything this needs - the engine, the device - is therefore read again
    /// after the dialog returns, and nothing is held in a local that could have gone stale.
    /// </para>
    /// <para>
    /// <b>It streams the file rather than loading it</b>, through <c>OpenFromPathAsync</c>, because a
    /// picked file is the case streaming exists for: a five-minute track opens at once instead of
    /// being decoded into a buffer first, and the page then shows what the stream path owns - the
    /// duration from the container when it declares one, the scrubber moving the decoder, the
    /// buffering readout, and <c>CanSeek</c> deciding whether Back and Forward 5 s do anything.
    /// A file small enough that loading would be harmless still tells the truth about the seam.
    /// </para>
    /// <para>
    /// <b>A file nobody claims is a message, not an exception.</b> The seam's own failure - unclaimed
    /// bytes, a truncated file, a container holding the wrong codec - arrives as
    /// <see cref="AudioFormatException"/>, which <see cref="RunAudioAction"/> puts in the readout. The
    /// page stays usable, so picking a text file is a way to read the error rather than a way to break
    /// the sample.
    /// </para>
    /// </remarks>
    private async Task PlayPickedFileAsync()
    {
        if (OwnerWindow is not { } owner || Shell.AudioEngine is not { } engine)
        {
            RefreshAudioReadout();
            return;
        }

        var path = owner.Application.Dialogs.OpenFile(
            new FileDialogOptions
            {
                Title = "Play an audio file",
                Filters =
                {
                    // MPEG first, because that is what this button is for; the rest are here because
                    // the seam knows them, and a WAV, FLAC or Ogg picked by hand is a legitimate way
                    // to prove that the same call reads all of them.
                    new FileFilter("Audio files", "*.mp3", "*.flac", "*.ogg", "*.oga", "*.wav"),
                    new FileFilter("MPEG audio", "*.mp3"),
                    new FileFilter("FLAC", "*.flac"),
                    new FileFilter("Ogg Vorbis", "*.ogg", "*.oga"),
                    new FileFilter("WAV", "*.wav"),
                    new FileFilter("All files", "*.*"),
                },
            },
            owner);

        if (path is null)
        {
            // A cancelled dialog is not a failure: it adds no message and clears none, so the readout
            // goes back to showing whatever was true before the dialog opened.
            RefreshAudioReadout();
            return;
        }

        ReleaseCurrent();

        // The box is read here, after the dialog, for the same reason the engine is: the modal call
        // re-entered the loop, so only what is read now is what the user chose.
        Play(await engine.OpenFromPathAsync(path), LoopRequested);
    }

    /// <summary>
    /// Runs a button's asynchronous work and puts whatever it throws somewhere the user can see.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is the fix for "the button plays nothing".</b> The MPEG button used to discard its task
    /// - <c>_ = PlayMp3Async()</c> - and the load it performed threw, because no format package was
    /// registered to claim the bytes. A discarded task's exception goes nowhere: no dialog, no line in
    /// the readout, no console. The button simply did nothing, and looked like a silent file rather
    /// than a missing registration.
    /// </para>
    /// <para>
    /// Everything a button's async work throws now lands in <see cref="ShowAudioStatus"/>, which the
    /// readout keeps showing until the next thing is played. A local function rather than an
    /// <c>async void</c> handler, so the task exists and its failure is caught by name.
    /// </para>
    /// </remarks>
    private void RunAudioAction(Func<Task> action)
    {
        _ = Observe();

        async Task Observe()
        {
            try
            {
                await action();
            }
            catch (Exception error)
            {
                ShowAudioStatus(error.Message);
            }
        }
    }

    /// <summary>Plays a clip that has already been opened or loaded, replacing what was playing.</summary>
    private void Play(AudioClip clip, bool loop)
    {
        // Something is playing again, so the last failure is no longer what the user is looking at.
        _audioStatus = null;

        if (Shell.AudioEngine is not { } engine)
        {
            clip.Dispose();
            RefreshAudioReadout();
            return;
        }

        Voice voice;

        try
        {
            voice = clip.Start(SelectedAudioDevice() ?? engine.DefaultDevice, loop);
        }
        catch (NotSupportedException)
        {
            // A stream that cannot seek cannot wrap. The clip is already open and owns its stream, so
            // it is released here rather than left to a caller's catch: the message is the answer to
            // the click, and unticking the box plays the file.
            clip.Dispose();
            ShowAudioStatus(CannotLoop);
            return;
        }

        voice.AddFinishedHandler(_ => RefreshAudioReadout());

        _audioClip = clip;
        _audioVoice = voice;
        ShowCover(clip);
        _audioPositionTimer ??= CreateAudioPositionTimer();
        _audioPositionTimer.Start();
        RefreshAudioReadout();
    }

    /// <summary>
    /// Pushes the box onto the voice that is playing, which is the live route to the same flag
    /// <see cref="Play"/> starts a voice with.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Nothing playing is not a failure.</b> Ticking the box with no voice started leaves it as the
    /// value the next <see cref="Play"/> reads, which is what it has always meant; the voice's own setter
    /// ignores a finished or lost one for the same reason - the sound it would have played has been
    /// handed to the device already, and a restarted voice would be a second start wearing the first
    /// one's name.
    /// </para>
    /// <para>
    /// <b>A refused flag is reported, not thrown.</b> <see cref="Voice.Loops"/> throws on a stream that
    /// cannot seek - a picked file is whatever the user chose - and a throw out of a check box handler
    /// would be a broken page. <see cref="Voice.CanSeek"/> is asked first so the message is the whole
    /// of the answer, and it is the same sentence the start route reports.
    /// </para>
    /// </remarks>
    private void OnLoopToggled()
    {
        if (AudioVoice is not { } voice || voice.Loops == LoopRequested)
        {
            return;
        }

        if (LoopRequested && !voice.CanSeek)
        {
            ShowAudioStatus(CannotLoop);
            return;
        }

        voice.Loops = LoopRequested;
        RefreshAudioReadout();
    }

    /// <summary>
    /// Stops the voice and disposes the clip, which is what releases a streamed clip's file.
    /// </summary>
    /// <remarks>
    /// Both, in this order: a voice keeps its clip alive, and a streamed clip holds the stream it reads
    /// from. Leaving the clip undisposed leaks a buffer for a loaded file and a file handle and a feeder
    /// thread for a streamed one, and picking files is a loop a user will run many times.
    /// </remarks>
    private void ReleaseCurrent()
    {
        _audioVoice?.Dispose();
        _audioVoice = null;
        _audioPending = null;

        var previous = _audioClip;
        _audioClip = null;
        previous?.Dispose();
    }

    /// <summary>
    /// Puts a message in the readout and keeps it there until something else is played.
    /// </summary>
    /// <remarks>
    /// The readout is refreshed every 50 ms while a voice plays, so an error written straight to
    /// <see cref="Label.Text"/> was replaced within one tick - visible for a frame, gone. The status
    /// field is what <see cref="RefreshAudioReadout"/> prints instead of its usual line while it is
    /// set, and playing anything clears it.
    /// </remarks>
    private void ShowAudioStatus(string message)
    {
        _audioStatus = message;

        if (_audioPositionTimer is { } timer)
        {
            timer.Stop();
        }

        RefreshAudioReadout();
    }

    /// <summary>Shows the artwork a clip carries, which is a tag's bytes handed to the image package.</summary>
    private void ShowCover(AudioClip clip)
    {
        if (_audioCover is null)
        {
            return;
        }

        if (clip.Tags.Artwork is not { } artwork)
        {
            _audioCover.Source = null;
            return;
        }

        try
        {
            var factory = new ImageDataFactory(
                [GifImageFormatProvider.Shared, WebpImageFormatProvider.Shared, SvgImageFormatProvider.Shared]);

            _audioCover.Source = factory.LoadFromBytes(artwork.Data.Span);
        }
        catch (ImageFormatException)
        {
            // A cover nobody can decode is a cover a player shows nothing for, which is not a reason
            // to fail the sound.
            _audioCover.Source = null;
        }
    }

    /// <summary>Moves the playing voice, which is a no-op - politely - on a clip that cannot seek.</summary>
    /// <param name="seconds">How far to move, negative for backwards.</param>
    private void SeekBy(double seconds)
    {
        if (_audioVoice is not { } voice || !voice.CanSeek)
        {
            return;
        }

        var target = voice.Position + TimeSpan.FromSeconds(seconds);

        voice.Seek(target < TimeSpan.Zero ? TimeSpan.Zero : target);
        RefreshAudioReadout();
    }

    /// <summary>A drag of the scrubber, which is continuous: it records where the drag is heading.</summary>
    /// <remarks>
    /// While the knob is held the thumb is the user's, so nothing here moves the voice: a seek per
    /// pointer move is dozens a second, and on a stream each one throws away the ring and rebuilds a
    /// decoder. The value is remembered and the seek happens once, in <see cref="OnScrubEnded"/>,
    /// which is what the committed value of a drag means.
    /// </remarks>
    private void OnScrub()
    {
        if (_audioScrubbing || _audioScrub is not { } scrub || AudioVoice is not { } voice || !voice.CanSeek)
        {
            return;
        }

        if (voice.Duration is not { } duration || duration <= TimeSpan.Zero)
        {
            return;
        }

        var target = TimeSpan.FromSeconds(duration.TotalSeconds * (scrub.Value / scrub.Maximum));

        if (!scrub.IsDragging)
        {
            // The wheel, the keyboard and a press on the track are discrete: each is already a commit.
            voice.Seek(target);
            RefreshAudioReadout();

            return;
        }

        _audioPending = target;
        RefreshAudioReadout();
    }

    /// <summary>The end of a drag, which is when the thumb's value is acted on.</summary>
    private void OnScrubEnded()
    {
        var pending = _audioPending;

        _audioPending = null;

        if (pending is not { } target)
        {
            return;
        }

        if (AudioVoice is { CanSeek: true } voice)
        {
            voice.Seek(target);
        }

        RefreshAudioReadout();
    }

    /// <summary>Refreshes the readout while a voice is playing, and stops when nothing is moving.</summary>
    private Timer CreateAudioPositionTimer()
    {
        var timer = new Timer(TimeSpan.FromMilliseconds(50));
        timer.AddTickHandler(_ =>
        {
            RefreshAudioReadout();

            if (AudioVoice is null)
            {
                timer.Stop();
            }
        });
        return timer;
    }

    /// <summary>Reports what the engine bound to, what is playing, and how far in it is.</summary>
    private void RefreshAudioReadout()
    {
        if (_audioReadout is null)
        {
            return;
        }

        // A failed action outranks the live readout: it is the answer to the click the user just made,
        // and it stays until something plays. Without this the 50 ms position timer replaced it on the
        // next tick, which is how a thrown load looked like a button that did nothing.
        if (_audioStatus is { } status)
        {
            _audioReadout.Text = status;
            return;
        }

        if (Shell.AudioEngine is not { } engine)
        {
            _audioReadout.Text = "This application did not call AddAudio, so there is no engine to report.";
            return;
        }

        var silent = engine.Devices.Count(device => device.IsNull) == engine.Devices.Count;
        var voice = _audioVoice;

        // A drag in progress says where it is heading rather than where the sound is, which is what the
        // readout is for while the thumb is held and the voice has not been asked to move yet.
        var state = _audioPending is { } pending && voice is not null
            ? $"seeking to {Seconds(pending)} {Of(voice.Duration)}"
            : voice switch
        {
            null => "nothing playing",
            { IsPaused: true } paused =>
                $"paused at {Seconds(paused.Position)} {Of(paused.Duration)}",

            // A finished voice whose length is unknown is described by where it stopped rather than by
            // a length it never had.
            { IsFinished: true } finished => finished.Duration is { } length
                ? $"finished after {Seconds(length)}"
                : $"finished at {Seconds(finished.Position)}",

            { IsLost: true } => "stopped: the device went away",
            { Loops: true } looping =>
                $"looping, {Seconds(looping.Position)} {Into(looping.Duration)}",
            _ => $"playing {Seconds(voice.Position)} {Of(voice.Duration)}",
        };

        // A streamed voice says what its stream is doing: buffering is the ring running dry, and the
        // count is how often it has - both polled, because a spinner is already redrawing.
        if (voice is { IsBuffering: true } buffering)
        {
            state += $" - buffering ({buffering.Underruns} underruns so far)";
        }

        if (voice is { } streamed)
        {
            state += streamed.CanSeek ? " - streaming, seekable" : " - streaming, cannot seek";
        }

        _audioReadout.Text =
            $"{engine.Path} \u00b7 {engine.Devices.Count} device" +
            $"{(engine.Devices.Count == 1 ? string.Empty : "s")}" +
            $"{(silent ? " (no sound card, so the silent one is in use)" : string.Empty)}\n" +
            $"Default: {engine.DefaultDevice.Name}" +
            $"{(engine.DefaultDevice.IsNull && engine.DefaultDevice.Reason is { Length: > 0 } reason ? $" - {reason}" : string.Empty)}\n" +
            $"Voice: {state}";

        // The caption follows the context once one exists, which happens the first time something plays.
        UpdateAudioRendererLabel();
        UpdateScrubber(voice);

        static string Seconds(TimeSpan value) =>
            value.TotalSeconds.ToString("0.00", CultureInfo.CurrentCulture) + " s";

        // A length a file does not state is unknown, not zero. A streamed clip reports the length its
        // container declares and null when it declares none - the MPEG stream decoder refuses to pass
        // over the frames at open, so a file with no Xing/Info/VBRI count has no length until its last
        // frame arrives. Rendering that as "0.00 s" asserted the clip was empty, which is a different
        // and false claim. There is deliberately no size-over-bitrate estimate either: a
        // variable-bitrate file would then show a confident wrong number.
        static string Of(TimeSpan? length) =>
            length is { } known ? $"of {Seconds(known)}" : "of unknown length";

        static string Into(TimeSpan? length) =>
            length is { } known ? $"into {Seconds(known)}" : "into an unknown length";
    }

    /// <summary>Moves the scrubber to the voice's position, without the move being read as a seek.</summary>
    /// <param name="voice">The voice to follow, or null when nothing is playing.</param>
    private void UpdateScrubber(Voice? voice)
    {
        if (_audioScrub is not { } scrub)
        {
            return;
        }

        if (voice is not { } playing || playing.Duration is not { } duration || duration <= TimeSpan.Zero)
        {
            return;
        }

        // The thumb belongs to the user while it is held: following the voice would drag it back out
        // from under the pointer, which on a stream is also what a seek per tick looks like.
        if (scrub.IsDragging)
        {
            return;
        }

        _audioScrubbing = true;

        try
        {
            scrub.Value = (float)(playing.Position.TotalSeconds / duration.TotalSeconds) * scrub.Maximum;
        }
        finally
        {
            _audioScrubbing = false;
        }
    }

    /// <summary>One row of the picker: the name, and what makes this device worth choosing or not.</summary>
    private static string DescribeAudioDevice(AudioDeviceInfo device) => device switch
    {
        { IsNull: true } => $"{device.Name} ({device.Reason ?? "silent"})",
        { IsDefault: true } => $"{device.Name} (default)",
        _ => device.Name,
    };
}
