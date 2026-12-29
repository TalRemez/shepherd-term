using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Cmux.Core.Config;

/// <summary>
/// Manages reading, writing, and caching of <see cref="CmuxSettings"/>.
/// Settings are stored at <c>%LOCALAPPDATA%/cmux/settings.json</c>.
/// </summary>
public static class SettingsService
{
    private static readonly string SettingsDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cmux");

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

    private static CmuxSettings? _current;

    /// <summary>
    /// The current in-memory settings instance (loaded on first access).
    /// </summary>
    public static CmuxSettings Current => _current ??= Load();

    /// <summary>
    /// Raised after <see cref="NotifyChanged"/> is called to signal that settings have been modified.
    /// </summary>
    public static event Action? SettingsChanged;

    /// <summary>
    /// Reads settings from disk. Returns a fresh default instance on any failure.
    /// </summary>
    public static CmuxSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
                return new CmuxSettings();

            var json = File.ReadAllText(SettingsPath);
            var settings = Deserialize(json, out var recovered);
            if (recovered)
                BackupUnreadableFile();
            return settings;
        }
        catch
        {
            BackupUnreadableFile();
            return new CmuxSettings();
        }
    }

    /// <summary>
    /// Deserializes settings JSON. If the document as a whole fails to bind, individual invalid
    /// properties (recursively, e.g. inside <c>agent</c>) are dropped so they fall back to their
    /// defaults instead of discarding every setting. <paramref name="recovered"/> is true when
    /// anything had to be dropped (or the document was unparseable).
    /// </summary>
    public static CmuxSettings Deserialize(string json, out bool recovered)
    {
        recovered = false;
        try
        {
            return JsonSerializer.Deserialize<CmuxSettings>(json, JsonOptions) ?? new CmuxSettings();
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
            return new CmuxSettings();
        }

        if (root == null)
            return new CmuxSettings();

        try
        {
            var pruned = PruneInvalid(root, IsValid);
            return pruned.Deserialize<CmuxSettings>(JsonOptions) ?? new CmuxSettings();
        }
        catch
        {
            return new CmuxSettings();
        }
    }

    private static bool IsValid(JsonObject candidate)
    {
        try
        {
            candidate.Deserialize<CmuxSettings>(JsonOptions);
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
    public static void Save(CmuxSettings? settings = null)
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

    /// <summary>
    /// Resets settings to defaults and persists the result.
    /// </summary>
    public static CmuxSettings Reset()
    {
        _current = new CmuxSettings();
        Save(_current);
        return _current;
    }

    /// <summary>
    /// Raises the <see cref="SettingsChanged"/> event.
    /// Call after modifying <see cref="Current"/> properties.
    /// </summary>
    public static void NotifyChanged() => SettingsChanged?.Invoke();
}
