namespace Cmux.Core.Services.Resume;

/// <summary>
/// <c>%LOCALAPPDATA%\cmux\logs\restore.log</c>: one line per restored pane on startup
/// (<c>REATTACHED</c>, <c>RESUME-PREPARED agent=… session=3f2a91c0… flags=skip</c>,
/// <c>RESTORED-SHELL-ONLY</c>, <c>ERROR</c>). Never prompt text or full session ids.
/// </summary>
public sealed class RestoreLog(string? path = null)
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cmux", "logs", "restore.log");

    private const long MaxBytes = 1024 * 1024;
    private readonly object _lock = new();

    public string FilePath { get; } = path ?? DefaultPath;

    public void Reattached(string paneId, string? note = null) =>
        Write($"REATTACHED pane={Short(paneId)}" + (note != null ? " " + note : ""));

    public void ResumePrepared(string paneId, string agent, string? sessionId, bool skip, bool preTyped) =>
        Write($"RESUME-PREPARED pane={Short(paneId)} agent={agent} session={RestoreBanner.ShortId(sessionId) ?? "last"} " +
              $"flags={(skip ? "skip" : "none")} pretype={(preTyped ? "on" : "off")}");

    public void ShellOnly(string paneId) => Write($"RESTORED-SHELL-ONLY pane={Short(paneId)}");

    public void Error(string paneId, string where, Exception ex) =>
        Write($"ERROR pane={Short(paneId)} {where}: {ex.GetType().Name}");

    public void Error(string paneId, string where, string reason) =>
        Write($"ERROR pane={Short(paneId)} {where}: {reason}");

    private static string Short(string paneId) => paneId.Length <= 8 ? paneId : paneId[..8];

    private void Write(string line)
    {
        try
        {
            lock (_lock)
            {
                var dir = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > MaxBytes)
                    File.Move(FilePath, FilePath + ".1", overwrite: true);
                File.AppendAllText(FilePath, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} {line}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never break restoring a pane.
        }
    }
}
