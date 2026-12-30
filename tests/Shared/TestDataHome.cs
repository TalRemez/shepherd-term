#pragma warning disable CA2255 // ModuleInitializer in a test assembly is intentional
using System.IO;
using System.Runtime.CompilerServices;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.TestSupport;

/// <summary>
/// Points every default data path of the test process (<see cref="ShepherdPaths.Home"/>: settings,
/// session, layouts, logs, <c>daemon-debug.log</c>, …) at a fresh temp folder before any test code
/// runs. Without it, code that falls back to the default paths (TerminalSession/DaemonClient debug
/// logging, a settings save) wrote into the user's real <c>%LOCALAPPDATA%\ShepherdTerm</c>; a
/// <c>daemon-debug.log</c> left there once made the cmux → Shepherd Term migration skip a real
/// upgrade. Linked into both test projects (ShepherdTerm.Tests and ShepherdTerm.UiTests).
/// <para>
/// It sets <c>STERM_HOME</c> (and the cmux-era <c>CMUX_HOME</c>) in the test process's environment,
/// which <see cref="ShepherdInstance.Current"/> reads on first use; processes the tests start inherit
/// it. A home given explicitly has no legacy folder, so nothing is migrated from
/// <c>%LOCALAPPDATA%\cmux</c> either. The guard tests (<c>TestDataHomeTests</c>) fail if the
/// default folder is in use anyway.
/// </para>
/// </summary>
internal static class TestDataHome
{
    /// <summary>The temp folder this test process uses as its Shepherd Term data home.</summary>
    public static string Path { get; private set; } = "";

    [ModuleInitializer]
    internal static void Init()
    {
        var home = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sterm-test-home-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        Environment.SetEnvironmentVariable(ShepherdInstance.HomeVariable, home);
        Environment.SetEnvironmentVariable(ShepherdInstance.LegacyHomeVariable, home);
        Path = home;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(home, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        };
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> or inside it.</summary>
    public static bool IsSameOrUnder(string path, string folder)
    {
        var p = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
        var f = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(folder));
        return string.Equals(p, f, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(f + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
