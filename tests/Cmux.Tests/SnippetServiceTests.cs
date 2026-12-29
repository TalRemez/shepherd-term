using System.Text.Json;
using Cmux.Core.Models;
using Cmux.Core.Services;
using FluentAssertions;
using Xunit;

namespace Cmux.Tests;

/// <summary>
/// SnippetService persists to the real %LOCALAPPDATA%\cmux\snippets.json from its constructor and
/// from every mutating method, so only the read-only paths (Search, GetCategories, SeedDefaults)
/// are exercised, on instances created without running the constructor.
/// </summary>
public class SnippetServiceTests
{
    private static SnippetService NewService(params Snippet[] snippets) =>
        Priv.Uninitialized<SnippetService>(("_snippets", snippets.ToList()), ("_lock", new object()));

    private static List<Snippet> Seeded()
    {
        var svc = NewService();
        Priv.Invoke(svc, "SeedDefaults");
        return Priv.GetField<List<Snippet>>(svc, "_snippets");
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
        var svc = NewService(new Snippet { Name = "x" });
        var all = svc.All;
        Priv.GetField<List<Snippet>>(svc, "_snippets").Clear();
        all.Should().HaveCount(1);
    }
}
