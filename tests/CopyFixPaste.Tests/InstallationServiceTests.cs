using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services;
using CopyFixPaste.Services.Installation;
using Microsoft.Win32;

namespace CopyFixPaste.Tests;

/// <summary>Writes shortcuts as small text files, so no test touches the Start menu or the shell.</summary>
internal sealed class FakeShortcuts : IShortcutFile
{
    public void Create(string linkPath, string targetPath, string description)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
        File.WriteAllText(linkPath, targetPath);
    }

    public string? ReadTarget(string linkPath) => File.Exists(linkPath) ? File.ReadAllText(linkPath) : null;
}

public sealed class InstallationServiceTests : IDisposable
{
    private readonly TempFolder _temp = new("install-");
    private readonly TestRegistry _registry = new();
    private readonly InstallPaths _paths;
    private readonly InstallationService _service;

    public InstallationServiceTests()
    {
        _paths = new InstallPaths(Path.Combine(_temp.Path, @"Local\Programs\CopyFixPaste"), Path.Combine(_temp.Path, @"StartMenu\Programs"));
        _service = new InstallationService(_registry.Root, _paths, new FakeShortcuts());
    }

    public void Dispose()
    {
        _registry.Dispose();
        _temp.Dispose();
    }

    /// <summary>An unpacked portable package in a Downloads folder, with its settings and statistics next to it.</summary>
    private string Portable(string folder = @"Downloads\CopyFixPaste-2.0-win-x64-portable", bool withData = true)
    {
        var exe = _temp.File($@"{folder}\CopyFixPaste.exe", "exe");
        _temp.File($@"{folder}\README.md", "# CopyFixPaste\n");
        _temp.File($@"{folder}\LICENSE.txt", TestSetup.License);
        _temp.File($@"{folder}\THIRD-PARTY-NOTICES.txt", "CopyFixPaste includes the following third-party software.");
        foreach (var license in AppFiles.LicenseFiles) _temp.File($@"{folder}\licenses\{license}", TestSetup.License);
        if (withData)
        {
            _temp.File($@"{folder}\CopyFixPaste.settings.jsonc", "{ \"ConfigVersion\": 3 }");
            _temp.File($@"{folder}\CopyFixPaste.stats.json", "{}");
        }
        return exe;
    }

    private static readonly string[] ProgramFiles = ["CopyFixPaste.exe", "CopyFixPaste.exe.old", "README.md", "LICENSE.txt", "THIRD-PARTY-NOTICES.txt"];

    private object? Value(string name)
    {
        using var key = _registry.Root.OpenSubKey(InstallationService.UninstallKey);
        return key?.GetValue(name);
    }

    [Fact]
    public void Installed_means_running_from_the_install_folder()
    {
        Assert.True(_service.IsInstalled(Path.Combine(_paths.InstallFolder, "CopyFixPaste.exe")));
        Assert.True(_service.IsInstalled(Path.Combine(_paths.InstallFolder.ToUpperInvariant() + "\\", "CopyFixPaste.exe")));
        Assert.False(_service.IsInstalled(Portable()));
    }

    [Fact]
    public void A_build_of_the_source_tree_is_a_dev_build()
    {
        _temp.File(@"repo\CopyFixPaste.csproj", "<Project/>");
        var output = Directory.CreateDirectory(Path.Combine(_temp.Path, @"repo\bin\Release\net10.0-windows\win-x64")).FullName;

        Assert.True(InstallationService.IsDevBuild(output));
        Assert.False(InstallationService.IsDevBuild(Path.GetDirectoryName(Portable())!));
        var tooDeep = Directory.CreateDirectory(Path.Combine(_temp.Path, @"repo\a\b\c\d\e\f")).FullName;
        Assert.False(InstallationService.IsDevBuild(tooDeep));
    }

