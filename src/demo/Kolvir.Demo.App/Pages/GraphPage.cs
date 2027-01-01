using System.Globalization;
using Kolvir.Feature.Audio;
using XDock = Kolvir.DockStyle;

namespace Kolvir.Demo;

/// <summary>
/// The Graph page: a filtered sawtooth built out of nodes, with a meter that reads the analyser.
/// </summary>
/// <remarks>
/// The page exists for the half no test can check - whether a graph is audible, and whether it sounds
/// like what it claims to be. A sawtooth through a low-pass is the first thing anyone builds, and the
/// filter sweep is the first thing anyone drags; the meter shows that the analyser is reading the same
/// samples the ear is.
/// </remarks>
internal sealed class GraphPage : DemoPage
{
    /// <summary>Builds the page, once, for the life of the window.</summary>
    /// <param name="shell">The window the page is shown in.</param>
    public GraphPage(DemoUi shell) : base(shell) => Initialize(Build());

    private AudioContext? _context;
    private OscillatorNode? _oscillator;
    private BiquadFilterNode? _filter;
    private GainNode? _gain;
    private DelayNode? _delay;
    private GainNode? _feedback;
    private AnalyserNode? _analyser;
    private TrackBar? _cutoff;
    private Label? _readout;
    private Timer? _meter;
    private bool _playing;

    /// <summary>Builds the card: the buttons, the readout and the explanation.</summary>
    private Panel Build()
    {
        var card = Card();
        card.Controls.Add(Heading("Graph"));

        var buttons = Row(34f);
        buttons.Controls.Add(GraphButton("Play sawtooth", Play));
        buttons.Controls.Add(GraphButton("Filter sweep", Sweep));
        buttons.Controls.Add(GraphButton("Echo", Echo));
        buttons.Controls.Add(GraphButton("Stop", Stop));
        card.Controls.Add(buttons);

        var cutoffRow = Row(42f);
        var cutoff = new TrackBar
        {
            Dock = XDock.Fill,
            Minimum = 100f,
            Maximum = 8000f,
            Value = 1200f,
            SmallChange = 50f,
            LargeChange = 500f,
        };

        cutoff.AddValueChangedHandler(_ => ApplyCutoff());
        cutoffRow.Controls.Add(cutoff);
        _cutoff = cutoff;
        card.Controls.Add(cutoffRow);

        var readout = new Label(string.Empty)
        {
            Dock = XDock.Top,
            AutoSize = false,
            Height = 72f,
            WrapText = true,
            Font = Theme.CaptionFont,
            ForeColor = ThemeColor.MutedForeground,
            Margin = new Thickness(0f, 0f, 0f, 10f),
        };
        _readout = readout;
        card.Controls.Add(readout);

        card.Controls.Add(new Label(
            "A filtered sawtooth, built from nodes rather than from a clip: an OscillatorNode whose " +
            "waveform is band-limited per octave, a BiquadFilterNode with the specification's " +
            "coefficients, and an AnalyserNode reading the same samples that reach the device. The " +
            "oscillator runs on the context's render thread, which is not the UI thread, the slider is " +
            "an automation ramp on the filter's cutoff, and the meter is computed when this page asks " +
            "for it rather than once per quantum.")
        {
            Dock = XDock.Top,
            AutoSize = false,
            Height = 92f,
            WrapText = true,
            Font = Theme.CaptionFont,
            ForeColor = ThemeColor.MutedForeground,
        });

        RefreshReadout();

        return card;
    }

    /// <summary>A button that sits beside the ones before it, on this page's row.</summary>
    private Button GraphButton(string text, Action action)
    {
        var button = new Button(text)
        {
            Dock = XDock.Left,
            AutoSize = true,
            Style = ButtonStyle.Secondary,
            Margin = new Thickness(0f, 0f, 8f, 0f),
        };
        button.AddClickHandler((_, _) => action());
        return button;
    }

    /// <summary>Builds the graph on the engine's default-device context and starts it.</summary>
    private void Play()
    {
        if (_playing)
        {
            return;
        }

        if (Shell.AudioEngine is not { } engine)
        {
            RefreshReadout();
            return;
        }

        var context = engine.GetContext(engine.DefaultDevice);

        _oscillator = new OscillatorNode(context) { Type = OscillatorType.Sawtooth, Frequency = { Value = 220f } };
        _filter = new BiquadFilterNode(context) { Type = BiquadFilterType.Lowpass, Frequency = { Value = _cutoff?.Value ?? 1200f } };
        _gain = new GainNode(context) { Gain = { Value = 0.15f } };
        _analyser = new AnalyserNode(context);

        _oscillator.Connect(_filter).Connect(_gain).Connect(_analyser).Connect(context.Destination);
        _oscillator.Start();

        _context = context;
        _playing = true;

        _ = context.ResumeAsync();

        _meter ??= CreateMeter();
        _meter.Start();
        RefreshReadout();
    }

