using System.Text.Json;
using Cmux.Core.IPC;

namespace Cmux.Cli;

/// <summary>
/// cmux CLI tool — Windows equivalent of the cmux macOS CLI.
/// Communicates with the running cmux app via named pipes.
///
/// Usage:
///   cmux notify --title "Title" --body "Body" [--options "a,b,c" | --menu "a,b,c"]
///   cmux ask --title "Title" --body "Question" [--options "a,b,c" | --menu "a,b,c"]
///   cmux state working|idle|needs-input|clear
///   cmux hook [--agent claude|codex] [--state working|idle|needs-input|clear]   (payload JSON on stdin)
///   cmux integrate claude [--bell|--no-bell] [--remove] [--status]   (standalone; no running cmux needed)
///   cmux integrate codex [--remove] [--status]
///   cmux workspace list
///   cmux workspace create --name "My Workspace"
///   cmux workspace select --index 0
///   cmux surface create
///   cmux split right
///   cmux split down
///   cmux status
/// </summary>
public static class Program
{
    /// <summary>
    /// Pipe tag of the cmux instance to talk to (pipe "cmux-{tag}"); null = default "cmux".
    /// Defaults to the CMUX_PIPE_TAG environment variable. Settable for tests.
    /// </summary>
    public static string? PipeTag { get; set; } = Environment.GetEnvironmentVariable("CMUX_PIPE_TAG");

    /// <summary>Timeout for a whole CLI request (connect + send + response).</summary>
    public static int TimeoutMs { get; set; } = 5000;

    /// <summary>
    /// Timeout for <c>cmux hook</c>: hooks run on every agent event, so they must never hold the
    /// agent up for long (and when cmux isn't running they return without connecting at all).
    /// </summary>
    public static int HookTimeoutMs { get; set; } = 1500;

    /// <summary>Where <c>cmux hook</c> reads the payload from (null = nothing to read). Settable for tests.</summary>
    public static Func<TextReader?> HookInput { get; set; } = () => Console.IsInputRedirected ? Console.In : null;

