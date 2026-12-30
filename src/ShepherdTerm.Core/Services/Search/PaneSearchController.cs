using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace ShepherdTerm.Core.Services.Search;

/// <summary>Tunables of <see cref="PaneSearchController"/>.</summary>
public sealed record PaneSearchSettings
{
    /// <summary>Quiet time after the last query change before searching.</summary>
    public TimeSpan Debounce { get; init; } = TimeSpan.FromMilliseconds(200);
    /// <summary>Per-match regex timeout (catastrophic patterns stop the pane instead of hanging).</summary>
    public TimeSpan RegexTimeout { get; init; } = TimeSpan.FromMilliseconds(200);
    /// <summary>Most matches kept per pane (the newest).</summary>
    public int MaxHitsPerPane { get; init; } = 200;
}

/// <summary>Matches of one pane, as shown in the panel.</summary>
public sealed class SearchPaneGroup
{
    public required PaneSearchResult Result { get; init; }
    public string PaneId => Result.Target.PaneId;
    public string SurfaceName => Result.Target.SurfaceName;
    public string PaneName => Result.Target.PaneName;
    public IReadOnlyList<PaneSearchHit> Hits => Result.Hits;
    public int MatchCount => Result.Hits.Count;

    /// <summary>"Terminal 1 › claude  (12)" (+ "200+" when capped, "timed out" for a slow regex).</summary>
    public string Header
    {
        get
        {
            var count = Result.Truncated ? $"{MatchCount}+" : MatchCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var suffix = Result.TimedOut ? ", regex timed out" : "";
            return $"{SurfaceName} › {PaneName}  ({count}{suffix})";
        }
    }
}

/// <summary>Panes of one workspace with matches.</summary>
public sealed class SearchWorkspaceGroup : INotifyPropertyChanged
{
    public string WorkspaceId { get; init; } = "";
    public string WorkspaceName { get; init; } = "";
    public ObservableCollection<SearchPaneGroup> Panes { get; } = [];
    public int MatchCount => Panes.Sum(p => p.MatchCount);
    public string Header => $"{WorkspaceName}  ({MatchCount})";

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Add(SearchPaneGroup pane)
    {
        Panes.Add(pane);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MatchCount)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Header)));
    }
}

/// <summary>
/// "Search all panes": debounces query changes, cancels the previous search, copies each pane's
/// text (under its SyncRoot, via <see cref="PaneSearchTarget.CopyText"/>) and searches it on a
/// background thread, streaming per-pane results into <see cref="Groups"/> through
/// <paramref name="post"/> (the UI dispatcher in the app). UI-agnostic so it is unit-testable.
/// </summary>
public sealed class PaneSearchController : INotifyPropertyChanged, IDisposable
{
    private readonly Func<IReadOnlyList<PaneSearchTarget>> _targets;
    private readonly IPaneSearchNavigator _navigator;
    private readonly Action<Action> _post;
    private readonly PaneSearchSettings _settings;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private int _generation;
    private string _query = "";
    private bool _caseSensitive;
    private bool _useRegex;
    private int _totalMatches;
    private string _status = "";
    private bool _isSearching;

    public PaneSearchController(
        Func<IReadOnlyList<PaneSearchTarget>> targets,
        IPaneSearchNavigator navigator,
        Action<Action> post,
        PaneSearchSettings? settings = null)
    {
        _targets = targets;
        _navigator = navigator;
        _post = post;
        _settings = settings ?? new PaneSearchSettings();
    }

    public ObservableCollection<SearchWorkspaceGroup> Groups { get; } = [];

    /// <summary>The running (or last) search, for tests and callers that want to await it.</summary>
    public Task Current { get; private set; } = Task.CompletedTask;

    /// <summary>Raised (through the post callback) for every pane with matches, as it arrives.</summary>
    public event Action<PaneSearchResult>? ResultAdded;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Query
    {
        get => _query;
        set { if (Set(ref _query, value ?? "")) Schedule(); }
    }

    public bool CaseSensitive
    {
        get => _caseSensitive;
        set { if (Set(ref _caseSensitive, value)) Schedule(); }
    }

    public bool UseRegex
    {
        get => _useRegex;
        set { if (Set(ref _useRegex, value)) Schedule(); }
    }

