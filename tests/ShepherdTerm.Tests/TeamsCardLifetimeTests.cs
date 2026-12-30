using ShepherdTerm.Core.Config;
using ShepherdTerm.Core.Services;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// Older cards stay usable: any unanswered card can be answered until it expires (default 24 h,
/// configurable up to the flow's 30-day wait limit), as long as its pane exists. Temp folders, fake clock.
/// </summary>
public class TeamsCardLifetimeTests : IDisposable
{
    private readonly AskHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Theory]
    [InlineData(24, 24)]
    [InlineData(336, 336)]
    [InlineData(720, 720)]
    [InlineData(721, 720)]
    [InlineData(100_000, 720)]
    [InlineData(0, 1)]
    [InlineData(-5, 1)]
    public void Lifetime_ClampedTo30Days(int configured, int expectedHours)
    {
        var settings = new ShepherdSettings { TeamsQuestionLifetimeHours = configured };
        TeamsAskOptions.FromSettings(settings, _ => null).QuestionLifetime.Should().Be(TimeSpan.FromHours(expectedHours));
        TeamsNotificationOptions.FromSettings(settings, () => null).QuestionLifetime.Should().Be(TimeSpan.FromHours(expectedHours));
    }

    [Fact]
    public void Lifetime_DefaultIs24Hours()
    {
        new ShepherdSettings().TeamsQuestionLifetimeHours.Should().Be(24);
        TeamsAskOptions.FromSettings(new ShepherdSettings(), _ => null).QuestionLifetime.Should().Be(TimeSpan.FromHours(24));
    }

    [Fact]
    public async Task ThirtyDayLifetime_AnswerOnDay29_Delivered()
    {
        _h.Options = _h.Options with { QuestionLifetime = TeamsAskOptions.LifetimeFromHours(720) };
        var q = _h.Ask(_h.PaneA);

        _h.Now += TimeSpan.FromDays(29);
        _h.Restart(); // weeks later, after restarts: the persisted question still counts

        (await _h.Answer(q.Id, "text", "yes")).Delivered.Should().BeTrue();
        _h.Host.Typed("pane-a").Should().Be("yes\r");
    }

    [Fact]
    public async Task ThirtyDayLifetime_AnswerAfter30Days_Expired()
    {
        _h.Options = _h.Options with { QuestionLifetime = TeamsAskOptions.LifetimeFromHours(720) };
        var q = _h.Ask(_h.PaneA);

        _h.Now += TimeSpan.FromDays(30);

        (await _h.Answer(q.Id, "text", "yes")).Reason.Should().Be("expired");
        _h.Host.TotalWrites.Should().Be(0);
    }

    [Fact]
    public async Task OlderCard_StillAnswerable_AfterNewerCardsForTheSamePane()
    {
        var older = _h.Ask(_h.PaneA);
        _h.Now += TimeSpan.FromHours(3);
        var newer = _h.Ask(_h.PaneA);
        (await _h.Answer(newer.Id, "text", "second")).Delivered.Should().BeTrue();

        _h.Now += TimeSpan.FromHours(20);
        (await _h.Answer(older.Id, "text", "first")).Delivered.Should().BeTrue();

        _h.Host.Writes("pane-a").Should().Equal("second", "\r", "first", "\r");
    }

    [Fact]
    public async Task OlderCard_PaneClosed_Rejected()
    {
        var older = _h.Ask(_h.PaneB);
        _h.Host.Remove("pane-b");
        _h.Now += TimeSpan.FromHours(5);
        (await _h.Answer(older.Id, "text", "hi")).Reason.Should().Be("pane no longer exists");
    }
}
