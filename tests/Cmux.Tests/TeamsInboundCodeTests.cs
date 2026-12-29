using System.Text;
using System.Text.Json;
using Cmux.Core.Config;
using Cmux.Core.Models;
using Cmux.Core.Services;
using FluentAssertions;
using Xunit;

namespace Cmux.Tests;

public class TeamsInboundCodeTests : IDisposable
{
    private readonly InboundHarness _h = new();

    public void Dispose() => _h.Dispose();

    private TeamsReplyCodeRegistry Registry => _h.Service.Codes;

    [Fact]
    public void Alphabet_HasNoAmbiguousCharacters()
    {
        TeamsReplyCodeRegistry.Alphabet.Should().NotContainAny("0", "O", "1", "I", "L");
        TeamsReplyCodeRegistry.Alphabet.Distinct().Should().HaveCount(TeamsReplyCodeRegistry.Alphabet.Length);
    }

    [Fact]
    public void Generate_UsesOnlyAlphabet()
    {
        for (var i = 0; i < 500; i++)
        {
            var code = Registry.Generate();
            code.Should().HaveLength(3);
            code.All(c => TeamsReplyCodeRegistry.Alphabet.Contains(c)).Should().BeTrue();
        }
    }

    [Fact]
    public void Issue_DifferentPanes_GetDistinctCodes()
    {
        var codes = Enumerable.Range(0, 300)
            .Select(i => Registry.Issue(new TeamsPaneRef("w", "s", $"p{i}"), "w", "p", null).Code)
            .ToList();
        codes.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Issue_CollidingRandom_StillUnique()
    {
        // A random source that always yields the same character forces collisions.
        var registry = new TeamsReplyCodeRegistry(new TeamsInboundStateStore(null), () => _h.Now, _ => 0);
        var a = registry.Issue(_h.PaneA, null, null, null).Code;
        var b = registry.Issue(_h.PaneB, null, null, null).Code;
        a.Should().Be("222");
        b.Should().Be("2222", "after repeated collisions the code grows to 4 characters");
    }

    [Fact]
    public void Issue_SamePaneUnanswered_ReusesCodeAndExtendsExpiry()
    {
        var first = Registry.Issue(_h.PaneA, "w", "p", "q1");
        _h.Now += TimeSpan.FromHours(20);
        var second = Registry.Issue(_h.PaneA, "w", "p", "q2");

        second.Code.Should().Be(first.Code);
        second.ExpiresAt.Should().Be(_h.Now + TeamsReplyCodeRegistry.DefaultLifetime);
        second.QuestionSummary.Should().Be("q2");
    }

    [Fact]
    public void Issue_AfterAnswer_IssuesFreshCodeAndRetiresOld()
    {
        var first = Registry.Issue(_h.PaneA, "w", "p", null);
        Registry.MarkAnswered(first.Code);
        var second = Registry.Issue(_h.PaneA, "w", "p", null);

        second.Code.Should().NotBe(first.Code);
        Registry.FindActive(first.Code).Should().BeNull();
        Registry.FindActive(second.Code).Should().NotBeNull();
    }

    [Fact]
    public void Issue_AfterExpiry_IssuesFreshCode()
    {
        var first = Registry.Issue(_h.PaneA, null, null, null, TimeSpan.FromHours(1));
        _h.Now += TimeSpan.FromHours(2);
        Registry.Issue(_h.PaneA, null, null, null).Code.Should().NotBe(first.Code);
    }

    [Fact]
    public void FindActive_ExpiresAfterLifetime()
    {
        var e = Registry.Issue(_h.PaneA, null, null, null, TimeSpan.FromHours(24));
        _h.Now += TimeSpan.FromHours(23.9);
        Registry.FindActive(e.Code).Should().NotBeNull();
        _h.Now += TimeSpan.FromHours(0.2);
        Registry.FindActive(e.Code).Should().BeNull();
        Registry.Find(e.Code).Should().NotBeNull("expired codes are remembered to answer 'expired'");
    }

    [Fact]
    public void FindActive_IsCaseInsensitiveAndAcceptsHash()
    {
        var e = Registry.Issue(_h.PaneA, null, null, null);
        Registry.FindActive("#" + e.Code.ToLowerInvariant())!.PaneId.Should().Be("pane-a");
    }

    [Fact]
    public void MarkAnswered_WithExtension_ExtendsLifetime()
    {
        var e = Registry.Issue(_h.PaneA, null, null, null, TimeSpan.FromHours(1));
        _h.Now += TimeSpan.FromMinutes(50);
        Registry.MarkAnswered(e.Code, TimeSpan.FromHours(1));
        _h.Now += TimeSpan.FromMinutes(30);
        Registry.FindActive(e.Code).Should().NotBeNull();
    }

    [Fact]
    public void History_PrunedAfterRetention()
    {
        var e = Registry.Issue(_h.PaneA, null, null, null, TimeSpan.FromHours(1));
        _h.Now += TimeSpan.FromHours(1) + TeamsReplyCodeRegistry.HistoryRetention + TimeSpan.FromMinutes(1);
        Registry.Issue(_h.PaneB, null, null, null);
        Registry.Find(e.Code).Should().BeNull();
    }

    [Fact]
    public void Persistence_CodesAndPairingSurviveRestart()
    {
        _h.PairDirect();
        var code = _h.Issue(_h.PaneA, "Allow edit?");

        _h.Restart();

        _h.Processor.Pairing!.UserId.Should().Be(InboundHarness.User);
        var e = _h.Service.Codes.FindActive(code)!;
        e.PaneId.Should().Be("pane-a");
        e.WorkspaceName.Should().Be("Backend");
        e.QuestionSummary.Should().Be("Allow edit?");
    }

    [Fact]
    public void Persistence_SeenIdsSurviveRestart()
    {
        _h.Service.Store.TryMarkSeen("m1").Should().BeTrue();
        _h.Restart();
        _h.Service.Store.TryMarkSeen("m1").Should().BeFalse();
    }

    [Fact]
    public void Persistence_CorruptStateFile_StartsUnpaired()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_h.StatePath)!);
        File.WriteAllText(_h.StatePath, "{ not json");
        _h.Restart();
        _h.Processor.Pairing.Should().BeNull();
    }

    [Fact]
    public void SeenIds_AreCapped()
    {
        var store = new TeamsInboundStateStore(null);
        for (var i = 0; i < TeamsInboundStateStore.MaxSeenIds + 10; i++)
            store.TryMarkSeen($"id{i}");
        store.Read(s => s.SeenMessageIds.Count).Should().Be(TeamsInboundStateStore.MaxSeenIds);
        store.TryMarkSeen("id5").Should().BeTrue("the oldest ids are evicted");
    }

    [Theory]
    [InlineData("#K7Q yes", new[] { "K7Q" })]
    [InlineData("yes #k7q", new[] { "K7Q" })]
    [InlineData("#K7Q and #M4XZ", new[] { "K7Q", "M4XZ" })]
    [InlineData("#K7Q #k7q", new[] { "K7Q" })]
    [InlineData("issue #12 and #toolong1", new string[0])]
    [InlineData("#0O1 has ambiguous chars", new string[0])]
    [InlineData("a#K7Q glued", new string[0])]
    [InlineData("&#K7Q; entity-like", new string[0])]
    public void FindCodeTokens_Matches(string text, string[] expected)
    {
        TeamsReplyCodeRegistry.FindCodeTokens(text).Should().Equal(expected);
    }

    // ── Outbound card integration ───────────────────────────────

    [Fact]
    public void OutboundCard_WithReplyCode_ShowsItProminently()
    {
        var n = new TerminalNotification { WorkspaceId = "w", SurfaceId = "s", PaneId = "p", Title = "Claude needs input", Body = "Allow?" };
        var json = TeamsCardBuilder.BuildJson(n, new TeamsNotificationContext { WorkspaceName = "Backend", PaneTitle = "claude" }, true, 0, "K7Q");

        using var doc = JsonDocument.Parse(json);
        var card = doc.RootElement.GetProperty("attachments")[0].GetProperty("content");
        var texts = card.GetProperty("body").EnumerateArray().Select(b => b.GetProperty("text").GetString()).ToList();
        texts[1].Should().Contain("Reply with **#K7Q**");
        card.GetProperty("fallbackText").GetString().Should().StartWith("#K7Q");
    }

    [Fact]
    public void OutboundCard_WithoutReplyCode_Unchanged()
    {
        var n = new TerminalNotification { WorkspaceId = "w", SurfaceId = "s", Title = "t", Body = "b" };
        TeamsCardBuilder.BuildJson(n, new TeamsNotificationContext(), true, 0).Should().NotContain("Reply with");
    }

    // ── Options ─────────────────────────────────────────────────

    [Fact]
    public void Options_DefaultFolder_PrefersOneDriveCommercial()
    {
        var env = new Dictionary<string, string?> { ["OneDriveCommercial"] = @"X:\OD Work", ["OneDrive"] = @"X:\OD" };
        TeamsInboundOptions.ResolveInboxFolder("", n => env.GetValueOrDefault(n)).Should().Be(@"X:\OD Work\cmux\inbox");
    }

    [Fact]
    public void Options_DefaultFolder_FallsBackToOneDrive_ThenNull()
    {
        TeamsInboundOptions.ResolveInboxFolder(null, n => n == "OneDrive" ? @"X:\OD" : null).Should().Be(@"X:\OD\cmux\inbox");
        TeamsInboundOptions.ResolveInboxFolder(null, _ => null).Should().BeNull();
    }

    [Fact]
    public void Options_ConfiguredFolder_ExpandsVariables()
    {
        TeamsInboundOptions.ResolveInboxFolder(@"%OneDrive%\x\%UNKNOWN%", n => n == "OneDrive" ? @"X:\OD" : null)
            .Should().Be(@"X:\OD\x\%UNKNOWN%");
    }

    [Fact]
    public void Options_FromSettings_DefaultsAreSafe()
    {
        var s = new CmuxSettings();
        var o = TeamsInboundOptions.FromSettings(s, _ => null);
        o.Enabled.Should().BeFalse();
        o.AllowScreen.Should().BeFalse();
        o.NormalizePunctuation.Should().BeTrue();
        o.RequireRecentNotification.Should().BeTrue();
        o.CodeLifetime.Should().Be(TimeSpan.FromHours(24));
        o.MaxMessageAge.Should().Be(TimeSpan.FromMinutes(15));
        o.MaxMessageLength.Should().Be(2000);
    }

    [Fact]
    public void Options_FromSettings_ClampsNonsense()
    {
        var s = new CmuxSettings { TeamsInboundCodeLifetimeHours = -5, TeamsInboundMaxMessageAgeMinutes = 0 };
        var o = TeamsInboundOptions.FromSettings(s, _ => null);
        o.CodeLifetime.Should().Be(TimeSpan.FromHours(1));
        o.MaxMessageAge.Should().Be(TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void Log_Rotates_AndNeverThrowsOnBadPath()
    {
        new TeamsInboundLog(Path.Combine(_h.Dir, "bad\0name.log")).Invoking(l => l.Write("x")).Should().NotThrow();

        var path = Path.Combine(_h.Dir, "rot.log");
        File.WriteAllText(path, new string('x', (int)TeamsInboundLog.MaxBytes + 10), Encoding.ASCII);
        new TeamsInboundLog(path).Write("fresh");
        File.Exists(path + ".1").Should().BeTrue();
        File.ReadAllText(path).Should().Contain("fresh").And.HaveLength("fresh".Length + 25 + Environment.NewLine.Length);
    }
}
