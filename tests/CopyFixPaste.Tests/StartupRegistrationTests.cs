using CopyFixPaste.Services;
using Microsoft.Win32;

namespace CopyFixPaste.Tests;

/// <summary>
/// A throwaway registry branch under HKCU that stands in for the user's hive. Each one is a top-level key of its own:
/// a shared parent that the last test deletes raced with tests creating their keys under it, which made tests fail
/// now and then (an access error from deleting a key that just got a subkey, or a key created in a deleted parent).
/// </summary>
/// <remarks>
/// Dispose deletes the key, but it never runs when the test host is killed or crashes, or when a constructor throws
/// after the key was made. So the key name carries the process ID, and the first TestRegistry of a run deletes the
/// keys of test processes that are no longer running. Keys of a run still in progress, in this or another process,
/// are left alone.
/// </remarks>
internal sealed class TestRegistry : IDisposable
{
    private const string Prefix = "CopyFixPaste.Tests-";
    private const string Parent = "Software";

    private readonly string _path = $@"{Parent}\{Prefix}{Environment.ProcessId}-{Guid.NewGuid():N}";

    static TestRegistry() => DeleteStaleKeys();

    public TestRegistry() => Root = Registry.CurrentUser.CreateSubKey(_path);

    public RegistryKey Root { get; }

    /// <summary>The same key without write access, for a write that must fail.</summary>
    public RegistryKey OpenReadOnly() => Registry.CurrentUser.OpenSubKey(_path, writable: false)!;

    public void Dispose()
    {
        Root.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_path, throwOnMissingSubKey: false);
    }

    /// <summary>Deletes the keys left behind by test processes that have ended.</summary>
    private static void DeleteStaleKeys()
    {
        try
        {
            using var parent = Registry.CurrentUser.OpenSubKey(Parent, writable: true);
            if (parent is null) return;

            foreach (var name in parent.GetSubKeyNames())
            {
                if (!name.StartsWith(Prefix, StringComparison.Ordinal) || !IsStale(parent, name)) continue;
                try { parent.DeleteSubKeyTree(name, throwOnMissingSubKey: false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    private static bool IsStale(RegistryKey parent, string name)
    {
        // "<prefix><pid>-<guid>": stale when that process has ended.
        var rest = name[Prefix.Length..];
        int dash = rest.IndexOf('-', StringComparison.Ordinal);
        if (dash > 0 && int.TryParse(rest[..dash], out int pid)) return !IsRunning(pid);

        // "<prefix><guid>", written before the process ID was added: no owner to ask, so only an empty one is deleted.
        using var key = parent.OpenSubKey(name);
        return key is { SubKeyCount: 0, ValueCount: 0 };
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false; // no process with this ID
        }
        catch (InvalidOperationException)
        {
            return false;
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
