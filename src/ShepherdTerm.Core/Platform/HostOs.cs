namespace ShepherdTerm.Core.Platform;

/// <summary>The operating systems Shepherd Term distinguishes. Other Unixes are treated like Linux.</summary>
public enum OsKind
{
    Windows,
    MacOS,
    Linux,
}

/// <summary>
/// The OS this process runs on. Pure helpers take an <see cref="OsKind"/> parameter instead of
/// asking the runtime, so their Unix behaviour is testable on Windows (and vice versa).
/// </summary>
public static class HostOs
{
    public static OsKind Current { get; } =
        OperatingSystem.IsWindows() ? OsKind.Windows
        : OperatingSystem.IsMacOS() ? OsKind.MacOS
        : OsKind.Linux;

    public static bool IsUnix(this OsKind os) => os != OsKind.Windows;

    /// <summary>
    /// Joins path parts with the separator of <paramref name="os"/> (so a test on Windows can build
    /// a macOS path); on the host OS this is <see cref="Path.Combine(string[])"/>.
    /// </summary>
    public static string Join(OsKind os, params string[] parts)
    {
        if (os == Current || (os == OsKind.Windows) == (Current == OsKind.Windows))
            return Path.Combine(parts);
        var result = "";
        foreach (var part in parts)
        {
            if (string.IsNullOrEmpty(part))
                continue;
            if (os == OsKind.Windows)
                result = result.Length == 0 || part.StartsWith('\\') || (part.Length > 1 && part[1] == ':')
                    ? part
                    : result.TrimEnd('\\') + "\\" + part;
            else
                result = result.Length == 0 || part.StartsWith('/') ? part : result.TrimEnd('/') + "/" + part;
        }
        return result;
    }

    /// <summary>The PATH list separator of <paramref name="os"/>.</summary>
    public static char PathListSeparator(OsKind os) => os == OsKind.Windows ? ';' : ':';

    /// <summary>The executable file name of a program: <c>name.exe</c> on Windows, <c>name</c> elsewhere.</summary>
    public static string ExecutableName(string name, OsKind os) => os == OsKind.Windows ? name + ".exe" : name;

    /// <summary>
    /// <see cref="Path.GetFullPath(string)"/> when <paramref name="os"/> is the host's kind of OS;
    /// unchanged otherwise (a macOS path in a test on Windows must not become <c>C:\…</c>).
    /// </summary>
    public static string FullPath(OsKind os, string path) =>
        (os == OsKind.Windows) == (Current == OsKind.Windows) ? Path.GetFullPath(path) : path;
}
