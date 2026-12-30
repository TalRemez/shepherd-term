namespace ShepherdTerm.Core.Services.Integration;

/// <summary>
/// Finds the installed <c>sterm.exe</c> for agent hooks. A hook must keep working after the next
/// rebuild, so a dev build (<c>…\bin\Debug\…</c>) is only a last resort: hooks pointing into a build
/// folder break on <c>dotnet clean</c> or when the worktree goes away.
/// </summary>
public static class StermExeLocator
{
    public const string ExeName = "sterm.exe";

    /// <summary>The default install folder of scripts/install.ps1.</summary>
    public static string DefaultInstallDir(Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        var local = environment("LOCALAPPDATA");
        if (string.IsNullOrWhiteSpace(local))
            local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "Programs", "ShepherdTerm");
    }

    /// <summary>Is this a build output folder rather than an install?</summary>
    public static bool IsBuildOutput(string path)
    {
        var p = path.Replace('/', '\\');
        return p.Contains(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase)
            || p.Contains(@"\bin\Release\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// sterm.exe next to the running app (an install), else the default install folder, else the
    /// first one on PATH, else one next to the app even if it's a build. Null when none exists.
    /// </summary>
    public static string? Find(string? appDirectory = null, Func<string, string?>? environment = null, Func<string, bool>? fileExists = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        fileExists ??= File.Exists;
        appDirectory ??= AppContext.BaseDirectory;

        var beside = Path.Combine(appDirectory, ExeName);
        if (!IsBuildOutput(beside) && fileExists(beside))
            return Path.GetFullPath(beside);

        var installed = Path.Combine(DefaultInstallDir(environment), ExeName);
        if (fileExists(installed))
            return Path.GetFullPath(installed);

        foreach (var dir in (environment("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string candidate;
            try
            {
                candidate = Path.Combine(dir.Trim('"'), ExeName);
            }
            catch (ArgumentException)
            {
                continue;
            }
            if (!IsBuildOutput(candidate) && fileExists(candidate))
                return Path.GetFullPath(candidate);
        }

        return fileExists(beside) ? Path.GetFullPath(beside) : null;
    }
}
