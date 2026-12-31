using System.Text.Json;
using ShepherdTerm.Core.Models;

namespace ShepherdTerm.Core.Services;

/// <summary>
/// Manages command snippets with JSON persistence to <c>%LOCALAPPDATA%/ShepherdTerm/snippets.json</c>
/// (or <c>snippets.json</c> in a caller-supplied directory).
/// Seeds useful defaults on first use.
/// </summary>
public class SnippetService
{
    private static readonly string DefaultDataDir = ShepherdTerm.Core.Config.ShepherdPaths.Home;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly string _dataDir;
    private readonly string _filePath;
    private readonly List<Snippet> _snippets = [];
    private readonly object _lock = new();
    // Serializes file writes so concurrent mutations never race on the temp file.
    private readonly object _saveLock = new();

    public IReadOnlyList<Snippet> All
    {
        get { lock (_lock) return _snippets.ToList().AsReadOnly(); }
    }

    public event Action? SnippetsChanged;

    /// <summary>Path of the backing JSON file.</summary>
    public string FilePath => _filePath;

    public SnippetService() : this(DefaultDataDir)
    {
    }

    /// <summary>
    /// Creates a service that stores <c>snippets.json</c> under <paramref name="dataDirectory"/>
    /// instead of %LOCALAPPDATA%\ShepherdTerm (used by tests).
    /// </summary>
    public SnippetService(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _dataDir = dataDirectory;
        _filePath = Path.Combine(dataDirectory, "snippets.json");
        Load();
    }

    public void Add(Snippet snippet)
    {
        ArgumentNullException.ThrowIfNull(snippet);
        Normalize(snippet);
        lock (_lock)
        {
            _snippets.Add(snippet);
        }
        Save();
        SnippetsChanged?.Invoke();
    }

    public void Update(Snippet snippet)
    {
        ArgumentNullException.ThrowIfNull(snippet);
        Normalize(snippet);
        lock (_lock)
        {
            var index = _snippets.FindIndex(s => s.Id == snippet.Id);
            if (index < 0) return;

            snippet.UpdatedAt = DateTime.UtcNow;
            _snippets[index] = snippet;
        }
        Save();
        SnippetsChanged?.Invoke();
    }

    public void Delete(string id)
    {
        lock (_lock)
        {
            _snippets.RemoveAll(s => s.Id == id);
        }
        Save();
        SnippetsChanged?.Invoke();
    }

    public void IncrementUseCount(string id)
    {
        lock (_lock)
        {
            var snippet = _snippets.Find(s => s.Id == id);
            if (snippet is null) return;

            snippet.UseCount++;
            snippet.UpdatedAt = DateTime.UtcNow;
        }
        Save();
        SnippetsChanged?.Invoke();
    }

    /// <summary>
    /// Searches snippets by name, content, category, tags, and description.
    /// Returns results sorted by favorite status (descending) then use count (descending).
    /// </summary>
    public List<Snippet> Search(string query)
    {
        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return _snippets
                    .OrderByDescending(s => s.IsFavorite)
                    .ThenByDescending(s => s.UseCount)
                    .ToList();
            }

