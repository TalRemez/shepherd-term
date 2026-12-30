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
        Console.WriteLine("cmux 1.0.6 (Windows)");
        return 0;
    }

    private static int Error(string message)
    {
        Console.Error.WriteLine($"Error: {message}");
        return 1;
    }
}
