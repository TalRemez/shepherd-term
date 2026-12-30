using System.Text.Json;
using ShepherdTerm.Core.Models;
using ShepherdTerm.Core.Services;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// Every SnippetService here is rooted in a per-test temp directory via the
/// <c>SnippetService(string dataDirectory)</c> constructor, so the real
/// %LOCALAPPDATA%\ShepherdTerm\snippets.json is never read or written.
/// </summary>
public sealed class SnippetServiceTests : IDisposable
{
    private readonly TempDir _tmp = new();

    public void Dispose() => _tmp.Dispose();

    private string SnippetsFile => Path.Combine(_tmp.Path, "snippets.json");

    private static JsonSerializerOptions Opts => Priv.GetStaticField<JsonSerializerOptions>(typeof(SnippetService), "JsonOptions");

    /// <summary>Creates a service whose backing file already contains exactly <paramref name="snippets"/>.</summary>
    private SnippetService NewService(params Snippet[] snippets)
    {
        File.WriteAllText(SnippetsFile, JsonSerializer.Serialize(snippets.ToList(), Opts));
        return new SnippetService(_tmp.Path);
    }

    private List<Snippet> Seeded()
    {
        using var fresh = new TempDir();
        return new SnippetService(fresh.Path).All.ToList();
    }

    // ── Snippet model ──────────────────────────────────────────────────

    [Fact]
    public void Resolve_ReplacesKnownPlaceholders_LeavesUnknown()
    {
        var s = new Snippet { Content = "ssh {{user}}@{{host}} -p {{port}}" };
        s.Resolve(new Dictionary<string, string> { ["user"] = "bob", ["host"] = "example.com" })
            .Should().Be("ssh bob@example.com -p {{port}}");
    }

    [Fact]
    public void Resolve_NullOrEmptyParameters_ReturnsContent()
    {
        var s = new Snippet { Content = "echo {{x}}" };
        s.Resolve(null).Should().Be("echo {{x}}");
        s.Resolve(new Dictionary<string, string>()).Should().Be("echo {{x}}");
        s.Resolve().Should().Be("echo {{x}}");
    }

    [Fact]
    public void Resolve_RepeatedPlaceholder_ReplacedEverywhere()
    {
        var s = new Snippet { Content = "{{a}}-{{a}}" };
        s.Resolve(new Dictionary<string, string> { ["a"] = "1" }).Should().Be("1-1");
    }

    [Fact]
    public void Resolve_ValueContainingRegexSpecials_InsertedLiterally()
    {
        var s = new Snippet { Content = "echo {{v}}" };
        s.Resolve(new Dictionary<string, string> { ["v"] = "$1 $$ {{v}}" }).Should().Be("echo $1 $$ {{v}}");
    }

    [Fact]
    public void Resolve_IsCaseSensitiveOnKeys()
    {
        var s = new Snippet { Content = "{{Name}}" };
        s.Resolve(new Dictionary<string, string> { ["name"] = "x" }).Should().Be("{{Name}}");
    }

    [Fact]
    public void GetPlaceholders_ReturnsDistinctInOrder()
    {
        var s = new Snippet { Content = "{{b}} {{a}} {{b}} {{ c }} {{d-e}} {not}" };
        s.GetPlaceholders().Should().Equal("b", "a");
    }

    [Fact]
    public void Snippet_Defaults()
    {
        var s = new Snippet();
        s.Id.Should().NotBeNullOrEmpty();
        s.Category.Should().Be("General");
        s.Tags.Should().BeEmpty();
        s.UseCount.Should().Be(0);
        s.IsFavorite.Should().BeFalse();
    }

    [Fact]
    public void Snippet_JsonRoundTrip_WithServiceOptions()
    {
        var opts = Priv.GetStaticField<JsonSerializerOptions>(typeof(SnippetService), "JsonOptions");
        var s = new Snippet { Name = "n", Content = "c {{x}}", Tags = ["a", "b"], IsFavorite = true, UseCount = 4 };
        var json = JsonSerializer.Serialize(new List<Snippet> { s }, opts);
        json.Should().Contain("\"isFavorite\": true");
        var back = JsonSerializer.Deserialize<List<Snippet>>(json, opts)!.Single();
        back.Id.Should().Be(s.Id);
        back.Tags.Should().Equal("a", "b");
        back.UseCount.Should().Be(4);
    }

