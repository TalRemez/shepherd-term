using System.Diagnostics;
using ShepherdTerm.Core.Platform;
using ShepherdTerm.Core.Terminal;

namespace ShepherdTerm.Core.Services;

/// <summary>How Ctrl+click on a file path opens it (setting <c>FileLinkOpener</c>).</summary>
public static class FileOpenerModes
{
    /// <summary>VS Code when <c>code</c> is on PATH, else the system default app.</summary>
    public const string Auto = "Auto";
    public const string VSCode = "VSCode";
    public const string Cursor = "Cursor";
    public const string System = "System";
    /// <summary><c>FileLinkCustomCommand</c> with {file} {line} {col}.</summary>
    public const string Custom = "Custom";

    public static IReadOnlyList<(string Mode, string Label)> All { get; } =
    [
        (Auto, "Auto (VS Code if installed, else default app)"),
        (VSCode, "VS Code"),
        (Cursor, "Cursor"),
        (System, "System default app"),
        (Custom, "Custom command"),
    ];
}

/// <summary>
/// A process to start for a file link: an executable plus an argument <b>list</b>. Text from the
/// terminal only ever becomes whole arguments (never a command string a shell would parse).
/// </summary>
public sealed record FileOpenCommand(string FileName, IReadOnlyList<string> Arguments, bool UseShellExecute)
{
    public ProcessStartInfo ToStartInfo()
    {
        var psi = new ProcessStartInfo(FileName) { UseShellExecute = UseShellExecute };
        foreach (var arg in Arguments)
            psi.ArgumentList.Add(arg);
        return psi;
    }
}

