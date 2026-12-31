using FluentAssertions;
using ShepherdTerm.Core.Terminal;
using Xunit;

namespace ShepherdTerm.Rendering.Tests;

public class HighlightFrameTests
{
    [Fact]
    public void WarmFrames_NeverReevaluateRules()
    {
        using var h = new RenderHarness(207, 58);
        h.Builder.Highlighting = HighlightRules.Build(true, null, null);
        for (int i = 0; i < 58; i++)
            h.Feed($"line {i} with some text: warning at src/Foo/Bar.cs(12,5) see https://example.com/x/{i} ERROR 404 passed 12.5ms\r\n");
        h.Build();
        int misses = h.Builder.HighlightCache.Misses;
        for (int i = 0; i < 5; i++) h.Build();
        h.Builder.HighlightCache.Misses.Should().Be(misses);
    }
}
