using System.Text;

namespace ShepherdTerm.Core.Services;

public enum TeamsWebhookSource
{
    None,
    EnvFile,
    UserEnvironment,
    ProcessEnvironment,
    SecretStore,
}

/// <summary>Where the webhook URL came from. <see cref="ToString"/> never includes the URL.</summary>
public sealed record TeamsWebhookResolution(string? Url, TeamsWebhookSource Source)
{
    public string Description => Source switch
    {
        TeamsWebhookSource.EnvFile => $"Using {TeamsWebhookUrlResolver.VariableName} from sterm.env",
        TeamsWebhookSource.UserEnvironment => $"Using {TeamsWebhookUrlResolver.VariableName} from user environment",
        TeamsWebhookSource.ProcessEnvironment => $"Using {TeamsWebhookUrlResolver.VariableName} from process environment",
        TeamsWebhookSource.SecretStore => "Using the webhook URL saved in Shepherd Term settings (encrypted)",
        _ => "Not configured",
    };

    // Records print all members by default; make sure the URL can never leak via ToString().
    public override string ToString() => Description;
}

/// <summary>
/// Resolves the Teams webhook URL fresh on every call (no caching, so edits apply without a restart).
/// First match wins:
/// <list type="number">
/// <item><c>%LOCALAPPDATA%\ShepherdTerm\sterm.env</c> (dotenv) key <c>STERM_TEAMS_WEBHOOK_URL</c></item>
/// <item>User environment variable (read from the registry each time), then the process variable</item>
/// <item>URL saved via the Settings window (DPAPI secret store)</item>
/// </list>
/// </summary>
public sealed class TeamsWebhookUrlResolver
{
    public const string VariableName = "STERM_TEAMS_WEBHOOK_URL";
    /// <summary>The cmux-era name; still read (file and environment) after the new one.</summary>
    public const string LegacyVariableName = "CMUX_TEAMS_WEBHOOK_URL";

    public static string DefaultEnvFilePath { get; } =
        ShepherdTerm.Core.Config.ShepherdPaths.Combine("sterm.env");

    private readonly string? _envFilePath;
    private readonly Func<string, string?> _userEnvironment;
    private readonly Func<string, string?> _processEnvironment;
    private readonly Func<string?> _savedUrl;

    /// <param name="envFilePath">Path of the dotenv file (null = skip).</param>
    /// <param name="userEnvironment">User-scope env lookup (null = skip).</param>
    /// <param name="processEnvironment">Process-scope env lookup (null = skip).</param>
    /// <param name="savedUrl">Lowest-priority saved URL (null = skip).</param>
    public TeamsWebhookUrlResolver(
        string? envFilePath,
        Func<string, string?>? userEnvironment,
        Func<string, string?>? processEnvironment,
        Func<string?>? savedUrl)
    {
        _envFilePath = envFilePath;
        _userEnvironment = userEnvironment ?? (_ => null);
        _processEnvironment = processEnvironment ?? (_ => null);
        _savedUrl = savedUrl ?? (() => null);
    }

    /// <summary>Production resolver: real sterm.env, real environment, DPAPI secret store.</summary>
    public static TeamsWebhookUrlResolver CreateDefault() => new(
        DefaultEnvFilePath,
        name => Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User),
        name => Environment.GetEnvironmentVariable(name),
        () => SecretStoreService.GetSecret(TeamsNotificationService.WebhookSecretName));

    public TeamsWebhookResolution Resolve()
    {
        var fromFile = TryGet(() => ReadEnvFile(_envFilePath));
        if (fromFile != null) return new(fromFile, TeamsWebhookSource.EnvFile);

        var fromUser = TryGet(() => _userEnvironment(VariableName) ?? _userEnvironment(LegacyVariableName));
        if (fromUser != null) return new(fromUser, TeamsWebhookSource.UserEnvironment);

        var fromProcess = TryGet(() => _processEnvironment(VariableName) ?? _processEnvironment(LegacyVariableName));
        if (fromProcess != null) return new(fromProcess, TeamsWebhookSource.ProcessEnvironment);

        var saved = TryGet(_savedUrl);
        if (saved != null) return new(saved, TeamsWebhookSource.SecretStore);

        return new(null, TeamsWebhookSource.None);
    }

    /// <summary>
    /// The URL from the dotenv file: <c>STERM_TEAMS_WEBHOOK_URL</c>, else the cmux-era
    /// <c>CMUX_TEAMS_WEBHOOK_URL</c>; then the same keys in a <c>cmux.env</c> next to it (a data
    /// folder that was used by cmux and not migrated).
    /// </summary>
    private static string? ReadEnvFile(string? path)
    {
        var value = ReadEnvFileValue(path, VariableName) ?? ReadEnvFileValue(path, LegacyVariableName);
        if (value != null || string.IsNullOrWhiteSpace(path))
            return value;
        var legacyFile = Path.Combine(Path.GetDirectoryName(path) ?? "", ShepherdTerm.Core.Config.LegacyDataMigration.LegacyEnvFileName);
        return ReadEnvFileValue(legacyFile, VariableName) ?? ReadEnvFileValue(legacyFile, LegacyVariableName);
    }

    private static string? TryGet(Func<string?> getter)
    {
        try
        {
            var value = getter()?.Trim();
            return string.IsNullOrEmpty(value) ? null : value;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Reads one key from a dotenv file. Missing/unreadable file → null.</summary>
    public static string? ReadEnvFileValue(string? path, string key)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        string content;
        // Share with editors that may hold the file open.
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            content = reader.ReadToEnd();

        return ParseDotEnv(content).TryGetValue(key, out var value) ? value : null;
    }

    /// <summary>
    /// Minimal dotenv parser: <c>KEY=VALUE</c> per line, blank lines and <c>#</c> comments skipped,
    /// optional <c>export </c> prefix, split on the first <c>=</c> only (values may contain <c>= &amp; %</c>),
    /// whitespace trimmed, one pair of matching surrounding quotes removed. Later keys win.
    /// </summary>
    public static Dictionary<string, string> ParseDotEnv(string? content)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(content))
            return result;

        if (content[0] == (char)0xFEFF)
            content = content[1..];

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim().TrimEnd('\r').Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;

            if (line.StartsWith("export ", StringComparison.Ordinal))
                line = line["export ".Length..].TrimStart();

            var eq = line.IndexOf('=');
            if (eq <= 0)
                continue;

            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();

            if (value.Length >= 2
                && (value[0] == '"' || value[0] == '\'')
                && value[^1] == value[0])
            {
                value = value[1..^1];
            }

            if (key.Length > 0)
                result[key] = value;
        }

        return result;
    }
}
