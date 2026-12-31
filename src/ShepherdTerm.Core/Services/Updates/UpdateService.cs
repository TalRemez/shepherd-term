using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Core.Services.Updates;

public enum UpdateCheckStatus
{
    /// <summary>The latest release is not newer than the running version.</summary>
    UpToDate,
    /// <summary>A newer release exists (<see cref="UpdateCheckResult.Release"/>).</summary>
    UpdateAvailable,
    /// <summary>A newer release exists but the user skipped this version (automatic checks only).</summary>
    Skipped,
    /// <summary>The repository has no published release (404).</summary>
    NoRelease,
    /// <summary>GitHub's API rate limit was hit; no request until <see cref="UpdateCheckResult.RetryAfter"/>.</summary>
    RateLimited,
    /// <summary>Network error, timeout, bad JSON, invalid repository setting…</summary>
    Failed,
    /// <summary>Updates aren't available on this OS yet (macOS/Linux): nothing was checked.</summary>
    Unsupported,
}

public sealed record UpdateCheckResult(UpdateCheckStatus Status, ReleaseInfo? Release = null, string? Message = null, DateTimeOffset? RetryAfter = null);

/// <summary>
/// Asks GitHub for the latest release and compares it with the running version. Never throws and
/// never updates anything by itself: it only reports, the user decides. Automatic checks run 30 s
/// after startup and then every 4 h (<see cref="IsCheckDue"/>); a 403/429 rate-limit response
/// pauses checks until GitHub's reset time.
/// </summary>
public sealed partial class UpdateService
{
    public const string DefaultRepository = "TalRemez/shepherd-term";
    public static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(4);
    /// <summary>Back-off after a network error or a bad response.</summary>
    public static readonly TimeSpan FailureRetry = TimeSpan.FromHours(1);

    private readonly HttpClient _http;
    private readonly Func<ShepherdSettings> _settings;
    private readonly Func<DateTimeOffset> _clock;

    public SemVersion CurrentVersion { get; }
    public DateTimeOffset StartedAt { get; }
    public DateTimeOffset? LastCheck { get; private set; }
    /// <summary>No request before this time (rate limit or failure back-off).</summary>
    public DateTimeOffset? NotBefore { get; private set; }
    public UpdateCheckResult? LastResult { get; private set; }
    /// <summary>Per-request timeout (10 s).</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// False off Windows: releases ship only the win-x64 zip and the updater is a PowerShell script, so
    /// checks are a no-op there (<see cref="IsCheckDue"/> false, <see cref="CheckAsync"/> returns
    /// <see cref="UpdateCheckStatus.Unsupported"/> without a request). Settable for tests.
    /// </summary>
    public bool IsSupported { get; init; } = OperatingSystem.IsWindows();

