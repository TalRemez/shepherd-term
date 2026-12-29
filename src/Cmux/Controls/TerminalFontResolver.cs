using System.Windows.Media;

namespace Cmux.Controls;

/// <summary>
/// Builds the terminal's FontFamily with a fallback chain. WPF silently substitutes a
/// proportional UI font when the configured family isn't installed (e.g. the "Cascadia Code"
/// default on machines without it), and has no glyphs for Nerd Font icons unless a Nerd Font
/// is in the chain — both of which show up as misaligned text or boxes.
/// </summary>
internal static class TerminalFontResolver
{
    private static readonly string[] MonospaceFallbacks =
        ["Cascadia Mono", "Cascadia Code", "Consolas", "Lucida Console", "Courier New"];

    private static readonly string[] SymbolFallbacks = ["Segoe UI Symbol", "Segoe UI Emoji"];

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

            var chain = new List<string>();

            // The setting itself may already be a comma-separated fallback list.
            foreach (var name in requested.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (IsInstalled(name))
                    chain.Add(name);
            }

            if (chain.Count == 0)
            {
                var mono = MonospaceFallbacks.FirstOrDefault(IsInstalled);
                if (mono != null)
                    chain.Add(mono);
            }

            if (_nerdFont != null)
                chain.Add(_nerdFont);

            chain.AddRange(SymbolFallbacks.Where(IsInstalled));

            var family = chain.Count > 0
                ? new FontFamily(string.Join(", ", chain.Distinct(StringComparer.OrdinalIgnoreCase)))
                : new FontFamily(requested.Length > 0 ? requested : "Consolas");

            Cache[requested] = family;
            return family;
        }
    }

    private static bool IsInstalled(string name) => _installed!.Contains(name);

    private static void EnsureFontList()
    {
        if (_installed != null)
            return;

        _installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var family in Fonts.SystemFontFamilies)
        {
            foreach (var name in family.FamilyNames.Values)
                _installed.Add(name);
            _installed.Add(family.Source);
        }

        // Prefer a "Nerd Font Mono" family (single-width icons), then any Nerd Font.
        _nerdFont = _installed
            .Where(n => n.Contains("Nerd Font", StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n.Contains("Nerd Font Mono", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(n => n.Length)
            .FirstOrDefault();
    }
}