    // ── SnippetService read paths ──────────────────────────────────────

    [Fact]
    public void SeedDefaults_ProducesTenUniqueSnippets()
    {
        var seeded = Seeded();
        seeded.Should().HaveCount(10);
        seeded.Select(s => s.Id).Should().OnlyHaveUniqueItems();
        seeded.Select(s => s.Name).Should().OnlyHaveUniqueItems();
        seeded.Count(s => s.IsFavorite).Should().Be(2);
    }

    [Fact]
    public void SeedDefaults_PlaceholdersAreDetected()
    {
        var seeded = Seeded();
        seeded.Single(s => s.Name == "SSH Connect").GetPlaceholders().Should().Equal("user", "host");
        seeded.Single(s => s.Name == "Kill Port").GetPlaceholders().Should().Equal("port");
        // Docker's Go-template "{{.ID}}" is not a placeholder (contains '.').
        seeded.Single(s => s.Name == "Docker PS").GetPlaceholders().Should().BeEmpty();
    }

    [Fact]
    public void Search_EmptyQuery_OrdersFavoritesThenUseCount()
    {
        var a = new Snippet { Name = "a", UseCount = 1 };
        var b = new Snippet { Name = "b", UseCount = 10 };
        var c = new Snippet { Name = "c", IsFavorite = true };
        var svc = NewService(a, b, c);
        svc.Search("  ").Select(s => s.Name).Should().Equal("c", "b", "a");
    }

    [Theory]
    [InlineData("GIT", 3)]          // name/category/tag
    [InlineData("staged", 1)]      // tag + description
    [InlineData("--graph", 1)]     // content
    [InlineData("powershell", 2)]  // category
    [InlineData("nonexistent", 0)]
    public void Search_MatchesAcrossFields(string query, int expected)
    {
        var svc = NewService(Seeded().ToArray());
        svc.Search(query).Should().HaveCount(expected);
    }

    [Fact]
    public void Search_TrimsQuery()
    {
        var svc = NewService(Seeded().ToArray());
        svc.Search("  ssh  ").Should().ContainSingle().Which.Name.Should().Be("SSH Connect");
    }

    [Fact]
    public void Search_NullDescription_DoesNotThrow()
    {
        var svc = NewService(new Snippet { Name = "x", Description = null });
        svc.Search("y").Should().BeEmpty();
    }

    [Fact]
    public void GetCategories_DistinctCaseInsensitiveSorted()
    {
        var svc = NewService(
            new Snippet { Category = "git" },
            new Snippet { Category = "Docker" },
            new Snippet { Category = "Git" },
            new Snippet { Category = "alpha" });
        var cats = svc.GetCategories();
        cats.Should().HaveCount(3);
        cats[0].Should().Be("alpha");
        cats[1].Should().Be("Docker");
        cats[2].Should().BeEquivalentTo("git");
    }

    [Fact]
    public void All_ReturnsSnapshot()
    {
        var x = new Snippet { Name = "x" };
        var svc = NewService(x);
        var all = svc.All;
        svc.Delete(x.Id);
        all.Should().HaveCount(1);
        svc.All.Should().BeEmpty();
    }

    // ── Persistence round-trips (temp directory only) ──────────────────

    [Fact]
    public void FirstRun_SeedsDefaults_AndWritesFile()
    {
        var svc = new SnippetService(_tmp.Path);
        svc.All.Should().HaveCount(10);
        svc.FilePath.Should().Be(SnippetsFile);
        File.Exists(SnippetsFile).Should().BeTrue();
        JsonSerializer.Deserialize<List<Snippet>>(File.ReadAllText(SnippetsFile), Opts).Should().HaveCount(10);
    }

    [Fact]
    public void Constructor_CreatesMissingDirectory()
    {
        var dir = Path.Combine(_tmp.Path, "a", "b");
        new SnippetService(dir).All.Should().HaveCount(10);
        File.Exists(Path.Combine(dir, "snippets.json")).Should().BeTrue();
    }