    public UpdateService(HttpClient http, SemVersion currentVersion, Func<ShepherdSettings> settings, Func<DateTimeOffset>? clock = null)
    {
        _http = http;
        _settings = settings;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        CurrentVersion = currentVersion;
        StartedAt = _clock();
    }

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})/[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex RepositoryRegex();

    /// <summary>"owner/name" as GitHub allows it; anything else (URLs, paths, query strings) is rejected.</summary>
    public static bool IsValidRepository(string? repository) =>
        repository != null && RepositoryRegex().IsMatch(repository) && !repository.Contains("..", StringComparison.Ordinal);

    /// <summary>The repository before the rename. A settings.json carried over from cmux has it saved.</summary>
    public const string LegacyRepository = "TalRemez/cmux_windows";

    public static string EffectiveRepository(ShepherdSettings settings) =>
        string.IsNullOrWhiteSpace(settings.UpdateRepository)
        || string.Equals(settings.UpdateRepository.Trim(), LegacyRepository, StringComparison.OrdinalIgnoreCase)
            ? DefaultRepository
            : settings.UpdateRepository.Trim();

    public static Uri LatestReleaseUri(string repository) =>
        new($"https://api.github.com/repos/{repository}/releases/latest");

    /// <summary>True when an automatic check should run now.</summary>
    public bool IsCheckDue()
    {
        if (!IsSupported || !_settings().CheckForUpdatesAutomatically)
            return false;
        var now = _clock();
        if (now < StartedAt + StartupDelay)
            return false;
        if (NotBefore is { } nb && now < nb)
            return false;
        return LastCheck is not { } last || now >= last + CheckInterval;
    }

    /// <summary>
    /// Fetches the latest release. <paramref name="manual"/> (Help → Check for updates) also reports a
    /// skipped version as available; automatic checks report it as <see cref="UpdateCheckStatus.Skipped"/>.
    /// </summary>
    public async Task<UpdateCheckResult> CheckAsync(bool manual = false, CancellationToken cancellationToken = default)
    {
        var result = await CheckCoreAsync(manual, cancellationToken).ConfigureAwait(false);
        LastResult = result;
        return result;
    }

    private async Task<UpdateCheckResult> CheckCoreAsync(bool manual, CancellationToken cancellationToken)
    {
        if (!IsSupported)
            return new UpdateCheckResult(UpdateCheckStatus.Unsupported, Message: "Updates are only available on Windows for now.");

        var settings = _settings();
        var now = _clock();
        if (NotBefore is { } nb && now < nb && LastResult?.Status == UpdateCheckStatus.RateLimited)
            return new UpdateCheckResult(UpdateCheckStatus.RateLimited, Message: "GitHub rate limit reached; try again later.", RetryAfter: nb);

        var repository = EffectiveRepository(settings);
        if (!IsValidRepository(repository))
            return new UpdateCheckResult(UpdateCheckStatus.Failed, Message: $"Invalid update repository \"{repository}\" (expected owner/name).");

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseUri(repository));
            AddGitHubHeaders(request, CurrentVersion);

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);

            if (IsRateLimited(response, out var reset))
            {
                NotBefore = reset;
                return new UpdateCheckResult(UpdateCheckStatus.RateLimited, Message: "GitHub rate limit reached; try again later.", RetryAfter: reset);
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                LastCheck = now;
                NotBefore = null;
                return new UpdateCheckResult(UpdateCheckStatus.NoRelease, Message: $"{repository} has no published release yet.");
            }

            if (!response.IsSuccessStatusCode)
                return Fail(now, $"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase}.");

            var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            var release = ReleaseInfo.Parse(json);
            if (release == null)
                return Fail(now, "The release information from GitHub could not be read.");

            LastCheck = now;
            NotBefore = null;
            if (release.Version <= CurrentVersion)
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate, release);
            if (!manual && IsSkipped(settings, release.Version))
                return new UpdateCheckResult(UpdateCheckStatus.Skipped, release);
            return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, release);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Fail(now, $"GitHub did not answer within {RequestTimeout.TotalSeconds:0} seconds.");
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, Message: "Cancelled.");
        }
        catch (Exception ex)
        {
            return Fail(now, $"Could not reach GitHub ({ex.GetType().Name}).");
        }
    }

    private UpdateCheckResult Fail(DateTimeOffset now, string message)
    {
        NotBefore = now + FailureRetry;
        return new UpdateCheckResult(UpdateCheckStatus.Failed, Message: message);
    }

    public static bool IsSkipped(ShepherdSettings settings, SemVersion version) =>
        SemVersion.TryParse(settings.SkippedUpdateVersion, out var skipped) && skipped.Equals(version);

    /// <summary>Remembers "Skip this version" (the caller saves the settings).</summary>
    public static void Skip(ShepherdSettings settings, ReleaseInfo release) =>
        settings.SkippedUpdateVersion = release.Version.ToString();

    internal static void AddGitHubHeaders(HttpRequestMessage request, SemVersion version)
    {
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("shepherd-term", version.ToString()));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
    }

    /// <summary>
    /// GitHub signals rate limiting with 403 or 429 plus <c>x-ratelimit-remaining: 0</c> (primary
    /// limit, reset in <c>x-ratelimit-reset</c> epoch seconds) or <c>retry-after</c> (secondary limit).
    /// A 403 without those headers is treated as rate limiting too, for an hour: retrying sooner
    /// would not help.
    /// </summary>
    private bool IsRateLimited(HttpResponseMessage response, out DateTimeOffset reset)
    {
        var now = _clock();
        reset = now + FailureRetry;
        if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests))
            return false;

        if (response.Headers.RetryAfter is { } ra)
        {
            if (ra.Delta is { } delta) reset = now + delta;
            else if (ra.Date is { } date) reset = date;
        }
        else if (response.Headers.TryGetValues("x-ratelimit-reset", out var values)
                 && long.TryParse(values.FirstOrDefault(), out var epoch))
        {
            var at = DateTimeOffset.FromUnixTimeSeconds(epoch);
            reset = at > now ? at : now + TimeSpan.FromMinutes(1);
        }
        return true;
    }
}
