using System.Windows;
using System.Windows.Media;

namespace ShepherdTerm.Controls;

/// <summary>
/// Builds the terminal's FontFamily with a fallback chain. WPF silently substitutes a
/// proportional UI font when the configured family isn't installed (e.g. the "Cascadia Code"
/// default on machines without it), and has no glyphs for Nerd Font icons unless a Nerd Font
/// is in the chain — both of which show up as misaligned text or boxes.
/// </summary>
internal static class TerminalFontResolver
{
    internal static readonly string[] MonospaceFallbacks =
        ["Cascadia Mono", "Cascadia Code", "Consolas", "Lucida Console", "Courier New"];

    internal static readonly string[] SymbolFallbacks = ["Segoe UI Symbol", "Segoe UI Emoji"];

    private static HashSet<string>? _installed;
    private static string? _nerdFont;
    private static readonly Dictionary<string, FontFamily> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static FontFamily Resolve(string? requested)
    {
        requested = requested?.Trim() ?? string.Empty;

        lock (Cache)
        {
            if (Cache.TryGetValue(requested, out var cached))
                return cached;

            EnsureFontList();

            var chain = BuildChain(requested, _installed!, _nerdFont, CanWpfResolve);
            var family = chain.Count > 0
                ? new FontFamily(string.Join(", ", chain))
                : new FontFamily(requested.Length > 0 ? requested : "Consolas");

            Cache[requested] = family;
            return family;
        }
    }

    /// <summary>
    /// Pure chain builder: requested (installed) families first, then a monospace fallback if none
    /// of the requested ones exist, then the preferred Nerd Font, then symbol/emoji fonts.
    /// </summary>
    internal static List<string> BuildChain(
        string? requested,
        ISet<string> installed,
        string? nerdFont,
        Func<string, bool>? extraResolver = null)
    {
        var chain = new List<string>();

        void Add(string name)
        {
            if (!chain.Contains(name, StringComparer.OrdinalIgnoreCase))
                chain.Add(name);
        }

        // The setting itself may already be a comma-separated fallback list.
        foreach (var name in (requested ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var resolved = ResolveName(name, installed, extraResolver);
            if (resolved != null)
                Add(resolved);
        }

        if (chain.Count == 0)
        {
            var mono = MonospaceFallbacks.FirstOrDefault(installed.Contains);
            if (mono != null)
                Add(mono);
        }

        if (nerdFont != null)
            Add(nerdFont);

        foreach (var symbol in SymbolFallbacks.Where(installed.Contains))
            Add(symbol);

        return chain;
    }

    /// <summary>
    /// Maps a configured family name to one WPF can load. Handles the abbreviated Nerd Font
    /// names used by Windows Terminal / GDI ("MesloLGM NF", "... NFM", "... NFP"), which WPF
    /// does not know: it only sees the typographic family ("MesloLGM Nerd Font Mono").
    /// </summary>
    internal static string? ResolveName(string name, ISet<string> installed, Func<string, bool>? extraResolver = null)
    {
        if (installed.Contains(name))
            return name;

        foreach (var (suffix, replacement) in new[] { (" NFM", " Nerd Font Mono"), (" NFP", " Nerd Font Propo"), (" NF", " Nerd Font") })
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                var expanded = name[..^suffix.Length] + replacement;
                if (installed.Contains(expanded))
                    return expanded;
            }
        }

        if (extraResolver != null && extraResolver(name))
            return name;

        return null;
    }

    /// <summary>Picks the best Nerd Font: a "Nerd Font Mono" family (single-width icons) first.</summary>
    internal static string? PickNerdFont(IEnumerable<string> installed) =>
        installed
            .Where(n => n.Contains("Nerd Font", StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n.Contains("Nerd Font Mono", StringComparison.OrdinalIgnoreCase) ? 0
                : n.Contains("Nerd Font Propo", StringComparison.OrdinalIgnoreCase) ? 2 : 1)
            .ThenBy(n => n.Length)
            .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

    /// <summary>Installed family names as WPF sees them (includes per-user fonts).</summary>
    internal static IReadOnlySet<string> InstalledFamilies
    {
        get
        {
            lock (Cache)
            {
                EnsureFontList();
                return _installed!;
            }
        }
    }

    internal static string? NerdFont
    {
        get
        {
            lock (Cache)
            {
                EnsureFontList();
                return _nerdFont;
            }
        }
    }

    private static bool CanWpfResolve(string name)
    {
        try
        {
            var typeface = new Typeface(new FontFamily(name), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            return typeface.TryGetGlyphTypeface(out _);
        }
        catch
        {
            return false;
        }
    }

    private static void EnsureFontList()
    {
        if (_installed != null)
            return;

        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var family in Fonts.SystemFontFamilies)
        {
            foreach (var name in family.FamilyNames.Values)
                installed.Add(name);
            installed.Add(family.Source);
        }

        _nerdFont = PickNerdFont(installed);
        _installed = installed;
    }
}
