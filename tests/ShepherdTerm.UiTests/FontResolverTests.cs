using System.IO;
using System.Windows;
using System.Windows.Media;
using ShepherdTerm.Controls;
using FluentAssertions;
using Xunit;

namespace ShepherdTerm.UiTests;

public class FontResolverTests
{
    private static HashSet<string> Set(params string[] names) => new(names, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void MissingFamily_FallsBackToFirstInstalledMonospace()
    {
        var chain = TerminalFontResolver.BuildChain("Cascadia Code", Set("Consolas", "Courier New"), nerdFont: null);
        chain[0].Should().Be("Consolas");
    }

    [Fact]
    public void InstalledRequestedFamily_ComesFirst()
    {
        var chain = TerminalFontResolver.BuildChain("Courier New", Set("Consolas", "Courier New", "Segoe UI Symbol"), nerdFont: null);
        chain.Should().Equal("Courier New", "Segoe UI Symbol");
    }

    [Fact]
    public void CommaList_KeepsInstalledEntriesInOrder_AndDropsMissingOnes()
    {
        var chain = TerminalFontResolver.BuildChain(" Nope , Lucida Console,Consolas ", Set("Consolas", "Lucida Console"), nerdFont: null);
        chain.Should().Equal("Lucida Console", "Consolas");
    }

    [Fact]
    public void NerdFont_IsAppendedAfterThePrimaryFont()
    {
        var chain = TerminalFontResolver.BuildChain("Consolas", Set("Consolas", "MesloLGM Nerd Font Mono", "Segoe UI Emoji"), "MesloLGM Nerd Font Mono");
        chain.Should().Equal("Consolas", "MesloLGM Nerd Font Mono", "Segoe UI Emoji");
    }

    [Fact]
    public void RequestedNerdFont_IsNotDuplicated()
    {
        var chain = TerminalFontResolver.BuildChain("MesloLGM Nerd Font Mono", Set("MesloLGM Nerd Font Mono"), "MesloLGM Nerd Font Mono");
        chain.Should().Equal("MesloLGM Nerd Font Mono");
    }

    [Fact]
    public void SymbolFallbacks_AreOnlyAddedWhenInstalled()
    {
        var chain = TerminalFontResolver.BuildChain("Consolas", Set("Consolas", "Segoe UI Emoji"), null);
        chain.Should().Equal("Consolas", "Segoe UI Emoji");
    }

    [Theory]
    [InlineData("MesloLGM NF", "MesloLGM Nerd Font")]
    [InlineData("MesloLGM NFM", "MesloLGM Nerd Font Mono")]
    [InlineData("MesloLGM NFP", "MesloLGM Nerd Font Propo")]
    public void AbbreviatedNerdFontNames_AreExpanded(string configured, string expected)
    {
        var installed = Set("MesloLGM Nerd Font", "MesloLGM Nerd Font Mono", "MesloLGM Nerd Font Propo");
        TerminalFontResolver.ResolveName(configured, installed).Should().Be(expected);
    }

    [Fact]
    public void PickNerdFont_PrefersMonoVariant_OverRegularAndPropo()
    {
        TerminalFontResolver.PickNerdFont(["Hack Nerd Font Propo", "Hack Nerd Font", "Hack Nerd Font Mono", "Arial"])
            .Should().Be("Hack Nerd Font Mono");
        TerminalFontResolver.PickNerdFont(["Arial", "Consolas"]).Should().BeNull();
    }

    [Fact]
    public void Resolve_UnknownFamily_UsesAnInstalledMonospaceFont() => Sta.Run(() =>
    {
        var family = TerminalFontResolver.Resolve("Definitely Not An Installed Font 7731");
        var first = family.Source.Split(',')[0].Trim();
        TerminalFontResolver.MonospaceFallbacks.Should().Contain(first);

        var typeface = new Typeface(new FontFamily(first), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        typeface.TryGetGlyphTypeface(out _).Should().BeTrue("the fallback must be a real, loadable font");
    });

    [Fact]
    public void Resolve_IncludesInstalledNerdFont() => Sta.Run(() =>
    {
        var nerd = TerminalFontResolver.NerdFont;
        var family = TerminalFontResolver.Resolve("Consolas");
        if (nerd == null)
            return; // no Nerd Font on this machine; nothing to assert

        family.Source.Should().Contain(nerd);
    });

    [Fact]
    public void Resolve_ChainCoversPowerlineGlyph_WhenANerdFontIsInstalled() => Sta.Run(() =>
    {
        if (TerminalFontResolver.NerdFont == null)
            return;

        var family = TerminalFontResolver.Resolve("Consolas");
        bool covered = family.Source.Split(',').Select(n => n.Trim()).Any(name =>
            new Typeface(new FontFamily(name), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal)
                .TryGetGlyphTypeface(out var glyphs) && glyphs.CharacterToGlyphMap.ContainsKey(0xE0B0));
        covered.Should().BeTrue("U+E0B0 (powerline) must not render as a box");
    });

    [Fact]
    public void Resolve_IsCached() => Sta.Run(() =>
    {
        TerminalFontResolver.Resolve("Consolas").Should().BeSameAs(TerminalFontResolver.Resolve("consolas"));
    });

    [Fact]
    public void InstalledFamilies_IncludePerUserFonts_WhenPresent() => Sta.Run(() =>
    {
        // oh-my-posh installs Nerd Fonts per-user (%LOCALAPPDATA%\Microsoft\Windows\Fonts);
        // they must be visible to the resolver, or icons fall back to boxes.
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\Windows\Fonts\");
        if (!Directory.Exists(dir))
            return;

        var userFamilies = Fonts.GetFontFamilies(dir).SelectMany(f => f.FamilyNames.Values).ToList();
        if (userFamilies.Count == 0)
            return;

        TerminalFontResolver.InstalledFamilies.Should().Contain(userFamilies.First());
    });
}
