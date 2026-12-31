using System.Runtime.CompilerServices;

namespace Kolvir;

/// <summary>
/// Simple tooltip text on a control, managed through the owning <see cref="Window"/>'s shared
/// <see cref="ToolTip"/>.
/// </summary>
/// <remarks>
/// The text is stored in a <see cref="ConditionalWeakTable{TKey,TValue}"/>, so a control that never
/// uses it costs nothing beyond a null answer. While the control is in a window, its text is kept on
/// that window's <see cref="Window.ToolTip"/>: joining the window adds it, leaving removes it, and
/// changing the property updates it. A control that is not in a window keeps the text until it joins
/// one.
/// </remarks>
public static class ToolTipExtensions
{
    private static readonly ConditionalWeakTable<Control, ToolTipTextState> States = new();

    extension(Control control)
    {
        /// <summary>
        /// The text shown when the pointer rests over the control, or null when it has none.
        /// </summary>
        /// <remarks>
        /// The text is applied to the <see cref="Window.ToolTip"/> of the window the control is in.
        /// Setting it while the control is outside a window keeps it for when the control joins one,
        /// and clearing it removes the tooltip from the window the control is currently in.
        /// </remarks>
        public string? ToolTipText
        {
            get
            {
                ArgumentNullException.ThrowIfNull(control);
                return States.TryGetValue(control, out var state) ? state.Text : null;
            }
            set
            {
                ArgumentNullException.ThrowIfNull(control);

                if (value is null)
                {
                    if (States.TryGetValue(control, out var state))
                    {
                        States.Remove(control);
                        state.Dispose();
                    }

                    return;
                }

                States.GetValue(control, static c => new ToolTipTextState(c)).SetText(value);
            }
        }
    }

    /// <summary>
    /// Tracks one control's tooltip text and its membership of a window, applying the text to the
    /// window's shared <see cref="ToolTip"/> as either changes.
    /// </summary>
    private sealed class ToolTipTextState : IDisposable
    {
        private readonly Control _control;
        private readonly IDisposable _hostChangedToken;
        private readonly IDisposable _disposingToken;
        private ToolTip? _appliedToolTip;
        private Window? _appliedWindow;
        private string? _appliedText;
        private bool _disposed;

        public ToolTipTextState(Control control)
        {
            _control = control;
            _hostChangedToken = control.AddHostChangedHandler(OnHostChanged);
            _disposingToken = control.AddDisposingHandler(OnDisposing);
        }

        public string? Text { get; private set; }

        public void SetText(string text)
        {
            Text = text;
            Apply();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Detach();
            _hostChangedToken.Dispose();
            _disposingToken.Dispose();
        }

        private void OnHostChanged(object sender) => Apply();

        private void OnDisposing(object sender) => Dispose();

        private void Apply()
        {
            if (_disposed)
            {
                return;
            }

            var window = _control.Window;

            if (_appliedWindow is not null && !ReferenceEquals(_appliedWindow, window))
            {
                Detach();
            }

            if (window is null || string.IsNullOrEmpty(Text))
            {
                Detach();
                return;
            }

            if (_appliedToolTip is null)
            {
                var toolTip = window.ToolTip;
                toolTip.SetToolTip(_control, Text);
                _appliedToolTip = toolTip;
                _appliedWindow = window;
                _appliedText = Text;
                return;
            }

            if (!string.Equals(_appliedText, Text, StringComparison.Ordinal))
            {
                _appliedToolTip.SetToolTip(_control, Text);
                _appliedText = Text;
            }
        }

        private void Detach()
        {
            var toolTip = _appliedToolTip;
            _appliedToolTip = null;
            _appliedWindow = null;
            _appliedText = null;

            toolTip?.SetToolTip(_control, null);
        }
    }
}