    public static async Task<int> Main(string[] args)
    {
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
                "integrate" => IntegrateCommand.Run(args[1..], Console.Out, Console.Error),
                "workspace" => await HandleWorkspace(args[1..]),
                "surface" => await HandleSurface(args[1..]),
                "split" => await HandleSplit(args[1..]),
                "status" => await HandleStatus(),
                "help" or "--help" or "-h" => PrintHelp(),
                "version" or "--version" or "-v" => PrintVersion(),
                _ => Error($"Unknown command: {command}"),
            };
        }
        catch (TimeoutException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            Console.Error.WriteLine("Could not reach cmux. Is cmux not running?");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> HandleNotify(string[] args, bool ask)
    {
        var cmdArgs = BuildNotifyArgs(args, ask, Environment.GetEnvironmentVariable);
        var response = await NamedPipeClient.SendCommand("NOTIFY", cmdArgs, PipeTag, TimeoutMs);
        Console.WriteLine(response);
        return 0;
    }

    /// <summary>
    /// Pipe arguments for <c>cmux notify</c> / <c>cmux ask</c>. The pane ids come from the
    /// CMUX_PANE_ID / CMUX_SURFACE_ID / CMUX_WORKSPACE_ID variables cmux sets in every shell it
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

        AddEnv(cmdArgs, "paneId", environment(Cmux.Core.Terminal.CmuxPaneEnvironment.PaneIdVariable));
        AddEnv(cmdArgs, "surfaceId", environment(Cmux.Core.Terminal.CmuxPaneEnvironment.SurfaceIdVariable));
        AddEnv(cmdArgs, "workspaceId", environment(Cmux.Core.Terminal.CmuxPaneEnvironment.WorkspaceIdVariable));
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
    /// Pipe arguments for <c>cmux state &lt;working|idle|needs-input|clear&gt;</c>: the state and the
    /// pane ids from CMUX_PANE_ID / CMUX_SURFACE_ID / CMUX_WORKSPACE_ID. Null (with an error) for a
    /// missing/unknown state or when not running inside a cmux pane.
    /// </summary>
    public static Dictionary<string, string>? BuildStateArgs(string[] args, Func<string, string?> environment, out string? error)
    {
        error = null;
        var parsed = ParseArgs(args);
        var raw = parsed.GetValueOrDefault("_arg0") ?? parsed.GetValueOrDefault("state");
        if (string.IsNullOrWhiteSpace(raw) || !Cmux.Core.Services.PaneActivityTracker.TryParseReport(raw, out var state))
        {
            error = $"Usage: cmux state <working|idle|needs-input|clear>{(string.IsNullOrWhiteSpace(raw) ? "" : $" (unknown state: {raw})")}";
            return null;
        }
        var paneId = environment(Cmux.Core.Terminal.CmuxPaneEnvironment.PaneIdVariable);
        if (string.IsNullOrWhiteSpace(paneId))
        {
            error = "cmux state must run inside a cmux pane (CMUX_PANE_ID is not set).";
            return null;
        }
        var cmdArgs = new Dictionary<string, string>
        {
            ["state"] = Cmux.Core.Services.PaneActivityTracker.ReportName(state),
            ["paneId"] = paneId.Trim(),
        };
        var surface = environment(Cmux.Core.Terminal.CmuxPaneEnvironment.SurfaceIdVariable);
        if (!string.IsNullOrWhiteSpace(surface)) cmdArgs["surfaceId"] = surface.Trim();
        var workspace = environment(Cmux.Core.Terminal.CmuxPaneEnvironment.WorkspaceIdVariable);
        if (!string.IsNullOrWhiteSpace(workspace)) cmdArgs["workspaceId"] = workspace.Trim();
        return cmdArgs;
    }

    /// <summary>
    /// <c>cmux hook</c>: for agent hooks. Silent (never writes stdout, which some agents read as hook
    /// output) and always exits 0, even when cmux isn't running, so it can never break the agent.
    /// </summary>
    private static async Task<int> HandleHook(string[] args)
    {
        try
        {
            var parsed = ParseArgs(args);
            var payload = parsed.GetValueOrDefault("_arg0") is { } inline && inline.TrimStart().StartsWith('{')
                ? inline // Codex "notify" passes the JSON as an argument
                : await ReadHookPayloadAsync();
            var cmdArgs = Cmux.Core.Services.AgentHook.BuildPipeArgs(
                payload, parsed.GetValueOrDefault("agent"), parsed.GetValueOrDefault("state"), Environment.GetEnvironmentVariable);
            if (cmdArgs == null || !NamedPipeClient.PipeExists(PipeTag))
                return 0;
            await NamedPipeClient.SendCommand(Cmux.Core.Services.AgentHook.PipeCommand, cmdArgs, PipeTag, HookTimeoutMs);
        }
        catch (Exception)
        {
            // Never fail the agent's hook: cmux not running, busy, or an odd payload are all fine.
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
        while (text.Length < Cmux.Core.Services.AgentHook.MaxPayloadChars)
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
            Console.Error.WriteLine("Usage: cmux workspace <list|create|select>");
            return 1;
        }

        var subcommand = args[0].ToLowerInvariant();
        var parsed = ParseArgs(args[1..]);

        return subcommand switch
        {
            "list" or "ls" => await SendAndPrint("WORKSPACE.LIST"),
            "create" or "new" => await SendAndPrint("WORKSPACE.CREATE", parsed),
            "select" => await SendAndPrint("WORKSPACE.SELECT", parsed),
            "next" => await SendAndPrint("WORKSPACE.NEXT"),
            "previous" or "prev" => await SendAndPrint("WORKSPACE.PREVIOUS"),
            _ => Error($"Unknown workspace command: {subcommand}"),
        };
    }

    private static async Task<int> HandleSurface(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: cmux surface <create>");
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
            Console.Error.WriteLine("Usage: cmux split <right|down>");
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

    private static async Task<int> SendAndPrint(string command, Dictionary<string, string>? args = null)
    {
        var response = await NamedPipeClient.SendCommand(command, args, PipeTag, TimeoutMs);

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

        return 0;
    }

    /// <summary>
    /// <c>cmux notify --update "&lt;text&gt;"</c>: an update that doesn't wait for a reply. The text is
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
        Console.WriteLine("""
            cmux - Terminal multiplexer for AI coding agents (Windows)

            Usage:
              cmux <command> [options]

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
                                    If the agent is still waiting afterwards, cmux sends a
                                    new card automatically.

              state <s>             Report this pane's agent state (for agent hooks):
                                    working | idle | needs-input | clear
                                    (uses CMUX_PANE_ID; clear = back to automatic detection)

              hook                  One command for all agent hook events (Claude Code hooks):
                                    reads the hook payload JSON on stdin, sets the pane state
                                    (prompt/tool → working, Notification → needs you, Stop →
                                    idle, SessionEnd → clear) and records the agent session id.
                                    Silent, always exits 0.
                --agent <name>      claude (default) or codex
                --state <s>         State to report when the payload has no known event

              integrate claude      Connect Claude Code to cmux (no running cmux needed): adds
                                    5 async "cmux hook" entries to ~/.claude/settings.json
                                    (backup first; only cmux's entries are touched)
                --bell              Also make Claude Code ring the terminal bell when it needs
                                    you (the previous setting is remembered)
                --no-bell           Put the previous notification setting back
                --remove            Remove cmux's hooks
                --status            Show what's installed
              integrate codex       Same for Codex: notify = [cmux.exe, hook, ...] in
                                    ~/.codex/config.toml (--remove, --status)

              workspace             Manage workspaces
                list                List all workspaces
                create              Create a new workspace
                  --name <text>     Workspace name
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

              status                Show cmux status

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
        Console.WriteLine($"cmux {Cmux.Core.Services.Updates.SemVersion.CurrentText} (Windows)");
        return 0;
    }

    private static int Error(string message)
    {
        Console.Error.WriteLine($"Error: {message}");
        return 1;
    }
}
