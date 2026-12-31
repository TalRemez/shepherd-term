using System.Runtime.InteropServices;

namespace ShepherdTerm.Core.Services;

public enum TeamsRecipientSource
{
    None,
    /// <summary>Settings → Recipient.</summary>
    Configured,
    /// <summary>The Windows sign-in UPN (<c>whoami /upn</c>).</summary>
    WindowsSignIn,
    /// <summary><c>responder.userPrincipalName</c> of the first valid answer.</summary>
    LearnedFromAnswer,
}

public sealed record TeamsRecipient(string? Upn, TeamsRecipientSource Source)
{
    public string Description => Source switch
    {
        TeamsRecipientSource.Configured => $"Teams messages go to: {Upn} (set here)",
        TeamsRecipientSource.WindowsSignIn => $"Teams messages go to: {Upn} (your Windows sign-in)",
        TeamsRecipientSource.LearnedFromAnswer => $"Teams messages go to: {Upn} (learned from your first answer)",
        _ => "Teams messages go to: unknown. Enter your Teams sign-in (e.g. you@company.com).",
    };
}

/// <summary>
/// Who the flow should message (<c>"recipient"</c> in every payload), so an exported flow contains
/// nothing user-specific. Order: configured setting → Windows sign-in UPN (looked up once and
/// cached) → responder learned from the first valid answer.
/// </summary>
public sealed class TeamsRecipientResolver
{
    private readonly Func<string?> _configured;
    private readonly Lazy<string?> _windowsUpn;
    private readonly Func<string?> _learned;

    public TeamsRecipientResolver(Func<string?> configured, Func<string?> windowsUpn, Func<string?> learned)
    {
        _configured = configured;
        _windowsUpn = new Lazy<string?>(() => { try { return windowsUpn(); } catch { return null; } });
        _learned = learned;
    }

    public TeamsRecipient Resolve()
    {
        if (Clean(_configured()) is { } configured)
            return new(configured, TeamsRecipientSource.Configured);
        if (Clean(_windowsUpn.Value) is { } windows)
            return new(windows, TeamsRecipientSource.WindowsSignIn);
        if (Clean(_learned()) is { } learned)
            return new(learned, TeamsRecipientSource.LearnedFromAnswer);
        return new(null, TeamsRecipientSource.None);
    }

    private static string? Clean(string? upn)
    {
        var s = upn?.Trim();
        return string.IsNullOrEmpty(s) || !s.Contains('@', StringComparison.Ordinal) ? null : s;
    }

    /// <summary>
    /// The signed-in user's UPN via <c>GetUserNameEx(NameUserPrincipal)</c> (same as <c>whoami /upn</c>);
    /// null for local accounts or when the domain can't be reached.
    /// </summary>
    public static string? GetWindowsUpn()
    {
        // secur32 exists only on Windows; elsewhere there is no sign-in UPN (configured/learned still work).
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            uint size = 256;
            var buffer = new char[size];
            if (!GetUserNameExW(NameUserPrincipal, buffer, ref size))
            {
                if (size <= buffer.Length || size > 4096)
                    return null;
                buffer = new char[size];
                if (!GetUserNameExW(NameUserPrincipal, buffer, ref size))
                    return null;
            }
            var upn = new string(buffer, 0, (int)Math.Min(size, (uint)buffer.Length)).TrimEnd('\0');
            return string.IsNullOrWhiteSpace(upn) ? null : upn;
        }
        catch
        {
            return null;
        }
    }

    private const int NameUserPrincipal = 8;

    [DllImport("secur32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserNameExW(int nameFormat, [Out] char[] nameBuffer, ref uint size);
}
