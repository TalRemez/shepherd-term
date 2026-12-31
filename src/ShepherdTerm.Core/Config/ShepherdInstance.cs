using System.Text.RegularExpressions;
using ShepherdTerm.Core.Platform;

namespace ShepherdTerm.Core.Config;

/// <summary>
/// Which Shepherd Term instance this process belongs to: its data folder (<see cref="Home"/>) and its pipe
/// and mutex names. The default instance uses <c>%LOCALAPPDATA%\ShepherdTerm</c>, the app pipe
/// <c>sterm</c>, the daemon pipe <c>sterm-daemon</c> and the mutex <c>Global\StermDaemon</c>.
/// On macOS the data folder is <c>~/Library/Application Support/ShepherdTerm</c>, on Linux
/// <c>$XDG_DATA_HOME/ShepherdTerm</c> (default <c>~/.local/share/ShepherdTerm</c>): the folder .NET
/// reports as <see cref="Environment.SpecialFolder.LocalApplicationData"/> there.
/// <para>
/// A separate instance (demos, testing next to the real one) is selected with
/// <c>STERM_INSTANCE=&lt;name&gt;</c> / <c>--instance &lt;name&gt;</c>: it suffixes the app pipe
/// (<c>sterm-&lt;name&gt;</c>), the daemon pipe (<c>sterm-daemon-&lt;name&gt;</c>) and the daemon mutex.
/// <c>STERM_HOME</c> / <c>--home &lt;dir&gt;</c> moves the data folder (settings, session, layouts,
/// logs, state files, sterm.env). A named instance without a home gets its own folder
/// (<c>%LOCALAPPDATA%\ShepherdTerm-&lt;name&gt;</c>), so two instances never share files.
/// </para>
/// <para>
/// Formerly cmux: the legacy <c>CMUX_INSTANCE</c> / <c>CMUX_HOME</c> / <c>CMUX_PIPE_TAG</c> are read
/// when the <c>STERM_*</c> variable is unset, and <see cref="LegacyHome"/> is the cmux-era folder
/// that <see cref="LegacyDataMigration"/> copies from on first run.
/// </para>
/// Command-line options win over the environment. They are read from the options before the
/// first non-option argument (<c>ShepherdTerm --instance demo</c>, <c>sterm --instance demo status</c>).
/// </summary>
public sealed partial record ShepherdInstance(string? Name, string Home)
{
    public const string InstanceVariable = "STERM_INSTANCE";
    public const string HomeVariable = "STERM_HOME";
    /// <summary>Older name of the CLI's instance selector (pipe <c>sterm-&lt;tag&gt;</c>); still honoured.</summary>
    public const string PipeTagVariable = "STERM_PIPE_TAG";
    /// <summary>The cmux-era names: read when the <c>STERM_*</c> one is unset, and still set in pane shells.</summary>
    public const string LegacyInstanceVariable = "CMUX_INSTANCE";
    public const string LegacyHomeVariable = "CMUX_HOME";
    public const string LegacyPipeTagVariable = "CMUX_PIPE_TAG";
    /// <summary>The cmux-era app pipe. The default instance also serves it, for old <c>cmux.exe</c> hooks.</summary>
    public const string LegacyAppPipeName = "cmux";
    public const string InstanceOption = "--instance";
    public const string HomeOption = "--home";

    public const string DefaultAppPipeName = "sterm";
    public const string DefaultDaemonPipeName = "sterm-daemon";
    public const string DefaultDaemonMutexName = @"Global\StermDaemon";

    /// <summary>The default instance's data folder: <c>%LOCALAPPDATA%\ShepherdTerm</c> (see the class for macOS/Linux).</summary>
    public static string DefaultHome => Path.Combine(LocalAppData, "ShepherdTerm");

    /// <summary>The cmux-era default data folder: <c>%LOCALAPPDATA%\cmux</c> (Windows only; there was no cmux elsewhere).</summary>
    public static string LegacyDefaultHome => Path.Combine(LocalAppData, "cmux");

    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>The OS this instance was resolved for: the host's, or an injected one in tests.</summary>
    public OsKind Os { get; init; } = HostOs.Current;

