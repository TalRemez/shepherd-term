using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShepherdTerm.Core.Terminal;

/// <summary>
/// Scrollback + screen of a pane, used to restore it after a restart (session.json) or a reattach
/// (daemon <c>SESSION_SNAPSHOT</c>).
/// <para>
/// The text lines are the format every sterm version reads. Colors and attributes are optional and
/// stored next to them (<see cref="StyleTable"/>, <see cref="ScrollbackStyles"/>,
/// <see cref="ScreenStyles"/>; see <see cref="SnapshotStyleCodec"/> for the encoding), so an older
/// Shepherd Term ignores them (System.Text.Json skips unknown properties) and still restores the text, and
/// a snapshot from an older Shepherd Term or daemon (no styles) restores as plain text.
/// </para>
/// </summary>
public class TerminalBufferSnapshot
{
    public int Cols { get; set; }
    public int Rows { get; set; }
    public int CursorRow { get; set; }
    public int CursorCol { get; set; }
    public List<string> ScrollbackLines { get; set; } = [];
    public List<string> ScreenLines { get; set; } = [];

    /// <summary>
    /// Distinct cell styles referenced by the per-line style strings. Entry 0 is always the
    /// default style (""). Null when the snapshot has no styles (old format or all default).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? StyleTable { get; set; }

    /// <summary>Style runs per <see cref="ScrollbackLines"/> entry ("" = all default). Null = no styles.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ScrollbackStyles { get; set; }

    /// <summary>Style runs per <see cref="ScreenLines"/> entry ("" = all default). Null = no styles.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ScreenStyles { get; set; }

    /// <summary>True when the snapshot carries colors/attributes.</summary>
    [JsonIgnore]
    public bool HasStyles => StyleTable is { Count: > 0 } && (ScrollbackStyles != null || ScreenStyles != null);

    /// <summary>Deep copy (all lists are copied, so the clone can be serialized while the source changes).</summary>
    public TerminalBufferSnapshot Clone() => new()
    {
        Cols = Cols,
        Rows = Rows,
        CursorRow = CursorRow,
        CursorCol = CursorCol,
        ScrollbackLines = ScrollbackLines.ToList(),
        ScreenLines = ScreenLines.ToList(),
        StyleTable = StyleTable?.ToList(),
        ScrollbackStyles = ScrollbackStyles?.ToList(),
        ScreenStyles = ScreenStyles?.ToList(),
    };

    // The daemon protocol uses default (PascalCase) names; older apps deserialize with default
    // options too, so keep both sides on JsonSerializer defaults.

    /// <summary>JSON for the daemon's <c>SESSION_SNAPSHOT</c> reply.</summary>
    public string ToJson() => JsonSerializer.Serialize(this);

    /// <summary>Parses a daemon snapshot (with or without styles). Null when it isn't valid JSON.</summary>
    public static TerminalBufferSnapshot? FromJson(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<TerminalBufferSnapshot>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
