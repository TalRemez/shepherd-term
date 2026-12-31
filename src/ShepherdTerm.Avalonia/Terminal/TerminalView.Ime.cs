using Avalonia;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Threading;

namespace ShepherdTerm.Avalonia.Terminal;

// Input methods (IME, dead keys): the pane is a text input client, so an input method composes
// (preedit) at the cursor cell and puts its candidate window there; the committed text arrives as
// TextInput and goes through HandleTextInput like typed text. While a composition is in progress
// the keys belong to the input method (HandleKey doesn't encode them). With macOS Option-as-Meta,
// an Option key that was sent as ESC+key must not leave a dead-key composition behind (Option+E
// would otherwise turn the next "e" into "é"), so a composition that starts right after one is
// cancelled.
public sealed partial class TerminalView
{
    private readonly TerminalInputMethodClient _ime;

    /// <summary>The input method's client for this pane (tests drive it directly).</summary>
    internal TerminalInputMethodClient InputMethodClient => _ime;

    /// <summary>Uncommitted input method text shown at the cursor, or null.</summary>
    public string? PreeditText => _ime.Preedit;

    private void OnTextInputMethodClientRequested(object? sender, TextInputMethodClientRequestedEventArgs e)
    {
        e.Client = _ime;
        e.Handled = true;
    }

    /// <summary>Called by BuildFrame with the cursor cell it drew; tells the input method when it moved.</summary>
    private void UpdateImeCursor()
    {
        var rect = new Rect(GridLeft + _viewport.CursorCol * _metrics.CellWidth, _viewport.CursorRow * _metrics.CellHeight,
            _metrics.CellWidth, _metrics.CellHeight);
        _ime.SetCursorRectangle(rect);
    }

    internal sealed class TerminalInputMethodClient(TerminalView view) : TextInputMethodClient
    {
        private Rect _cursor;
        private bool _metaKeyConsumed;
        private bool _resetPosted;

        public string? Preedit { get; private set; }
        public bool IsComposing => !string.IsNullOrEmpty(Preedit);

        public override Visual TextViewVisual => view;
        public override bool SupportsPreedit => true;
        public override bool SupportsSurroundingText => false;
        public override string SurroundingText => "";
        public override Rect CursorRectangle => _cursor;
        public override TextSelection Selection { get; set; }

        /// <summary>A key down starts: a composition after it is the input method's own again.</summary>
        public void OnKeyDown() => _metaKeyConsumed = false;

        /// <summary>The key was sent as Option-as-Meta: drop a dead-key composition the input method starts for it.</summary>
        public void OnMetaKeyConsumed() => _metaKeyConsumed = true;

        public override void SetPreeditText(string? preeditText)
        {
            if (_metaKeyConsumed && !string.IsNullOrEmpty(preeditText))
            {
                // Option+E with Option-as-Meta: the shell already got ESC e. Cancel the dead key.
                Preedit = null;
                if (!_resetPosted)
                {
                    _resetPosted = true;
                    Dispatcher.UIThread.Post(() =>
                    {
                        _resetPosted = false;
                        RequestReset();
                    });
                }
                return;
            }
            var text = string.IsNullOrEmpty(preeditText) ? null : preeditText;
            if (text == Preedit)
                return;
            Preedit = text;
            view.RequestRender();
        }

        /// <summary>The input method committed text (TextInput): the composition is over.</summary>
        public void OnCommitted()
        {
            if (Preedit == null)
                return;
            Preedit = null;
            view.RequestRender();
        }

        public void SetCursorRectangle(Rect rect)
        {
            if (rect == _cursor)
                return;
            _cursor = rect;
            RaiseCursorRectangleChanged();
        }
    }
}
