using System.Text;
using Cmux.Core.Models;
using Cmux.Core.Services;
using FluentAssertions;
using Xunit;

namespace Cmux.Tests;

/// <summary>
/// AgentConversationStoreService writes to the real %LOCALAPPDATA%\cmux\agent folder (static readonly),
/// so CreateThread/AppendMessage/GetMessages are not exercised. We test the JSONL reader against temp
/// files and the in-memory query logic on instances created without the constructor.
/// </summary>
public class AgentConversationStoreServiceTests
{
    private static List<AgentConversationMessage> Read(string path)
    {
        var list = new List<AgentConversationMessage>();
        Priv.InvokeStatic(typeof(AgentConversationStoreService), "ReadMessagesFromFile", path, list);
        return list;
    }

    private static string Line(string id, string content, string role = "user") =>
        $"{{\"id\":\"{id}\",\"threadId\":\"t\",\"role\":\"{role}\",\"content\":\"{content}\",\"createdAtUtc\":\"2026-01-01T00:00:00Z\"}}";

    private static AgentConversationStoreService NewStore(params AgentConversationThread[] threads)
    {
        var dict = new Dictionary<string, AgentConversationThread>(StringComparer.Ordinal);
        foreach (var t in threads) dict[t.Id] = t;
        return Priv.Uninitialized<AgentConversationStoreService>(("_threads", dict), ("_lock", new object()));
    }

    private static AgentConversationThread T(string id, string ws, string sf, string pane, int minutes, string title = "t", string preview = "", string agent = "assistant") =>
        new()
        {
            Id = id, WorkspaceId = ws, SurfaceId = sf, PaneId = pane, Title = title,
            LastMessagePreview = preview, AgentName = agent,
            UpdatedAtUtc = new DateTime(2026, 1, 1, 0, minutes, 0, DateTimeKind.Utc),
        };

    // ── ReadMessagesFromFile ───────────────────────────────────────────

    [Fact]
    public void Read_WellFormedJsonLines()
    {
        using var tmp = new TempDir();
        var p = tmp.File("t.jsonl", Line("1", "hi") + "\n" + Line("2", "yo", "assistant") + "\n");
        var msgs = Read(p);
        msgs.Select(m => m.Id).Should().Equal("1", "2");
        msgs[1].Role.Should().Be("assistant");
        msgs[0].ThreadId.Should().Be("t");
    }

    [Fact]
    public void Read_EmptyFile_ReturnsNothing()
    {
        using var tmp = new TempDir();
        Read(tmp.File("t.jsonl", "")).Should().BeEmpty();
    }

    [Fact]
    public void Read_BomOnly_ReturnsNothing()
    {
        using var tmp = new TempDir();
        var p = Path.Combine(tmp.Path, "t.jsonl");
        File.WriteAllBytes(p, [0xEF, 0xBB, 0xBF]);
        Read(p).Should().BeEmpty();
    }

