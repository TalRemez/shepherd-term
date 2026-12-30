using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ShepherdTerm.Core.Config;

namespace ShepherdTerm.ViewModels;

/// <summary>
/// The "Away from Shepherd Term" toggle (title bar pill, command palette, shortcut): while on, Teams treats
/// Shepherd Term as inactive, so questions and notifications go out right away even while Shepherd Term is focused.
/// Persisted as <see cref="ShepherdSettings.TeamsAway"/>. Settings access is injected so tests never
/// touch the real settings file.
/// </summary>
public partial class TeamsAwayState : ObservableObject
{
    public const string Shortcut = "Ctrl+Shift+Y";
    public const string OffLabel = "Away";
    public const string OnLabel = "Away: Teams on";
    public const string AvailableToolTip = "Send agent questions to Teams right away, even while Shepherd Term is open (" + Shortcut + ")";
    public const string UnavailableToolTip = "Set up Teams in Settings → Notifications first";

    /// <summary>Input right after turning Away on (the click itself, moving on) is not "coming back".</summary>
    public static readonly TimeSpan ReturnGracePeriod = TimeSpan.FromSeconds(5);

    private readonly Func<ShepherdSettings> _settings;
    private readonly Action<ShepherdSettings> _save;
    private readonly Func<bool> _isConfigured;
    private readonly Func<DateTimeOffset> _utcNow;
    private DateTimeOffset _turnedOnAt = DateTimeOffset.MinValue;

    /// <param name="settings">Current settings (read and modified in place).</param>
    /// <param name="save">Persists the settings.</param>
    /// <param name="isConfigured">Is Teams forwarding on with a webhook URL?</param>
    public TeamsAwayState(
        Func<ShepherdSettings> settings,
        Action<ShepherdSettings> save,
        Func<bool> isConfigured,
        Func<DateTimeOffset>? utcNow = null)
    {
        _settings = settings;
        _save = save;
        _isConfigured = isConfigured;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        Refresh();
    }

    /// <summary>Raised after the user switched Away (argument: the new state).</summary>
    public event Action<bool>? Changed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Label), nameof(ToolTip), nameof(IsActive))]
    private bool _isAway;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTip), nameof(IsActive))]
    [NotifyCanExecuteChangedFor(nameof(ToggleCommand))]
    private bool _isAvailable;

    /// <summary>On and usable (drives the highlighted look).</summary>
    public bool IsActive => IsAway && IsAvailable;

    public string Label => IsAway ? OnLabel : OffLabel;

    public string ToolTip => IsAvailable ? AvailableToolTip : UnavailableToolTip;

    /// <summary>Re-reads the persisted state and whether Teams is configured (after Settings change).</summary>
    public void Refresh()
    {
        bool configured;
        try { configured = _isConfigured(); }
        catch { configured = false; }
        IsAvailable = configured;
        IsAway = _settings().TeamsAway;
    }

    [RelayCommand(CanExecute = nameof(IsAvailable))]
    public void Toggle() => Set(!IsAway);

    /// <summary>Switches Away on/off, persists it and raises <see cref="Changed"/>. Ignored while Teams isn't set up.</summary>
    public void Set(bool away)
    {
        if (away && !IsAvailable)
            return;
        var settings = _settings();
        if (settings.TeamsAway == away && IsAway == away)
            return;
        settings.TeamsAway = away;
        _save(settings);
        IsAway = away;
        if (away)
            _turnedOnAt = _utcNow();
        Changed?.Invoke(away);
    }

    /// <summary>
    /// Keyboard/mouse input in Shepherd Term: with "Turn off Away when I return" on, the user is back, so
    /// Away goes off (not within <see cref="ReturnGracePeriod"/> of turning it on).
    /// </summary>
    public void UserReturned()
    {
        if (!IsAway || !_settings().TeamsAwayAutoOff)
            return;
        if (_utcNow() - _turnedOnAt < ReturnGracePeriod)
            return;
        Set(false);
    }
}
