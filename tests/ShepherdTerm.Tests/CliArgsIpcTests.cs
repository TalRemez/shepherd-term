using FluentAssertions;
using Xunit;

namespace ShepherdTerm.Tests;

/// <summary>
/// CLI argument parsing (ShepherdTerm.Cli.Program.ParseArgs) plus Main() paths that return before any pipe
/// connection is attempted (so the user's running Shepherd Term instance is never contacted).
/// </summary>
[Collection("Console")]
public class CliArgsIpcTests
{
    private static Dictionary<string, string> Parse(params string[] args) =>
        (Dictionary<string, string>)Priv.InvokeStatic(typeof(ShepherdTerm.Cli.Program), "ParseArgs", (object)args)!;

    private static int RunMain(params string[] args)
    {
        var origOut = Console.Out;
        var origErr = Console.Error;
        Console.SetOut(TextWriter.Null);
        Console.SetError(TextWriter.Null);
        try { return ShepherdTerm.Cli.Program.Main(args).GetAwaiter().GetResult(); }
        finally
        {
            Console.SetOut(origOut);
            Console.SetError(origErr);
        }
    }

    [Fact]
    public void ParseArgs_Empty() => Parse().Should().BeEmpty();

    [Fact]
    public void ParseArgs_LongOptionsWithValues()
    {
        Parse("--title", "Build done", "--body", "All good")
            .Should().Equal(new Dictionary<string, string> { ["title"] = "Build done", ["body"] = "All good" });
    }

    [Fact]
    public void ParseArgs_LongFlagWithoutValue_IsTrue()
    {
        var p = Parse("--verbose", "--name", "x", "--force");
        p["verbose"].Should().Be("true");
        p["name"].Should().Be("x");
        p["force"].Should().Be("true");
    }

    [Fact]
    public void ParseArgs_ShortOptions()
    {
        var p = Parse("-n", "ws", "-q");
        p["n"].Should().Be("ws");
        p["q"].Should().Be("true");
    }

    [Fact]
    public void ParseArgs_Positionals_NumberedIndependently()
    {
        var p = Parse("Title", "--subtitle", "s", "Body");
        p["_arg0"].Should().Be("Title");
        p["_arg1"].Should().Be("Body");
        p["subtitle"].Should().Be("s");
    }

    [Fact]
    public void ParseArgs_NegativeNumberAfterLongOption_IsValue()
    {
        Parse("--index", "-1")["index"].Should().Be("-1");
    }

    [Fact]
    public void ParseArgs_LongDashedTokenThatIsNotAShortOption_IsPositional()
    {
        Parse("-abc")["_arg0"].Should().Be("-abc");
    }

    [Fact]
    public void ParseArgs_RepeatedOption_LastWins()
    {
        Parse("--name", "a", "--name", "b")["name"].Should().Be("b");
    }

    [Fact]
    public void ParseArgs_ValuePreservesSpacesAndQuotes()
    {
        Parse("--body", "say \"hi\" it's  ok")["body"].Should().Be("say \"hi\" it's  ok");
    }

    [Fact]
    public void ParseArgs_EqualsSyntax_IsSupported()
    {
        // Regression (was a bug): "--title=Hello" is stored as key "title=Hello" with value "true" (no --key=value support).
        Parse("--title=Hello").Should().Contain("title", "Hello");
    }

    [Fact]
    public void ParseArgs_ShortOptionWithNegativeValue()
    {
        // Regression (was a bug): short options refuse any value starting with '-', so "-i -1" yields i=true and a bogus option "1".
        Parse("-i", "-1").Should().Contain("i", "-1");
    }

    [Theory]
    [InlineData("--version")]
    [InlineData("-v")]
    [InlineData("version")]
    [InlineData("help")]
    [InlineData("--help")]
    [InlineData("-h")]
    public void Main_InfoCommands_ReturnZero(string arg) => RunMain(arg).Should().Be(0);

    [Fact]
    public void Main_NoArgs_PrintsHelp_ReturnsZero() => RunMain().Should().Be(0);

    [Theory]
    [InlineData("bogus")]
    [InlineData("workspace")]
    [InlineData("workspace", "explode")]
    [InlineData("surface")]
    [InlineData("surface", "explode")]
    [InlineData("split")]
    [InlineData("split", "diagonal")]
    [InlineData("palette")]
    [InlineData("palette", "run")]
    [InlineData("focus")]
    [InlineData("send", "--pane", "p1")]
    [InlineData("send", "--text", "hi")]
    [InlineData("pane")]
    public void Main_InvalidUsage_ReturnsOne(params string[] args) => RunMain(args).Should().Be(1);

    [Fact]
    public void Main_CommandIsCaseInsensitive() => RunMain("VERSION").Should().Be(0);
}

[CollectionDefinition("Console", DisableParallelization = true)]
public class ConsoleCollection { }
