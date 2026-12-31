using System.Text.Json;
using ShepherdTerm.Core.IPC;

namespace ShepherdTerm.Cli;

/// <summary>
/// Shepherd Term CLI tool — Windows equivalent of the Shepherd Term macOS CLI.
/// Communicates with the running Shepherd Term app via named pipes.
///
/// Usage:
///   sterm notify --title "Title" --body "Body" [--options "a,b,c" | --menu "a,b,c"]
///   sterm ask --title "Title" --body "Question" [--options "a,b,c" | --menu "a,b,c"]
///   sterm state working|idle|needs-input|clear
///   sterm hook [--agent claude|codex] [--state working|idle|needs-input|clear]   (payload JSON on stdin)
///   sterm integrate claude [--bell|--no-bell] [--remove] [--status]   (standalone; no running Shepherd Term needed)
///   sterm integrate codex [--remove] [--status]
///   sterm workspace list
///   sterm workspace create --name "My Workspace" [--preset "3 Claude agents"]
///   sterm palette list | sterm palette run "Agent dashboard"
///   sterm search-all "redis"
///   sterm focus --pane &lt;id&gt; | --workspace &lt;name|index&gt;
///   sterm send --pane &lt;id&gt; --text "yes" [--enter]
///   sterm pane list [--workspace &lt;name|index&gt; | --workspace-id &lt;id&gt;]
///   sterm pane text --pane &lt;id&gt; [--last N]
///   sterm --instance demo status   (a separate instance; or STERM_INSTANCE / STERM_PIPE_TAG)
///   sterm workspace select --index 0
///   sterm surface create
///   sterm split right
///   sterm split down
///   sterm status
/// </summary>
public static class Program
{
    /// <summary>
    /// Pipe tag of the Shepherd Term instance to talk to (pipe "sterm-{tag}"); null = default "sterm".
    /// Defaults to STERM_PIPE_TAG, else STERM_INSTANCE (both set in the shells of a separate
    /// instance); a leading <c>--instance &lt;name&gt;</c> overrides it. Settable for tests.
    /// </summary>
    public static string? PipeTag { get; set; } = DefaultPipeTag(Environment.GetEnvironmentVariable);

    /// <summary>
    /// STERM_PIPE_TAG, else STERM_INSTANCE (each falling back to its cmux-era CMUX_* name). Not
    /// validated here: an odd name just names a pipe that doesn't exist (the call fails), which is
    /// safer than falling back to the default instance.
    /// </summary>
    public static string? DefaultPipeTag(Func<string, string?> environment) =>
        ShepherdTerm.Core.Config.ShepherdInstance.ReadVariable(environment, ShepherdTerm.Core.Config.ShepherdInstance.PipeTagVariable)
        ?? ShepherdTerm.Core.Config.ShepherdInstance.ReadVariable(environment, ShepherdTerm.Core.Config.ShepherdInstance.InstanceVariable);

    /// <summary>
    /// Strips the global options before the command (<c>sterm --instance demo status</c>):
    /// <c>--instance</c> sets <see cref="PipeTag"/>; <c>--home</c> is accepted and ignored (the
    /// data folder comes from STERM_HOME; the CLI only needs the pipe).
    /// </summary>
    public static string[] ApplyGlobalOptions(string[] args)
    {
        if (args.Length == 0 || !args[0].StartsWith("--", StringComparison.Ordinal))
            return args;
        var (instance, _, rest) = ShepherdTerm.Core.Config.ShepherdInstance.ReadGlobalOptions(args);
        if (!string.IsNullOrWhiteSpace(instance))
            PipeTag = instance.Trim();
        return rest;
    }

    /// <summary>Timeout for a whole CLI request (connect + send + response).</summary>
    public static int TimeoutMs { get; set; } = 5000;

    /// <summary>
    /// Timeout for <c>sterm hook</c>: hooks run on every agent event, so they must never hold the
    /// agent up for long (and when Shepherd Term isn't running they return without connecting at all).
    /// </summary>
    public static int HookTimeoutMs { get; set; } = 1500;

    /// <summary>Where <c>sterm hook</c> reads the payload from (null = nothing to read). Settable for tests.</summary>
    public static Func<TextReader?> HookInput { get; set; } = () => Console.IsInputRedirected ? Console.In : null;

