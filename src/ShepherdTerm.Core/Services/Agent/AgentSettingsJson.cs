using System.Text.Json;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Core.Services.Agent;

/// <summary>
/// Settings-window helpers for the Agent section (shared by the WPF and Avalonia apps): parse and
/// validate the custom tools, MCP servers and submit profiles JSON before saving.
/// </summary>
public static class AgentSettingsJson
{
    public static bool TryParseCustomToolsJson(string text, out List<AgentCustomToolConfig> tools, out string error)
    {
        tools = [];
        error = "";
        try
        {
            if (string.IsNullOrWhiteSpace(text))
                return true;

            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                error = "Custom tools JSON must be an array.";
                return false;
            }

            tools = JsonSerializer.Deserialize<List<AgentCustomToolConfig>>(text) ?? [];
            return true;
        }
        catch (Exception ex)
        {
            error = $"Invalid custom tools JSON: {ex.Message}";
            return false;
        }
    }

    public static bool TryParseMcpServersJson(string text, out List<AgentMcpServerConfig> servers, out string error)
    {
        servers = [];
        error = "";
        try
        {
            if (string.IsNullOrWhiteSpace(text))
                return true;

            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                error = "MCP servers JSON must be an array.";
                return false;
            }

            servers = JsonSerializer.Deserialize<List<AgentMcpServerConfig>>(text) ?? [];
            return true;
        }
        catch (Exception ex)
        {
            error = $"Invalid MCP servers JSON: {ex.Message}";
            return false;
        }
    }

    public static bool TryParseSubmitProfilesJson(string text, out List<AgentSubmitProfileConfig> profiles, out string error)
    {
        profiles = [];
        error = "";
        try
        {
            if (string.IsNullOrWhiteSpace(text))
                return true;

            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                error = "Submit profiles JSON must be an array.";
                return false;
            }

            profiles = JsonSerializer.Deserialize<List<AgentSubmitProfileConfig>>(text) ?? [];
            return true;
        }
        catch (Exception ex)
        {
            error = $"Invalid submit profiles JSON: {ex.Message}";
            return false;
        }
    }

    public static bool ValidateCustomTools(IEnumerable<AgentCustomToolConfig> tools, out string error)
    {
        var list = tools.ToList();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < list.Count; i++)
        {
            var t = list[i];
            var row = i + 1;

            if (string.IsNullOrWhiteSpace(t.Name))
            {
                error = $"Custom tool at index {row} is missing 'name'.";
                return false;
            }

            if (!names.Add(t.Name.Trim()))
            {
                error = $"Duplicate custom tool name: '{t.Name}'.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(t.CommandTemplate))
            {
                error = $"Custom tool '{t.Name}' is missing 'commandTemplate'.";
                return false;
            }
        }

        error = "";
        return true;
    }

    public static bool ValidateMcpServers(IEnumerable<AgentMcpServerConfig> servers, out string error)
    {
        var list = servers.ToList();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < list.Count; i++)
        {
            var s = list[i];
            var row = i + 1;

            if (string.IsNullOrWhiteSpace(s.Name))
            {
                error = $"MCP server at index {row} is missing 'name'.";
                return false;
            }

            if (!names.Add(s.Name.Trim()))
            {
                error = $"Duplicate MCP server name: '{s.Name}'.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(s.Command))
            {
                error = $"MCP server '{s.Name}' is missing 'command'.";
                return false;
            }
        }

        error = "";
        return true;
    }

    public static bool ValidateSubmitProfiles(IEnumerable<AgentSubmitProfileConfig> profiles, out string error)
    {
        var list = profiles.ToList();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < list.Count; i++)
        {
            var p = list[i];
            var row = i + 1;

            if (string.IsNullOrWhiteSpace(p.Name))
            {
                error = $"Submit profile at index {row} is missing 'name'.";
                return false;
            }

            if (!names.Add(p.Name.Trim()))
            {
                error = $"Duplicate submit profile name: '{p.Name}'.";
                return false;
            }

            var normalizedOrder = (p.SubmitOrder ?? "").Trim();
            if (string.IsNullOrWhiteSpace(normalizedOrder))
            {
                error = $"Submit profile '{p.Name}' is missing 'submitOrder'.";
                return false;
            }

            foreach (var token in normalizedOrder.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var key = token.Trim().ToLowerInvariant();
                if (key is not ("enter" or "linefeed" or "crlf" or "lf" or "cr" or "ctrl+j" or "ctrl+m"))
                {
                    error = $"Submit profile '{p.Name}' has unsupported submit key '{token}'.";
                    return false;
                }
            }

            p.RepeatCount = Math.Clamp(p.RepeatCount, 1, 8);
            p.DelayMs = Math.Clamp(p.DelayMs, 0, 3000);
            p.WaitMs = p.WaitMs < 0 ? -1 : Math.Clamp(p.WaitMs, 0, 5000);
        }

        error = "";
        return true;
    }
}
