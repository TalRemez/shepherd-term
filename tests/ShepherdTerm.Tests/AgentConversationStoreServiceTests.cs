using System.Text;
using System.Text.Json;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// Every store is rooted in a per-test temp directory via the
/// <c>AgentConversationStoreService(string rootDirectory)</c> constructor, so the real
/// %LOCALAPPDATA%\ShepherdTerm\agent folder is never touched.
/// </summary>
public sealed class AgentConversationStoreServiceTests : IDisposable
{
    private readonly TempDir _tmp = new();

    public void Dispose() => _tmp.Dispose();

    private string Root => Path.Combine(_tmp.Path, "agent");
    private string IndexPath => Path.Combine(Root, "threads.json");
    private string ThreadsDir => Path.Combine(Root, "threads");

    private static JsonSerializerOptions IndexOpts =>
        Priv.GetStaticField<JsonSerializerOptions>(typeof(AgentConversationStoreService), "JsonOptions");
    private static List<AgentConversationMessage> Read(string path)
    {
        var list = new List<AgentConversationMessage>();
        Priv.InvokeStatic(typeof(AgentConversationStoreService), "ReadMessagesFromFile", path, list);
        return list;
    }

    private static string Line(string id, string content, string role = "user") =>
        $"{{\"id\":\"{id}\",\"threadId\":\"t\",\"role\":\"{role}\",\"content\":\"{content}\",\"createdAtUtc\":\"2026-01-01T00:00:00Z\"}}";

