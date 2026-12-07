using CopyFixPaste.Services;
using Microsoft.Win32;

namespace CopyFixPaste.Tests;

/// <summary>A throwaway registry branch under HKCU that stands in for the user's hive.</summary>
internal sealed class TestRegistry : IDisposable
{
    private const string Parent = @"Software\CopyFixPaste.Tests";
    private readonly string _path = Parent + @"\" + Guid.NewGuid().ToString("N");

    public TestRegistry() => Root = Registry.CurrentUser.CreateSubKey(_path);

    public RegistryKey Root { get; }

    public void Dispose()
    {
        Root.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_path, throwOnMissingSubKey: false);
        using var parent = Registry.CurrentUser.OpenSubKey(Parent);
        if (parent is { SubKeyCount: 0, ValueCount: 0 })
        {
            try { Registry.CurrentUser.DeleteSubKey(Parent, throwOnMissingSubKey: false); }
            catch (InvalidOperationException) { } // another test created a key in the meantime
        }
    }
}

public sealed class StartupRegistrationTests : IDisposable
{
    private const string Exe = @"C:\Program Files\CopyFixPaste\CopyFixPaste.exe";
    private readonly TestRegistry _registry = new();

    public void Dispose() => _registry.Dispose();

    private StartupRegistration For(string exe) => new(_registry.Root, exe);

    private object? RunValue()
    {
        using var run = _registry.Root.OpenSubKey(StartupRegistration.RunKey);
        return run?.GetValue(StartupRegistration.ValueName);
    }

    private void SetApproved(byte firstByte)
    {
        using var approved = _registry.Root.CreateSubKey(StartupRegistration.ApprovedKey);
        approved.SetValue(StartupRegistration.ValueName, new byte[] { firstByte, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
    }

    [Fact]
    public void Off_by_default() => Assert.False(For(Exe).IsEnabled);

    [Fact]
    public void Turning_on_writes_the_quoted_path_and_turning_off_removes_it()
    {
        var startup = For(Exe);

        startup.SetEnabled(true);
        Assert.Equal($"\"{Exe}\"", RunValue());
        Assert.True(startup.IsEnabled);

        startup.SetEnabled(false);
        Assert.Null(RunValue());
        Assert.False(startup.IsEnabled);
    }

    [Fact]
    public void An_entry_for_a_moved_exe_counts_as_off()
    {
        For(@"C:\Old\CopyFixPaste.exe").SetEnabled(true);

        Assert.False(For(Exe).IsEnabled);
    }

    [Fact]
    public void Turned_off_in_Windows_startup_apps_counts_as_off_until_turned_on_again()
    {
        var startup = For(Exe);
        startup.SetEnabled(true);
        SetApproved(0x03);
        Assert.False(startup.IsEnabled);

        startup.SetEnabled(true);
        Assert.True(startup.IsEnabled);
    }

    [Fact]
    public void Turned_on_in_Windows_startup_apps_counts_as_on()
    {
        var startup = For(Exe);
        startup.SetEnabled(true);
        SetApproved(0x02);

        Assert.True(startup.IsEnabled);
    }
}
