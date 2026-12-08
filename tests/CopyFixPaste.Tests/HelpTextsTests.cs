using System.Text.RegularExpressions;

namespace CopyFixPaste.Tests;

/// <summary>Reads the XAML sources, so a help key without a text or a setting without help fails here, not on screen.</summary>
public partial class HelpTextsTests
{
    [GeneratedRegex(""""Help\.Key(?:="|" Value=")([^"]+)"""")]
    private static partial Regex HelpKey();

    [GeneratedRegex("""<local:SettingRow(?=[\s>])[^>]*>""")]
    private static partial Regex SettingRowTag();

    private static IEnumerable<(string File, string Text)> Xaml() =>
        Directory.EnumerateFiles(Path.Combine(TestPaths.SourceFolder(), "UI"), "*.xaml").Select(file => (Path.GetFileName(file), File.ReadAllText(file)));

    [Fact]
    public void Every_help_key_used_in_XAML_has_a_text()
    {
        var keys = Xaml().SelectMany(x => HelpKey().Matches(x.Text).Select(m => (x.File, Key: m.Groups[1].Value))).ToList();

        Assert.True(keys.Count > 50, $"only {keys.Count} help keys found");
        Assert.DoesNotContain(keys, k => string.IsNullOrWhiteSpace(HelpTexts.Get(k.Key)));
    }

    [Fact]
    public void Every_setting_row_has_a_help_key()
    {
        var settings = Xaml().Single(x => x.File == "SettingsWindow.xaml").Text;

        Assert.DoesNotContain(SettingRowTag().Matches(settings).Select(m => m.Value), tag => !tag.Contains("Help.Key=", StringComparison.Ordinal));
    }

    [Fact]
    public void Texts_are_short()
    {
        var keys = Xaml().SelectMany(x => HelpKey().Matches(x.Text).Select(m => m.Groups[1].Value)).Distinct();

        Assert.All(keys, key => Assert.InRange(HelpTexts.Get(key)!.Length, 10, 320));
    }
}