    /// <summary>The folder that holds the default data folders (<c>%LOCALAPPDATA%</c>, <c>~/Library/Application Support</c>, <c>~/.local/share</c>).</summary>
    public string DataRoot { get; init; } = LocalAppData;

    private string InstanceDefaultHome => HostOs.Join(Os, DataRoot, "ShepherdTerm");

    /// <summary>
    /// The folder the cmux build of this instance used: <c>%LOCALAPPDATA%\cmux</c> for the default
    /// folder, <c>%LOCALAPPDATA%\cmux-&lt;name&gt;</c> for a named instance's default folder; null for
    /// a home given explicitly (<c>--home</c> / <c>STERM_HOME</c>: nothing to migrate), and always null
    /// off Windows (cmux only ever shipped for Windows).
    /// </summary>
    public string? LegacyHome =>
        Os != OsKind.Windows ? null
        : SamePath(Home, InstanceDefaultHome) ? HostOs.Join(Os, DataRoot, "cmux")
        : Name != null && SamePath(Home, HostOs.Join(Os, DataRoot, $"ShepherdTerm-{Name}")) ? HostOs.Join(Os, DataRoot, $"cmux-{Name}")
        : null;

    // Windows and macOS file systems are case-insensitive by default, Linux's aren't.
    private bool SamePath(string a, string b) =>
        string.Equals(TrimEnd(a), TrimEnd(b), Os == OsKind.Linux ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    private string TrimEnd(string path) =>
        (Os == OsKind.Windows) == OperatingSystem.IsWindows() ? Path.TrimEndingDirectorySeparator(path)
        : path.Length > 1 ? path.TrimEnd('/', '\\') : path;

    /// <summary>True for the normal, unnamed instance (default pipes and mutex).</summary>
    public bool IsDefaultInstance => Name == null;

    /// <summary>True when the data folder is the default one (<see cref="DefaultHome"/> for the host).</summary>
    public bool IsDefaultHome => SamePath(Home, InstanceDefaultHome);

    /// <summary>The app's CLI pipe: <c>sterm</c> or <c>sterm-&lt;name&gt;</c>.</summary>
    public string AppPipeName => AppPipeNameFor(Name);

    /// <summary>The daemon's pipe: <c>sterm-daemon</c> or <c>sterm-daemon-&lt;name&gt;</c>.</summary>
    public string DaemonPipeName => Name == null ? DefaultDaemonPipeName : $"{DefaultDaemonPipeName}-{Name}";

    /// <summary>The daemon's single-instance mutex (one daemon per pipe).</summary>
    public string DaemonMutexName => DaemonMutexNameFor(DaemonPipeName);

    /// <summary>A path inside <see cref="Home"/>.</summary>
    public string PathFor(params string[] parts) => HostOs.Join(Os, [Home, .. parts]);

    public static string AppPipeNameFor(string? tag) => string.IsNullOrEmpty(tag) ? DefaultAppPipeName : $"{DefaultAppPipeName}-{tag}";

    /// <summary>Mutex for a daemon pipe; the default pipe keeps the historical name.</summary>
    public static string DaemonMutexNameFor(string daemonPipeName) =>
        daemonPipeName == DefaultDaemonPipeName ? DefaultDaemonMutexName : $@"{DefaultDaemonMutexName}-{daemonPipeName}";

    /// <summary>Letters, digits, '.', '_' and '-' (it ends up in pipe, mutex and folder names).</summary>
    public static bool IsValidName(string? name) => name != null && ValidName().IsMatch(name);

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,39}$")]
    private static partial Regex ValidName();

    /// <summary>
    /// Resolves the instance from leading command-line options and the environment. Throws
    /// <see cref="ArgumentException"/> for an invalid instance name: silently falling back to the
    /// default instance would make a "separate" instance talk to the real one.
    /// </summary>
    public static ShepherdInstance Resolve(IReadOnlyList<string> args, Func<string, string?> environment) =>
        Resolve(args, environment, HostOs.Current, LocalAppData);

