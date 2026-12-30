using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services.Integration;

namespace ShepherdTerm.Cli;

/// <summary>Parsed <c>sterm integrate</c> arguments.</summary>
public sealed record IntegrateOptions
{
    /// <summary>"claude" or "codex".</summary>
    public required string Target { get; init; }
    public bool Status { get; init; }
    public bool Remove { get; init; }
    /// <summary>true = --bell, false = --no-bell, null = leave the bell option alone.</summary>
    public bool? Bell { get; init; }
    /// <summary>Hidden: Claude Code settings.json / Codex config.toml to edit (tests). Default: the real one.</summary>
    public string? SettingsPath { get; init; }
    /// <summary>Hidden: Shepherd Term's settings.json, where the previous notification channel is remembered (tests).</summary>
    public string? AppSettingsPath { get; init; }
    /// <summary>The sterm.exe the hooks run. Default: this sterm.exe.</summary>
    public string? StermPath { get; init; }
}

/// <summary>
/// <c>sterm integrate claude [--bell|--no-bell] [--remove] [--status]</c> and
/// <c>sterm integrate codex [--remove] [--status]</c>: the Settings window's installers from the
/// command line. Runs standalone (no running Shepherd Term needed) and, unlike <c>sterm hook</c>, prints a
/// short human-readable result. Uses the same <see cref="ClaudeSettingsInstaller"/> /
/// <see cref="CodexConfigInstaller"/>, so the same safety rules apply (backup, atomic write,
/// invalid JSON refused, idempotent).
/// </summary>
public static class IntegrateCommand
{
    public const string Usage = """
        Usage:
          sterm integrate claude [--bell | --no-bell] [--remove] [--status]
          sterm integrate codex [--remove] [--status]

          (no option)   Install or repair the hooks (Claude Code: 5 async hooks in
                        ~/.claude/settings.json; Codex: notify in ~/.codex/config.toml)
          --bell        Also ask Claude Code to ring the terminal bell when it needs you
                        (preferredNotifChannel = terminal_bell; the old value is remembered)
          --no-bell     Put Claude Code's previous notification channel back
          --remove      Remove Shepherd Term's hooks (only Shepherd Term's) and undo --bell
          --status      Show what's installed; change nothing
        """;