/// <summary>Builds <see cref="FileOpenCommand"/>s for the opener modes. Pure; PATH lookup is injectable.</summary>
public static class FileOpenerCommandBuilder
{
    // ShellExecute on these would run them instead of opening them: show them in Explorer instead.
    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".msi", ".msp",
        ".lnk", ".scr", ".hta", ".cpl", ".jar", ".reg", ".pif", ".url", ".appref-ms", ".application", ".msc", ".scf",
    };

    // macOS/Linux: files the default app would run rather than show: they are revealed in the folder instead.
    private static readonly HashSet<string> UnixExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".app", ".command", ".tool", ".sh", ".bash", ".zsh", ".fish", ".pkg", ".mpkg", ".dmg", ".terminal",
        ".workflow", ".scpt", ".jar", ".desktop", ".appimage", ".run", ".bin", ".deb", ".rpm",
    };

    /// <summary>The program that opens files with their default app: <c>open</c> on macOS, <c>xdg-open</c> on Linux.</summary>
    public static string UnixOpener(OsKind os) => os == OsKind.MacOS ? "/usr/bin/open" : "xdg-open";

    // cmd.exe re-parses the arguments of a batch file: never hand it terminal text containing these.
    private static readonly char[] CmdMetaCharacters = ['&', '|', '<', '>', '^', '%', '!', '"', '(', ')', '\r', '\n'];

    /// <summary>
    /// The command that opens <paramref name="target"/>; null when it must not be opened (a custom
    /// command or editor shim that is a batch file and the path contains cmd metacharacters).
    /// </summary>
    /// <param name="findOnPath">Finds an executable by name on PATH (".exe", ".cmd", ".bat"); default <see cref="FindOnPath"/>.</param>
    /// <param name="fileExists">For locating an editor's real executable next to its PATH shim.</param>
    /// <param name="os">The OS whose openers to use (default: this one); injectable for tests.</param>
    public static FileOpenCommand? Build(string? mode, string? customTemplate, FileLinkTarget target,
        Func<string, string?>? findOnPath = null, Func<string, bool>? fileExists = null, OsKind? os = null)
    {
        var kind = os ?? HostOs.Current;
        findOnPath ??= name => FindOnPath(name, kind);
        fileExists ??= File.Exists;

        if (target.IsDirectory)
            return kind == OsKind.Windows
                ? new FileOpenCommand("explorer.exe", [target.FullPath], false)
                : new FileOpenCommand(UnixOpener(kind), [target.FullPath], false);

        switch (mode ?? FileOpenerModes.Auto)
        {
            case FileOpenerModes.Custom when !string.IsNullOrWhiteSpace(customTemplate):
                return BuildCustom(customTemplate, target);
            case FileOpenerModes.Cursor:
                return BuildEditor("cursor", "Cursor.exe", target, findOnPath, fileExists, kind) ?? BuildSystem(target, kind);
            case FileOpenerModes.System:
                return BuildSystem(target, kind);
            case FileOpenerModes.VSCode:
            case FileOpenerModes.Auto:
            default:
                return BuildEditor("code", "Code.exe", target, findOnPath, fileExists, kind) ?? BuildSystem(target, kind);
        }
    }

    /// <summary>Opens with the file's associated app; executables are only selected in Explorer.</summary>
    public static FileOpenCommand BuildSystem(FileLinkTarget target) => BuildSystem(target, HostOs.Current);

    /// <summary>
    /// Opens with the file's associated app. Windows: ShellExecute, executables only selected in Explorer.
    /// macOS: <c>open file</c>, executables/installers/scripts revealed in Finder (<c>open -R</c>). Linux:
    /// <c>xdg-open file</c>, executables/scripts: <c>xdg-open</c> on their folder. Never through a shell.
    /// </summary>
    public static FileOpenCommand BuildSystem(FileLinkTarget target, OsKind os)
    {
        var extension = Path.GetExtension(target.FullPath);
        if (os == OsKind.Windows)
        {
            if (ExecutableExtensions.Contains(extension))
                return new FileOpenCommand("explorer.exe", ["/select,", target.FullPath], false);
            return new FileOpenCommand(target.FullPath, [], true);
        }

        var risky = UnixExecutableExtensions.Contains(extension) || ExecutableExtensions.Contains(extension);
        if (os == OsKind.MacOS)
            return new FileOpenCommand(UnixOpener(os), risky ? ["-R", target.FullPath] : [target.FullPath], false);
        if (risky)
        {
            var slash = target.FullPath.LastIndexOf('/');
            var folder = slash > 0 ? target.FullPath[..slash] : "/";
            return new FileOpenCommand(UnixOpener(os), [folder], false);
        }
        return new FileOpenCommand(UnixOpener(os), [target.FullPath], false);
    }

    /// <summary>VS Code / Cursor: <c>-g file:line:col</c>. Prefers the real .exe over the PATH .cmd shim.</summary>
    private static FileOpenCommand? BuildEditor(string name, string exeName, FileLinkTarget target,
        Func<string, string?> findOnPath, Func<string, bool> fileExists, OsKind os)
    {
        var found = findOnPath(name);
        // macOS: the editor's command-line tool often isn't on PATH ("Install 'code' command in
        // PATH" is a manual step), but it is inside the app bundle.
        if (string.IsNullOrEmpty(found) && os == OsKind.MacOS)
            found = MacAppBundleCli(name, fileExists, Environment.GetEnvironmentVariable("HOME"));
        if (string.IsNullOrEmpty(found))
            return null;

        var exe = found;
        if (os == OsKind.Windows && !found.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            // <install>\bin\code.cmd -> <install>\Code.exe; Cursor: <install>\resources\app\bin\cursor.cmd -> <install>\Cursor.exe
            var dir = Path.GetDirectoryName(found);
            for (int up = 0; up < 4 && !string.IsNullOrEmpty(dir); up++)
            {
                var candidate = Path.Combine(dir, exeName);
                if (fileExists(candidate))
                {
                    exe = candidate;
                    break;
                }
                dir = Path.GetDirectoryName(dir);
            }
        }

        var location = target.FullPath;
        if (target.Line is { } line)
            location += ":" + line + (target.Column is { } col ? ":" + col : "");
        string[] args = ["-g", location];
        return IsBatchFile(exe) && args.Any(HasCmdMeta) ? null : new FileOpenCommand(exe, args, false);
    }

    /// <summary>
    /// The CLI inside an installed macOS editor bundle (/Applications or ~/Applications):
    /// <c>Visual Studio Code.app/Contents/Resources/app/bin/code</c>, <c>Cursor.app/…/bin/cursor</c>; null when not installed.
    /// </summary>
    public static string? MacAppBundleCli(string name, Func<string, bool> fileExists, string? home)
    {
        string? bundle = name switch
        {
            "code" => "Visual Studio Code.app",
            "cursor" => "Cursor.app",
            _ => null,
        };
        if (bundle == null)
            return null;
        var roots = new List<string> { "/Applications" };
        if (!string.IsNullOrEmpty(home) && home.StartsWith('/'))
            roots.Add(home.TrimEnd('/') + "/Applications");
        return roots.Select(root => $"{root}/{bundle}/Contents/Resources/app/bin/{name}").FirstOrDefault(fileExists);
    }

    /// <summary>
    /// Custom template, e.g. <c>"C:\Program Files\Notepad++\notepad++.exe" -n{line} {file}</c>. The template is
    /// split into arguments first (double quotes group), then {file}, {line} and {col} are replaced
    /// inside each argument, so a path can never add arguments. The executable itself is never
    /// taken from the terminal text.
    /// </summary>
    public static FileOpenCommand? BuildCustom(string template, FileLinkTarget target)
    {
        var tokens = SplitTemplate(template);
        if (tokens.Count == 0 || tokens[0].Contains('{'))
            return null;

        var args = tokens.Skip(1).Select(t => t
            .Replace("{file}", target.FullPath, StringComparison.OrdinalIgnoreCase)
            .Replace("{line}", (target.Line ?? 1).ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{col}", (target.Column ?? 1).ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (!tokens.Skip(1).Any(t => t.Contains("{file}", StringComparison.OrdinalIgnoreCase)))
            args.Add(target.FullPath);

        return IsBatchFile(tokens[0]) && args.Any(HasCmdMeta) ? null : new FileOpenCommand(tokens[0], args, false);
    }

    /// <summary>Splits a command template into arguments; double quotes group (and are removed).</summary>
    public static List<string> SplitTemplate(string template)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        bool quoted = false, any = false;
        foreach (char c in template ?? "")
        {
            if (c == '"')
            {
                quoted = !quoted;
                any = true;
            }
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (any)
                    tokens.Add(current.ToString());
                current.Clear();
                any = false;
            }
            else
            {
                current.Append(c);
                any = true;
            }
        }
        if (any)
            tokens.Add(current.ToString());
        return tokens;
    }

    private static bool IsBatchFile(string fileName) =>
        fileName.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

    private static bool HasCmdMeta(string arg) => arg.IndexOfAny(CmdMetaCharacters) >= 0;

    /// <summary>First <c>name.exe</c>, <c>name.cmd</c> or <c>name.bat</c> on PATH (macOS/Linux: <c>name</c>), or null.</summary>
    public static string? FindOnPath(string name) => FindOnPath(name, HostOs.Current);

    private static string? FindOnPath(string name, OsKind os)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path))
            return null;
        string[] extensions = os == OsKind.Windows ? [".exe", ".cmd", ".bat"] : [""];
        foreach (var dir in path.Split(HostOs.PathListSeparator(os), StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var ext in extensions)
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim('"'), name + ext);
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch (ArgumentException)
                {
                    // Malformed PATH entry.
                }
            }
        }
        return null;
    }
}

/// <summary>Opens file links. The UI uses <see cref="ProcessFileLinkOpener"/>; tests substitute a fake.</summary>
public interface IFileLinkOpener
{
    /// <summary>Opens the target; returns an error message for the user, or null on success.</summary>
    string? Open(FileLinkTarget target);
}

/// <summary>Starts the configured opener process (<see cref="FileOpenerCommandBuilder"/>).</summary>
public sealed class ProcessFileLinkOpener(Func<(string? Mode, string? CustomTemplate)> settings) : IFileLinkOpener
{
    public string? Open(FileLinkTarget target)
    {
        var (mode, template) = settings();
        var command = FileOpenerCommandBuilder.Build(mode, template, target);
        if (command == null)
            return "Not opened: the path contains characters a batch-file opener could misread.";
        try
        {
            using var _ = Process.Start(command.ToStartInfo());
            return null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return $"Could not start {Path.GetFileName(command.FileName)}: {ex.Message}";
        }
    }
}