    /// <summary>Ramps the cutoff up and back down, which is the sound the graph exists for.</summary>
    private void Sweep()
    {
        if (_filter is not { } filter || _context is not { } context)
        {
            return;
        }

        double now = context.CurrentTime;

        filter.Frequency.SetValueAtTime(200f, now);
        filter.Frequency.ExponentialRampToValueAtTime(6000f, now + 1.5);
        filter.Frequency.ExponentialRampToValueAtTime(200f, now + 3.0);
    }

    /// <summary>Ramps the cutoff to whatever the slider now holds, which is what dragging is for.</summary>
    private void ApplyCutoff()
    {
        if (_filter is not { } filter || _context is not { } context || _cutoff is not { } cutoff)
        {
            return;
        }

        double now = context.CurrentTime;

        filter.Frequency.CancelScheduledValues(now);
        filter.Frequency.SetValueAtTime(filter.Frequency.Value, now);
        filter.Frequency.ExponentialRampToValueAtTime(cutoff.Value, now + 0.05);
    }

    /// <summary>Adds a delayed, attenuated copy of the same signal, once.</summary>
    private void Echo()
    {
        if (!_playing || _context is not { } context || _gain is not { } gain || _delay is not null)
        {
            return;
        }

        _delay = new DelayNode(context, 2);
        _delay.DelayTime.Value = 0.25f;
        _feedback = new GainNode(context) { Gain = { Value = 0.4f } };

        gain.Connect(_delay);
        _delay.Connect(_feedback).Connect(_delay);
        _delay.Connect(_analyser is { } analyser ? analyser : context.Destination);

        RefreshReadout();
    }

    /// <summary>Stops the graph and releases the nodes, leaving the device's context alone.</summary>
    private void Stop()
    {
        _oscillator?.Stop();

        _oscillator?.Dispose();
        _filter?.Dispose();
        _gain?.Dispose();
        _delay?.Dispose();
        _feedback?.Dispose();
        _analyser?.Dispose();

        _oscillator = null;
        _filter = null;
        _gain = null;
        _delay = null;
        _feedback = null;
        _analyser = null;
        _context = null;
        _playing = false;

        _meter?.Stop();
        RefreshReadout();
    }

    /// <summary>Reads the analyser twenty times a second while the graph runs.</summary>
    private Timer CreateMeter()
    {
        var timer = new Timer(TimeSpan.FromMilliseconds(50));
        timer.AddTickHandler(_ =>
        {
            RefreshReadout();

            if (!_playing)
            {
                timer.Stop();
            }
        });

        return timer;
    }

    /// <summary>Reports what the graph is doing and what the analyser sees.</summary>
    private void RefreshReadout()
    {
        if (_readout is null)
        {
            return;
        }

        if (Shell.AudioEngine is not { } engine)
        {
            _readout.Text = "This application did not call AddAudio, so there is no engine to render into.";
            return;
        }

        if (!_playing || _context is not { } context)
        {
            _readout.Text = $"{engine.Path} \u00b7 {engine.DefaultDevice.Name} \u00b7 nothing playing";
            return;
        }

        string meter = "no analyser";

        if (_analyser is { } analyser)
        {
            var spectrum = new float[analyser.FrequencyBinCount];
            analyser.GetFloatFrequencyData(spectrum);

            int peak = 0;

            for (int bin = 1; bin < spectrum.Length; bin++)
            {
                if (spectrum[bin] > spectrum[peak])
                {
                    peak = bin;
                }
            }

            double frequency = peak * (double)context.SampleRate / analyser.FftSize;

            meter =
                $"peak {frequency.ToString("0", CultureInfo.CurrentCulture)} Hz " +
                $"at {spectrum[peak].ToString("0.0", CultureInfo.CurrentCulture)} dB";
        }

        string cutoff = _filter?.Frequency.Value.ToString("0", CultureInfo.CurrentCulture) ?? "-";
        string echo = _delay is null ? string.Empty : " \u00b7 echo on";

        _readout.Text =
            $"{engine.Path} \u00b7 {engine.DefaultDevice.Name} \u00b7 {context.SampleRate} Hz\n" +
            $"Cutoff {cutoff} Hz{echo}\n" +
            $"Analyser: {meter}";
    }
}