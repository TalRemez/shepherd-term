using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace ShepherdTerm.Core.IPC;

/// <summary>
/// Named pipe server for Shepherd Term CLI/API communication.
/// Windows equivalent of the Unix domain socket used by Shepherd Term on macOS.
/// Pipe name: \\.\pipe\sterm (or \\.\pipe\sterm-{tag} for tagged instances).
///
/// Wire format (one request and one response per connection, UTF-8 without BOM):
/// <list type="bullet">
/// <item>Request: one JSON object per line: <c>{"command":"NOTIFY","args":{"title":"x","body":"y"}}</c>.
/// Arg values may be any JSON type (non-strings are passed to the handler as their JSON text).
/// The legacy plain-text form <c>COMMAND key=value key2="v w"</c> is still accepted.</item>
/// <item>Response: the handler's string on one line. JSON responses have raw line breaks
/// (insignificant whitespace) replaced by spaces; non-JSON multi-line text is sent as a JSON
/// string literal, which <see cref="NamedPipeClient"/> unwraps.</item>
/// </list>
/// </summary>
public sealed class NamedPipeServer : IDisposable
{
    internal static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _pipeName;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;

    public string PipeName => _pipeName;

    /// <summary>
    /// Invoked when a command is received. Args: (command, args dictionary).
    /// Returns the response JSON string.
    /// </summary>
    public Func<string, Dictionary<string, string>, Task<string>>? OnCommand { get; set; }

    public NamedPipeServer(string? tag = null)
    {
        _pipeName = PipeNameForTag(tag);
    }

    private NamedPipeServer(string pipeName, bool exactName)
    {
        _ = exactName;
        _pipeName = pipeName;
    }

    /// <summary>A server on an exact pipe name (the cmux-era <c>cmux</c> pipe; tests).</summary>
    public static NamedPipeServer ForPipeName(string pipeName) => new(pipeName, exactName: true);

