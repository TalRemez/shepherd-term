using System.Windows;
using System.Windows.Media;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Controls;

// Clickable file paths: Ctrl+hover underlines a path (C:\…, /c/…, src/foo.cs:12:5, Foo.cs(12,5)) and
// shows where it resolves to; Ctrl+click opens it with the configured opener (Settings → Terminal).
// Detection runs on the rendered row copy (what is on screen), only while Ctrl is held and only
// when the hovered row or frame changes; nothing runs per output chunk.
public partial class TerminalControl
{
    private static readonly Color FileLinkColor = Color.FromRgb(0x22, 0xD3, 0xEE);

    internal sealed record FileLinkHover(int Row, FilePathMatch Match, FileLinkTarget? Target);

    private FileLinkHover? _hoveredPath;
    private string? _cachedRowText;
    private int _linkScanFrame;

    // Toast (small in-pane message, e.g. "File not found: …").
    private string? _toastText;
    private DateTime _toastUntil;
    private System.Windows.Threading.DispatcherTimer? _toastTimer;

    /// <summary>Opens Ctrl+clicked file links (replaceable in tests).</summary>
    internal IFileLinkOpener FileLinkOpener { get; set; } = new ProcessFileLinkOpener(
        () => (SettingsService.Current.FileLinkOpener, SettingsService.Current.FileLinkCustomCommand));

    internal FileLinkHover? HoveredFileLink => _hoveredPath;

    /// <summary>The last toast shown (also after it faded), for tests.</summary>
    internal string? LastToast { get; private set; }

    /// <summary>Updates the hovered path for a row text (null = none); true when it changed.</summary>
    private bool UpdateFileLinkHover(string? rowText, int row, int col)
    {
        FileLinkHover? next = null;
        if (rowText != null && _blockOptions.FileLinks && _session != null && FilePathDetector.FindAt(rowText, col) is { } match)
        {
            // Same link as before: keep its resolution (no file-system check per mouse move).
            next = _hoveredPath is { } current && current.Row == row && current.Match == match
                ? current
                : new FileLinkHover(row, match, FilePathDetector.ResolveTarget(match, _session.WorkingDirectory));
        }

        bool changed = !Equals(next, _hoveredPath);
        _hoveredPath = next;
        return changed;
    }

    /// <summary>Ctrl+click on the hovered path: opens it if it exists, else shows "File not found". True when a path was hovered.</summary>
    private bool TryOpenHoveredFileLink()
    {
        if (_hoveredPath is not { } hover || _session == null)
            return false;

        // Re-check now: the file may have appeared or gone since the hover.
        var target = FilePathDetector.ResolveTarget(hover.Match, _session.WorkingDirectory);
        if (target == null)
        {
            ShowToast($"Can't resolve {hover.Match.Path}: the pane's working directory is unknown");
            return true;
        }
        if (!target.Exists)
        {
            ShowToast($"File not found: {target.FullPath}");
            return true;
        }

        var error = FileLinkOpener.Open(target);
        if (error != null)
            ShowToast(error);
        return true;
    }

    private void DrawFileLinkHover(DrawingContext dc)
    {
        if (_hoveredPath is not { } hover || hover.Row >= _rows)
            return;
        bool exists = hover.Target?.Exists == true;
        var color = exists ? FileLinkColor : BlockNeutralColor;
        var pen = new Pen(GetCachedBrush(color), 1);
        if (!exists)
            pen.DashStyle = DashStyles.Dash;
        pen.Freeze();
        // Snapped to a device pixel so the 1px line stays crisp (and the link color exact).
        double y = Math.Floor(hover.Row * _cellHeight + _cellHeight - 1) + 0.5;
        dc.DrawLine(pen, new Point(hover.Match.StartCol * _cellWidth, y), new Point((hover.Match.EndCol + 1) * _cellWidth, y));
    }

    /// <summary>Tooltip for the hovered path, then the toast. Control coordinates.</summary>
    private void DrawOverlayTexts(DrawingContext dc, double dpi)
    {
        if (_hoveredPath is { } hover && hover.Row < _rows)
        {
            string caption;
            if (hover.Target is not { } t)
            {
                caption = $"{hover.Match.Path}: working directory unknown";
            }
            else
            {
                var location = t.FullPath + (t.Line is { } l ? ":" + l + (t.Column is { } c ? ":" + c : "") : "");
                caption = !t.Exists ? location + "  (not found)"
                    : t.IsDirectory ? location + "  (folder: Ctrl+click opens Explorer)"
                    : location + "  (Ctrl+click to open)";
            }

            double x = _gridLeft + hover.Match.StartCol * _cellWidth;
            bool below = (hover.Row + 2) * _cellHeight < ActualHeight;
            var anchor = below ? new Point(x, (hover.Row + 1) * _cellHeight + 2) : new Point(x, hover.Row * _cellHeight - 2);
            DrawCaption(dc, dpi, caption, anchor, above: !below);
        }

        if (_toastText != null && DateTime.UtcNow < _toastUntil)
            DrawCaption(dc, dpi, _toastText, new Point(ActualWidth / 2, ActualHeight - 8), above: true, centered: true);
    }

    /// <summary>Shows a small message at the bottom of the pane for a few seconds.</summary>
    internal void ShowToast(string text)
    {
        LastToast = text;
        _toastText = text;
        _toastUntil = DateTime.UtcNow.AddSeconds(3);
        if (_toastTimer == null)
        {
            _toastTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3.1) };
            _toastTimer.Tick += (_, _) =>
            {
                _toastTimer.Stop();
                _toastText = null;
                RequestRender();
            };
        }
        _toastTimer.Stop();
        _toastTimer.Start();
        RequestRender(System.Windows.Threading.DispatcherPriority.Render);
    }
}
