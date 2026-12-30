using System.Windows.Media;
using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Controls;

// Highlight rules (Settings → Highlighting): render-time recoloring of default-foreground text.
// Works on the row copy the renderer already took under the buffer lock; the buffer, selection
// text, search, snapshots and transcripts never see it.
public partial class TerminalControl
{
    private readonly HighlightRowCache _highlightCache = new();
    private HighlightRuleSet? _highlightOverride;
    private readonly Dictionary<ushort, Color> _highlightColors = [];
    private Color _highlightColorsBg;

    /// <summary>
    /// Rules used by this terminal. Normally follows settings; setting it pins a rule set (tests).
    /// </summary>
    internal HighlightRuleSet Highlighting
    {
        get => _highlightCache.Rules;
        set
        {
            _highlightOverride = value;
            SetHighlightRules(value);
        }
    }

    internal HighlightRowCache HighlightCache => _highlightCache;

    private void RefreshHighlightRules()
    {
        if (_highlightOverride == null)
            SetHighlightRules(HighlightRuleSet.FromSettings(SettingsService.Current));
    }

    private void SetHighlightRules(HighlightRuleSet rules)
    {
        if (ReferenceEquals(_highlightCache.Rules, rules))
            return;
        _highlightCache.Rules = rules;
        _highlightColors.Clear();
        RequestRender(System.Windows.Threading.DispatcherPriority.Render);
    }

    /// <summary>
    /// Applies the highlight rules to one row after pass 1 resolved its colors: overrides
    /// <c>_rowFg</c> and adds style flags to the <c>_rowCells</c> copy, only for cells drawn in the
    /// theme's default foreground (not app-colored, inverse, hidden or selected).
    /// </summary>
    private void ApplyRowHighlights(int visRow)
    {
        var rules = _highlightCache.Rules;
        if (rules.IsEmpty)
            return;

        var styles = _highlightCache.GetRowStyles(_rowCells.AsSpan(0, _cols));
        if (styles.IsEmpty)
            return;

        int n = Math.Min(styles.Length, _cols);
        for (int c = 0; c < n; c++)
        {
            var index = styles[c];
            if (index == 0)
                continue;

            ref var cell = ref _rowCells[c];
            if (!HighlightRuleSet.IsEligible(cell) || _selection.IsSelected(visRow, c))
                continue;

            var style = rules.StyleAt(index);
            _rowFg[c] = HighlightColor(index, style);
            if (style.Bold) cell.Attribute.Flags |= CellFlags.Bold;
            if (style.Italic) cell.Attribute.Flags |= CellFlags.Italic;
            if (style.Underline) cell.Attribute.Flags |= CellFlags.Underline;
        }
    }

    /// <summary>
    /// The rule color, nudged toward black/white when it would be hard to read on the theme
    /// background (the built-in palette is tuned for dark themes).
    /// </summary>
    private Color HighlightColor(ushort index, HighlightStyle style)
    {
        var bg = EffectiveBackground;
        if (bg != _highlightColorsBg)
        {
            _highlightColors.Clear();
            _highlightColorsBg = bg;
        }
        if (_highlightColors.TryGetValue(index, out var cached))
            return cached;

        var fg = style.Foreground;
        var color = Color.FromRgb(fg.R, fg.G, fg.B);
        var target = ContrastingColor(bg);
        for (int i = 0; i < 6 && ContrastRatio(color, bg) < 3.0; i++)
        {
            color = Color.FromRgb(
                (byte)((color.R + target.R) / 2),
                (byte)((color.G + target.G) / 2),
                (byte)((color.B + target.B) / 2));
        }

        _highlightColors[index] = color;
        return color;
    }
}
