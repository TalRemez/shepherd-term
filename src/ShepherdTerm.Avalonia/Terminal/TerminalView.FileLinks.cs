using System.Diagnostics;
using Avalonia.Input;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Avalonia.Terminal;

/// <summary>Opens a URL in the default browser; replaceable in tests.</summary>
public interface IUrlOpener
{
    /// <summary>Opens the URL; returns an error message for the user, or null on success.</summary>
    string? Open(string url);
}

/// <summary>
/// The OS default browser, never through a shell: Windows <c>UseShellExecute</c> on the URL itself,
/// macOS <c>open</c>, Linux <c>xdg-open</c>, with the URL as a single ArgumentList entry. On
/// macOS/Linux a <c>file://</c> URL goes through the file opener's system rule instead, so a
/// script or app (<c>.command</c>, <c>.app</c>, <c>.sh</c>…) is revealed in its folder, not run.
/// </summary>
public sealed class SystemUrlOpener : IUrlOpener
{
    public static ProcessStartInfo StartInfo(string url) => StartInfo(url, ShepherdTerm.Core.Platform.HostOs.Current);

    internal static ProcessStartInfo StartInfo(string url, ShepherdTerm.Core.Platform.OsKind os)
    {
        if (os == ShepherdTerm.Core.Platform.OsKind.Windows)
            return new ProcessStartInfo(url) { UseShellExecute = true };
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            return FileOpenerCommandBuilder.BuildSystem(new FileLinkTarget(path, null, null, true, false), os).ToStartInfo();
        }
        var psi = new ProcessStartInfo(FileOpenerCommandBuilder.UnixOpener(os)) { UseShellExecute = false };
        psi.ArgumentList.Add(url);
        return psi;
    }

    public string? Open(string url)
    {
        // Only what UrlDetector matches (http/https/ftp/file); anything else is not a link.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "ftp" or "file"))
            return "Not a web link: " + url;
        try
        {
            using var _ = Process.Start(StartInfo(uri.AbsoluteUri));
            return null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return "Could not open the link: " + ex.Message;
        }
    }
}

// Clickable URLs and file paths (port of the WPF TerminalControl.FileLinks + URL hover):
// primary+hover (Ctrl, Cmd on macOS) underlines a URL or a path (C:\…, /c/…, src/foo.cs:12:5,
// Foo.cs(12,5)) and shows where it resolves to; primary+click opens it (URLs in the default
// browser, files with the configured opener). Detection runs on the rendered row copy (what is on
// screen, also scrolled back or with collapsed blocks), only while the modifier is held and only
// when the hovered row or the frame changes; nothing runs per output chunk.
public sealed partial class TerminalView
{
    public sealed record FileLinkHover(int Row, FilePathMatch Match, FileLinkTarget? Target);

    private FileLinkHover? _hoveredPath;
    private (int Row, int StartCol, int EndCol, string Url)? _hoveredUrl;
    private string? _linkCaption;
    private int _lastLinkRow = -1;
    private int _linkScanFrame;
    private string? _cachedRowText;
    private List<(int startCol, int endCol, string url)>? _cachedRowUrls;
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor TextCursor = new(StandardCursorType.Ibeam);

    /// <summary>Opens primary+clicked file links (replaceable in tests).</summary>
    public IFileLinkOpener FileLinkOpener { get; set; } = new ProcessFileLinkOpener(
        () => (SettingsService.Current.FileLinkOpener, SettingsService.Current.FileLinkCustomCommand));

    /// <summary>Opens primary+clicked URLs (replaceable in tests).</summary>
    public IUrlOpener UrlOpener { get; set; } = new SystemUrlOpener();

    public FileLinkHover? HoveredFileLink => _hoveredPath;
    public string? HoveredUrl => _hoveredUrl?.Url;

    /// <summary>Link detection for a pointer position (pointer moves); requests a frame only when the hover changed.</summary>
    private void UpdateLinkHover(int row, int col, bool primaryHeld)
    {
        if (!primaryHeld || _session == null || row >= _viewport.ViewRows || _blocks.IsPlaceholderRow(row))
        {
            ClearLinkHover();
            return;
        }

        // Only re-scan when the row (or the frame) changes.
        if (row != _lastLinkRow || _linkScanFrame != _blocks.FrameNumber)
        {
            _lastLinkRow = row;
            _linkScanFrame = _blocks.FrameNumber;
            var cells = _viewport.Lines[row];
            _cachedRowText = UrlDetector.GetRowText(cells.AsSpan(0, Math.Min(_viewport.ViewCols, cells.Length)));
            _cachedRowUrls = UrlDetector.FindUrls(_cachedRowText);
        }

        var oldUrl = _hoveredUrl;
        _hoveredUrl = null;
        if (_cachedRowUrls != null)
        {
            foreach (var (startCol, endCol, url) in _cachedRowUrls)
            {
                if (col >= startCol && col <= endCol)
                {
                    _hoveredUrl = (row, startCol, endCol, url);
                    break;
                }
            }
        }

        bool pathChanged = UpdateFileLinkHover(_hoveredUrl.HasValue ? null : _cachedRowText, row, col);
        Cursor = _hoveredUrl.HasValue || _hoveredPath != null ? HandCursor : TextCursor;
        if (_hoveredUrl != oldUrl || pathChanged)
        {
            _linkCaption = LinkCaption();
            RequestRender();
        }
    }

    private void ClearLinkHover()
    {
        if (!_hoveredUrl.HasValue && _hoveredPath == null)
            return;
        _hoveredUrl = null;
        _hoveredPath = null;
        _linkCaption = null;
        _lastLinkRow = -1;
        _cachedRowUrls = null;
        Cursor = TextCursor;
        RequestRender();
    }

    /// <summary>Updates the hovered path for a row text (null = none); true when it changed.</summary>
    private bool UpdateFileLinkHover(string? rowText, int row, int col)
    {
        FileLinkHover? next = null;
        if (rowText != null && _blocks.Options.FileLinks && _session != null && FilePathDetector.FindAt(rowText, col) is { } match)
        {
            // Same link as before: keep its resolution (no file-system check per pointer move).
            next = _hoveredPath is { } current && current.Row == row && current.Match == match
                ? current
                : new FileLinkHover(row, match, FilePathDetector.ResolveTarget(match, _session.WorkingDirectory));
        }

        bool changed = !Equals(next, _hoveredPath);
        _hoveredPath = next;
        return changed;
    }

    private string? LinkCaption()
    {
        var click = Shortcuts.IsMac ? "⌘+click" : "Ctrl+click";
        if (_hoveredUrl is { } url)
            return $"{url.Url}  ({click} to open)";
        if (_hoveredPath is not { } hover)
            return null;
        if (hover.Target is not { } t)
            return $"{hover.Match.Path}: working directory unknown";
        var location = t.FullPath + (t.Line is { } l ? ":" + l + (t.Column is { } c ? ":" + c : "") : "");
        return !t.Exists ? location + "  (not found)"
            : t.IsDirectory ? $"{location}  (folder: {click} opens it)"
            : $"{location}  ({click} to open)";
    }

    /// <summary>primary+click on the hovered URL or path. True when a link was hovered (the click is consumed).</summary>
    private bool TryOpenHoveredLink()
    {
        if (_hoveredUrl is { } url)
        {
            if (UrlOpener.Open(url.Url) is { } error)
                ShowToast(error);
            return true;
        }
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
        if (FileLinkOpener.Open(target) is { } failure)
            ShowToast(failure);
        return true;
    }
}
