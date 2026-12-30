using System.Text;
using System.Text.RegularExpressions;

namespace Cmux.Core.Services.Integration;

/// <summary>State of the <c>notify</c> line in Codex's config.toml.</summary>
public enum CodexNotifyState
{
    NotInstalled,
    /// <summary><c>notify = ["&lt;this cmux.exe&gt;", "hook", "--agent", "codex"]</c>.</summary>
    Installed,
    /// <summary>cmux's notify line, but for another cmux.exe: Repair.</summary>
    DifferentPath,
    /// <summary>Another notify program (Codex runs only one): left alone.</summary>
    Custom,
    /// <summary>The file can't be read, or its shape is beyond the line-based editor: nothing is written.</summary>
    Unreadable,
}

public sealed record CodexIntegrationStatus(CodexNotifyState State, string? OtherPath, bool FileExists, string? Error = null)
{
    public bool CanRepair => State == CodexNotifyState.DifferentPath;

    public string Describe(bool ascii = false) => State switch
    {
        CodexNotifyState.Installed => $"Notify installed {(ascii ? "(ok)" : "✓")}",
        CodexNotifyState.NotInstalled => "Not installed",
        CodexNotifyState.DifferentPath => $"Installed, but pointing at a different cmux.exe ({OtherPath}): Repair to fix",
        CodexNotifyState.Custom => "Custom notify program found (Codex runs only one; left as is)",
        _ => $"Can't edit Codex config: {Error}",
    };
}

