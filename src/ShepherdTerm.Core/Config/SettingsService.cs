using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ShepherdTerm.Core.Config;

/// <summary>
/// Manages reading, writing, and caching of <see cref="ShepherdSettings"/>.
/// Settings are stored at <c>%LOCALAPPDATA%/ShepherdTerm/settings.json</c>.
/// </summary>
public static class SettingsService
{
    private static readonly string SettingsDir = ShepherdPaths.Home;

    private static readonly string SettingsPath =
        Path.Combine(SettingsDir, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        // Be forgiving with hand-edited files: comments, trailing commas, "16" for 16.
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    private static readonly JsonNodeOptions NodeOptions = new() { PropertyNameCaseInsensitive = false };

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static ShepherdSettings? _current;

    /// <summary>
    /// The current in-memory settings instance (loaded on first access).
    /// </summary>
    public static ShepherdSettings Current => _current ??= Load();

    /// <summary>
    /// Raised after <see cref="NotifyChanged"/> is called to signal that settings have been modified.
    /// </summary>
    public static event Action? SettingsChanged;

    /// <summary>
    /// Reads settings from disk. Returns a fresh default instance on any failure.
    /// </summary>
    public static ShepherdSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
                return new ShepherdSettings();

            var json = File.ReadAllText(SettingsPath);
            var settings = Deserialize(json, out var recovered);
            if (recovered)
                BackupUnreadableFile();
            MigrateLegacyValues(settings);
            return settings;
        }
        catch
        {
            BackupUnreadableFile();
            return new ShepherdSettings();
        }
    }

    /// <summary>
    /// Values a settings.json carried over from cmux (before the rename) may hold: the old
    /// repository name for update checks becomes the new one.
    /// </summary>
    public static void MigrateLegacyValues(ShepherdSettings settings)
    {
        if (string.Equals(settings.UpdateRepository?.Trim(), Services.Updates.UpdateService.LegacyRepository, StringComparison.OrdinalIgnoreCase))
            settings.UpdateRepository = Services.Updates.UpdateService.DefaultRepository;
    }

    /// <summary>
    /// Deserializes settings JSON. If the document as a whole fails to bind, individual invalid
    /// properties (recursively, e.g. inside <c>agent</c>) are dropped so they fall back to their
    /// defaults instead of discarding every setting. <paramref name="recovered"/> is true when
    /// anything had to be dropped (or the document was unparseable).
    /// </summary>
    public static ShepherdSettings Deserialize(string json, out bool recovered)
    {
        recovered = false;
        try
        {
            return JsonSerializer.Deserialize<ShepherdSettings>(json, JsonOptions) ?? new ShepherdSettings();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException or FormatException or OverflowException)
        {
            recovered = true;
        }

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(json, NodeOptions, DocumentOptions) as JsonObject;
        }
        catch
        {
            return new ShepherdSettings();
        }

        if (root == null)
            return new ShepherdSettings();

        try
        {
            var pruned = PruneInvalid(root, IsValid);
            return pruned.Deserialize<ShepherdSettings>(JsonOptions) ?? new ShepherdSettings();
        }
        catch
        {
            return new ShepherdSettings();
        }
    }

    private static bool IsValid(JsonObject candidate)
    {
        try
        {
            candidate.Deserialize<ShepherdSettings>(JsonOptions);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Returns a copy of <paramref name="source"/> keeping only properties that bind successfully.
    /// Nested objects that fail are pruned recursively so only the bad leaf is lost.
    /// </summary>
    private static JsonObject PruneInvalid(JsonObject source, Func<JsonObject, bool> isValid)
    {
        var good = new JsonObject(NodeOptions);
        foreach (var (name, value) in source.ToList())
        {
            if (isValid(new JsonObject(NodeOptions) { [name] = value?.DeepClone() }))
            {
                good[name] = value?.DeepClone();
                continue;
            }

            if (value is JsonObject child)
            {
                var prunedChild = PruneInvalid(child, inner => isValid(new JsonObject(NodeOptions) { [name] = inner }));
                if (isValid(new JsonObject(NodeOptions) { [name] = prunedChild.DeepClone() }))
                    good[name] = prunedChild;
            }
        }
        return good;
    }

    /// <summary>
    /// Copies an unreadable/partially-invalid settings.json aside (settings.json.&lt;timestamp&gt;.bak)
    /// so a later <see cref="Save"/> does not destroy the user's hand edits.
    /// </summary>
    private static void BackupUnreadableFile()
    {
        try
        {
            if (!File.Exists(SettingsPath))
                return;
            var backup = $"{SettingsPath}.{DateTime.Now:yyyyMMdd-HHmmss}.bak";
            File.Copy(SettingsPath, backup, overwrite: true);
        }
        catch
        {
            // Best effort.
        }
    }

    /// <summary>
    /// Persists the given settings to disk atomically (write to .tmp, then move).
    /// </summary>
    public static void Save(ShepherdSettings? settings = null)
    {
        settings ??= Current;

        try
        {
            Directory.CreateDirectory(SettingsDir);

            var tmpPath = SettingsPath + ".tmp";
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, SettingsPath, overwrite: true);
        }
        catch
        {
            // Swallow write failures (permission issues, disk full, etc.)
            // to avoid crashing the application.
        }
    }

    /// <summary>Shepherd Term's settings.json (<c>%LOCALAPPDATA%\ShepherdTerm\settings.json</c>).</summary>
    public static string DefaultPath => SettingsPath;

    /// <summary>Reads a settings file without touching the cached <see cref="Current"/> (defaults when missing or unreadable).</summary>
    public static ShepherdSettings ReadFile(string path)
    {
        try
        {
            return File.Exists(path) ? Deserialize(File.ReadAllText(path), out _) : new ShepherdSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ShepherdSettings();
        }
    }

    /// <summary>
    /// Sets a few keys of the settings file at <paramref name="path"/> without rewriting the rest
    /// (for <c>sterm integrate</c>, which runs outside the app). Unknown keys stay; an unparseable file
    /// is left alone (returns false). Written atomically.
    /// </summary>
    public static bool PatchFile(string path, ShepherdSettings source, IEnumerable<string> keys)
    {
        try
        {
            JsonObject root;
            if (File.Exists(path))
            {
                var text = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(text))
                    root = new JsonObject(NodeOptions);
                else if (JsonNode.Parse(text, NodeOptions, DocumentOptions) is JsonObject parsed)
                    root = parsed;
                else
                    return false;
            }
            else
            {
                root = new JsonObject(NodeOptions);
            }

            var values = JsonSerializer.SerializeToNode(source, JsonOptions) as JsonObject;
            if (values == null)
                return false;
            foreach (var key in keys)
                root[key] = values[key]?.DeepClone();

            var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
            Directory.CreateDirectory(dir);
            var tmpPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(tmpPath, root.ToJsonString(JsonOptions));
            File.Move(tmpPath, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Resets settings to defaults and persists the result.
    /// </summary>
    public static ShepherdSettings Reset()
    {
        _current = new ShepherdSettings();
        Save(_current);
        return _current;
    }

    /// <summary>
    /// Raises the <see cref="SettingsChanged"/> event.
    /// Call after modifying <see cref="Current"/> properties.
    /// </summary>
    public static void NotifyChanged() => SettingsChanged?.Invoke();
}