    /// <summary>
    /// <see cref="Resolve(IReadOnlyList{string}, Func{string, string?})"/> for an injected OS, with the data
    /// root taken from <paramref name="environment"/> only (<see cref="DataRootFor"/>), so the macOS and
    /// Linux layouts are testable on Windows.
    /// </summary>
    public static ShepherdInstance Resolve(IReadOnlyList<string> args, Func<string, string?> environment, OsKind os) =>
        Resolve(args, environment, os, DataRootFor(os, environment));

    /// <summary>
    /// The default data root of <paramref name="os"/> from environment variables: Windows
    /// <c>%LOCALAPPDATA%</c>; macOS <c>$HOME/Library/Application Support</c>; Linux <c>$XDG_DATA_HOME</c>
    /// when it is an absolute path, else <c>$HOME/.local/share</c> (the XDG base directory rules .NET
    /// follows for <see cref="Environment.SpecialFolder.LocalApplicationData"/>).
    /// </summary>
    public static string DataRootFor(OsKind os, Func<string, string?> environment)
    {
        if (os == OsKind.Windows)
            return Blank(environment("LOCALAPPDATA")) ?? "";
        var home = Blank(environment("HOME")) ?? "/";
        if (os == OsKind.MacOS)
            return HostOs.Join(os, home, "Library", "Application Support");
        var xdg = Blank(environment("XDG_DATA_HOME"));
        return xdg != null && xdg.StartsWith('/') ? xdg : HostOs.Join(os, home, ".local", "share");
    }

    private static ShepherdInstance Resolve(IReadOnlyList<string> args, Func<string, string?> environment, OsKind os, string dataRoot)
    {
        var options = ReadGlobalOptions(args);
        var name = Blank(options.Instance) ?? ReadVariable(environment, InstanceVariable);
        var home = Blank(options.Home) ?? ReadVariable(environment, HomeVariable);

        if (name != null && !IsValidName(name))
            throw new ArgumentException($"Invalid Shepherd Term instance name '{name}': use letters, digits, '.', '_' or '-' (max 40).");

        string resolvedHome;
        if (home != null)
            resolvedHome = HostOs.FullPath(os, ExpandHome(Environment.ExpandEnvironmentVariables(home), os, environment));
        else if (name != null)
            resolvedHome = HostOs.Join(os, dataRoot, $"ShepherdTerm-{name}");
        else
            resolvedHome = HostOs.Join(os, dataRoot, "ShepherdTerm");
        return new ShepherdInstance(name, resolvedHome) { Os = os, DataRoot = dataRoot };
    }

    /// <summary>macOS/Linux: a leading <c>~/</c> in <c>--home</c> / <c>STERM_HOME</c> means <c>$HOME/</c> (no shell expanded it).</summary>
    private static string ExpandHome(string path, OsKind os, Func<string, string?> environment)
    {
        if (os == OsKind.Windows || !(path == "~" || path.StartsWith("~/", StringComparison.Ordinal)))
            return path;
        var userHome = Blank(environment("HOME")) ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return path == "~" ? userHome : HostOs.Join(os, userHome, path[2..]);
    }