            var q = query.Trim();
            return _snippets
                .Where(s =>
                    s.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    s.Content.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    s.Category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    s.Tags.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase)) ||
                    (s.Description?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false))
                .OrderByDescending(s => s.IsFavorite)
                .ThenByDescending(s => s.UseCount)
                .ToList();
        }
    }

    /// <summary>
    /// Returns distinct category names, sorted alphabetically.
    /// </summary>
    public List<string> GetCategories()
    {
        lock (_lock)
        {
            return _snippets
                .Select(s => s.Category)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    private void Load()
    {
        string json;
        try
        {
            if (!File.Exists(_filePath))
            {
                lock (_lock) SeedDefaults();
                Save();
                return;
            }

            json = File.ReadAllText(_filePath);
        }
        catch
        {
            // Unreadable (locked / permissions): run with defaults but never overwrite the file.
            lock (_lock) SeedDefaults();
            return;
        }

        List<Snippet?>? loaded;
        try
        {
            loaded = string.IsNullOrWhiteSpace(json)
                ? null
                : JsonSerializer.Deserialize<List<Snippet?>>(json, JsonOptions);
        }
        catch
        {
            loaded = null;
        }

        if (loaded == null)
        {
            // Corrupt or empty file: keep a copy of what was there before re-seeding, so user
            // snippets can be recovered by hand instead of being silently destroyed.
            if (!string.IsNullOrWhiteSpace(json))
                BackupCorruptFile();
            lock (_lock)
            {
                _snippets.Clear();
                SeedDefaults();
            }
            Save();
            return;
        }

        // A valid (possibly empty) list is the user's data: an empty list means the user deleted
        // every snippet, so the defaults must not come back.
        lock (_lock)
        {
            foreach (var snippet in loaded)
            {
                if (snippet == null)
                    continue;
                Normalize(snippet);
                _snippets.Add(snippet);
            }
        }
    }

    private static void Normalize(Snippet snippet)
    {
        if (string.IsNullOrWhiteSpace(snippet.Id))
            snippet.Id = Guid.NewGuid().ToString();
        snippet.Name ??= "";
        snippet.Content ??= "";
        snippet.Category = string.IsNullOrWhiteSpace(snippet.Category) ? "General" : snippet.Category;
        snippet.Tags = snippet.Tags?.Where(t => t != null).ToList() ?? [];
    }

    private void BackupCorruptFile()
    {
        try
        {
            File.Copy(_filePath, $"{_filePath}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss-fff}", overwrite: true);
        }
        catch
        {
            // Best effort.
        }
    }

    private void Save()
    {
        // Snapshot inside the save lock: with the snapshot taken first, a thread holding an older
        // snapshot could write after a thread with a newer one and leave stale data on disk
        // (SnippetServiceTests.ConcurrentMutations_AllPersisted failed that way on CI).
        lock (_saveLock)
        {
            string json;
            lock (_lock)
            {
                // Serialize a consistent snapshot; enumerating _snippets outside the lock could throw
                // "collection was modified" and silently drop the save.
                json = JsonSerializer.Serialize(_snippets, JsonOptions);
            }

            string? tempPath = null;
            try
            {
                Directory.CreateDirectory(_dataDir);
                tempPath = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, _filePath, overwrite: true);
                tempPath = null;
            }
            catch
            {
                // Best effort — don't crash on save failure
            }
            finally
            {
                if (tempPath != null)
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }
    }

    private void SeedDefaults()
    {
        _snippets.AddRange(
        [
            new Snippet
            {
                Name = "Git Status",
                Content = "git status -sb",
                Category = "Git",
                Tags = ["git", "status"],
                Description = "Show short branch and tracking info",
                IsFavorite = true,
            },
            new Snippet
            {
                Name = "Git Log Pretty",
                Content = "git log --oneline --graph --decorate -20",
                Category = "Git",
                Tags = ["git", "log", "history"],
                Description = "Compact graph log of recent commits",
                IsFavorite = true,
            },
            new Snippet
            {
                Name = "Git Diff Staged",
                Content = "git diff --cached --stat",
                Category = "Git",
                Tags = ["git", "diff", "staged"],
                Description = "Show staged changes summary",
            },
            new Snippet
            {
                Name = "Docker PS",
                Content = "docker ps --format \"table {{.ID}}\\t{{.Image}}\\t{{.Status}}\\t{{.Ports}}\"",
                Category = "Docker",
                Tags = ["docker", "containers"],
                Description = "List running containers in a formatted table",
            },
            new Snippet
            {
                Name = "Find Large Files",
                Content = "find . -type f -size +{{size}} -exec ls -lh {} + | sort -k5 -hr",
                Category = "Files",
                Tags = ["find", "disk", "large"],
                Description = "Find files larger than the specified size (e.g. 100M)",
            },
            new Snippet
            {
                Name = "Kill Port",
                Content = "npx kill-port {{port}}",
                Category = "Network",
                Tags = ["port", "kill", "process"],
                Description = "Kill the process occupying a given port",
            },
            new Snippet
            {
                Name = "SSH Connect",
                Content = "ssh {{user}}@{{host}}",
                Category = "Network",
                Tags = ["ssh", "remote"],
                Description = "Connect to a remote host via SSH",
            },
            new Snippet
            {
                Name = "Disk Usage",
                Content = "Get-ChildItem -Recurse | Measure-Object -Property Length -Sum | Select-Object @{N='SizeMB';E={[math]::Round($_.Sum/1MB,2)}}",
                Category = "PowerShell",
                Tags = ["disk", "powershell", "size"],
                Description = "Calculate total size of files in current directory",
            },
            new Snippet
            {
                Name = "Process by Name",
                Content = "Get-Process -Name {{name}} | Format-Table Id, CPU, WorkingSet64, ProcessName -AutoSize",
                Category = "PowerShell",
                Tags = ["process", "powershell"],
                Description = "List processes matching a given name with CPU and memory info",
            },
            new Snippet
            {
                Name = "Watch Directory",
                Content = "watch -n 1 'ls -la {{path}}'",
                Category = "Files",
                Tags = ["watch", "monitor", "directory"],
                Description = "Continuously monitor directory contents",
            },
        ]);
    }
}
