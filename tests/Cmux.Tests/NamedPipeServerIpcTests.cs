using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Cmux.Core.IPC;
using FluentAssertions;
using Xunit;

namespace Cmux.Tests;

public class NamedPipeServerArgParsingIpcTests
{
    private static Dictionary<string, string> ParseArgs(string s)
    {
        var d = new Dictionary<string, string>();
        Priv.InvokeStatic(typeof(NamedPipeServer), "ParseArgs", s, d);
        return d;
    }

    private static List<string> Split(string s) =>
        ((IEnumerable<string>)Priv.InvokeStatic(typeof(NamedPipeServer), "SplitRespectingQuotes", s)!).ToList();

    [Fact]
    public void Constructor_PipeNameFromTag()
    {
        new NamedPipeServer().PipeName.Should().Be("cmux");
        new NamedPipeServer("").PipeName.Should().Be("cmux");
        new NamedPipeServer("dev").PipeName.Should().Be("cmux-dev");
    }

    [Fact]
    public void Split_SpacesAndQuotes()
    {
        Split("a  b \"c d\" 'e f' g\"h i\"j").Should().Equal("a", "b", "c d", "e f", "gh ij");
    }

    [Fact]
    public void Split_EmptyQuotes_ProduceNothing()
    {
        Split("\"\" a").Should().Equal("a");
    }

    [Fact]
    public void Split_UnterminatedQuote_TakesRest()
    {
        Split("a \"b c").Should().Equal("a", "b c");
    }

    [Fact]
    public void ParseArgs_KeyValuePairs()
    {
        var a = ParseArgs("title=Hello body=\"Hello world\" n=3");
        a.Should().Contain("title", "Hello").And.Contain("body", "Hello world").And.Contain("n", "3");
    }

    [Fact]
    public void ParseArgs_ValueContainingEquals_KeepsRest()
    {
        ParseArgs("expr=a=b=c")["expr"].Should().Be("a=b=c");
    }

    [Fact]
    public void ParseArgs_EmptyValue()
    {
        ParseArgs("k=")["k"].Should().Be("");
    }

    [Fact]
    public void ParseArgs_DuplicateKey_LastWins()
    {
        ParseArgs("k=1 k=2")["k"].Should().Be("2");
    }

    [Fact]
    public void ParseArgs_LeadingEquals_IsPositional()
    {
        ParseArgs("=x").Should().Contain("_arg0", "=x");
    }

    [Fact]
    public void ParseArgs_PositionalOnly()
    {
        ParseArgs("one two").Should().Contain("_arg0", "one").And.Contain("_arg1", "two");
    }

    [Fact]
    [Trait("Status", "KnownBug")]
    public void ParseArgs_PositionalIndexIgnoresNamedArgs()
    {
        // BUG: positional keys use "_arg" + args.Count, so a positional after a named arg becomes _arg1 instead of _arg0.
        ParseArgs("k=v first").Should().Contain("_arg0", "first");
    }

    [Fact]
    public void ParseArgs_JsonStringMap()
    {
        var a = ParseArgs("{\"text\":\"echo hi there\",\"submit\":\"true\"}");
        a.Should().HaveCount(2);
        a["text"].Should().Be("echo hi there");
    }

    [Fact]
    public void ParseArgs_JsonWithEscapedNewline_PreservesIt()
    {
        ParseArgs("{\"text\":\"line1\\nline2\"}")["text"].Should().Be("line1\nline2");
    }

    [Fact]
    [Trait("Status", "KnownBug")]
    public void ParseArgs_JsonWithNonStringValues_IsUnderstood()
    {
        // BUG: JSON args are deserialized as Dictionary<string,string>; {"index":0} throws and falls back to
        // space-splitting the raw JSON, producing garbage keys like "{index:0}".
        var a = ParseArgs("{\"index\":0,\"submit\":true}");
        a.Should().Contain("index", "0");
    }

    [Fact]
    public void ParseArgs_MalformedJson_FallsBackToKeyValue()
    {
        var a = ParseArgs("{oops k=v");
        a["k"].Should().Be("v");
    }
}