    /// <summary>
    /// The <c>--instance</c> / <c>--home</c> values among the leading options (before the first
    /// argument that isn't an option or an option's value), plus the arguments without them.
    /// </summary>
    public static (string? Instance, string? Home, string[] Remaining) ReadGlobalOptions(IReadOnlyList<string> args)
    {
        string? instance = null, home = null;
        var rest = new List<string>(args.Count);
        var i = 0;
        for (; i < args.Count; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
                break;
            var hasValue = i + 1 < args.Count;
            if (string.Equals(arg, InstanceOption, StringComparison.OrdinalIgnoreCase) && hasValue)
                instance = args[++i];
            else if (string.Equals(arg, HomeOption, StringComparison.OrdinalIgnoreCase) && hasValue)
                home = args[++i];
            else
            {
                rest.Add(arg);
                // "--pipe name": keep the value with its option.
                if (hasValue && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    rest.Add(args[++i]);
            }
        }
        for (; i < args.Count; i++)
            rest.Add(args[i]);
        return (instance, home, rest.ToArray());
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static ShepherdInstance? _current;

    /// <summary>
    /// This process's instance, resolved once from its command line and environment. Every default
    /// data path and pipe name goes through it (see <see cref="ShepherdPaths"/>).
    /// </summary>
    public static ShepherdInstance Current
    {
        get
        {
            var current = Volatile.Read(ref _current);
            if (current != null)
                return current;
            var resolved = Resolve(Environment.GetCommandLineArgs().Skip(1).ToArray(), Environment.GetEnvironmentVariable);
            return Interlocked.CompareExchange(ref _current, resolved, null) ?? resolved;
        }
    }

    /// <summary>
    /// Variables for the shells of a separate instance, so <c>sterm.exe</c> run inside a pane talks
    /// to this instance; empty for the default one (nothing changes there). The cmux-era
    /// <c>CMUX_*</c> names are set too (for one release), so scripts written for cmux keep working.
    /// </summary>
    public IReadOnlyDictionary<string, string> ShellEnvironment()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Name != null)
        {
            env[InstanceVariable] = env[LegacyInstanceVariable] = Name;
            env[PipeTagVariable] = env[LegacyPipeTagVariable] = Name;
        }
        if (!IsDefaultHome)
            env[HomeVariable] = env[LegacyHomeVariable] = Home;
        return env;
    }

    /// <summary>
    /// Reads a <c>STERM_*</c> variable, falling back to its cmux-era <c>CMUX_*</c> name. Blank = unset.
    /// </summary>
    public static string? ReadVariable(Func<string, string?> environment, string name) =>
        Blank(environment(name)) ?? (name == LegacyVariableName(name) ? null : Blank(environment(LegacyVariableName(name))));

    /// <summary>An environment lookup where every <c>STERM_*</c> name falls back to its <c>CMUX_*</c> name.</summary>
    public static Func<string, string?> WithLegacyFallback(Func<string, string?> environment) =>
        name => ReadVariable(environment, name);

    /// <summary><c>STERM_X</c> → <c>CMUX_X</c> (other names unchanged).</summary>
    public static string LegacyVariableName(string name) =>
        name.StartsWith("STERM_", StringComparison.Ordinal) ? "CMUX_" + name["STERM_".Length..] : name;
}

/// <summary>Default data paths of this process's Shepherd Term instance (<see cref="ShepherdInstance.Current"/>).</summary>
public static class ShepherdPaths
{
    /// <summary><c>%LOCALAPPDATA%\ShepherdTerm</c>, or the instance's <c>STERM_HOME</c>.</summary>
    public static string Home => ShepherdInstance.Current.Home;

    /// <summary>
    /// First run after the rename: copies the cmux-era data folder into <see cref="Home"/> when
    /// <see cref="Home"/> doesn't exist yet or holds only logs (no migration marker, no settings,
    /// session, layouts or pane agents; <see cref="LegacyDataMigration.NeedsMigration"/>). Cheap when there's
    /// nothing to do; the app, the daemon and the CLI call it before they touch the data folder.
    /// Never throws.
    /// </summary>
    public static LegacyMigrationResult EnsureMigrated()
    {
        try
        {
            var instance = ShepherdInstance.Current;
            return instance.LegacyHome is { } legacy
                ? LegacyDataMigration.Migrate(legacy, instance.Home)
                : LegacyMigrationResult.NothingToDo;
        }
        catch (Exception ex)
        {
            return LegacyMigrationResult.Failed(ex.Message);
        }
    }

    /// <summary>A path inside <see cref="Home"/>.</summary>
    public static string Combine(params string[] parts) => ShepherdInstance.Current.PathFor(parts);
}
