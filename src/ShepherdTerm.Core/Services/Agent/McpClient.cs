using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Core.Services.Agent;

internal sealed class McpToolDescriptor
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public JsonElement InputSchema { get; init; }
}

internal sealed class McpServerClient : IDisposable
{
    private readonly AgentMcpServerConfig _config;

    public McpServerClient(AgentMcpServerConfig config)
    {
        _config = config;
    }

    public async Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken ct)
    {
        using var session = new McpProcessSession(_config);
        await session.InitializeAsync(ct);

        var response = await session.SendRequestAsync("tools/list", new Dictionary<string, object?>(), ct);
        if (!response.TryGetProperty("result", out var result) ||
            !result.TryGetProperty("tools", out var toolsElement) ||
            toolsElement.ValueKind != JsonValueKind.Array)
            return [];

        var tools = new List<McpToolDescriptor>();
        foreach (var tool in toolsElement.EnumerateArray())
        {
            var name = tool.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(name))
                continue;

            var description = tool.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
            JsonElement schema = default;
            if (tool.TryGetProperty("inputSchema", out var s1))
                schema = s1.Clone();
            else if (tool.TryGetProperty("input_schema", out var s2))
                schema = s2.Clone();
            else
            {
                using var schemaDoc = JsonDocument.Parse("""{"type":"object","properties":{},"additionalProperties":true}""");
                schema = schemaDoc.RootElement.Clone();
            }

            tools.Add(new McpToolDescriptor
            {
                Name = name,
                Description = description,
                InputSchema = schema,
            });
        }

        return tools;
    }

    public async Task<string> CallToolAsync(string toolName, JsonElement args, CancellationToken ct)
    {
        using var session = new McpProcessSession(_config);
        await session.InitializeAsync(ct);

        object? argObject = JsonSerializer.Deserialize<object>(args.GetRawText());
        var response = await session.SendRequestAsync("tools/call", new Dictionary<string, object?>
        {
            ["name"] = toolName,
            ["arguments"] = argObject ?? new Dictionary<string, object?>(),
        }, ct);

        if (response.TryGetProperty("error", out var err))
            return err.ToString();

        if (!response.TryGetProperty("result", out var result))
            return response.ToString();

        if (result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var block in content.EnumerateArray())
            {
                if (block.TryGetProperty("type", out var type) && string.Equals(type.GetString(), "text", StringComparison.OrdinalIgnoreCase))
                {
                    if (block.TryGetProperty("text", out var text))
                        sb.AppendLine(text.GetString());
                }
                else
                {
                    sb.AppendLine(block.ToString());
                }
            }
            return sb.ToString().Trim();
        }

        return result.ToString();
    }

    public void Dispose()
    {
    }
}

internal sealed class McpProcessSession : IDisposable
{
    private readonly Process _process;
    private readonly Stream _stdin;
    private readonly Stream _stdout;
    private int _nextId;
    private bool _initialized;

    public McpProcessSession(AgentMcpServerConfig config)
    {
        var psi = new ProcessStartInfo
        {
            FileName = config.Command,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var arg in SplitArgs(config.Arguments))
            psi.ArgumentList.Add(arg);

        if (!string.IsNullOrWhiteSpace(config.WorkingDirectory) && Directory.Exists(config.WorkingDirectory))
            psi.WorkingDirectory = config.WorkingDirectory;

        _process = new Process { StartInfo = psi };
        if (!_process.Start())
            throw new InvalidOperationException($"Failed to start MCP server process: {config.Command}");

        _stdin = _process.StandardInput.BaseStream;
        _stdout = _process.StandardOutput.BaseStream;
    }

    public async Task InitializeAsync(CancellationToken ct)
    {
        if (_initialized)
            return;

        await SendRequestAsync("initialize", new Dictionary<string, object?>
        {
            ["protocolVersion"] = "2024-11-05",
            ["capabilities"] = new Dictionary<string, object?>(),
            ["clientInfo"] = new Dictionary<string, object?>
            {
                ["name"] = "shepherd-term",
                ["version"] = ShepherdTerm.Core.Services.Updates.SemVersion.CurrentText,
            },
        }, ct);

        await SendNotificationAsync("notifications/initialized", new Dictionary<string, object?>(), ct);
        _initialized = true;
    }

    public async Task<JsonElement> SendRequestAsync(string method, object? parameters, CancellationToken ct)
    {
        int id = Interlocked.Increment(ref _nextId);
        await WriteFrameAsync(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters,
        }, ct);

        while (true)
        {
            var frame = await ReadFrameAsync(ct);
            if (frame.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.Number && idElement.TryGetInt32(out var frameId) && frameId == id)
                return frame;
        }
    }

    private async Task SendNotificationAsync(string method, object? parameters, CancellationToken ct)
    {
        await WriteFrameAsync(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = parameters,
        }, ct);
    }

    private async Task WriteFrameAsync(object payload, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload);
        var body = Encoding.UTF8.GetBytes(json);
        var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");

        await _stdin.WriteAsync(header, ct);
        await _stdin.WriteAsync(body, ct);
        await _stdin.FlushAsync(ct);
    }

    private async Task<JsonElement> ReadFrameAsync(CancellationToken ct)
    {
        int contentLength = 0;

        while (true)
        {
            var line = await ReadAsciiLineAsync(_stdout, ct);
            if (line == null)
                throw new IOException("MCP stream closed.");

            if (line.Length == 0)
                break;

            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                var value = line["Content-Length:".Length..].Trim();
                _ = int.TryParse(value, out contentLength);
            }
        }

        if (contentLength <= 0)
            throw new IOException("Invalid MCP frame: missing Content-Length.");

        var buffer = new byte[contentLength];
        int read = 0;
        while (read < contentLength)
        {
            int n = await _stdout.ReadAsync(buffer.AsMemory(read, contentLength - read), ct);
            if (n == 0)
                throw new IOException("MCP stream closed while reading frame.");
            read += n;
        }

        using var doc = JsonDocument.Parse(buffer);
        return doc.RootElement.Clone();
    }

    private static async Task<string?> ReadAsciiLineAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new List<byte>(64);
        var one = new byte[1];

        while (true)
        {
            int n = await stream.ReadAsync(one.AsMemory(0, 1), ct);
            if (n == 0)
            {
                if (bytes.Count == 0)
                    return null;
                break;
            }

            var b = one[0];
            if (b == (byte)'\n')
                break;

            if (b != (byte)'\r')
                bytes.Add(b);
        }

        return Encoding.ASCII.GetString(bytes.ToArray());
    }

    private static IEnumerable<string> SplitArgs(string? args)
    {
        if (string.IsNullOrWhiteSpace(args))
            yield break;

        var current = new StringBuilder();
        bool inQuote = false;
        char quoteChar = '\0';

        foreach (var ch in args)
        {
            if (inQuote)
            {
                if (ch == quoteChar)
                {
                    inQuote = false;
                    continue;
                }
                current.Append(ch);
                continue;
            }

            if (ch is '"' or '\'')
            {
                inQuote = true;
                quoteChar = ch;
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();
                    current.Clear();
                }
                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0)
            yield return current.ToString();
    }

    public void Dispose()
    {
        try { _stdin.Dispose(); } catch { }
        try { _stdout.Dispose(); } catch { }
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch { }
        try { _process.Dispose(); } catch { }
    }
}