    [Fact]
    public void Read_WithUtf8Bom_ParsesAll()
    {
        using var tmp = new TempDir();
        var p = Path.Combine(tmp.Path, "t.jsonl");
        File.WriteAllText(p, Line("1", "a") + "\n" + Line("2", "b") + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Read(p).Select(m => m.Id).Should().Equal("1", "2");
    }

    [Fact]
    public void Read_MalformedMiddleLine_KeepsGoodLines()
    {
        using var tmp = new TempDir();
        var p = tmp.File("t.jsonl", Line("1", "a") + "\n{not json at all\n" + Line("3", "c") + "\n");
        Read(p).Select(m => m.Id).Should().Equal("1", "3");
    }

    [Fact]
    public void Read_TruncatedLastLine_KeepsEarlierLines()
    {
        using var tmp = new TempDir();
        var p = tmp.File("t.jsonl", Line("1", "a") + "\n" + Line("2", "b") + "\n{\"id\":\"3\",\"cont");
        Read(p).Select(m => m.Id).Should().Equal("1", "2");
    }

    [Fact]
    public void Read_BlankLinesAndCrLf_AreTolerated()
    {
        using var tmp = new TempDir();
        var p = tmp.File("t.jsonl", "\r\n" + Line("1", "a") + "\r\n\r\n   \r\n" + Line("2", "b") + "\r\n");
        Read(p).Select(m => m.Id).Should().Equal("1", "2");
    }

    [Fact]
    public void Read_ConcatenatedObjectsOnOneLine_AreBothRead()
    {
        using var tmp = new TempDir();
        var p = tmp.File("t.jsonl", Line("1", "a") + Line("2", "b"));
        Read(p).Select(m => m.Id).Should().Equal("1", "2");
    }

    [Fact]
    public void Read_ContentWithEscapedNewlinesAndUnicode()
    {
        using var tmp = new TempDir();
        var p = tmp.File("t.jsonl", "{\"id\":\"1\",\"content\":\"line1\\nline2 \\u00e9 \\ud83d\\ude00\"}\n");
        Read(p).Single().Content.Should().Be("line1\nline2 é 😀");
    }

    [Fact]
    public void Read_WrongTypedField_SkipsOnlyThatLine()
    {
        using var tmp = new TempDir();
        var p = tmp.File("t.jsonl", Line("1", "a") + "\n{\"id\":\"2\",\"inputTokens\":\"many\"}\n" + Line("3", "c") + "\n");
        Read(p).Select(m => m.Id).Should().Equal("1", "3");
    }

    [Fact]
    public void Read_MissingFields_UseModelDefaults()
    {
        using var tmp = new TempDir();
        var p = tmp.File("t.jsonl", "{\"id\":\"x\"}\n");
        var m = Read(p).Single();
        m.Role.Should().Be("user");
        m.Content.Should().BeEmpty();
        m.InputTokens.Should().Be(0);
    }

    // ── In-memory thread queries ───────────────────────────────────────

    [Fact]
    public void GetThreads_NoFilters_ReturnsAllNewestFirst()
    {
        var store = NewStore(T("a", "w1", "s1", "p1", 1), T("b", "w2", "s2", "p2", 3), T("c", "w1", "s1", "p2", 2));
        store.GetThreads("", "", "").Select(t => t.Id).Should().Equal("b", "c", "a");
    }

    [Fact]
    public void GetThreads_FiltersByWorkspaceSurfacePane()
    {
        var store = NewStore(T("a", "w1", "s1", "p1", 1), T("b", "w2", "s2", "p2", 3), T("c", "w1", "s1", "p2", 2));
        store.GetThreads("w1", "", "").Select(t => t.Id).Should().Equal("c", "a");
        store.GetThreads("w1", "s1", "p2").Select(t => t.Id).Should().Equal("c");
        store.GetThreads(null!, null!, "p2").Select(t => t.Id).Should().Equal("b", "c");
    }

    [Fact]
    public void GetThreads_RespectsMaxEntries_MinimumOne()
    {
        var store = NewStore(T("a", "w", "s", "p", 1), T("b", "w", "s", "p", 2));
        store.GetThreads("", "", "", maxEntries: 1).Should().ContainSingle().Which.Id.Should().Be("b");
        store.GetThreads("", "", "", maxEntries: 0).Should().ContainSingle();
    }

    [Fact]
    public void GetThreads_ReturnsClones()
    {
        var store = NewStore(T("a", "w", "s", "p", 1, title: "orig"));
        store.GetThreads("", "", "")[0].Title = "mutated";
        store.GetThread("a")!.Title.Should().Be("orig");
    }

    [Fact]
    public void GetThread_Unknown_ReturnsNull()
    {
        NewStore().GetThread("nope").Should().BeNull();
    }

    [Fact]
    public void SearchThreads_MatchesTitlePreviewAgent_CaseInsensitive()
    {
        var store = NewStore(
            T("a", "w", "s", "p", 1, title: "Refactor parser"),
            T("b", "w", "s", "p", 2, preview: "the PARSER crashed"),
            T("c", "w", "s", "p", 3, agent: "parser-bot"),
            T("d", "w", "s", "p", 4, title: "other"));
        store.SearchThreads("", "", "", "parser").Select(t => t.Id).Should().Equal("c", "b", "a");
    }

    [Fact]
    public void SearchThreads_BlankQuery_EqualsGetThreads()
    {
        var store = NewStore(T("a", "w", "s", "p", 1), T("b", "x", "s", "p", 2));
        store.SearchThreads("w", "", "", "   ").Select(t => t.Id).Should().Equal("a");
        store.SearchThreads("", "", "", null!).Should().HaveCount(2);
    }

    [Fact]
    public void SearchThreads_AppliesScopeFilters()
    {
        var store = NewStore(T("a", "w1", "s", "p", 1, title: "x"), T("b", "w2", "s", "p", 2, title: "x"));
        store.SearchThreads("w2", "", "", "x").Select(t => t.Id).Should().Equal("b");
    }

    [Fact]
    public void Models_Defaults()
    {
        var t = new AgentConversationThread();
        t.AgentName.Should().Be("assistant");
        t.Title.Should().Be("Conversation");
        t.Id.Should().HaveLength(32);
        var m = new AgentConversationMessage();
        m.Role.Should().Be("user");
        m.IsCompactionSummary.Should().BeFalse();
    }
}
