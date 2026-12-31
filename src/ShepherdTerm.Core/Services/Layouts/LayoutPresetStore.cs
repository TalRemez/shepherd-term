using System.Text;
using System.Text.Json;
using ShepherdTerm.Core.Models;

namespace ShepherdTerm.Core.Services.Layouts;

/// <summary>
/// Layout presets on disk: one JSON file per preset in <see cref="Directory"/> (default
/// <c>%LOCALAPPDATA%\ShepherdTerm\layouts</c>; injectable so tests never touch the user's folder), plus the
/// built-in presets. Writes are atomic (unique temp file in the same folder, then replace).
/// Invalid files are skipped and reported, never deleted.
/// </summary>
public sealed class LayoutPresetStore
{
    public const int MaxPanes = 32;
    public const int MaxDepth = 16;
    public const string ThreeClaudeAgents = "3 Claude agents";
    public const string Grid2x2 = "2×2 grid";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly object _fileLock = new();

    public LayoutPresetStore(string? directory = null)
    {
        Directory = directory ?? DefaultDirectory;
    }

    public static string DefaultDirectory => ShepherdTerm.Core.Config.ShepherdPaths.Combine("layouts");

    public string Directory { get; }

    /// <summary>Problems found by the last <see cref="LoadUserPresets"/> ("file: reason").</summary>
    public IReadOnlyList<string> LastErrors { get; private set; } = [];

    /// <summary>The presets shipped with Shepherd Term.</summary>
    public static IReadOnlyList<LayoutPreset> BuiltIns()
    {
        static LayoutPresetPane Claude(int n) => new() { Name = $"claude {n}", StartupCommand = "claude", RunOnOpen = false };
        static LayoutPresetPane Shell() => new();

        return
        [
            new LayoutPreset
            {
                Name = ThreeClaudeAgents,
                Description = "Three panes side by side, each with `claude` pre-typed.",
                IsBuiltIn = true,
                Surfaces =
                [
                    new LayoutPresetSurface
                    {
                        Name = "Agents",
                        Root = LayoutPresetNode.Split(SplitDirection.Vertical, 2.0 / 3,
                            LayoutPresetNode.Split(SplitDirection.Vertical, 0.5,
                                LayoutPresetNode.Leaf(Claude(1)),
                                LayoutPresetNode.Leaf(Claude(2))),
                            LayoutPresetNode.Leaf(Claude(3))),
                    },
                ],
            },
            new LayoutPreset
            {
                Name = Grid2x2,
                Description = "Four shells in a 2×2 grid.",
                IsBuiltIn = true,
                Surfaces =
                [
                    new LayoutPresetSurface
                    {
                        Name = "Grid",
                        Root = LayoutPresetNode.Split(SplitDirection.Horizontal, 0.5,
                            LayoutPresetNode.Split(SplitDirection.Vertical, 0.5, LayoutPresetNode.Leaf(Shell()), LayoutPresetNode.Leaf(Shell())),
                            LayoutPresetNode.Split(SplitDirection.Vertical, 0.5, LayoutPresetNode.Leaf(Shell()), LayoutPresetNode.Leaf(Shell()))),
                    },
                ],
            },
        ];
    }

