using System.Text.RegularExpressions;

namespace Cmux.Core.Config;

/// <summary>
/// Which cmux instance this process belongs to: its data folder (<see cref="Home"/>) and its pipe
/// and mutex names. The default instance uses <c>%LOCALAPPDATA%\cmux</c>, the app pipe
/// <c>cmux</c>, the daemon pipe <c>cmux-daemon</c> and the mutex <c>Global\CmuxDaemon</c>.
/// <para>
/// A separate instance (demos, testing next to the real one) is selected with
/// <c>CMUX_INSTANCE=&lt;name&gt;</c> / <c>--instance &lt;name&gt;</c>: it suffixes the app pipe
/// (<c>cmux-&lt;name&gt;</c>), the daemon pipe (<c>cmux-daemon-&lt;name&gt;</c>) and the daemon mutex.
/// <c>CMUX_HOME</c> / <c>--home &lt;dir&gt;</c> moves the data folder (settings, session, layouts,
/// logs, state files, cmux.env). A named instance without a home gets its own folder
/// (<c>%LOCALAPPDATA%\cmux-&lt;name&gt;</c>), so two instances never share files.
/// </para>
/// Command-line options win over the environment. They are read from the options before the
/// first non-option argument (<c>cmuxw --instance demo</c>, <c>cmux --instance demo status</c>).
/// </summary>
public sealed partial record CmuxInstance(string? Name, string Home)
{
    public const string InstanceVariable = "CMUX_INSTANCE";
    public const string HomeVariable = "CMUX_HOME";
    /// <summary>Older name of the CLI's instance selector (pipe <c>cmux-&lt;tag&gt;</c>); still honoured.</summary>
    public const string PipeTagVariable = "CMUX_PIPE_TAG";
    public const string InstanceOption = "--instance";
    public const string HomeOption = "--home";

    public const string DefaultAppPipeName = "cmux";
    public const string DefaultDaemonPipeName = "cmux-daemon";
    public const string DefaultDaemonMutexName = @"Global\CmuxDaemon";

    /// <summary>The default instance's data folder: <c>%LOCALAPPDATA%\cmux</c>.</summary>
    public static string DefaultHome => Path.Combine(LocalAppData, "cmux");

    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>True for the normal, unnamed instance (default pipes and mutex).</summary>
    public bool IsDefaultInstance => Name == null;

    /// <summary>True when the data folder is <see cref="DefaultHome"/>.</summary>
    public bool IsDefaultHome => string.Equals(Path.TrimEndingDirectorySeparator(Home), Path.TrimEndingDirectorySeparator(DefaultHome), StringComparison.OrdinalIgnoreCase);

    /// <summary>The app's CLI pipe: <c>cmux</c> or <c>cmux-&lt;name&gt;</c>.</summary>
    public string AppPipeName => AppPipeNameFor(Name);

    /// <summary>The daemon's pipe: <c>cmux-daemon</c> or <c>cmux-daemon-&lt;name&gt;</c>.</summary>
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
    public static CmuxInstance Resolve(IReadOnlyList<string> args, Func<string, string?> environment)
    {
        var options = ReadGlobalOptions(args);
        var name = Blank(options.Instance) ?? Blank(environment(InstanceVariable));
        var home = Blank(options.Home) ?? Blank(environment(HomeVariable));

        if (name != null && !IsValidName(name))
            throw new ArgumentException($"Invalid cmux instance name '{name}': use letters, digits, '.', '_' or '-' (max 40).");

        string resolvedHome;
        if (home != null)
            resolvedHome = Path.GetFullPath(Environment.ExpandEnvironmentVariables(home));
        else if (name != null)
            resolvedHome = Path.Combine(LocalAppData, $"cmux-{name}");
        else
            resolvedHome = DefaultHome;
        return new CmuxInstance(name, resolvedHome);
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

    private static CmuxInstance? _current;

    /// <summary>
    /// This process's instance, resolved once from its command line and environment. Every default
    /// data path and pipe name goes through it (see <see cref="CmuxPaths"/>).
    /// </summary>
    public static CmuxInstance Current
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
    /// Variables for the shells of a separate instance, so <c>cmux.exe</c> run inside a pane talks
    /// to this instance; empty for the default one (nothing changes there).
    /// </summary>
    public IReadOnlyDictionary<string, string> ShellEnvironment()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Name != null)
        {
            env[InstanceVariable] = Name;
            env[PipeTagVariable] = Name;
        }
        if (!IsDefaultHome)
            env[HomeVariable] = Home;
        return env;
    }
}

/// <summary>Default data paths of this process's cmux instance (<see cref="CmuxInstance.Current"/>).</summary>
public static class CmuxPaths
{
    /// <summary><c>%LOCALAPPDATA%\cmux</c>, or the instance's <c>CMUX_HOME</c>.</summary>
    public static string Home => CmuxInstance.Current.Home;

    /// <summary>A path inside <see cref="Home"/>.</summary>
    public static string Combine(params string[] parts) => CmuxInstance.Current.PathFor(parts);
}