    [Fact]
    public void AddUpdateDeleteIncrement_PersistAcrossInstances()
    {
        var svc = NewService();
        var changes = 0;
        svc.SnippetsChanged += () => changes++;

        var s = new Snippet { Name = "Deploy 🚀", Content = "kubectl apply -f {{file}}", Category = "Kübernetes", Tags = ["k8s", "日本"] };
        svc.Add(s);
        svc.IncrementUseCount(s.Id);
        svc.IncrementUseCount(s.Id);
        svc.Update(new Snippet { Id = s.Id, Name = "Deploy v2", Content = s.Content, Category = s.Category, Tags = s.Tags, UseCount = 2, IsFavorite = true });
        var other = new Snippet { Name = "tmp" };
        svc.Add(other);
        svc.Delete(other.Id);
        changes.Should().Be(6);

        var reloaded = new SnippetService(_tmp.Path).All.Should().ContainSingle().Subject;
        reloaded.Id.Should().Be(s.Id);
        reloaded.Name.Should().Be("Deploy v2");
        reloaded.Category.Should().Be("Kübernetes");
        reloaded.Tags.Should().Equal("k8s", "日本");
        reloaded.UseCount.Should().Be(2);
        reloaded.IsFavorite.Should().BeTrue();
        Directory.GetFiles(_tmp.Path, "*.tmp").Should().BeEmpty();
    }

    [Fact]
    public void Update_UnknownId_IsIgnored()
    {
        var svc = NewService(new Snippet { Name = "a" });
        svc.Update(new Snippet { Name = "ghost" });
        new SnippetService(_tmp.Path).All.Should().ContainSingle().Which.Name.Should().Be("a");
    }

    [Fact]
    public void Add_Null_Throws()
    {
        var svc = NewService();
        var act = () => svc.Add(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void DeletingEverySnippet_DoesNotResurrectDefaults()
    {
        // Regression: an empty (but valid) snippets.json used to be treated like a missing file and re-seeded.
        var svc = new SnippetService(_tmp.Path);
        foreach (var s in svc.All) svc.Delete(s.Id);

        new SnippetService(_tmp.Path).All.Should().BeEmpty();
    }

    [Theory]
    [InlineData("{ this is not json")]
    [InlineData("{\"name\":\"object not array\"}")]
    [InlineData("null")]
    public void CorruptFile_ReseedsDefaults_AndKeepsBackupOfOriginal(string content)
    {
        File.WriteAllText(SnippetsFile, content);

        var svc = new SnippetService(_tmp.Path);

        svc.All.Should().HaveCount(10);
        var backup = Directory.GetFiles(_tmp.Path, "snippets.json.corrupt-*").Should().ContainSingle().Subject;
        File.ReadAllText(backup).Should().Be(content);
    }

    [Fact]
    public void NullEntriesAndNullFields_AreNormalized()
    {
        File.WriteAllText(SnippetsFile,
            "[null,{\"id\":\"\",\"name\":null,\"content\":null,\"category\":null,\"tags\":null,\"description\":null},{\"name\":\"ok\",\"tags\":[\"a\",null]}]");

        var svc = new SnippetService(_tmp.Path);

        svc.All.Should().HaveCount(2);
        svc.All.Should().OnlyContain(s => s.Name != null && s.Content != null && s.Tags != null && !string.IsNullOrEmpty(s.Id));
        svc.All[0].Category.Should().Be("General");
        svc.All[1].Tags.Should().Equal("a");
        var search = () => svc.Search("zzz");
        search.Should().NotThrow();
        svc.GetCategories().Should().NotContainNulls();
    }

    [Fact]
    public void ConcurrentMutations_AllPersisted()
    {
        var svc = NewService();

        Parallel.For(0, 100, i => svc.Add(new Snippet { Name = "s" + i, Content = "echo " + i }));
        Parallel.ForEach(svc.All, s => svc.IncrementUseCount(s.Id));

        var reloaded = new SnippetService(_tmp.Path).All;
        reloaded.Should().HaveCount(100);
        reloaded.Should().OnlyContain(s => s.UseCount == 1);
        Directory.GetFiles(_tmp.Path, "*.tmp").Should().BeEmpty();
    }

    [Fact]
    public void LargeSnippetFile_RoundTrips()
    {
        var many = Enumerable.Range(0, 2000)
            .Select(i => new Snippet { Name = $"n{i}", Content = new string('x', 500) + " ✓ " + i })
            .ToArray();
        var svc = NewService(many);
        svc.All.Should().HaveCount(2000);
        svc.Search("✓ 1999").Should().ContainSingle();
    }
}
