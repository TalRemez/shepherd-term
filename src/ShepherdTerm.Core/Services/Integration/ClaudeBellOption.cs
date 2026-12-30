using ShepherdTerm.Core.Config;

namespace ShepherdTerm.Core.Services.Integration;

/// <summary>
/// "Ask Claude Code to ring the terminal bell when it needs me": sets Claude Code's
/// <c>preferredNotifChannel</c> and remembers the previous value in Shepherd Term's settings
/// (<see cref="ShepherdSettings.ClaudeNotifChannelRemembered"/> / <see cref="ShepherdSettings.ClaudePreviousNotifChannel"/>)
/// so turning it off puts it back. The caller persists <paramref name="memo"/> when
/// <see cref="Apply"/> reports a change to it.
/// </summary>
public static class ClaudeBellOption
{
    /// <summary>Turns the option on or off. <paramref name="memoChanged"/> = the memo fields changed and must be saved.</summary>
    public static IntegrationResult Apply(ClaudeSettingsInstaller installer, bool on, ShepherdSettings memo, out bool memoChanged)
    {
        memoChanged = false;
        if (on)
        {
            var result = installer.EnableTerminalBell(out var remember, out var previous);
            if (result.Success && remember)
            {
                memo.ClaudeNotifChannelRemembered = true;
                memo.ClaudePreviousNotifChannel = previous;
                memoChanged = true;
            }
            return result;
        }

        var restored = installer.RestoreNotifChannel(memo.ClaudeNotifChannelRemembered, memo.ClaudePreviousNotifChannel);
        if (restored.Success && (memo.ClaudeNotifChannelRemembered || memo.ClaudePreviousNotifChannel != null))
        {
            memo.ClaudeNotifChannelRemembered = false;
            memo.ClaudePreviousNotifChannel = null;
            memoChanged = true;
        }
        return restored;
    }

    /// <summary>The Shepherd Term settings keys that hold the memo (camelCase, as in settings.json).</summary>
    public static readonly string[] MemoKeys = ["claudeNotifChannelRemembered", "claudePreviousNotifChannel"];
}