    /// <summary>User presets (sorted by name) followed by built-ins whose name isn't taken by a user preset.</summary>
    public List<LayoutPreset> All()
    {
        var user = LoadUserPresets();
        var names = new HashSet<string>(user.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
        return [.. user, .. BuiltIns().Where(b => !names.Contains(b.Name))];
    }

    public LayoutPreset? Find(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        return All().FirstOrDefault(p => string.Equals(p.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Reads every <c>*.json</c> in <see cref="Directory"/>; invalid files go to <see cref="LastErrors"/>.</summary>
    public List<LayoutPreset> LoadUserPresets()
    {
        var presets = new List<LayoutPreset>();
        var errors = new List<string>();
        string[] files;
        try
        {
            files = System.IO.Directory.Exists(Directory) ? System.IO.Directory.GetFiles(Directory, "*.json") : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LastErrors = [$"{Directory}: {ex.Message}"];
            return presets;
        }

        lock (_fileLock)
        {
            foreach (var file in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var preset = TryLoad(file, out var error);
                if (preset != null)
                    presets.Add(preset);
                else
                    errors.Add($"{Path.GetFileName(file)}: {error}");
            }
        }

        LastErrors = errors;
        return presets.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Parses and validates one preset file. Null with a reason when it can't be used.</summary>
    public static LayoutPreset? TryLoad(string path, out string? error)
    {
        try
        {
            var json = File.ReadAllText(path);
            return Parse(json, out error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return null;
        }
    }

    public static LayoutPreset? Parse(string json, out string? error)
    {
        LayoutPreset? preset;
        try
        {
            preset = JsonSerializer.Deserialize<LayoutPreset>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            error = "invalid JSON: " + ex.Message;
            return null;
        }

        if (preset == null)
        {
            error = "empty file";
            return null;
        }
        if (!Validate(preset, out error))
            return null;
        Normalize(preset);
        return preset;
    }

    /// <summary>Checks a preset can be recreated: a name, ≥ 1 surface, well-formed trees, ≤ <see cref="MaxPanes"/> panes.</summary>
    public static bool Validate(LayoutPreset preset, out string? error)
    {
        error = null;
        if (preset.Version > LayoutPreset.CurrentVersion)
            error = $"version {preset.Version} is newer than this Shepherd Term understands";
        else if (string.IsNullOrWhiteSpace(preset.Name))
            error = "missing name";
        else if (preset.Surfaces is not { Count: > 0 })
            error = "no surfaces";
        else
        {
            int panes = 0;
            foreach (var surface in preset.Surfaces)
            {
                if (surface?.Root == null)
                {
                    error = "surface without layout";
                    break;
                }
                if (!ValidateNode(surface.Root, 0, ref panes, out error))
                    break;
            }
            if (error == null && panes > MaxPanes)
                error = $"too many panes ({panes} > {MaxPanes})";
        }
        return error == null;
    }

    private static bool ValidateNode(LayoutPresetNode node, int depth, ref int panes, out string? error)
    {
        error = null;
        if (depth > MaxDepth)
        {
            error = "layout nested too deeply";
            return false;
        }
        if (node.IsLeaf)
        {
            panes++;
            return true;
        }
        if (node.First == null || node.Second == null)
        {
            error = "split without two children";
            return false;
        }
        if (!Enum.TryParse<SplitDirection>(node.Direction, ignoreCase: true, out _))
        {
            error = $"unknown split direction '{node.Direction}'";
            return false;
        }
        return ValidateNode(node.First, depth + 1, ref panes, out error)
            && ValidateNode(node.Second, depth + 1, ref panes, out error);
    }

    private static void Normalize(LayoutPreset preset)
    {
        preset.Name = preset.Name.Trim();
        foreach (var surface in preset.Surfaces)
        {
            if (string.IsNullOrWhiteSpace(surface.Name))
                surface.Name = "Terminal";
            NormalizeNode(surface.Root!);
        }
        preset.SelectedSurfaceIndex = Math.Clamp(preset.SelectedSurfaceIndex, 0, preset.Surfaces.Count - 1);
    }

    private static void NormalizeNode(LayoutPresetNode node)
    {
        if (node.IsLeaf)
            return;
        node.Ratio = double.IsFinite(node.Ratio)
            ? Math.Clamp(node.Ratio, SplitNode.MinSplitRatio, SplitNode.MaxSplitRatio)
            : 0.5;
        NormalizeNode(node.First!);
        NormalizeNode(node.Second!);
    }

    public static string Serialize(LayoutPreset preset) => JsonSerializer.Serialize(preset, JsonOptions);

    /// <summary>File used for a preset name (invalid file-name characters replaced).</summary>
    public string PathFor(string name) => Path.Combine(Directory, SafeFileName(name) + ".json");

    // Windows' invalid file-name characters on every OS, so a preset file can be copied between
    // machines (macOS/Linux would otherwise allow ':' '*' '?' '"' '<' '>' '|' '\').
    private static readonly char[] PortableInvalidFileNameChars =
        ['"', '<', '>', '|', ':', '*', '?', '\\', '/', .. Enumerable.Range(0, 32).Select(i => (char)i)];

    public static string SafeFileName(string name)
    {
        var invalid = PortableInvalidFileNameChars;
        var sb = new StringBuilder(name.Trim().Length);
        foreach (var c in name.Trim())
            sb.Append(invalid.Contains(c) ? '_' : c);
        var s = sb.ToString().Trim('.', ' ');
        if (s.Length == 0) s = "layout";
        if (s.Length > 80) s = s[..80];
        // Reserved device names (CON, NUL, COM1, …) can't be file names on Windows.
        var stem = s.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3])))
            s = "_" + s;
        return s;
    }

    /// <summary>Validates and atomically writes the preset (replacing one with the same name).</summary>
    public void Save(LayoutPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if (!Validate(preset, out var error))
            throw new ArgumentException("Invalid layout preset: " + error, nameof(preset));

        preset.Version = LayoutPreset.CurrentVersion;
        preset.Name = preset.Name.Trim();
        var json = Serialize(preset);

        lock (_fileLock)
        {
            System.IO.Directory.CreateDirectory(Directory);
            var path = PathFor(preset.Name);
            var temp = Path.Combine(Directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(temp, json, new UTF8Encoding(false));
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
            }
        }
    }

    /// <summary>Deletes a user preset. False when there is no such file.</summary>
    public bool Delete(string name)
    {
        lock (_fileLock)
        {
            var path = FileOf(name);
            if (path == null)
                return false;
            File.Delete(path);
            return true;
        }
    }

    /// <summary>Renames a user preset (written under the new name first, then the old file removed).</summary>
    public bool Rename(string oldName, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName))
            throw new ArgumentException("A preset needs a name.", nameof(newName));

        LayoutPreset? preset;
        string? oldPath;
        lock (_fileLock)
        {
            oldPath = FileOf(oldName);
            if (oldPath == null)
                return false;
            preset = TryLoad(oldPath, out _);
            if (preset == null)
                return false;
        }

        preset.Name = newName.Trim();
        Save(preset);
        lock (_fileLock)
        {
            if (!string.Equals(Path.GetFullPath(oldPath), Path.GetFullPath(PathFor(preset.Name)), StringComparison.OrdinalIgnoreCase))
                File.Delete(oldPath);
        }
        return true;
    }

    /// <summary>The file holding the user preset called <paramref name="name"/> (by content, then by file name).</summary>
    private string? FileOf(string name)
    {
        if (!System.IO.Directory.Exists(Directory))
            return null;
        foreach (var file in System.IO.Directory.GetFiles(Directory, "*.json"))
        {
            var preset = TryLoad(file, out _);
            if (preset != null && string.Equals(preset.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))
                return file;
        }
        var byName = PathFor(name);
        return File.Exists(byName) ? byName : null;
    }
}