    public int TotalMatches
    {
        get => _totalMatches;
        private set => Set(ref _totalMatches, value);
    }

    /// <summary>"12 matches in 3 panes", "Searching…", "Invalid regex: …", "".</summary>
    public string Status
    {
        get => _status;
        private set => Set(ref _status, value);
    }

    public bool IsSearching
    {
        get => _isSearching;
        private set => Set(ref _isSearching, value);
    }

    /// <summary>Selects the hit's pane, scrolls to the line and highlights the match.</summary>
    public void Navigate(PaneSearchHit hit) => _navigator.NavigateTo(hit);

    /// <summary>Re-runs the current query (e.g. when the panel is reopened).</summary>
    public void Refresh() => Schedule();

    /// <summary>Stops a running search and clears the results.</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            _generation++;
            _cts?.Cancel();
            _cts = null;
        }
        Groups.Clear();
        TotalMatches = 0;
        IsSearching = false;
        Status = "";
    }

    private void Schedule()
    {
        CancellationTokenSource cts;
        int generation;
        lock (_gate)
        {
            _cts?.Cancel();
            _cts = cts = new CancellationTokenSource();
            generation = ++_generation;
        }

        var options = new PaneSearchOptions(_query, _caseSensitive, _useRegex);
        if (string.IsNullOrEmpty(options.Query))
        {
            Groups.Clear();
            TotalMatches = 0;
            IsSearching = false;
            Status = "";
            Current = Task.CompletedTask;
            return;
        }

        var regex = PaneTextSearcher.BuildRegex(options, _settings.RegexTimeout, out var error);
        if (regex == null)
        {
            Groups.Clear();
            TotalMatches = 0;
            IsSearching = false;
            Status = "Invalid regex: " + error;
            Current = Task.CompletedTask;
            return;
        }

        // Collected on the caller's (UI) thread: the view models aren't thread-safe.
        var targets = _targets();
        IsSearching = true;
        Status = "Searching…";
        var token = cts.Token;
        Current = Task.Run(async () =>
        {
            await Task.Delay(_settings.Debounce, token).ConfigureAwait(false);
            Post(generation, () => { Groups.Clear(); TotalMatches = 0; });

            int panes = 0, timedOut = 0;
            foreach (var target in targets)
            {
                token.ThrowIfCancellationRequested();
                ShepherdTerm.Core.Terminal.BufferTextCopy? text;
                try { text = target.CopyText(); }
                catch (ObjectDisposedException) { continue; } // pane closed meanwhile
                if (text == null)
                    continue;
                var result = PaneTextSearcher.Search(target, text, regex, _settings.MaxHitsPerPane, token);
                if (result.TimedOut)
                    timedOut++;
                if (result.Hits.Count == 0)
                    continue;
                panes++;
                Post(generation, () => AddResult(result));
            }

            int paneCount = panes, timeouts = timedOut;
            Post(generation, () =>
            {
                IsSearching = false;
                Status = Summary(TotalMatches, paneCount, timeouts);
            });
        }, token).ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void Post(int generation, Action action)
    {
        _post(() =>
        {
            lock (_gate)
            {
                if (generation != _generation)
                    return;
                action();
            }
        });
    }

    private void AddResult(PaneSearchResult result)
    {
        var target = result.Target;
        var group = Groups.FirstOrDefault(g => g.WorkspaceId == target.WorkspaceId);
        if (group == null)
        {
            group = new SearchWorkspaceGroup { WorkspaceId = target.WorkspaceId, WorkspaceName = target.WorkspaceName };
            Groups.Add(group);
        }
        group.Add(new SearchPaneGroup { Result = result });
        TotalMatches += result.Hits.Count;
        ResultAdded?.Invoke(result);
    }

    public static string Summary(int matches, int panes, int timedOut = 0)
    {
        var text = matches == 0
            ? "No matches"
            : $"{matches} match{(matches == 1 ? "" : "es")} in {panes} pane{(panes == 1 ? "" : "s")}";
        if (timedOut > 0)
            text += $" (regex timed out in {timedOut} pane{(timedOut == 1 ? "" : "s")})";
        return text;
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _generation++;
            _cts?.Cancel();
            _cts = null;
        }
    }
}
