using ShepherdTerm.Core.Platform;

namespace ShepherdTerm.Core.Services.Integration;

/// <summary>
/// Finds the installed <c>sterm.exe</c> (<c>sterm</c> on macOS/Linux) for agent hooks. A hook must keep
/// working after the next rebuild, so a dev build (<c>…\bin\Debug\…</c>) is only a last resort: hooks
/// pointing into a build folder break on <c>dotnet clean</c> or when the worktree goes away.
/// </summary>
public static class StermExeLocator
{
    /// <summary>The Windows file name (kept for callers that build hook commands for Windows).</summary>
    public const string ExeName = "sterm.exe";

    /// <summary><c>sterm.exe</c> on Windows, <c>sterm</c> elsewhere.</summary>
    public static string ExeNameFor(OsKind os) => HostOs.ExecutableName("sterm", os);

    /// <summary>The default install folder of scripts/install.ps1.</summary>
    public static string DefaultInstallDir(Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        var local = environment("LOCALAPPDATA");
        if (string.IsNullOrWhiteSpace(local))
            local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "Programs", "ShepherdTerm");
    }

    /// <summary>
    /// Where an install puts the CLI, in order. Windows: <c>%LOCALAPPDATA%\Programs\ShepherdTerm</c>.
    /// macOS: the app bundle in <c>/Applications</c> or <c>~/Applications</c> (<c>ShepherdTerm.app/Contents/MacOS</c>),
    /// then <c>/usr/local/bin</c> and <c>/opt/homebrew/bin</c>. Linux: <c>~/.local/bin</c>,
    /// <c>~/.local/share/ShepherdTerm/bin</c>, <c>/usr/local/bin</c>, <c>/opt/shepherdterm</c>.
    /// </summary>
    public static IReadOnlyList<string> InstallDirs(OsKind os, Func<string, string?> environment)
    {
        if (os == OsKind.Windows)
        {
            var local = environment("LOCALAPPDATA");
            if (string.IsNullOrWhiteSpace(local))
                local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return [HostOs.Join(os, local, "Programs", "ShepherdTerm")];
        }
        var home = environment("HOME") is { Length: > 0 } h ? h : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (os == OsKind.MacOS)
        {
            return
            [
                "/Applications/ShepherdTerm.app/Contents/MacOS",
                HostOs.Join(os, home, "Applications", "ShepherdTerm.app", "Contents", "MacOS"),
                "/usr/local/bin",
                "/opt/homebrew/bin",
            ];
        }
        return
        [
            HostOs.Join(os, home, ".local", "bin"),
            HostOs.Join(os, home, ".local", "share", "ShepherdTerm", "bin"),
            "/usr/local/bin",
            "/opt/shepherdterm",
        ];
    }

    /// <summary>Is this a build output folder rather than an install?</summary>
    public static bool IsBuildOutput(string path)
    {
        var p = path.Replace('/', '\\');
        return p.Contains(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase)
            || p.Contains(@"\bin\Release\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// sterm next to the running app (an install), else the default install folder(s), else the
    /// first one on PATH, else one next to the app even if it's a build. Null when none exists.
    /// </summary>
    public static string? Find(string? appDirectory = null, Func<string, string?>? environment = null, Func<string, bool>? fileExists = null)
        => Find(HostOs.Current, appDirectory, environment, fileExists);

    /// <summary><see cref="Find(string?, Func{string, string?}?, Func{string, bool}?)"/> for an injected OS (tests).</summary>
    public static string? Find(OsKind os, string? appDirectory = null, Func<string, string?>? environment = null, Func<string, bool>? fileExists = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        fileExists ??= File.Exists;
        appDirectory ??= AppContext.BaseDirectory;
        var exeName = ExeNameFor(os);

        var beside = HostOs.Join(os, appDirectory, exeName);
        if (!IsBuildOutput(beside) && fileExists(beside))
            return HostOs.FullPath(os, beside);

        foreach (var dir in InstallDirs(os, environment))
        {
            var installed = HostOs.Join(os, dir, exeName);
            if (fileExists(installed))
                return HostOs.FullPath(os, installed);
        }

        foreach (var dir in (environment("PATH") ?? "").Split(HostOs.PathListSeparator(os), StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string candidate;
            try
            {
                candidate = HostOs.Join(os, dir.Trim('"'), exeName);
            }
            catch (ArgumentException)
            {
                continue;
            }
            if (!IsBuildOutput(candidate) && fileExists(candidate))
                return HostOs.FullPath(os, candidate);
        }

        return fileExists(beside) ? HostOs.FullPath(os, beside) : null;
    }
}
