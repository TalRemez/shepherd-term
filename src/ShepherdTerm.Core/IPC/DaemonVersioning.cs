using System.Reflection;
using System.Security.Cryptography;

namespace ShepherdTerm.Core.IPC;

/// <summary>
/// Identifies a daemon build by hashing the binaries it runs from, so the app can detect a daemon
/// that survived an update and is still executing old code.
/// </summary>
public static class DaemonBuildInfo
{
    /// <summary>Files whose content defines the daemon's behaviour.</summary>
    public static readonly string[] BuildFiles = ["sterm-daemon.dll", "ShepherdTerm.Core.dll"];

    /// <summary>
    /// SHA-256 (truncated to 16 hex chars) over the daemon binaries in <paramref name="directory"/>,
    /// or null when the daemon dll is not there.
    /// </summary>
    public static string? ComputeBuildId(string? directory)
    {
        if (string.IsNullOrEmpty(directory)) return null;
        try
        {
            if (!File.Exists(Path.Combine(directory, BuildFiles[0])))
                return null;

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var name in BuildFiles)
            {
                var path = Path.Combine(directory, name);
                sha.AppendData(System.Text.Encoding.UTF8.GetBytes(name + "\0"));
                if (File.Exists(path))
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var buf = new byte[81920];
                    int n;
                    while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                        sha.AppendData(buf, 0, n);
                }
            }
            return Convert.ToHexString(sha.GetHashAndReset())[..16];
        }
        catch
        {
            return null;
        }
    }

    public static string GetInformationalVersion(Assembly? assembly)
    {
        var attr = assembly?.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        return attr?.InformationalVersion ?? assembly?.GetName().Version?.ToString() ?? "unknown";
    }
}

public enum DaemonVersionDecision
{
    /// <summary>Daemon matches what the app expects.</summary>
    Compatible,
    /// <summary>Daemon is outdated but idle: shut it down and start the current exe.</summary>
    Restart,
    /// <summary>Daemon is outdated but has live sessions (or other clients): keep using it, warn.</summary>
    UseOutdated,
}

public static class DaemonVersionPolicy
{
    /// <summary>
    /// Decides what to do with a daemon that answered the handshake.
    /// </summary>
    /// <param name="hello">HELLO info, or null for a legacy (v1) daemon.</param>
    /// <param name="expectedBuildId">Build id of the daemon exe the app would launch; null if unknown.</param>
    /// <param name="liveSessions">Live session count (from HELLO, or SESSION_LIST for legacy daemons).</param>
    /// <param name="otherClients">Clients other than this one (unknown for legacy daemons: pass 0).</param>
    public static DaemonVersionDecision Decide(DaemonHelloInfo? hello, string? expectedBuildId, int liveSessions, int otherClients)
    {
        if (!IsOutdated(hello, expectedBuildId))
            return DaemonVersionDecision.Compatible;

        return liveSessions == 0 && otherClients == 0
            ? DaemonVersionDecision.Restart
            : DaemonVersionDecision.UseOutdated;
    }

    public static bool IsOutdated(DaemonHelloInfo? hello, string? expectedBuildId)
    {
        if (hello == null) return true; // legacy daemon
        if (hello.ProtocolVersion != DaemonProtocol.Version) return true;
        if (expectedBuildId != null && hello.BuildId != null
            && !string.Equals(hello.BuildId, expectedBuildId, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }
}
