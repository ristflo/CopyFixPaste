using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services;

namespace CopyFixPaste.Tests;

public class HotkeyServiceTests
{
    [Fact]
    public void Registration_failures_read_as_sentences()
    {
        Assert.True(HotkeyParser.TryParse("Ctrl+Shift+Alt+F", out var main, out _));
        Assert.True(HotkeyParser.TryParse("Ctrl+Shift+1", out var grammar, out _));
        var config = AppConfig.CreateDefault();
        var grammarName = HotkeyNames.ForMode(DefaultModes.GrammarId, CaptureSource.Selection);

        Assert.Equal("Rewrite selection (Ctrl+Shift+Alt+F) is already in use by another app or by Windows.",
            new HotkeyRegistrationFailure(HotkeyNames.Selection, HotkeyNames.Label(HotkeyNames.Selection), main, HotkeyRegistrationFailure.InUse).Message);
        Assert.Equal("Grammar only: rewrite selection (Ctrl+Shift+1) could not be registered.",
            new HotkeyRegistrationFailure(grammarName, HotkeyNames.Label(grammarName, config), grammar, HotkeyRegistrationFailure.NotRegistered).Message);
    }

    [Fact]
    public void Mode_shortcut_names_map_back_to_their_mode_and_source()
    {
        foreach (var source in new[] { CaptureSource.Selection, CaptureSource.Clipboard })
            Assert.Equal<(CaptureSource, string?)?>((source, "m-1a2b3c"), HotkeyNames.Parse(HotkeyNames.ForMode("m-1a2b3c", source)));

        Assert.Equal<(CaptureSource, string?)?>((CaptureSource.Selection, null), HotkeyNames.Parse(HotkeyNames.Selection));
        Assert.Equal<(CaptureSource, string?)?>((CaptureSource.Clipboard, null), HotkeyNames.Parse(HotkeyNames.Clipboard));
        Assert.Null(HotkeyNames.Parse("LevelA"));
        Assert.Null(HotkeyNames.Parse("Mode::Selection"));
    }

    [Fact]
    public void Labels_name_the_mode_and_survive_a_missing_one()
    {
        var config = AppConfig.CreateDefault();
        Assert.Equal("Rewrite clipboard", HotkeyNames.Label(HotkeyNames.Clipboard));
        Assert.Equal("Improve text: rewrite clipboard", HotkeyNames.Label(HotkeyNames.ForMode(DefaultModes.ImproveId, CaptureSource.Clipboard), config));
        Assert.Equal("m-gone00: rewrite selection", HotkeyNames.Label(HotkeyNames.ForMode("m-gone00", CaptureSource.Selection), config));
    }

    private static HotkeyBinding Binding(string name, string keys) => new(name, name, FakeProbe.Chord(keys), (_, _) => { });

    private static readonly HotkeyBinding Main = Binding(HotkeyNames.Selection, "Ctrl+Shift+Alt+F");
    private static readonly HotkeyBinding Clip = Binding(HotkeyNames.Clipboard, "Ctrl+Shift+Alt+V");

    [Fact]
    public void A_failed_apply_restores_the_previous_set()
    {
        var registrar = new FakeRegistrar();
        var service = new HotkeyService(registrar);
        service.ApplyBestEffort([Main]);
        registrar.Taken.Add(FakeProbe.Chord("Ctrl+Shift+1"));

        var failures = service.ApplyOrRollback([Clip, Binding("Mode:a:Selection", "Ctrl+Shift+1")]);

        Assert.Equal(HotkeyRegistrationFailure.InUse, Assert.Single(failures).Reason);
        Assert.Equal([Main.Name], registrar.Registered.Keys);
        Assert.Equal([Main], service.Active);
    }

    [Fact]
    public void Suspend_takes_the_shortcuts_off_and_the_last_resume_registers_them_again()
    {
        var registrar = new FakeRegistrar();
        var service = new HotkeyService(registrar);
        service.ApplyBestEffort([Main, Clip]);

        service.Suspend();
        service.Suspend();
        Assert.Empty(registrar.Registered);
        Assert.True(service.IsSuspended);
        Assert.Equal([Main, Clip], service.Active);

        Assert.Empty(service.Resume());
        Assert.Empty(registrar.Registered); // one suspension is still open

        Assert.Empty(service.Resume());
        Assert.Equivalent(new[] { Main.Name, Clip.Name }, registrar.Registered.Keys);
        Assert.False(service.IsSuspended);

        Assert.Empty(service.Resume()); // no suspension: nothing happens
        Assert.Equal(2, registrar.Registered.Count);
    }

    [Fact]
    public void A_set_applied_while_suspended_is_refused_and_the_previous_set_comes_back_on_resume()
    {
        var registrar = new FakeRegistrar();
        var service = new HotkeyService(registrar);
        service.ApplyBestEffort([Main]);
        service.Suspend();

        Assert.Throws<InvalidOperationException>(() => service.ApplyOrRollback([Clip]));
        Assert.Empty(registrar.Registered);

        Assert.Empty(service.Resume());
        Assert.Equal([Main.Name], registrar.Registered.Keys);
    }

    [Fact]
    public void A_start_up_set_applied_while_suspended_is_registered_on_resume_and_failures_are_reported_then()
    {
        var registrar = new FakeRegistrar();
        var service = new HotkeyService(registrar);
        service.Suspend();

        Assert.Empty(service.ApplyBestEffort([Main, Clip]));
        Assert.Empty(registrar.Registered);

        registrar.Taken.Add(Clip.Chord);
        var failures = service.Resume();
        Assert.Equal(Clip.Name, Assert.Single(failures).Name);
        Assert.Equal([Main.Name], registrar.Registered.Keys);
    }

    [Fact]
    public void Unregister_all_while_suspended_leaves_nothing_to_register()
    {
        var registrar = new FakeRegistrar();
        var service = new HotkeyService(registrar);
        service.ApplyBestEffort([Main]);
        service.Suspend();

        service.UnregisterAll();
        service.Resume();

        Assert.Empty(registrar.Registered);
    }

    [Fact]
    public void Long_balloon_texts_are_cut_at_a_line()
    {
        var lines = Enumerable.Range(1, 20).Select(i => $"Mode {i}: rewrite selection (Ctrl+Shift+{i % 10}) is already in use.").ToList();

        var text = App.BalloonText(lines);

        Assert.True(text.Length <= 255);
        Assert.EndsWith("…", text, StringComparison.Ordinal);
        Assert.StartsWith(lines[0] + "\n", text, StringComparison.Ordinal);
        Assert.Equal("short\ntext", App.BalloonText(["short", "text"]));
    }
}