    public static async Task<int> Main(string[] args)
    {
        // Hidden: the macOS/Linux pty launcher (setsid + controlling tty + execve; see UnixPtyExec).
        // First, before anything else runs: it replaces this process with the pane's shell.
        if (args.Length > 0 && args[0] == ShepherdTerm.Core.Terminal.Pty.UnixPtySpawner.LauncherVerb)
            return ShepherdTerm.Core.Terminal.Pty.UnixPtyExec.Run(args[1..]);

        args = ApplyGlobalOptions(args);
        if (args.Length == 0)
        {
            PrintHelp();
            return 0;
        }

        var command = args[0].ToLowerInvariant();

        try
        {
            return command switch
            {
                "notify" => await HandleNotify(args[1..], ask: false),
                "ask" => await HandleNotify(args[1..], ask: true),
                "state" => await HandleState(args[1..]),
                "hook" => await HandleHook(args[1..]),
                "integrate" => RunIntegrate(args[1..]),
                "workspace" => await HandleWorkspace(args[1..]),
                "surface" => await HandleSurface(args[1..]),
                "split" => await HandleSplit(args[1..]),
                "palette" => await SendRequest(BuildPaletteRequest(args[1..], out var paletteError), paletteError),
                "search-all" or "searchall" => await SendRequest(BuildSearchAllRequest(args[1..]), null),
                "focus" => await SendRequest(BuildFocusRequest(args[1..], out var focusError), focusError),
                "send" => await SendRequest(BuildSendRequest(args[1..], out var sendError), sendError),
                "pane" => await SendRequest(BuildPaneRequest(args[1..], out var paneError), paneError),
                "status" => await HandleStatus(),
                "help" or "--help" or "-h" => PrintHelp(),
                "version" or "--version" or "-v" => PrintVersion(),
                _ => Error($"Unknown command: {command}"),
            };
        }
        catch (TimeoutException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            Console.Error.WriteLine("Could not reach Shepherd Term. Is Shepherd Term not running?");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static int RunIntegrate(string[] args)
    {
        // integrate may write the app's settings (bell option): copy the cmux-era data folder first
        // if the app never ran since the rename, so it isn't skipped for an almost empty new folder.
        ShepherdTerm.Core.Config.ShepherdPaths.EnsureMigrated();
        return IntegrateCommand.Run(args, Console.Out, Console.Error);
    }

    private static async Task<int> HandleNotify(string[] args, bool ask)
    {
        var cmdArgs = BuildNotifyArgs(args, ask, Environment.GetEnvironmentVariable);
        var response = await NamedPipeClient.SendCommand("NOTIFY", cmdArgs, PipeTag, TimeoutMs);
        Console.WriteLine(response);
        return 0;
    }

    /// <summary>
    /// Pipe arguments for <c>sterm notify</c> / <c>sterm ask</c>. The pane ids come from the
    /// STERM_PANE_ID / STERM_SURFACE_ID / STERM_WORKSPACE_ID variables Shepherd Term sets in every shell it
    /// starts, so a hook running inside a pane is attributed to that pane.
    /// </summary>
    public static Dictionary<string, string> BuildNotifyArgs(string[] args, bool ask, Func<string, string?> environment)
    {
        var parsed = ParseArgs(args);
        var title = parsed.GetValueOrDefault("title", parsed.GetValueOrDefault("_arg0", ask ? "Question" : "Terminal"));
        var body = parsed.GetValueOrDefault("body", parsed.GetValueOrDefault("_arg1", ""));
        var subtitle = parsed.GetValueOrDefault("subtitle");

        var cmdArgs = new Dictionary<string, string>
        {
            ["title"] = title,
            ["body"] = body,
        };
        if (subtitle != null) cmdArgs["subtitle"] = subtitle;
        if (parsed.TryGetValue("options", out var options) && !string.IsNullOrWhiteSpace(options) && options != "true")
            cmdArgs["options"] = options;
        if (parsed.TryGetValue("menu", out var menu) && !string.IsNullOrWhiteSpace(menu) && menu != "true")
            cmdArgs["menu"] = menu;
        if (ask) cmdArgs["ask"] = "true";
        else ApplyUpdateArgs(parsed, cmdArgs);

        // A shell started by cmux (before the rename) only has the CMUX_* names.
        environment = ShepherdTerm.Core.Config.ShepherdInstance.WithLegacyFallback(environment);

        AddEnv(cmdArgs, "paneId", environment(ShepherdTerm.Core.Terminal.StermPaneEnvironment.PaneIdVariable));
        AddEnv(cmdArgs, "surfaceId", environment(ShepherdTerm.Core.Terminal.StermPaneEnvironment.SurfaceIdVariable));
        AddEnv(cmdArgs, "workspaceId", environment(ShepherdTerm.Core.Terminal.StermPaneEnvironment.WorkspaceIdVariable));
        return cmdArgs;

        static void AddEnv(Dictionary<string, string> target, string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                target[key] = value.Trim();
        }
    }

    private static async Task<int> HandleState(string[] args)
    {
        var cmdArgs = BuildStateArgs(args, Environment.GetEnvironmentVariable, out var error);
        if (cmdArgs == null)
            return Error(error!);
        var response = await NamedPipeClient.SendCommand("PANE.STATE", cmdArgs, PipeTag, TimeoutMs);
        Console.WriteLine(response);
        return response.Contains("\"error\"", StringComparison.Ordinal) ? 1 : 0;
    }

    /// <summary>
    /// Pipe arguments for <c>sterm state &lt;working|idle|needs-input|clear&gt;</c>: the state and the
    /// pane ids from STERM_PANE_ID / STERM_SURFACE_ID / STERM_WORKSPACE_ID (or the cmux-era CMUX_*).
    /// Null (with an error) for a missing/unknown state or when not running inside a Shepherd Term pane.
    /// </summary>
    public static Dictionary<string, string>? BuildStateArgs(string[] args, Func<string, string?> environment, out string? error)
    {
        error = null;
        environment = ShepherdTerm.Core.Config.ShepherdInstance.WithLegacyFallback(environment);
        var parsed = ParseArgs(args);
        var raw = parsed.GetValueOrDefault("_arg0") ?? parsed.GetValueOrDefault("state");
        if (string.IsNullOrWhiteSpace(raw) || !ShepherdTerm.Core.Services.PaneActivityTracker.TryParseReport(raw, out var state))
        {
            error = $"Usage: sterm state <working|idle|needs-input|clear>{(string.IsNullOrWhiteSpace(raw) ? "" : $" (unknown state: {raw})")}";
            return null;
        }
        var paneId = environment(ShepherdTerm.Core.Terminal.StermPaneEnvironment.PaneIdVariable);
        if (string.IsNullOrWhiteSpace(paneId))
        {
            error = "sterm state must run inside a Shepherd Term pane (STERM_PANE_ID is not set).";
            return null;
        }
        var cmdArgs = new Dictionary<string, string>
        {
            ["state"] = ShepherdTerm.Core.Services.PaneActivityTracker.ReportName(state),
            ["paneId"] = paneId.Trim(),
        };
        var surface = environment(ShepherdTerm.Core.Terminal.StermPaneEnvironment.SurfaceIdVariable);
        if (!string.IsNullOrWhiteSpace(surface)) cmdArgs["surfaceId"] = surface.Trim();
        var workspace = environment(ShepherdTerm.Core.Terminal.StermPaneEnvironment.WorkspaceIdVariable);
        if (!string.IsNullOrWhiteSpace(workspace)) cmdArgs["workspaceId"] = workspace.Trim();
        return cmdArgs;
    }

    /// <summary>
    /// <c>sterm hook</c>: for agent hooks. Silent (never writes stdout, which some agents read as hook
    /// output) and always exits 0, even when Shepherd Term isn't running, so it can never break the agent.
    /// </summary>
    private static async Task<int> HandleHook(string[] args)
    {
        try
        {
            var parsed = ParseArgs(args);
            var payload = parsed.GetValueOrDefault("_arg0") is { } inline && inline.TrimStart().StartsWith('{')
                ? inline // Codex "notify" passes the JSON as an argument
                : await ReadHookPayloadAsync();
            var cmdArgs = ShepherdTerm.Core.Services.AgentHook.BuildPipeArgs(
                payload, parsed.GetValueOrDefault("agent"), parsed.GetValueOrDefault("state"), Environment.GetEnvironmentVariable);
            if (cmdArgs == null || !NamedPipeClient.PipeExists(PipeTag))
                return 0;
            await NamedPipeClient.SendCommand(ShepherdTerm.Core.Services.AgentHook.PipeCommand, cmdArgs, PipeTag, HookTimeoutMs);
        }
        catch (Exception)
        {
            // Never fail the agent's hook: Shepherd Term not running, busy, or an odd payload are all fine.
        }
        return 0;
    }

    private static async Task<string?> ReadHookPayloadAsync()
    {
        var reader = HookInput();
        if (reader == null)
            return null;
        var buffer = new char[8192];
        var text = new System.Text.StringBuilder();
        using var cts = new CancellationTokenSource(HookTimeoutMs);
        while (text.Length < ShepherdTerm.Core.Services.AgentHook.MaxPayloadChars)
        {
            int read;
            try { read = await reader.ReadAsync(buffer.AsMemory(), cts.Token); }
            catch (OperationCanceledException) { break; }
            if (read <= 0)
                break;
            text.Append(buffer, 0, read);
        }
        return text.ToString();
    }

    private static async Task<int> HandleWorkspace(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: sterm workspace <list|create|select>");
            return 1;
        }

        var subcommand = args[0].ToLowerInvariant();
        var parsed = ParseArgs(args[1..]);

        return subcommand switch
        {
            "list" or "ls" => await SendAndPrint("WORKSPACE.LIST"),
            "create" or "new" => await SendRequest(BuildWorkspaceCreateRequest(args[1..]), null),
            "select" => await SendAndPrint("WORKSPACE.SELECT", parsed),
            "next" => await SendAndPrint("WORKSPACE.NEXT"),
            "previous" or "prev" => await SendAndPrint("WORKSPACE.PREVIOUS"),
            _ => Error($"Unknown workspace command: {subcommand}"),
        };
    }

    /// <summary>A pipe command and its arguments, built from the CLI arguments.</summary>
    public sealed record CliRequest(string Command, Dictionary<string, string> Args);

    /// <summary><c>sterm workspace create [--name n] [--preset p]</c> (the name may be positional).</summary>
    public static CliRequest BuildWorkspaceCreateRequest(string[] args)
    {
        var parsed = ParseArgs(args);
        var cmdArgs = new Dictionary<string, string>();
        if ((Option(parsed, "name", "n") ?? JoinPositionals(parsed)) is { } name)
            cmdArgs["name"] = name;
        if (Option(parsed, "preset", "p") is { } preset)
            cmdArgs["preset"] = preset;
        return new CliRequest("WORKSPACE.CREATE", cmdArgs);
    }

    /// <summary><c>sterm palette list</c> / <c>sterm palette run "&lt;title or unique prefix&gt;"</c>.</summary>
    public static CliRequest? BuildPaletteRequest(string[] args, out string? error)
    {
        error = null;
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        if (sub is "list" or "ls")
            return new CliRequest("PALETTE.LIST", []);
        if (sub is "run" or "exec")
        {
            var parsed = ParseArgs(args[1..]);
            if ((Option(parsed, "title") ?? JoinPositionals(parsed)) is { } title)
                return new CliRequest("PALETTE.RUN", new() { ["title"] = title.Trim() });
            error = "Usage: sterm palette run \"<command title>\"";
            return null;
        }
        error = "Usage: sterm palette <list | run \"<command title>\">";
        return null;
    }

    /// <summary><c>sterm search-all "&lt;query&gt;"</c>: opens the Search-all panel with the query (empty = just open it).</summary>
    public static CliRequest BuildSearchAllRequest(string[] args)
    {
        var parsed = ParseArgs(args);
        var query = Option(parsed, "query", "q") ?? JoinPositionals(parsed) ?? "";
        return new CliRequest("SEARCHALL.OPEN", new() { ["query"] = query });
    }

    /// <summary><c>sterm focus --pane &lt;id&gt;</c> or <c>sterm focus --workspace &lt;name|index&gt;</c>.</summary>
    public static CliRequest? BuildFocusRequest(string[] args, out string? error)
    {
        error = null;
        var parsed = ParseArgs(args);
        var pane = Option(parsed, "pane", "pane-id");
        var workspace = Option(parsed, "workspace", "w");
        if ((pane == null) == (workspace == null))
        {
            error = "Usage: sterm focus --pane <id> | --workspace <name|index>";
            return null;
        }
        return new CliRequest("FOCUS", pane != null ? new() { ["paneId"] = pane } : new() { ["workspace"] = workspace! });
    }

    /// <summary>
    /// <c>sterm send --pane &lt;id&gt; --text "..." [--enter]</c>: types text into a pane. The app strips
    /// control characters (newlines become spaces) and presses Enter as a separate write.
    /// </summary>
    public static CliRequest? BuildSendRequest(string[] args, out string? error)
    {
        error = null;
        var parsed = ParseArgs(args);
        var pane = Option(parsed, "pane", "pane-id");
        var text = parsed.TryGetValue("text", out var t) && t != "true" ? t : JoinPositionals(parsed) ?? "";
        var enter = parsed.ContainsKey("enter");
        if (pane == null || (text.Length == 0 && !enter))
        {
            error = "Usage: sterm send --pane <id> --text <text> [--enter]";
            return null;
        }
        var cmdArgs = new Dictionary<string, string> { ["paneId"] = pane, ["text"] = text };
        if (enter)
            cmdArgs["enter"] = "true";
        return new CliRequest("PANE.SEND", cmdArgs);
    }

    /// <summary>
    /// <c>sterm pane list [--workspace &lt;name|index&gt; | --workspace-id &lt;id&gt;]</c>: panes of a
    /// workspace's selected tab, with their agent state. <c>sterm pane text --pane &lt;id&gt; [--last N]</c>:
    /// the pane's last lines, recent command blocks and whether its shell is at a prompt.
    /// </summary>
    public static CliRequest? BuildPaneRequest(string[] args, out string? error)
    {
        error = null;
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        if (sub == "text")
        {
            var textArgs = ParseArgs(args[1..]);
            var pane = Option(textArgs, "pane", "pane-id");
            if (pane == null)
            {
                error = "Usage: sterm pane text --pane <id> [--last N]";
                return null;
            }
            var request = new CliRequest("PANE.TEXT", new() { ["paneId"] = pane });
            if (Option(textArgs, "last", "n") is { } last)
                request.Args["last"] = last;
            return request;
        }
        if (sub is not ("list" or "ls"))
        {
            error = "Usage: sterm pane list [--workspace <name|index>] | sterm pane text --pane <id> [--last N]";
            return null;
        }
        var parsed = ParseArgs(args[1..]);
        var cmdArgs = new Dictionary<string, string>();
        if (Option(parsed, "workspace-id") is { } workspaceId)
            cmdArgs["workspaceId"] = workspaceId;
        else if (Option(parsed, "workspace", "w") is { } workspace)
            cmdArgs[int.TryParse(workspace, out _) ? "workspaceIndex" : "workspaceName"] = workspace;
        return new CliRequest("PANE.LIST", cmdArgs);
    }

    /// <summary>The first of <paramref name="keys"/> given with a value (a bare flag doesn't count).</summary>
    private static string? Option(Dictionary<string, string> parsed, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (parsed.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) && value != "true")
                return value.Trim();
        }
        return null;
    }

    /// <summary>Positional arguments joined with spaces (so <c>sterm palette run Agent dashboard</c> works unquoted); null if none.</summary>
    private static string? JoinPositionals(Dictionary<string, string> parsed)
    {
        var parts = new List<string>();
        for (int i = 0; parsed.TryGetValue($"_arg{i}", out var part); i++)
            parts.Add(part);
        var joined = string.Join(" ", parts).Trim();
        return joined.Length == 0 ? null : joined;
    }

    /// <summary>Sends a built request and prints the reply; exit code 1 for a usage error or an error reply.</summary>
    private static async Task<int> SendRequest(CliRequest? request, string? usageError)
    {
        if (request == null)
            return Error(usageError ?? "Invalid arguments");
        return await SendAndPrint(request.Command, request.Args, failOnError: true);
    }

    private static async Task<int> HandleSurface(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: sterm surface <create>");
            return 1;
        }

        var subcommand = args[0].ToLowerInvariant();

        return subcommand switch
        {
            "create" or "new" => await SendAndPrint("SURFACE.CREATE"),
            "next" => await SendAndPrint("SURFACE.NEXT"),
            "previous" or "prev" => await SendAndPrint("SURFACE.PREVIOUS"),
            _ => Error($"Unknown surface command: {subcommand}"),
        };
    }

    private static async Task<int> HandleSplit(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: sterm split <right|down>");
            return 1;
        }

        var direction = args[0].ToLowerInvariant();

        return direction switch
        {
            "right" or "vertical" or "v" => await SendAndPrint("SPLIT.RIGHT"),
            "down" or "horizontal" or "h" => await SendAndPrint("SPLIT.DOWN"),
            _ => Error($"Unknown split direction: {direction}"),
        };
    }

    private static async Task<int> HandleStatus()
    {
        return await SendAndPrint("STATUS");
    }

    private static async Task<int> SendAndPrint(string command, Dictionary<string, string>? args = null, bool failOnError = false)
    {
        var response = await NamedPipeClient.SendCommand(command, args, PipeTag, TimeoutMs);
        var failed = failOnError && IsErrorReply(response);

        // Pretty-print JSON
        try
        {
            using var doc = JsonDocument.Parse(response);
            var pretty = JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true });
            Console.WriteLine(pretty);
        }
        catch
        {
            Console.WriteLine(response);
        }

        return failed ? 1 : 0;
    }

    /// <summary>A reply with <c>"ok": false</c> or an <c>"error"</c> property.</summary>
    public static bool IsErrorReply(string response)
    {
        try
        {
            using var doc = JsonDocument.Parse(response);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            if (doc.RootElement.TryGetProperty("error", out _))
                return true;
            return doc.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// <c>sterm notify --update "&lt;text&gt;"</c>: an update that doesn't wait for a reply. The text is
    /// the body (unless <c>--body</c> is given); the title defaults to "Update".
    /// </summary>
    private static void ApplyUpdateArgs(Dictionary<string, string> parsed, Dictionary<string, string> cmdArgs)
    {
        if (!parsed.TryGetValue("update", out var update))
            return;
        cmdArgs["update"] = "true";
        if (update != "true" && !parsed.ContainsKey("body") && !parsed.ContainsKey("_arg1"))
            cmdArgs["body"] = update;
        if (!parsed.ContainsKey("title") && !parsed.ContainsKey("_arg0"))
            cmdArgs["title"] = "Update";
    }

    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        var result = new Dictionary<string, string>();
        int positional = 0;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            if (arg.StartsWith("--") && arg.Length > 2)
            {
                var key = arg[2..];
                int eq = key.IndexOf('=');
                if (eq > 0)
                {
                    // --key=value
                    result[key[..eq]] = key[(eq + 1)..];
                }
                else if (i + 1 < args.Length && !args[i + 1].StartsWith("--"))
                {
                    result[key] = args[i + 1];
                    i++;
                }
                else
                {
                    result[key] = "true";
                }
            }
            else if (arg.StartsWith('-') && arg.Length == 2 && !IsNumber(arg))
            {
                var key = arg[1..];
                // Values may start with '-' only when they are numbers ("-i -1").
                if (i + 1 < args.Length && (!args[i + 1].StartsWith('-') || IsNumber(args[i + 1])))
                {
                    result[key] = args[i + 1];
                    i++;
                }
                else
                {
                    result[key] = "true";
                }
            }
            else
            {
                result[$"_arg{positional}"] = arg;
                positional++;
            }
        }

        return result;
    }

    private static bool IsNumber(string s) =>
        double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _);

    private static int PrintHelp()
    {
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "cmux", StringComparison.OrdinalIgnoreCase))
            Console.WriteLine("Note: cmux.exe is the deprecated name of sterm.exe (Shepherd Term was called cmux); use sterm.\n");
        Console.WriteLine("""
            Shepherd Term (sterm) - Terminal multiplexer for AI coding agents (Windows)

            Usage:
              sterm <command> [options]

            Commands:
              notify                Send a notification
                --title <text>      Notification title (default: "Terminal")
                --body <text>       Notification body
                --subtitle <text>   Notification subtitle
                --options <a,b,c>   Expected answers, shown as a hint on the Teams card
                --menu <a,b,c>      Numbered menu "1) a  2) b", shown as a hint on the Teams card
                --update <text>     An update that doesn't wait for a reply (e.g. "tests passed,
                                    starting the build"). The Teams card has an optional reply
                                    box; a reply is typed into this pane. No "still waiting"
                                    cards; rate limited like notifications. Title: "Update"
                                    unless --title is given.

              ask                   Ask a question that can be answered from Teams
                --title <text>      Question title (e.g. the agent name)
                --body <text>       The question
                --options <a,b,c>   Expected answers, shown as a hint: "Reply with one of: a · b"
                --menu <a,b,c>      Numbered menu, shown as a hint: "Reply with the number:
                                    1) a  2) b" (the digit selects in Claude Code / Codex
                                    menus; the Enter after it is harmless)
                                    The card has a text box and one Send button: Send types
                                    the text + Enter; an empty box presses Enter alone.
                                    If the agent is still waiting afterwards, Shepherd Term sends a
                                    new card automatically.

              state <s>             Report this pane's agent state (for agent hooks):
                                    working | idle | needs-input | clear
                                    (uses STERM_PANE_ID; clear = back to automatic detection)

              hook                  One command for all agent hook events (Claude Code hooks):
                                    reads the hook payload JSON on stdin, sets the pane state
                                    (prompt/tool → working, Notification → needs you, Stop →
                                    idle, SessionEnd → clear) and records the agent session id.
                                    Silent, always exits 0.
                --agent <name>      claude (default) or codex
                --state <s>         State to report when the payload has no known event

              integrate claude      Connect Claude Code (the app needn't be running): adds
                                    5 async "sterm hook" entries to ~/.claude/settings.json
                                    (backup first; only Shepherd Term's entries are touched;
                                    old "cmux hook" entries are replaced)
                --bell              Also make Claude Code ring the terminal bell when it needs
                                    you (the previous setting is remembered)
                --no-bell           Put the previous notification setting back
                --remove            Remove Shepherd Term's hooks
                --status            Show what's installed
              integrate codex       Same for Codex: notify = [sterm.exe, hook, ...] in
                                    ~/.codex/config.toml (--remove, --status)

              workspace             Manage workspaces
                list                List all workspaces
                create              Create a new workspace (prints its id and pane ids)
                  --name <text>     Workspace name
                  --preset <name>   Lay it out like this layout preset (its startup
                                    commands are typed as the preset says)
                select              Select a workspace
                  --index <n>       Workspace index (0-based)
                  --id <id>         Workspace ID
                next                Switch to next workspace
                previous            Switch to previous workspace

              surface               Manage surfaces (tabs within workspace)
                create              Create a new surface
                next                Switch to next surface
                previous            Switch to previous surface

              split                 Split the focused pane
                right               Split vertically (left/right)
                down                Split horizontally (top/bottom)

              palette list          List the command palette's entries
              palette run <title>   Run a palette entry by exact title or unique prefix
                                    (e.g. "Agent dashboard", "Search all panes")
              search-all <query>    Open Search all panes with this query
              focus                 Focus a pane or a workspace
                --pane <id>         Pane id (from "workspace create" / "pane list")
                --workspace <w>     Workspace name or index (1-based)
              send                  Type text into a pane (control characters are
                                    stripped, newlines become spaces)
                --pane <id>         Target pane id
                --text <text>       Text to type
                --enter             Then press Enter (a separate write)
              pane list             Panes of a workspace's tab, with their agent state
                --workspace <w>     Workspace name or index (default: the selected one)
                --workspace-id <id> Workspace id (from "workspace create")
              pane text             A pane's last lines, command blocks (exit codes) and
                                    whether its shell is at a prompt (JSON)
                --pane <id>         Pane id
                --last <n>          Lines to return (default 40)

              status                Show Shepherd Term status

            Global options (before the command):
              --instance <name>     Talk to a separate Shepherd Term instance (pipe "sterm-<name>",
                                    started with "ShepherdTerm.exe --instance <name>"). Default:
                                    STERM_PIPE_TAG, then STERM_INSTANCE (set in its panes; the
                                    old CMUX_* names are read too).

            Keyboard Shortcuts (in the app):
              Ctrl+N                New workspace
              Ctrl+1-8              Jump to workspace 1-8
              Ctrl+9                Jump to last workspace
              Ctrl+Shift+W          Close workspace
              Ctrl+B                Toggle sidebar
              Ctrl+T                New surface (tab)
              Ctrl+W                Close surface
              Ctrl+D                Split right
              Ctrl+Shift+D          Split down
              Ctrl+Alt+Arrow        Focus pane directionally
              Ctrl+I                Toggle notification panel
              Ctrl+Shift+U          Jump to latest unread
            """);
        return 0;
    }

    private static int PrintVersion()
    {
        Console.WriteLine($"Shepherd Term {ShepherdTerm.Core.Services.Updates.SemVersion.CurrentText} (Windows)");
        return 0;
    }

    private static int Error(string message)
    {
        Console.Error.WriteLine($"Error: {message}");
        return 1;
    }
}