    public static IntegrateOptions? Parse(string[] args, out string? error)
    {
        error = null;
        string? target = null;
        bool status = false, remove = false;
        bool? bell = null;
        string? settingsPath = null, appSettingsPath = null, stermPath = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg.ToLowerInvariant())
            {
                case "--status":
                    status = true;
                    break;
                case "--remove" or "--uninstall":
                    remove = true;
                    break;
                case "--bell":
                    bell = true;
                    break;
                case "--no-bell":
                    bell = false;
                    break;
                case "--settings-path" or "--config-path" or "--sterm-settings" or "--sterm-path":
                    if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        error = $"{arg} needs a value";
                        return null;
                    }
                    var value = args[++i];
                    switch (arg.ToLowerInvariant())
                    {
                        case "--sterm-settings": appSettingsPath = value; break;
                        case "--sterm-path": stermPath = value; break;
                        default: settingsPath = value; break;
                    }
                    break;
                default:
                    if (arg.StartsWith('-') || target != null)
                    {
                        error = $"Unknown option: {arg}";
                        return null;
                    }
                    target = arg.ToLowerInvariant();
                    break;
            }
        }

        if (target is not ("claude" or "codex"))
        {
            error = target == null ? "Which agent? claude or codex" : $"Unknown agent: {target} (claude or codex)";
            return null;
        }
        if (target == "codex" && bell != null)
        {
            error = "--bell / --no-bell are for Claude Code only";
            return null;
        }
        if (status && (remove || bell != null))
        {
            error = "--status changes nothing; don't combine it with --remove / --bell";
            return null;
        }
        if (remove && bell == true)
        {
            error = "--remove and --bell contradict each other";
            return null;
        }
        return new IntegrateOptions
        {
            Target = target,
            Status = status,
            Remove = remove,
            Bell = bell,
            SettingsPath = settingsPath,
            AppSettingsPath = appSettingsPath,
            StermPath = stermPath,
        };
    }

    /// <summary>Runs the command. 0 = done (or nothing to do), 1 = refused / failed, 2 = usage error.</summary>
    public static int Run(string[] args, TextWriter output, TextWriter errors, string? processPath = null, Func<DateTime>? now = null)
    {
        if (args.Length == 0 || args[0] is "help" or "--help" or "-h")
        {
            output.WriteLine(Usage);
            return args.Length == 0 ? 2 : 0;
        }
        var options = Parse(args, out var error);
        if (options == null)
        {
            errors.WriteLine($"Error: {error}");
            errors.WriteLine(Usage);
            return 2;
        }

        var exe = options.StermPath ?? processPath ?? Environment.ProcessPath;
        if (exe != null && !options.Status && !options.Remove && StermExeLocator.IsBuildOutput(exe))
            output.WriteLine($"Note: {exe} is a build output; the hooks break when it's rebuilt or deleted. Prefer the installed sterm.exe.");

        return options.Target == "claude"
            ? RunClaude(options, exe, output, errors, now)
            : RunCodex(options, exe, output, errors, now);
    }

    private static int RunClaude(IntegrateOptions options, string? exe, TextWriter output, TextWriter errors, Func<DateTime>? now)
    {
        var installer = new ClaudeSettingsInstaller(options.SettingsPath ?? ClaudeSettingsInstaller.DefaultSettingsPath(), now);
        var appSettingsPath = options.AppSettingsPath ?? SettingsService.DefaultPath;
        output.WriteLine($"Claude Code settings: {installer.SettingsPath}");

        if (options.Status)
        {
            var status = installer.GetStatus(exe);
            output.WriteLine($"Hooks: {status.Describe(ascii: true)}");
            output.WriteLine($"Terminal bell: {(status.TerminalBell ? "on" : "off")}");
            return status.State == ClaudeHookState.Unreadable ? 1 : 0;
        }

        bool ok;
        if (options.Remove)
        {
            ok = Report(installer.Remove(), output, errors);
            // --remove undoes the bell only if Shepherd Term set it (a terminal_bell the user chose stays);
            // --no-bell restores it either way.
            var memo = SettingsService.ReadFile(appSettingsPath);
            if (ok && (options.Bell == false || memo.ClaudeNotifChannelRemembered))
                ok = ApplyBell(installer, false, memo, appSettingsPath, output, errors);
            return ok ? 0 : 1;
        }

        if (exe == null)
        {
            errors.WriteLine("Error: can't tell where sterm.exe is; pass --sterm-path.");
            return 1;
        }
        ok = Report(installer.Install(exe), output, errors);
        if (ok && options.Bell is { } bell)
            ok = ApplyBell(installer, bell, SettingsService.ReadFile(appSettingsPath), appSettingsPath, output, errors);
        if (ok)
            output.WriteLine("New Claude Code sessions pick up the hooks (restart running ones).");
        return ok ? 0 : 1;
    }

    private static bool ApplyBell(ClaudeSettingsInstaller installer, bool on, ShepherdSettings memo, string appSettingsPath, TextWriter output, TextWriter errors)
    {
        var result = ClaudeBellOption.Apply(installer, on, memo, out var memoChanged);
        if (result.Success && memoChanged && !SettingsService.PatchFile(appSettingsPath, memo, ClaudeBellOption.MemoKeys))
            output.WriteLine($"Note: couldn't remember the previous notification channel in {appSettingsPath}.");
        return Report(result, output, errors);
    }

    private static int RunCodex(IntegrateOptions options, string? exe, TextWriter output, TextWriter errors, Func<DateTime>? now)
    {
        var installer = new CodexConfigInstaller(options.SettingsPath ?? CodexConfigInstaller.DefaultConfigPath(), now);
        output.WriteLine($"Codex config: {installer.ConfigPath}");
        if (options.Status)
        {
            var status = installer.GetStatus(exe);
            output.WriteLine($"Notify: {status.Describe(ascii: true)}");
            return status.State == CodexNotifyState.Unreadable ? 1 : 0;
        }
        if (options.Remove)
            return Report(installer.Remove(), output, errors) ? 0 : 1;
        if (exe == null)
        {
            errors.WriteLine("Error: can't tell where sterm.exe is; pass --sterm-path.");
            return 1;
        }
        return Report(installer.Install(exe), output, errors) ? 0 : 1;
    }

    private static bool Report(IntegrationResult result, TextWriter output, TextWriter errors)
    {
        if (!result.Success)
        {
            errors.WriteLine($"Error: {result.Message}");
            return false;
        }
        output.WriteLine(result.Message);
        if (result.BackupPath != null)
            output.WriteLine($"Backup: {result.BackupPath}");
        return true;
    }
}
