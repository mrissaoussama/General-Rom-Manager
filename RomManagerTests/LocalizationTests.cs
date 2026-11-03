using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;
using AvaloniaUI.Resources;
using AwesomeAssertions;

namespace RomManagerTests;

public class LocalizationTests
{
    private static IEnumerable<(string Key, string Value)> AllStrings() =>
        Strings.ResourceManager.GetResourceSet(CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: true)!
            .Cast<DictionaryEntry>().Select(e => ((string)e.Key, (string)e.Value!));

    [Fact]
    public void EveryStringHasText() =>
        AllStrings().Where(s => string.IsNullOrWhiteSpace(s.Value)).Should().BeEmpty();

    // A broken placeholder ("{0" or "{0:N0") would throw when the UI formats it. Strings without numbered
    // placeholders are shown as they are ("{rom}" in the emulator hint is literal text).
    [Fact]
    public void EveryFormatStringFormats()
    {
        var args = Enumerable.Repeat<object>(new AnyFormat(), 10).ToArray();
        foreach (var (key, value) in AllStrings().Where(s => Regex.IsMatch(s.Value, @"\{\d")))
        {
            var act = () => string.Format(CultureInfo.InvariantCulture, value, args);
            act.Should().NotThrow(key);
        }
    }

    // Values pasted from C# interpolated strings ("{1}others.Count", ", $Europe") show code to the user.
    [Fact]
    public void NoValueContainsCode()
    {
        var code = new Regex(@"\$[A-Za-z{]|\.(Count|Length|Name|Value)\b|\}[A-Za-z]+\.[A-Za-z]|\{[A-Za-z_][A-Za-z0-9_.]*\.[A-Za-z]");
        AllStrings().Where(s => code.IsMatch(s.Value)).Select(s => $"{s.Key}: {s.Value}").Should().BeEmpty();
    }

    // Every numbered placeholder up to the highest one is used: "{0} … {2}" without {1} is a dropped argument.
    [Fact]
    public void PlaceholdersHaveNoGaps()
    {
        foreach (var (key, value) in AllStrings())
        {
            var used = Regex.Matches(value, @"(?<!\{)\{(\d+)(?:[,:][^}]*)?\}").Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToHashSet();
            if (used.Count == 0) continue;
            Enumerable.Range(0, used.Max() + 1).Should().BeSubsetOf(used, key);
        }
    }

    [Fact]
    public void OneGameOneRomSummaryFormats()
    {
        var text = string.Format(CultureInfo.InvariantCulture, Strings.Console_GameSHaveSeveralVersionsRegionPriorityOthersCoun, 3, string.Join(", ", "USA", "Europe"), 4);
        text.Should().Be("3 game(s) have several versions. Region priority: USA, Europe. 4 file(s) will move.");
    }

    [Fact]
    public void Labels_UseResourcesAndFallBackToTheKey()
    {
        Labels.Property("TitleID").Should().Be("Title ID");
        Labels.Property("Release Date").Should().Be("Release date");
        Labels.Property("SomeModuleProperty").Should().Be("SomeModuleProperty");
        Labels.Property("SomeModuleProperty", "Module header").Should().Be("Module header");
        Labels.Value("HasUpdate").Should().Be("Has update");
        Labels.Value("Europe").Should().Be("Europe");
    }

    private sealed class AnyFormat : IFormattable
    {
        public string ToString(string? format, IFormatProvider? provider) => "x";
    }
}