    /// <summary>Creates a store whose index file already contains <paramref name="threads"/>.</summary>
    private AgentConversationStoreService NewStore(params AgentConversationThread[] threads)
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(IndexPath, JsonSerializer.Serialize(threads.ToList(), IndexOpts));
        return new AgentConversationStoreService(Root);
    }

    private AgentConversationStoreService OpenStore() => new(Root);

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

    // ── Persistence round-trips (temp directory only) ──────────────────

    [Fact]
    public void Constructor_CreatesStorageUnderGivenRoot()
    {
        var store = OpenStore();
        store.GetRootDirectoryPath().Should().Be(Root);
        Directory.Exists(ThreadsDir).Should().BeTrue();
    }

    [Fact]
    public void CreateThread_AppendMessages_RoundTripAcrossInstances()
    {
        var store = OpenStore();
        var changes = 0;
        store.StoreChanged += () => changes++;

        var thread = store.CreateThread("w", "s", "p", "  claude  ");
        thread.AgentName.Should().Be("claude");

        store.AppendMessage(new AgentConversationMessage { ThreadId = thread.Id, Role = " USER ", Content = "héllo 日本 😀\nsecond line", InputTokens = 5 });
        store.AppendMessage(new AgentConversationMessage { ThreadId = thread.Id, Role = "assistant", Content = "hi", OutputTokens = 7, TotalTokens = 12, IsCompactionSummary = true });
        changes.Should().Be(3);

        var reopened = OpenStore();
        var t = reopened.GetThread(thread.Id)!;
        t.MessageCount.Should().Be(2);
        t.TotalInputTokens.Should().Be(5);
        t.TotalOutputTokens.Should().Be(7);
        t.TotalTokens.Should().Be(12);
        t.CompactionCount.Should().Be(1);
        t.LastMessagePreview.Should().Be("hi");

        var msgs = reopened.GetMessages(thread.Id);
        msgs.Select(m => m.Role).Should().Equal("user", "assistant");
        msgs[0].Content.Should().Be("héllo 日本 😀\nsecond line");
        msgs.Should().OnlyContain(m => !string.IsNullOrEmpty(m.Id));
        Directory.GetFiles(Root, "*.tmp").Should().BeEmpty();
    }

    [Fact]
    public void AppendMessage_PreviewIsSingleLineAndTruncated()
    {
        var store = OpenStore();
        var thread = store.CreateThread("w", "s", "p", "a");
        store.AppendMessage(new AgentConversationMessage { ThreadId = thread.Id, Content = "a\r\nb " + new string('z', 300) });
        var preview = store.GetThread(thread.Id)!.LastMessagePreview;
        preview.Should().StartWith("a b ").And.EndWith("...").And.NotContain("\n");
        preview.Length.Should().Be(163);
    }

    [Fact]
    public void AppendMessage_UnknownOrMissingThread_Throws()
    {
        var store = OpenStore();
        var unknown = () => store.AppendMessage(new AgentConversationMessage { ThreadId = "nope" });
        unknown.Should().Throw<InvalidOperationException>();
        var missing = () => store.AppendMessage(new AgentConversationMessage { ThreadId = "" });
        missing.Should().Throw<InvalidOperationException>();
        var nul = () => store.AppendMessage(null!);
        nul.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void GetMessages_MaxEntries_ReturnsNewest()
    {
        var store = OpenStore();
        var thread = store.CreateThread("w", "s", "p", "a");
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 10; i++)
            store.AppendMessage(new AgentConversationMessage { ThreadId = thread.Id, Content = "m" + i, CreatedAtUtc = t0.AddMinutes(i) });

        store.GetMessages(thread.Id, maxEntries: 3).Select(m => m.Content).Should().Equal("m7", "m8", "m9");
    }

    [Theory]
    [InlineData("../threads")]
    [InlineData("..\\..\\secrets")]
    [InlineData("C:\\Windows\\win")]
    [InlineData("a/b")]
    [InlineData("")]
    public void GetMessages_PathTraversalIds_ReturnEmpty(string threadId)
    {
        // A file that a traversal id would resolve to if it were not rejected.
        File.WriteAllText(Path.Combine(_tmp.Path, "threads.jsonl"), Line("1", "leak") + "\n");
        OpenStore().GetMessages(threadId).Should().BeEmpty();
    }

    [Fact]
    public void CorruptIndex_IsBackedUp_AndThreadsRecoveredFromMessageFiles()
    {
        var store = OpenStore();
        var thread = store.CreateThread("w", "s", "p", "a");
        store.AppendMessage(new AgentConversationMessage { ThreadId = thread.Id, Content = "first", InputTokens = 2 });
        store.AppendMessage(new AgentConversationMessage { ThreadId = thread.Id, Content = "last" });

        File.WriteAllText(IndexPath, "{ corrupt");

        var reopened = OpenStore();
        var recovered = reopened.GetThread(thread.Id);
        recovered.Should().NotBeNull();
        recovered!.MessageCount.Should().Be(2);
        recovered.TotalInputTokens.Should().Be(2);
        recovered.LastMessagePreview.Should().Be("last");
        reopened.GetMessages(thread.Id).Should().HaveCount(2);

        Directory.GetFiles(Root, "threads.json.corrupt-*").Should().ContainSingle()
            .Which.Should().Match(p => File.ReadAllText(p) == "{ corrupt");
        // Index was rewritten and is valid again.
        OpenStore().GetThread(thread.Id).Should().NotBeNull();
    }

    [Fact]
    public void MissingIndex_ThreadsRecoveredFromMessageFiles()
    {
        Directory.CreateDirectory(ThreadsDir);
        File.WriteAllText(Path.Combine(ThreadsDir, "abc123.jsonl"), Line("1", "a") + "\n" + Line("2", "b") + "\n");

        var store = OpenStore();
        store.GetThread("abc123")!.MessageCount.Should().Be(2);
        File.Exists(IndexPath).Should().BeTrue();
    }

    [Fact]
    public void Index_NullEntriesAndFields_AreNormalized()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(IndexPath, "[null,{\"id\":\"t1\",\"title\":null,\"agentName\":null,\"lastMessagePreview\":null,\"workspaceId\":null},{\"id\":\"../evil\"}]");

        var store = OpenStore();
        var all = store.GetThreads("", "", "");
        all.Should().ContainSingle().Which.Id.Should().Be("t1");
        var search = () => store.SearchThreads("", "", "", "x");
        search.Should().NotThrow();
        store.GetThread("t1")!.AgentName.Should().Be("assistant");
    }

    [Fact]
    public void Index_IsWrittenAtomically_NoTempFilesLeft()
    {
        var store = OpenStore();
        for (int i = 0; i < 20; i++)
            store.CreateThread("w", "s", "p", "a" + i);
        Directory.GetFiles(Root, "*.tmp").Should().BeEmpty();
        JsonSerializer.Deserialize<List<AgentConversationThread>>(File.ReadAllText(IndexPath), IndexOpts).Should().HaveCount(20);
    }

    [Fact]
    public void ConcurrentAppends_AllMessagesPersisted()
    {
        var store = OpenStore();
        var thread = store.CreateThread("w", "s", "p", "a");

        Parallel.For(0, 100, i => store.AppendMessage(new AgentConversationMessage { ThreadId = thread.Id, Content = "m" + i }));

        var reopened = OpenStore();
        reopened.GetThread(thread.Id)!.MessageCount.Should().Be(100);
        reopened.GetMessages(thread.Id).Select(m => m.Content).Should().BeEquivalentTo(Enumerable.Range(0, 100).Select(i => "m" + i));
    }
}
