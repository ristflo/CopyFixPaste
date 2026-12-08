using CopyFixPaste.Configuration;

namespace CopyFixPaste.Tests;

/// <summary>Where the config is found, with a fake exe folder and a fake %LOCALAPPDATA%.</summary>
public sealed class ConfigLocatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "CopyFixPaste.Tests", "locate-" + Guid.NewGuid().ToString("N"));
    private readonly string _exe;
    private readonly string _localAppData;
    private readonly ConfigLocator _locator;

    public ConfigLocatorTests()
    {
        _exe = Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;
        _localAppData = Directory.CreateDirectory(Path.Combine(_root, "local")).FullName;
        _locator = new ConfigLocator(_exe, _localAppData);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static void Touch(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "{}");
    }

    [Fact]
    public void The_file_next_to_the_exe_comes_first()
    {
        Touch(_locator.ExeFolderFile);
        Touch(_locator.FallbackFile);

        var location = _locator.Locate();

        Assert.Equal(new ConfigLocation(_locator.ExeFolderFile, ConfigOrigin.NextToExe), location);
        Assert.Equal(_exe, location.DataFolder);
    }

    [Fact]
    public void The_fallback_folder_is_used_when_the_exe_folder_has_none()
    {
        Touch(_locator.FallbackFile);

        Assert.Equal(new ConfigLocation(_locator.FallbackFile, ConfigOrigin.Fallback), _locator.Locate());
    }

    [Fact]
    public void A_backup_alone_counts_as_found()
    {
        Touch(ConfigStore.BackupPath(_locator.ExeFolderFile));

        Assert.Equal(ConfigOrigin.NextToExe, _locator.Locate().Origin);
    }

    [Fact]
    public void A_first_start_goes_next_to_a_writable_exe()
    {
        var location = _locator.Locate();

        Assert.Equal(new ConfigLocation(_locator.ExeFolderFile, ConfigOrigin.FirstStart), location);
        Assert.Empty(Directory.GetFiles(_exe)); // the write probe leaves nothing behind
    }

    [Fact]
    public void A_first_start_finds_the_1_1_settings()
    {
        Touch(_locator.LegacyFile);

        var location = _locator.Locate();

        Assert.Equal(ConfigOrigin.FirstStart, location.Origin);
        Assert.Equal(Path.Combine(_localAppData, "CopyFixPaste", "settings.json"), location.LegacyFile);
    }

    [Fact]
    public void A_folder_that_does_not_exist_is_not_writable()
    {
        Assert.False(ConfigLocator.IsWritable(Path.Combine(_root, "missing")));
        Assert.True(ConfigLocator.IsWritable(_exe));
    }
}