    public static string PipeNameForTag(string? tag) => Config.ShepherdInstance.AppPipeNameFor(tag);

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _listenTask = Task.Run(() => ListenLoop(_cts.Token));
    }

    private async Task ListenLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);

                var accepted = pipe;
                pipe = null;
                _ = Task.Run(() => HandleConnection(accepted, ct), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                break;
            }
            catch (Exception)
            {
                // Pipe error (e.g. client vanished mid-connect): never let it kill the loop.
                pipe?.Dispose();
                try { await Task.Delay(100, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task HandleConnection(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try
        {
            using (pipe)
            {
                // No StreamWriter: with Encoding.UTF8 it writes a BOM before anything else, and the
                // old client did the same, so each side blocked waiting for the other to read.
                // detectEncodingFromByteOrderMarks skips a BOM sent by old clients.
                using var reader = new StreamReader(pipe, Utf8NoBom, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);

                var requestLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestLine)) return;

                string response;
                try
                {
                    var (command, args) = ParseRequestLine(requestLine);
                    if (command.Length == 0)
                        response = JsonSerializer.Serialize(new { error = "Empty command" });
                    else if (OnCommand != null)
                        response = await OnCommand(command, args).ConfigureAwait(false) ?? "";
                    else
                        response = JsonSerializer.Serialize(new { error = "No handler registered" });
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    response = JsonSerializer.Serialize(new { error = ex.Message, type = ex.GetType().Name });
                }

                var bytes = Utf8NoBom.GetBytes(FrameResponse(response) + "\n");
                await pipe.WriteAsync(bytes, ct).ConfigureAwait(false);
                await pipe.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (IOException)
        {
            // Client disconnected
        }
        catch (OperationCanceledException)
        {
            // Server shutting down
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Parses a request line: JSON (<c>{"command":..,"args":{..}}</c>) or legacy
    /// <c>COMMAND key=value ...</c>. The command is upper-cased.
    /// </summary>
    public static (string Command, Dictionary<string, string> Args) ParseRequestLine(string line)
    {
        var args = new Dictionary<string, string>();
        var trimmed = line.Trim();

        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("command", out var cmdEl) && cmdEl.ValueKind == JsonValueKind.String)
                {
                    if (root.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Object)
                        AddJsonArgs(argsEl, args);
                    return ((cmdEl.GetString() ?? "").Trim().ToUpperInvariant(), args);
                }
            }
            catch (JsonException)
            {
                // fall through to legacy parsing
            }
        }

        var parts = trimmed.Split(' ', 2);
        var command = parts[0].ToUpperInvariant();
        if (parts.Length > 1)
            ParseArgs(parts[1], args);
        return (command, args);
    }

    private static void AddJsonArgs(JsonElement obj, Dictionary<string, string> args)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            args[prop.Name] = prop.Value.ValueKind switch
            {
                JsonValueKind.String => prop.Value.GetString() ?? "",
                JsonValueKind.Null or JsonValueKind.Undefined => "",
                _ => prop.Value.GetRawText(), // numbers, true/false, nested objects/arrays
            };
        }
    }

    private static void ParseArgs(string argsString, Dictionary<string, string> args)
    {
        // Support both key=value and JSON formats
        var trimmed = argsString.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    AddJsonArgs(doc.RootElement, args);
                    return;
                }
            }
            catch (JsonException)
            {
                // Fall through to key=value parsing
            }
        }

        int positional = 0;
        foreach (var part in SplitRespectingQuotes(trimmed))
        {
            int eq = part.IndexOf('=');
            if (eq > 0)
            {
                var key = part[..eq];
                var value = part[(eq + 1)..].Trim('"', '\'');
                args[key] = value;
            }
            else
            {
                // Positional arguments are numbered independently of named ones.
                args["_arg" + positional] = part;
                positional++;
            }
        }
    }

    private static IEnumerable<string> SplitRespectingQuotes(string input)
    {
        var current = new StringBuilder();
        bool inQuote = false;
        char quoteChar = '\0';

        foreach (var c in input)
        {
            if (inQuote)
            {
                if (c == quoteChar)
                {
                    inQuote = false;
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c is '"' or '\'')
            {
                inQuote = true;
                quoteChar = c;
            }
            else if (c == ' ')
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0)
            yield return current.ToString();
    }

    /// <summary>Makes a handler response safe to send as a single line.</summary>
    internal static string FrameResponse(string response)
    {
        if (response.IndexOfAny(['\r', '\n']) < 0)
            return response;

        if (IsJson(response))
        {
            // Raw CR/LF can only occur as insignificant whitespace in valid JSON.
            return response.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
        }

        return JsonSerializer.Serialize(response); // JSON string literal; client unwraps it
    }

    private static bool IsJson(string text)
    {
        var t = text.TrimStart();
        if (t.Length == 0 || (t[0] != '{' && t[0] != '[')) return false;
        try
        {
            using var _ = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public void Stop()
    {
        _cts?.Cancel();
        try { _listenTask?.Wait(TimeSpan.FromSeconds(2)); } catch { }
    }

    public void Dispose()
    {
        Stop();
        _cts?.Dispose();
    }
}

/// <summary>
/// Client for connecting to the Shepherd Term named pipe server (used by the CLI).
/// </summary>
public static class NamedPipeClient
{
    /// <summary>
    /// Sends one command and returns the response. The whole exchange (connect, write, read) is
    /// bounded by <paramref name="timeoutMs"/>; on expiry a <see cref="TimeoutException"/> is thrown.
    /// </summary>
    public static async Task<string> SendCommand(string command, Dictionary<string, string>? args = null, string? tag = null, int timeoutMs = 5000)
    {
        var pipeName = NamedPipeServer.PipeNameForTag(tag);
        using var cts = new CancellationTokenSource(timeoutMs);
        bool connected = false;

        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(cts.Token).ConfigureAwait(false);
            connected = true;

            var request = FormatRequest(command, args);
            var bytes = NamedPipeServer.Utf8NoBom.GetBytes(request + "\n");
            await pipe.WriteAsync(bytes, cts.Token).ConfigureAwait(false);
            await pipe.FlushAsync(cts.Token).ConfigureAwait(false);

            // detectEncodingFromByteOrderMarks: tolerate a BOM from older servers.
            using var reader = new StreamReader(pipe, NamedPipeServer.Utf8NoBom, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
            var response = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
            return UnwrapResponse(response ?? "");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new TimeoutException(connected
                ? $"Shepherd Term did not respond within {timeoutMs} ms (pipe '{pipeName}')."
                : $"Could not connect to Shepherd Term (pipe '{pipeName}') within {timeoutMs} ms. Is Shepherd Term running?");
        }
    }

    /// <summary>
    /// Is a server listening on the pipe? Answers immediately (WaitNamedPipe with a 1 ms wait): only
    /// "no such pipe" is false, a pipe whose instances are all busy still exists. Lets agent hooks
    /// return at once when Shepherd Term isn't running instead of waiting for a connect timeout.
    /// </summary>
    public static bool PipeExists(string? tag = null) => PipeNameExists(NamedPipeServer.PipeNameForTag(tag));

    /// <summary><see cref="PipeExists"/> for an exact pipe name.</summary>
    public static bool PipeNameExists(string pipeName)
    {
        var path = @"\\.\pipe\" + pipeName;
        if (WaitNamedPipe(path, 1))
            return true;
        return Marshal.GetLastWin32Error() != ErrorFileNotFound;
    }

    private const int ErrorFileNotFound = 2;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "WaitNamedPipeW")]
    private static extern bool WaitNamedPipe(string name, uint timeout);

    /// <summary>Serializes a request as one JSON line: {"command":..,"args":{..}}.</summary>
    public static string FormatRequest(string command, Dictionary<string, string>? args)
    {
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["command"] = command,
            ["args"] = args ?? new Dictionary<string, string>(),
        });
    }

    /// <summary>Unwraps a JSON string literal (used by the server for multi-line plain-text responses).</summary>
    public static string UnwrapResponse(string line)
    {
        if (line.Length >= 2 && line[0] == '"')
        {
            try { return JsonSerializer.Deserialize<string>(line) ?? line; }
            catch (JsonException) { }
        }
        return line;
    }
}