/// <summary>
/// Writes <c>notify = ["&lt;cmux.exe&gt;", "hook", "--agent", "codex"]</c> into
/// <c>~/.codex/config.toml</c> with a deliberately minimal line-based editor (no TOML library):
/// it only touches a single-line top-level <c>notify = [...]</c> (before the first <c>[table]</c>)
/// and refuses anything it can't edit with certainty (a multi-line notify, multi-line strings before
/// the first table, another program's notify). Same safety as <see cref="ClaudeSettingsInstaller"/>:
/// backup, atomic write, idempotent.
/// </summary>
public sealed class CodexConfigInstaller(string configPath, Func<DateTime>? now = null)
{
    private static readonly Regex TableHeader = new(@"^\s*\[\[?\s*[A-Za-z0-9_\-""'][^\]]*\]\]?\s*(#.*)?$", RegexOptions.CultureInvariant);
    private static readonly Regex NotifyKey = new(@"^\s*notify\s*=", RegexOptions.CultureInvariant);
    private static readonly Regex TomlString = new(@"""((?:[^""\\]|\\.)*)""|'([^']*)'", RegexOptions.CultureInvariant);

    private readonly Func<DateTime> _now = now ?? (() => DateTime.Now);

    public string ConfigPath { get; } = configPath;

    /// <summary><c>%CODEX_HOME%\config.toml</c> or <c>~/.codex/config.toml</c>.</summary>
    public static string DefaultConfigPath(Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        var home = environment("CODEX_HOME");
        if (!string.IsNullOrWhiteSpace(home))
            return Path.Combine(home.Trim(), "config.toml");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "config.toml");
    }

    /// <summary>The line cmux writes.</summary>
    public static string NotifyLine(string cmuxExePath) =>
        $"notify = [\"{Escape(IntegrationFile.NormalizeExePath(cmuxExePath))}\", \"hook\", \"--agent\", \"codex\"]";

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    /// <summary>The string elements of a one-line TOML array (escapes in basic strings resolved for \\ and \").</summary>
    public static List<string> ParseStringArray(string valueText)
    {
        var result = new List<string>();
        foreach (Match m in TomlString.Matches(valueText))
        {
            result.Add(m.Groups[1].Success
                ? m.Groups[1].Value.Replace("\\\"", "\"").Replace("\\\\", "\\")
                : m.Groups[2].Value);
        }
        return result;
    }

    /// <summary>Is this notify array cmux's (<c>…cmux[.exe]</c>, <c>hook</c>, …)?</summary>
    public static bool IsCmuxNotify(IReadOnlyList<string> items)
    {
        if (items.Count < 2 || !string.Equals(items[1], "hook", StringComparison.OrdinalIgnoreCase))
            return false;
        var program = items[0].Replace('\\', '/');
        var name = program[(program.LastIndexOf('/') + 1)..];
        return name.Equals("cmux.exe", StringComparison.OrdinalIgnoreCase) || name.Equals("cmux", StringComparison.OrdinalIgnoreCase);
    }

    // ── Line scan ───────────────────────────────────────────────

    private sealed record Scan(List<string> Lines, int NotifyIndex, int FirstTableIndex, List<string>? NotifyItems, string Newline, bool EndsWithNewline);

    private Scan? Read(out bool exists, out string? error)
    {
        error = null;
        string? text;
        try
        {
            text = IntegrationFile.Read(ConfigPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            exists = File.Exists(ConfigPath);
            error = ex.Message;
            return null;
        }
        exists = text != null;
        text ??= "";
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var endsWithNewline = text.Length == 0 || text.EndsWith('\n');
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0)
            lines.RemoveAt(lines.Count - 1);

        var notifyIndex = -1;
        var firstTable = -1;
        List<string>? notifyItems = null;
        var depth = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (depth == 0 && TableHeader.IsMatch(line))
            {
                firstTable = i;
                break;
            }
            var code = StripComment(line);
            if (code.Contains("\"\"\"", StringComparison.Ordinal) || code.Contains("'''", StringComparison.Ordinal))
            {
                error = "config.toml has a multi-line string before its first [table]; add the notify line by hand.";
                return null;
            }
            var startDepth = depth;
            depth += BracketDelta(code);
            if (startDepth == 0 && NotifyKey.IsMatch(code))
            {
                if (notifyIndex >= 0)
                {
                    error = "config.toml has two notify lines; fix it by hand.";
                    return null;
                }
                if (depth != 0)
                {
                    error = "config.toml has a multi-line notify = [...]; edit it by hand.";
                    return null;
                }
                notifyIndex = i;
                notifyItems = ParseStringArray(code[(code.IndexOf('=') + 1)..]);
            }
            if (depth < 0)
            {
                error = "config.toml has unbalanced brackets before its first [table]; fix it first.";
                return null;
            }
        }
        if (depth != 0)
        {
            error = "config.toml has an unterminated array; fix it first.";
            return null;
        }
        return new Scan(lines, notifyIndex, firstTable, notifyItems, newline, endsWithNewline);
    }

    /// <summary>The line without a trailing # comment (outside strings).</summary>
    private static string StripComment(string line)
    {
        var inBasic = false;
        var inLiteral = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inBasic)
            {
                if (c == '\\') i++;
                else if (c == '"') inBasic = false;
            }
            else if (inLiteral)
            {
                if (c == '\'') inLiteral = false;
            }
            else if (c == '"') inBasic = true;
            else if (c == '\'') inLiteral = true;
            else if (c == '#') return line[..i];
        }
        return line;
    }

    /// <summary>[ minus ] outside strings.</summary>
    private static int BracketDelta(string code)
    {
        var delta = 0;
        var inBasic = false;
        var inLiteral = false;
        for (var i = 0; i < code.Length; i++)
        {
            var c = code[i];
            if (inBasic)
            {
                if (c == '\\') i++;
                else if (c == '"') inBasic = false;
            }
            else if (inLiteral)
            {
                if (c == '\'') inLiteral = false;
            }
            else if (c == '"') inBasic = true;
            else if (c == '\'') inLiteral = true;
            else if (c == '[') delta++;
            else if (c == ']') delta--;
        }
        return delta;
    }

    private IntegrationResult Write(Scan scan, string message)
    {
        var text = new StringBuilder();
        for (var i = 0; i < scan.Lines.Count; i++)
        {
            text.Append(scan.Lines[i]);
            if (i < scan.Lines.Count - 1 || scan.EndsWithNewline)
                text.Append(scan.Newline);
        }
        var backup = IntegrationFile.WriteWithBackup(ConfigPath, text.ToString(), _now());
        return new IntegrationResult(true, true, message, backup);
    }

    // ── API ─────────────────────────────────────────────────────

    public CodexIntegrationStatus GetStatus(string? cmuxExePath)
    {
        var scan = Read(out var exists, out var error);
        if (scan == null)
            return new CodexIntegrationStatus(CodexNotifyState.Unreadable, null, exists, error);
        if (scan.NotifyItems == null)
            return new CodexIntegrationStatus(CodexNotifyState.NotInstalled, null, exists);
        if (!IsCmuxNotify(scan.NotifyItems))
            return new CodexIntegrationStatus(CodexNotifyState.Custom, null, exists);
        if (cmuxExePath != null && !IntegrationFile.SamePath(scan.NotifyItems[0], cmuxExePath))
            return new CodexIntegrationStatus(CodexNotifyState.DifferentPath, scan.NotifyItems[0], exists);
        return new CodexIntegrationStatus(CodexNotifyState.Installed, null, exists);
    }

    /// <summary>Install or Repair cmux's notify line. Refuses (no write) when another notify program is set.</summary>
    public IntegrationResult Install(string cmuxExePath)
    {
        if (string.IsNullOrWhiteSpace(cmuxExePath))
            return IntegrationResult.Failed("cmux.exe wasn't found; install cmux first (scripts/install.ps1).");
        try
        {
            var scan = Read(out _, out var error);
            if (scan == null)
                return IntegrationResult.Failed(error!);
            var line = NotifyLine(cmuxExePath);
            if (scan.NotifyIndex >= 0)
            {
                if (!IsCmuxNotify(scan.NotifyItems!))
                    return IntegrationResult.Failed("Codex already has another notify program (it runs only one); nothing was changed.");
                if (scan.Lines[scan.NotifyIndex].Trim() == line)
                    return IntegrationResult.Unchanged("Codex notify is already installed");
                scan.Lines[scan.NotifyIndex] = line;
            }
            else
            {
                // Top-level keys must come before the first [table]; also keep the comments above that
                // table with it.
                var at = scan.FirstTableIndex >= 0 ? scan.FirstTableIndex : scan.Lines.Count;
                while (scan.FirstTableIndex >= 0 && at > 0 && (scan.Lines[at - 1].TrimStart().StartsWith('#') || scan.Lines[at - 1].Trim().Length == 0))
                    at--;
                scan.Lines.Insert(at, line);
                if (scan.FirstTableIndex >= 0 && scan.Lines[at + 1].Trim().Length > 0)
                    scan.Lines.Insert(at + 1, "");
            }
            return Write(scan, $"Codex notify installed for {IntegrationFile.NormalizeExePath(cmuxExePath)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return IntegrationResult.Failed($"Couldn't update {ConfigPath}: {ex.Message}");
        }
    }

    /// <summary>Removes cmux's notify line (only cmux's).</summary>
    public IntegrationResult Remove()
    {
        try
        {
            var scan = Read(out _, out var error);
            if (scan == null)
                return IntegrationResult.Failed(error!);
            if (scan.NotifyIndex < 0 || !IsCmuxNotify(scan.NotifyItems!))
                return IntegrationResult.Unchanged("No cmux notify to remove");
            scan.Lines.RemoveAt(scan.NotifyIndex);
            return Write(scan, "Codex notify removed");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return IntegrationResult.Failed($"Couldn't update {ConfigPath}: {ex.Message}");
        }
    }
}
