using System.Text.RegularExpressions;

namespace ShepherdTerm.Core.Config;

/// <summary>
/// Which Shepherd Term instance this process belongs to: its data folder (<see cref="Home"/>) and its pipe
/// and mutex names. The default instance uses <c>%LOCALAPPDATA%\ShepherdTerm</c>, the app pipe
/// <c>sterm</c>, the daemon pipe <c>sterm-daemon</c> and the mutex <c>Global\StermDaemon</c>.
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

    /// <summary>The default instance's data folder: <c>%LOCALAPPDATA%\ShepherdTerm</c>.</summary>
    public static string DefaultHome => Path.Combine(LocalAppData, "ShepherdTerm");

    /// <summary>The cmux-era default data folder: <c>%LOCALAPPDATA%\cmux</c>.</summary>
    public static string LegacyDefaultHome => Path.Combine(LocalAppData, "cmux");

    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>
    /// The folder the cmux build of this instance used: <c>%LOCALAPPDATA%\cmux</c> for the default
    /// folder, <c>%LOCALAPPDATA%\cmux-&lt;name&gt;</c> for a named instance's default folder; null for
    /// a home given explicitly (<c>--home</c> / <c>STERM_HOME</c>: nothing to migrate).
    /// </summary>
    public string? LegacyHome =>
        SamePath(Home, DefaultHome) ? LegacyDefaultHome
        : Name != null && SamePath(Home, Path.Combine(LocalAppData, $"ShepherdTerm-{Name}")) ? Path.Combine(LocalAppData, $"cmux-{Name}")
        : null;

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>True for the normal, unnamed instance (default pipes and mutex).</summary>
    public bool IsDefaultInstance => Name == null;

    /// <summary>True when the data folder is <see cref="DefaultHome"/>.</summary>
    public bool IsDefaultHome => SamePath(Home, DefaultHome);

    /// <summary>The app's CLI pipe: <c>sterm</c> or <c>sterm-&lt;name&gt;</c>.</summary>
    public string AppPipeName => AppPipeNameFor(Name);

    /// <summary>The daemon's pipe: <c>sterm-daemon</c> or <c>sterm-daemon-&lt;name&gt;</c>.</summary>
    public string DaemonPipeName => Name == null ? DefaultDaemonPipeName : $"{DefaultDaemonPipeName}-{Name}";

    /// <summary>The daemon's single-instance mutex (one daemon per pipe).</summary>
    public string DaemonMutexName => DaemonMutexNameFor(DaemonPipeName);

    /// <summary>A path inside <see cref="Home"/>.</summary>
    public string PathFor(params string[] parts) => Path.Combine([Home, .. parts]);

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
    public static ShepherdInstance Resolve(IReadOnlyList<string> args, Func<string, string?> environment)
    {
        var options = ReadGlobalOptions(args);
        var name = Blank(options.Instance) ?? ReadVariable(environment, InstanceVariable);
        var home = Blank(options.Home) ?? ReadVariable(environment, HomeVariable);

        if (name != null && !IsValidName(name))
            throw new ArgumentException($"Invalid Shepherd Term instance name '{name}': use letters, digits, '.', '_' or '-' (max 40).");

        string resolvedHome;
        if (home != null)
            resolvedHome = Path.GetFullPath(Environment.ExpandEnvironmentVariables(home));
        else if (name != null)
            resolvedHome = Path.Combine(LocalAppData, $"ShepherdTerm-{name}");
        else
            resolvedHome = DefaultHome;
        return new ShepherdInstance(name, resolvedHome);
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