    [Fact]
    public void Install_copies_the_package_and_the_settings_and_registers_the_copy()
    {
        var exe = Portable();
        var folder = Path.GetDirectoryName(exe)!;

        var installed = _service.Install(exe, folder).Exe;

        Assert.Equal(_paths.InstalledExe, installed);
        foreach (var name in new[] { "CopyFixPaste.exe", "README.md", "LICENSE.txt", "THIRD-PARTY-NOTICES.txt", @"licenses\Apache-2.0.txt",
                     "CopyFixPaste.settings.jsonc", "CopyFixPaste.stats.json" })
        {
            Assert.True(File.Exists(Path.Combine(_paths.InstallFolder, name)), name);
        }
        Assert.True(File.Exists(exe)); // the copy that ran it stays

        Assert.Equal(installed, File.ReadAllText(_paths.ShortcutPath));
        Assert.Equal("CopyFixPaste", Value("DisplayName"));
        Assert.Equal(AppInfo.FullVersion, Value("DisplayVersion"));
        Assert.Equal("ristflo", Value("Publisher"));
        Assert.Equal(_paths.InstallFolder, Value("InstallLocation"));
        Assert.Equal(installed, Value("DisplayIcon"));
        Assert.Equal($"\"{installed}\" --uninstall", Value("UninstallString"));
        Assert.Equal(1, Value("NoModify"));
        Assert.Equal(1, Value("NoRepair"));
        Assert.Equal(0, Value("EstimatedSize")); // a 3-byte exe
        Assert.True(_service.RegisteredFor(installed));
    }

    [Fact]
    public void Install_moves_start_with_Windows_to_the_installed_copy_only_when_it_was_on()
    {
        var exe = Portable();
        new StartupRegistration(_registry.Root, exe).SetEnabled(true);

        var installed = _service.Install(exe, Path.GetDirectoryName(exe)!).Exe;

        Assert.True(new StartupRegistration(_registry.Root, installed).IsEnabled);
        Assert.False(new StartupRegistration(_registry.Root, exe).IsEnabled);
    }

    [Fact]
    public void A_run_entry_turned_off_in_Windows_moves_and_stays_off()
    {
        var exe = Portable();
        new StartupRegistration(_registry.Root, exe).SetEnabled(true);
        var turnedOff = new byte[12] { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
        using (var approved = _registry.Root.CreateSubKey(StartupRegistration.ApprovedKey))
            approved.SetValue(StartupRegistration.ValueName, turnedOff, RegistryValueKind.Binary);

        var installed = _service.Install(exe, Path.GetDirectoryName(exe)!).Exe;

        var moved = new StartupRegistration(_registry.Root, installed);
        Assert.True(moved.PointsHere);
        Assert.False(moved.IsEnabled); // still off, as the user chose in Windows
        using var state = _registry.Root.OpenSubKey(StartupRegistration.ApprovedKey)!;
        Assert.Equal(turnedOff, state.GetValue(StartupRegistration.ValueName));
    }

    [Fact]
    public void Install_without_start_with_Windows_adds_no_run_entry()
    {
        var exe = Portable();

        var installed = _service.Install(exe, Path.GetDirectoryName(exe)!).Exe;

        Assert.False(new StartupRegistration(_registry.Root, installed).PointsHere);
    }

    [Fact]
    public void Install_keeps_the_settings_of_an_earlier_installation_and_leaves_settings_from_elsewhere()
    {
        var exe = Portable();
        var existing = _temp.File(Path.Combine(_paths.InstallFolder, "CopyFixPaste.settings.jsonc"), "installed settings");

        var copies = _service.PlanInstall(exe, Path.GetDirectoryName(exe)!);
        Assert.DoesNotContain(copies, c => c.Target.EndsWith(".jsonc", StringComparison.Ordinal));

        _service.Install(exe, Path.GetDirectoryName(exe)!);
        Assert.Equal("installed settings", File.ReadAllText(existing));

        // Settings in the fallback folder are found by the installed copy there; nothing is copied.
        Assert.Single(_service.PlanInstall(Portable(@"Elsewhere\CopyFixPaste", withData: false), Path.Combine(_temp.Path, "fallback")),
            c => c.Target == _paths.InstalledExe);
    }

    [Fact]
    public void Install_says_whether_the_settings_file_was_copied()
    {
        var exe = Portable();
        var folder = Path.GetDirectoryName(exe)!;
        Assert.True(_service.Install(exe, folder).SettingsCopied);
        Assert.False(_service.Install(exe, folder).SettingsCopied); // the installed copy has its own now

        // Only the statistics are there: the settings of this copy, if any, are in its backup.
        File.Delete(Path.Combine(_paths.InstallFolder, "CopyFixPaste.settings.jsonc"));
        File.Move(Path.Combine(folder, "CopyFixPaste.settings.jsonc"), Path.Combine(folder, "CopyFixPaste.settings.jsonc.bak"));
        Assert.False(_service.Install(exe, folder).SettingsCopied);
    }

    [Fact]
    public void Another_programs_readme_next_to_a_portable_exe_is_neither_copied_nor_deleted()
    {
        var exe = _temp.File(@"Downloads\CopyFixPaste.exe", "exe");
        var readme = _temp.File(@"Downloads\README.md", "# Some other project");
        var notices = _temp.File(@"Downloads\THIRD-PARTY-NOTICES.txt", "Other notices");
        var license = _temp.File(@"Downloads\LICENSE.txt", "MIT License");

        Assert.Single(_service.PlanInstall(exe, Path.Combine(_temp.Path, "fallback")));
        var plan = _service.PlanRemoval(exe, Path.Combine(_temp.Path, "fallback"), deleteSettings: false);

        Assert.Equal([exe], plan.Files);
        Assert.DoesNotContain(readme, plan.Files);
        Assert.DoesNotContain(notices, plan.Files);
        Assert.DoesNotContain(license, plan.Files);
    }

    [Fact]
    public void Deleting_a_copy_in_Downloads_never_removes_the_Downloads_folder()
    {
        var exe = Portable(@"Downloads", withData: true);
        var downloads = Path.GetDirectoryName(exe)!;

        var plan = _service.PlanRemoval(exe, downloads, deleteSettings: true);

        Assert.DoesNotContain(downloads, plan.Folders);
        Assert.Contains(Path.Combine(downloads, "licenses"), plan.Folders);
        Assert.Contains(Path.Combine(downloads, "logs"), plan.Folders);
        Assert.Contains(Path.Combine(downloads, "README.md"), plan.Files);
        Assert.Contains(Path.Combine(downloads, "CopyFixPaste.settings.jsonc"), plan.Files);
    }

    [Fact]
    public void Removal_without_settings_deletes_only_the_program()
    {
        var exe = Portable();
        var folder = Path.GetDirectoryName(exe)!;
        _temp.File(Path.Combine(folder, "CopyFixPaste.exe.old"), "old");

        var plan = _service.PlanRemoval(exe, folder, deleteSettings: false);

        var expected = ProgramFiles
            .Concat(AppFiles.LicenseFiles.Select(l => Path.Combine("licenses", l)))
            .Select(name => Path.Combine(folder, name));
        Assert.Equal(expected.Order(), plan.Files.Order());
        Assert.Equal([Path.Combine(folder, "licenses"), folder], plan.Folders);
    }

    [Fact]
    public void Removal_with_settings_lists_the_data_files_by_name_even_those_written_at_exit()
    {
        var exe = Portable(withData: false);
        var data = Path.Combine(_temp.Path, @"Local\CopyFixPaste");
        _temp.File(Path.Combine(data, "CopyFixPaste.settings.v4.bak.jsonc"), "{}");
        _temp.File(Path.Combine(data, "CopyFixPaste.settings.damaged-20261208-101500.jsonc"), "{");
        _temp.File(Path.Combine(data, "CopyFixPaste.stats.damaged-20261208-101500.json"), "{");
        _temp.File(Path.Combine(data, @"updates\CopyFixPaste-2.1-win-x64-portable.zip"), "zip");
        _temp.File(Path.Combine(data, @"updates\CopyFixPaste-2.1\CopyFixPaste.exe"), "new");
        _temp.File(Path.Combine(data, @"updates\CopyFixPaste-2.1\licenses\Apache-2.0.txt"), "license");
        // What an earlier 2.0 build wrote: generic names, ours in a folder named CopyFixPaste.
        _temp.File(Path.Combine(data, @"logs\diagnostics.log"), "log");
        _temp.File(Path.Combine(data, @"updates\2.0.9\CopyFixPaste.exe"), "old staging");
        var foreign = _temp.File(Path.Combine(data, "notes.txt"), "the user's");

        var plan = _service.PlanRemoval(exe, data, deleteSettings: true);

        foreach (var name in new[]
                 {
                     "CopyFixPaste.settings.jsonc", "CopyFixPaste.settings.jsonc.bak", "CopyFixPaste.stats.json",
                     @"logs\CopyFixPaste.diagnostics.log", @"logs\CopyFixPaste.diagnostics.1.log", "CopyFixPaste.settings.v4.bak.jsonc",
                     "CopyFixPaste.settings.damaged-20261208-101500.jsonc", "CopyFixPaste.stats.damaged-20261208-101500.json",
                     @"updates\CopyFixPaste-2.1-win-x64-portable.zip", @"updates\CopyFixPaste-2.1\CopyFixPaste.exe",
                     @"updates\CopyFixPaste-2.1\licenses\Apache-2.0.txt", @"logs\diagnostics.log", @"updates\2.0.9\CopyFixPaste.exe",
                 })
        {
            Assert.Contains(Path.Combine(data, name), plan.Files);
        }
        Assert.DoesNotContain(foreign, plan.Files);
        Assert.All(plan.Files, file => Assert.DoesNotContain('*', file));

        // Deeper folders come first, and the data folder (named CopyFixPaste) is removed last, if empty.
        var folders = plan.Folders.ToList();
        Assert.True(folders.IndexOf(Path.Combine(data, @"updates\CopyFixPaste-2.1\licenses")) < folders.IndexOf(Path.Combine(data, @"updates\CopyFixPaste-2.1")));
        Assert.True(folders.IndexOf(Path.Combine(data, @"updates\CopyFixPaste-2.1")) < folders.IndexOf(Path.Combine(data, "updates")));
        Assert.True(folders.IndexOf(Path.Combine(data, "updates")) < folders.IndexOf(data));
    }

    [Fact]
    public void A_folder_with_the_name_of_a_data_file_is_not_planned()
    {
        var exe = Portable(@"Downloads", withData: false);
        var data = Path.GetDirectoryName(exe)!;
        _temp.File(@"Downloads\CopyFixPaste.stats.json\letter.txt", "the user's");
        _temp.File(@"Downloads\CopyFixPaste.settings.jsonc.bak\letter.txt", "the user's");

        var plan = _service.PlanRemoval(exe, data, deleteSettings: true);

        Assert.DoesNotContain(Path.Combine(data, "CopyFixPaste.stats.json"), plan.Files);
        Assert.DoesNotContain(Path.Combine(data, "CopyFixPaste.settings.jsonc.bak"), plan.Files);
        Assert.Contains(Path.Combine(data, "CopyFixPaste.settings.jsonc"), plan.Files); // may still be written at exit
    }

    [Fact]
    public void A_foreign_log_and_update_folder_in_Downloads_are_not_planned()
    {
        // A portable copy run straight from Downloads keeps its data there, next to other programs' files.
        var exe = Portable(@"Downloads");
        var data = Path.GetDirectoryName(exe)!;
        var foreignLog = _temp.File(@"Downloads\logs\diagnostics.log", "another program's log");
        var foreignStaged = _temp.File(@"Downloads\updates\3.2\README.md", "# CopyFixPaste\nanother program's update");
        var ownLog = _temp.File(@"Downloads\logs\CopyFixPaste.diagnostics.log", "log");
        var ownStaged = _temp.File(@"Downloads\updates\CopyFixPaste-2.1\CopyFixPaste.exe", "new");

        var plan = _service.PlanRemoval(exe, data, deleteSettings: true);

        Assert.DoesNotContain(foreignLog, plan.Files);
        Assert.DoesNotContain(foreignStaged, plan.Files);
        Assert.DoesNotContain(Path.Combine(data, @"updates\3.2"), plan.Folders);
        Assert.Contains(ownLog, plan.Files);
        Assert.Contains(ownStaged, plan.Files);
        Assert.DoesNotContain(data, plan.Folders); // Downloads itself is never removed
    }

    [Fact]
    public void In_the_install_folder_every_package_document_is_ours()
    {
        Directory.CreateDirectory(_paths.InstallFolder);
        var exe = _temp.File(Path.Combine(_paths.InstallFolder, "CopyFixPaste.exe"), "exe");
        var readme = _temp.File(Path.Combine(_paths.InstallFolder, "README.md"), "an older readme without the heading");

        var plan = _service.PlanRemoval(exe, _paths.InstallFolder, deleteSettings: false);

        Assert.Contains(readme, plan.Files);
        Assert.Contains(_paths.InstallFolder, plan.Folders);
    }

    [Theory]
    [InlineData(@"Desktop", false)]
    [InlineData(@"Downloads", false)]
    [InlineData(@"Tools\CFP", false)]
    [InlineData(@"Downloads\CopyFixPaste-2.0-win-x64-portable", true)]
    [InlineData(@"Local\CopyFixPaste", true)]
    public void Only_folders_named_for_CopyFixPaste_or_the_install_folder_may_be_removed(string folder, bool allowed) =>
        Assert.Equal(allowed, _service.MayRemoveFolder(Path.Combine(_temp.Path, folder)));

    [Fact]
    public void A_drive_root_is_never_removed() => Assert.False(_service.MayRemoveFolder(@"C:\"));

    [Fact]
    public void Removing_registration_takes_only_what_points_to_this_copy()
    {
        var portable = Portable();
        var installed = _service.Install(portable, Path.GetDirectoryName(portable)!).Exe;
        new StartupRegistration(_registry.Root, installed).SetEnabled(true);

        // Deleting the portable copy leaves the installed one working.
        _service.RemoveRegistration(portable);
        Assert.True(File.Exists(_paths.ShortcutPath));
        Assert.True(_service.RegisteredFor(installed));
        Assert.True(new StartupRegistration(_registry.Root, installed).IsEnabled);

        _service.RemoveRegistration(installed);
        Assert.False(File.Exists(_paths.ShortcutPath));
        Assert.False(_service.RegisteredFor(installed));
        Assert.Null(Value("DisplayName"));
        Assert.False(new StartupRegistration(_registry.Root, installed).PointsHere);
    }

    [Fact]
    public void A_run_entry_turned_off_in_Windows_is_removed_too()
    {
        var exe = Portable();
        var startup = new StartupRegistration(_registry.Root, exe);
        startup.SetEnabled(true);
        using (var approved = _registry.Root.CreateSubKey(StartupRegistration.ApprovedKey))
            approved.SetValue(StartupRegistration.ValueName, new byte[12] { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
        Assert.False(startup.IsEnabled);

        _service.RemoveRegistration(exe);

        Assert.False(startup.PointsHere);
    }

    [Fact]
    public void The_shell_link_writes_a_shortcut_that_reads_back_its_target()
    {
        // The real COM interop, in a temporary folder rather than the Start menu.
        var target = Portable();
        var link = Path.Combine(_temp.Path, @"links\CopyFixPaste.lnk");
        var shell = new ShellLinkFile();

        shell.Create(link, target, "Test shortcut");

        Assert.True(File.Exists(link));
        Assert.True(InstallationService.SamePath(target, shell.ReadTarget(link)!));
        Assert.Null(shell.ReadTarget(Path.Combine(_temp.Path, "missing.lnk")));
    }

    [Fact]
    public void After_an_update_the_entry_shows_the_new_version()
    {
        var portable = Portable();
        var installed = _service.Install(portable, Path.GetDirectoryName(portable)!).Exe;
        using (var key = _registry.Root.CreateSubKey(InstallationService.UninstallKey)) key.SetValue("DisplayVersion", "1.0");

        _service.RefreshRegistration(installed);
        Assert.Equal(AppInfo.FullVersion, Value("DisplayVersion"));

        // A portable copy never writes the entry.
        _registry.Root.DeleteSubKeyTree(InstallationService.UninstallKey);
        _service.RefreshRegistration(portable);
        Assert.Null(Value("DisplayName"));
    }
}

public sealed class CleanupScriptTests
{
    // Example paths on drive D, so the public export's check for real user profile folders doesn't flag them.
    private static readonly RemovalPlan Plan = new(
        [@"D:\Users\Jürgen\Downloads\CopyFixPaste\CopyFixPaste.exe", @"D:\Users\Jürgen\Downloads\CopyFixPaste\100% done\README.md"],
        [@"D:\Users\Jürgen\Downloads\CopyFixPaste\licenses", @"D:\Users\Jürgen\Downloads\CopyFixPaste"]);

    private static readonly string Script = CleanupScript.Build(4242, "CopyFixPaste.exe", Plan);

    private static string[] Lines => Script.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void It_waits_for_the_process_then_deletes_each_file_by_name_and_removes_folders_only_when_empty()
    {
        Assert.Equal("@echo off", Lines[0]);
        Assert.Equal("setlocal DisableDelayedExpansion", Lines[1]);
        Assert.Contains("chcp 65001 >NUL", Lines);
        Assert.Contains(@"set tools=%SystemRoot%\System32", Lines);
        Assert.Contains("\"%tools%\\tasklist.exe\" /FI \"PID eq 4242\" /FO CSV /NH 2>NUL | \"%tools%\\find.exe\" /I \"CopyFixPaste.exe\" >NUL", Lines);
        Assert.Contains($"if %tries% GEQ {CleanupScript.MaxWaitSeconds} goto remove", Lines);

        var removal = Lines.SkipWhile(line => line != ":remove").Skip(1).ToList();
        Assert.Equal(
        [
            // A folder with a file's name is left alone: del would delete the files in it.
            """if exist "D:\Users\Jürgen\Downloads\CopyFixPaste\CopyFixPaste.exe" if not exist "D:\Users\Jürgen\Downloads\CopyFixPaste\CopyFixPaste.exe\" del /f /q "D:\Users\Jürgen\Downloads\CopyFixPaste\CopyFixPaste.exe" 2>NUL""",
            """if exist "D:\Users\Jürgen\Downloads\CopyFixPaste\100%% done\README.md" if not exist "D:\Users\Jürgen\Downloads\CopyFixPaste\100%% done\README.md\" del /f /q "D:\Users\Jürgen\Downloads\CopyFixPaste\100%% done\README.md" 2>NUL""",
            "rmdir \"D:\\Users\\Jürgen\\Downloads\\CopyFixPaste\\licenses\" 2>NUL",
            "rmdir \"D:\\Users\\Jürgen\\Downloads\\CopyFixPaste\" 2>NUL",
            "(goto) 2>NUL & del /f /q \"%~f0\"",
        ], removal);
    }

    [Fact]
    public void Cmd_runs_the_script_without_AutoRun_or_delayed_expansion_whatever_the_user_name()
    {
        var start = CleanupScript.StartInfo(@"D:\Users\Anna & Ben\AppData\Local\Temp\x.cmd");

        // The full path: by name, Windows would first look in the folder of the exe and in the current one.
        Assert.Equal(Path.Combine(Environment.SystemDirectory, "cmd.exe"), start.FileName);
        Assert.Equal("""/d /v:off /s /c ""D:\Users\Anna & Ben\AppData\Local\Temp\x.cmd"" """.TrimEnd(), start.Arguments);
        Assert.Empty(start.ArgumentList);
        Assert.False(start.UseShellExecute);
        Assert.True(start.CreateNoWindow);
        Assert.Equal(@"D:\Users\Anna & Ben\AppData\Local\Temp", start.WorkingDirectory);
    }

    [Fact]
    public void It_holds_no_recursive_delete_and_no_wildcard()
    {
        Assert.DoesNotContain("/s", Script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("rd ", Script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("*", Script, StringComparison.Ordinal);
        Assert.DoesNotContain("?", Script, StringComparison.Ordinal);
        Assert.Equal(2, Lines.Count(line => line.Contains(" del /f /q \"D:", StringComparison.Ordinal)));
    }
}

public sealed class CommandLineTests
{
    [Fact]
    public void No_arguments_is_a_normal_start()
    {
        var args = CommandLine.Parse([]);

        Assert.Equal((false, null, null, false), (args.Uninstall, args.AfterUpdate, args.WaitPid, args.Settings));
        Assert.Empty(args.Ignored);
    }

    [Fact]
    public void Every_argument_is_read()
    {
        var args = CommandLine.Parse(["--after-update", "1.1", "--wait-pid", "1234", "--settings"]);

        Assert.Equal("1.1", args.AfterUpdate);
        Assert.Equal(1234, args.WaitPid);
        Assert.True(args.Settings);
        Assert.False(args.Uninstall);
        Assert.Empty(args.Ignored);
        Assert.True(CommandLine.Parse(["--UNINSTALL"]).Uninstall);
    }

    [Theory]
    [InlineData("--wait-pid")]
    [InlineData("--wait-pid", "abc")]
    [InlineData("--wait-pid", "-5")]
    [InlineData("--after-update", "<script>")]
    [InlineData("--after-update")]
    [InlineData("--something")]
    [InlineData("C:\\file.txt")]
    public void Unknown_or_incomplete_arguments_are_ignored(params string[] args)
    {
        var parsed = CommandLine.Parse(args);

        Assert.Null(parsed.WaitPid);
        Assert.Null(parsed.AfterUpdate);
        Assert.NotEmpty(parsed.Ignored);
    }

    [Fact]
    public void A_missing_value_does_not_swallow_the_next_argument()
    {
        var args = CommandLine.Parse(["--wait-pid", "--settings"]);

        Assert.Null(args.WaitPid);
        Assert.True(args.Settings);
    }
}
