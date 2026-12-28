using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services;
using CopyFixPaste.Services.Llm;
using CopyFixPaste.Services.Installation;
using CopyFixPaste.Services.Statistics;
using CopyFixPaste.Services.Updates;
using Microsoft.Win32;

namespace CopyFixPaste.Tests;

/// <summary>Registers shortcuts in memory. Chords in <see cref="Taken"/> behave as if another app held them.</summary>
internal sealed class FakeRegistrar : IHotkeyRegistrar
{
    public HashSet<HotkeyChord> Taken { get; } = [];
    public Dictionary<string, HotkeyChord> Registered { get; } = [];

    public bool TryRegister(HotkeyBinding binding)
    {
        if (Taken.Contains(binding.Chord) || Registered.ContainsValue(binding.Chord)) return false;
        Registered[binding.Name] = binding.Chord;
        return true;
    }

    public void Unregister(string name) => Registered.Remove(name);
}

internal sealed class FakeProbe(params string[] inUse) : IHotkeyProbe
{
    private readonly HashSet<HotkeyChord> _inUse = inUse.Select(Chord).ToHashSet();

    public List<HotkeyChord> Asked { get; } = [];

    public bool IsInUse(HotkeyChord chord)
    {
        Asked.Add(chord);
        return _inUse.Contains(chord);
    }

    public static HotkeyChord Chord(string text) => TestChords.Parse(text);
}

/// <summary>A Settings window on a temp config, a test registry and in-memory shortcuts. Build it on the UI thread.</summary>
internal sealed class SettingsHarness : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "CopyFixPaste.Tests", Guid.NewGuid().ToString("N"));
    private readonly HttpMessageHandler _http;

    /// <param name="beforeOpen">Runs just before the window is built: to move the clock or set Windows values.</param>
    /// <param name="updates">Builds the update manager on the harness's store; null leaves updates out, as before phase 4.</param>
    public SettingsHarness(Action<AppConfig>? setup = null, Action<FakeRegistrar>? takeKeys = null, FakeProbe? probe = null,
        Action<SettingsHarness>? beforeOpen = null, Func<ConfigStore, UpdateManager>? updates = null,
        IInstallationActions? installation = null, bool readOnlyWindowsSettings = false, HttpMessageHandler? http = null)
    {
        _http = http ?? new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        Store = new ConfigStore(Path.Combine(_folder, ConfigFormat.FileName), Clock);
        if (setup is not null)
        {
            var config = AppConfig.CreateDefault();
            setup(config);
            Store.Save(config);
        }

        takeKeys?.Invoke(Registrar);
        Hotkeys = new HotkeyService(Registrar);
        Hotkeys.ApplyBestEffort(Bindings(Store.Current));
        Probe = probe ?? new FakeProbe();
        Statistics = new StatisticsStore(Path.Combine(_folder, StatisticsStore.FileName), Clock, TimeSpan.Zero);
        Updates = updates?.Invoke(Store);
        beforeOpen?.Invoke(this);
        Context = new SettingsContext(Store, Credentials, new ProviderRouter(Credentials, _http), Hotkeys, Bindings,
            new StartupRegistration(UserRegistry.Root, @"C:\Apps\CopyFixPaste.exe"),
            new WindowsClipboardFeatures(readOnlyWindowsSettings ? _readOnlyUser = UserRegistry.OpenReadOnly() : UserRegistry.Root,
                MachineRegistry.Root), Probe, Clock, Statistics, Updates, installation);
        Window = new SettingsWindow(Context);
        // Never the real task dialog in a test: count the question and answer it with DiscardAnswer.
        Window.ConfirmDiscard = () =>
        {
            DiscardQuestions++;
            return DiscardAnswer;
        };
        Window.ConfirmDelete = question =>
        {
            DeleteQuestions.Add(question);
            return DeleteAnswer;
        };
    }

    /// <summary>The "Delete the mode …?" questions asked.</summary>
    public List<string> DeleteQuestions { get; } = [];

    /// <summary>The answer to "Delete the mode …?": true deletes.</summary>
    public bool DeleteAnswer { get; set; } = true;

    /// <summary>How often "Discard your changes?" was asked.</summary>
    public int DiscardQuestions { get; private set; }

    /// <summary>The answer to "Discard your changes?": true discards.</summary>
    public bool DiscardAnswer { get; set; } = true;

    private RegistryKey? _readOnlyUser;

    public static readonly DateTimeOffset Now = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);

    public ManualClock Clock { get; } = new(Now);
    public ConfigStore Store { get; }
    public MemoryCredentialStore Credentials { get; } = new();
    public FakeRegistrar Registrar { get; } = new();
    public HotkeyService Hotkeys { get; }
    public FakeProbe Probe { get; }
    public StatisticsStore Statistics { get; }
    public TestRegistry UserRegistry { get; } = new();
    public TestRegistry MachineRegistry { get; } = new();
    /// <summary>What the window was built with; a test can open another window on it.</summary>
    public SettingsContext Context { get; }
    public SettingsWindow Window { get; }
    public UpdateManager? Updates { get; }

    public static IReadOnlyList<HotkeyBinding> Bindings(AppConfig config) =>
    [
        .. config.AllShortcuts()
            .Where(s => HotkeyParser.TryParse(s.Value, out _, out _))
            .Select(s => new HotkeyBinding(s.Name, HotkeyNames.Label(s.Name, config), FakeProbe.Chord(s.Value), (_, _) => { })),
    ];

    public AppConfig Reload()
    {
        var store = new ConfigStore(Store.FilePath, Clock);
        store.Load();
        return store.Current;
    }

    public void Dispose()
    {
        // The registry keys go even when an earlier step throws, so a failing test leaves none behind.
        try
        {
            _http.Dispose();
            Updates?.Dispose();
            // A statistics write still running would hold its temp file.
            Statistics.PendingWrite.GetAwaiter().GetResult();
            try { Directory.Delete(_folder, recursive: true); }
            catch (DirectoryNotFoundException) { }
        }
        finally
        {
            _readOnlyUser?.Dispose();
            UserRegistry.Dispose();
            MachineRegistry.Dispose();
        }
    }
}

public class SettingsWindowTests
{
    [Fact]
    public void After_a_save_whose_Windows_part_failed_later_edits_stay_in_the_window() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(readOnlyWindowsSettings: true);
        var w = h.Window;

        w.chkWindowsHistory.IsChecked = true;
        Click(w.btnSave);
        Assert.Contains("could not be changed", w.txtStatus.Text); // the window stays open
        var saved = h.Reload().Modes[0].Prompt;

        w.lstModes.SelectedIndex = 0;
        w.txtModePrompt.Text = "An edit that was never saved.";

        Assert.Equal(saved, h.Store.Current.Modes[0].Prompt);
        Assert.Equal(saved, h.Reload().Modes[0].Prompt);
    });

    [Fact]
    public void Opens_with_the_saved_settings_keeps_the_shortcuts_registered_and_writes_nothing() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;

        var names = DefaultModes.Create().Select(mode => mode.Name).ToList();
        Assert.Equal(names, w.lstModes.Items.Cast<ModeListItem>().Select(item => item.Name));
        Assert.Equal(names, Texts(w.cmbDefaultMode));
        Assert.Equal(ProviderIds.All, Tags(w.cmbProvider));
        Assert.Equal(ProviderIds.All, w.lstProviders.Items.Cast<ProviderListItem>().Select(p => p.Id));

        // The documented defaults, and the first mode in the editor.
        Assert.Equal(ProviderIds.Local, SelectedTag(w.cmbProvider));
        Assert.Equal(DefaultModes.ImproveId, SelectedTag(w.cmbDefaultMode));
        Assert.True(w.rdoUseDefaultMode.IsChecked);
        Assert.Equal(DefaultModes.GrammarPrompt, w.txtModePrompt.Text);
        Assert.Equal("Default (the running model)", w.cmbModeModel.Text);
        Assert.Equal(ShortcutSettings.DefaultRewriteSelection, w.txtSelectionHotkey.Text);
        Assert.NotNull(w.Icon);
        Assert.False(w.chkStartWithWindows.IsChecked);
        Assert.Equal($"CopyFixPaste {AppInfo.FullVersion} settings", w.Title);
        Assert.Equal($"Version {AppInfo.FullVersion}", w.txtAboutVersion.Text);
        Assert.Equal("Rewrites selected text with an LLM from a global shortcut.", w.txtAboutDescription.Text);
        Assert.Equal("Copyright © 2026 ristflo", w.txtAboutCopyright.Text);
        Assert.Equal(new Uri("https://github.com/ristflo/CopyFixPaste"), w.lnkRepository.NavigateUri);
        Assert.Equal(h.Store.FilePath, w.txtConfigPath.Text);

        Assert.Equal(2, h.Registrar.Registered.Count); // the two main shortcuts stay registered while Settings is open
        Assert.False(h.Hotkeys.IsSuspended);
        Assert.False(File.Exists(h.Store.FilePath));
    });

    [Fact]
    public void The_mode_editor_edits_every_field_of_a_mode_and_save_writes_them() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(config => config.Modes[1].SelectionShortcut = "Ctrl+Shift+2");
        var w = h.Window;

        w.lstModes.SelectedIndex = 1;
        Assert.Equal("Improve text", w.txtModeName.Text);
        Assert.Equal("Ctrl+Shift+2", w.txtModeSelection.Text);

        w.txtModeName.Text = "Polish";
        w.txtModePrompt.Text = "Polish this.";
        Select(w.cmbModeProvider, ProviderIds.ClaudeCli);
        Assert.Contains("claude-opus-5-5", w.cmbModeModel.Items.Cast<string>());
        w.cmbModeModel.Text = "claude-opus-5-5";
        Select(w.cmbModeThinking, nameof(ThinkingLevel.High));
        Select(w.cmbModeLength, nameof(ExpectedLength.Any));
        w.chkDefaultMode.IsChecked = true;
        Assert.Equal("Polish", ((ModeListItem)w.lstModes.SelectedItem).Name);

        Click(w.btnSave);

        var saved = h.Reload().Modes[1];
        Assert.Equal(("Polish", "Polish this.", ProviderIds.ClaudeCli, "claude-opus-5-5", ThinkingLevel.High, ExpectedLength.Any, "Ctrl+Shift+2"),
            (saved.Name, saved.Prompt, saved.Provider, saved.Model, saved.Thinking, saved.ExpectedLength, saved.SelectionShortcut));
        Assert.Equal(saved.Id, h.Reload().Shortcuts.DefaultModeId);
        Assert.Contains(HotkeyNames.ForMode(saved.Id, CaptureSource.Selection), h.Registrar.Registered.Keys);
    });

    [Fact]
    public void Thinking_levels_the_provider_cannot_use_are_greyed_out_with_a_reason() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;

        var levels = w.cmbModeThinking.Items.Cast<ComboBoxItem>().ToList();
        Assert.Equal(Enum.GetNames<ThinkingLevel>(), levels.Select(item => (string)item.Tag));
        Assert.All(levels, item => Assert.True(item.IsEnabled)); // the local model takes every level

        Select(w.cmbModeProvider, ProviderIds.ClaudeCli);
        var off = w.cmbModeThinking.Items.Cast<ComboBoxItem>().Single(item => (string)item.Tag == nameof(ThinkingLevel.Off));
        Assert.False(off.IsEnabled);
        Assert.Equal(ProviderCapabilities.ThinkingUnsupportedReason(ProviderIds.ClaudeCli, ThinkingLevel.Off), Help.GetText(off));
    });

    [Fact]
    public void Changing_the_provider_resets_the_model_and_an_unsupported_thinking_level() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(config =>
        {
            config.Modes[0].Provider = ProviderIds.Anthropic;
            config.Modes[0].Model = "claude-opus-5-5";
            config.Modes[0].Thinking = ThinkingLevel.Off;
        });
        h.Credentials.Set(CredentialIds.Anthropic, "sk-ant-test");
        var w = h.Window;

        Select(w.cmbModeProvider, ProviderIds.AntigravityCli);
        Assert.Equal("Default (the CLI's own)", w.cmbModeModel.Text);
        Assert.Equal(nameof(ThinkingLevel.Default), SelectedTag(w.cmbModeThinking));

        Click(w.btnSave);
        var saved = h.Reload().Modes[0];
        Assert.Equal((ProviderIds.AntigravityCli, "", ThinkingLevel.Default), (saved.Provider, saved.Model, saved.Thinking));
    });

    [Fact]
    public void A_provider_with_a_highlighted_field_is_marked_and_shown_first() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(config =>
            config.ChangeNotices = [new("Providers.ClaudeApi.Model", "The retired model was replaced.", SettingsHarness.Now)]);
        var w = h.Window;

        var items = w.lstProviders.Items.Cast<ProviderListItem>().ToList();
        Assert.Equal([ProviderIds.Anthropic], items.Where(p => p.HasNotice).Select(p => p.Id));
        Assert.Equal("Claude API, has changed settings", items.Single(p => p.HasNotice).ToString());
        Assert.Equal(ProviderIds.Local, ((ProviderListItem)w.lstProviders.SelectedItem).Id); // the default, until the page opens

        // Opening the page shows the changed field instead of the default provider's.
        w.tabs.SelectedItem = w.tabProviders;
        Assert.Equal(ProviderIds.Anthropic, ((ProviderListItem)w.lstProviders.SelectedItem).Id);
        Assert.Equal(Visibility.Visible, w.pnlAnthropic.Visibility);

        // Only the first time: a provider the user picks stays selected when the page opens again.
        w.lstProviders.SelectedItem = w.lstProviders.Items.Cast<ProviderListItem>().Single(p => p.Id == ProviderIds.Local);
        w.tabs.SelectedItem = w.tabModes;
        w.tabs.SelectedItem = w.tabProviders;
        Assert.Equal(ProviderIds.Local, ((ProviderListItem)w.lstProviders.SelectedItem).Id);
        Assert.True(w.lstProviders.Items.Cast<ProviderListItem>().Single(p => p.Id == ProviderIds.Anthropic).HasNotice);
    });

    [Fact]
    public void A_late_connection_check_cannot_report_on_another_provider() => UiThread.Run(() =>
    {
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new GatedHandler(answer.Task, _ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var h = new SettingsHarness(http: server);
        var w = h.Window;
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        try
        {
            w.tabs.SelectedItem = w.tabProviders;
            var check = w.CheckConnectionAsync();
            Assert.False(w.btnCheck.IsEnabled);
            w.lstProviders.SelectedItem = w.lstProviders.Items.Cast<ProviderListItem>().Single(p => p.Id == ProviderIds.Gemini);
            answer.SetResult();
            WaitFor(check);

            Assert.True(w.btnCheck.IsEnabled);
            Assert.Empty(w.txtCheckResult.Text);
            Assert.Null(w.txtCheckResult.ToolTip);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }
    });

    [Fact]
    public void A_late_model_list_never_fills_the_list_of_another_mode() => UiThread.Run(() =>
    {
        // The local server answers only when the test lets it, and ignores the cancellation, as a slow server would.
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new GatedHandler(answer.Task, request => request.RequestUri!.AbsolutePath == "/v1/models"
            ? StubHandler.Json(HttpStatusCode.OK, """{"object":"list","data":[{"id":"qwen36","object":"model"}]}""")
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        using var h = new SettingsHarness(config => config.Modes[1].Provider = ProviderIds.Anthropic, http: server);
        var w = h.Window;
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        try
        {
            w.lstModes.SelectedIndex = 0; // a local mode: its drop-down asks the server
            var listing = w.ShowRunningModelsAsync(w.cmbModeModel);
            w.lstModes.SelectedIndex = 1; // a Claude API mode, before the answer
            answer.SetResult();
            WaitFor(listing);

            Assert.Equal($"Default ({ProviderSettings.DefaultAnthropicModel})", w.cmbModeModel.Items[0]);
            Assert.DoesNotContain("qwen36", w.cmbModeModel.Items.Cast<string>());

            // Asked for the local mode and left alone, the list does get the running model.
            w.lstModes.SelectedIndex = 0;
            WaitFor(w.ShowRunningModelsAsync(w.cmbModeModel));
            Assert.Equal(["Default (the running model)", "qwen36"], w.cmbModeModel.Items.Cast<string>());
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }
    });

    /// <summary>Runs the dispatcher until <paramref name="task"/> ends, so its continuations on this thread run.</summary>
    private static void WaitFor(Task task)
    {
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    [Fact]
    public void Modes_can_be_added_duplicated_and_reordered() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(config => config.Modes[0].SelectionShortcut = "Ctrl+Shift+1");
        var w = h.Window;

        Click(w.btnAddMode);
        Assert.Equal(1, w.lstModes.SelectedIndex);
        Assert.Equal("New mode", w.txtModeName.Text);
        Assert.Equal(nameof(ExpectedLength.Same), SelectedTag(w.cmbModeLength));
        w.txtModePrompt.Text = "Translate to English.";

        w.lstModes.SelectedIndex = 0;
        Click(w.btnDuplicateMode);
        Assert.Equal("Grammar only copy", w.txtModeName.Text);
        Assert.Equal("", w.txtModeSelection.Text); // shortcuts stay unique

        Click(w.btnModeUp);
        Assert.Equal(0, w.lstModes.SelectedIndex);
        Assert.False(w.btnModeUp.IsEnabled);

        Click(w.btnSave);
        var modes = h.Reload().Modes;
        Assert.Equal(["Grammar only copy", "Grammar only", "New mode", "Improve text", "Professional rewrite", "Generate prompt"],
            modes.Select(m => m.Name));
        Assert.Equal(DefaultModes.GrammarPrompt, modes[0].Prompt);
        Assert.Equal(modes.Count, modes.Select(m => m.Id).Distinct().Count());
    });

    [Fact]
    public void A_mode_without_a_prompt_is_not_saved() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;

        Click(w.btnAddMode);
        Click(w.btnSave);

        Assert.Contains("needs a prompt", w.txtStatus.Text, StringComparison.Ordinal);
        Assert.False(File.Exists(h.Store.FilePath));
    });

    [Fact]
    public void A_shortcut_that_cannot_be_registered_saves_nothing_and_keeps_the_working_set() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(config => config.Modes[0].SelectionShortcut = "Ctrl+Shift+1",
            registrar => registrar.Taken.Add(FakeProbe.Chord("Ctrl+Shift+1")));
        var w = h.Window;
        var before = File.ReadAllText(h.Store.FilePath);
        var registered = h.Registrar.Registered.ToDictionary();

        // The saved shortcut failed at start-up, so the overview says so even with the warnings off.
        w.chkWarnConflicts.IsChecked = false;
        var row = Overview(w).Single(r => r.Keys == "Ctrl+Shift+1");
        Assert.Contains("Not registered", row.Summary, StringComparison.Ordinal);

        w.txtModeName.Text = "Spelling";
        Click(w.btnSave);

        Assert.StartsWith("Nothing was saved.", w.txtStatus.Text, StringComparison.Ordinal);
        Assert.Contains("Ctrl+Shift+1", w.txtStatus.Text, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(h.Store.FilePath));
        Assert.Equal(registered, h.Registrar.Registered);
    });

    [Fact]
    public void Shortcut_warnings_name_known_conflicts_and_the_overview_lists_every_shortcut() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(config =>
        {
            config.Shortcuts.RewriteSelection = "Ctrl+Shift+P";
            config.Modes[2].ClipboardShortcut = "Ctrl+Alt+Q";
        }, registrar => registrar.Taken.Add(FakeProbe.Chord("Ctrl+Alt+Q")), new FakeProbe("Ctrl+Alt+Q"));
        var w = h.Window;

        Assert.Contains("Command Palette", w.warnSelectionHotkey.Text, StringComparison.Ordinal);
        var rows = Overview(w);
        Assert.Equal(["Ctrl+Shift+P", ShortcutSettings.DefaultRewriteClipboard, "Ctrl+Alt+Q"], rows.Select(r => r.Keys));
        Assert.Equal("Professional rewrite: rewrite clipboard", rows[2].Runs);
        Assert.Contains(HotkeyConflicts.InUseMessage, rows[2].Details, StringComparison.Ordinal);
        Assert.Contains("AltGr", rows[2].Details, StringComparison.Ordinal);
        Assert.Null(rows[1].Details);

        // Our own registered keys are never probed: they would always look taken.
        Assert.DoesNotContain(FakeProbe.Chord("Ctrl+Shift+P"), h.Probe.Asked);

        w.chkWarnConflicts.IsChecked = false;
        Assert.Equal("", w.warnSelectionHotkey.Text);
    });

    [Fact]
    public void Second_keys_are_shown_once_turned_on_and_saved() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;
        Assert.Equal(Visibility.Collapsed, w.rowSecondKeyWait.Visibility);
        Assert.Equal(Visibility.Collapsed, w.rowModeSecondKey.Visibility);
        Assert.Equal(2, Overview(w).Count);

        w.rdoWaitForKey.IsChecked = true;
        Assert.Equal(Visibility.Visible, w.rowSecondKeyWait.Visibility);
        Assert.Equal(Visibility.Visible, w.rowModeSecondKey.Visibility);
        Assert.True(w.cmbDefaultMode.IsEnabled); // used when the time runs out
        Assert.Equal("G", w.txtModeSecondKey.Text);
        Assert.Equal(["then G", "then I", "then R", "then P"], Overview(w).Skip(2).Select(r => r.Keys));

        w.txtSecondKeyWait.Text = "soon";
        w.RefreshSaveButton();
        Assert.Equal(ShortcutSettings.SecondKeyWaitError, w.txtStatus.Text);
        w.txtSecondKeyWait.Text = "600";
        Click(w.btnSave);

        var saved = h.Reload().Shortcuts;
        Assert.Equal((MainShortcutBehavior.SecondKey, 600), (saved.MainShortcutBehavior, saved.SecondKeyWaitMs));
        Assert.Equal(2, h.Registrar.Registered.Count); // second keys are not registered with Windows
    });

    [Fact]
    public void A_second_key_used_twice_is_reported_and_not_saved() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(config => config.Modes[0].SecondKey = "P");
        var w = h.Window;
        Assert.Equal("", w.warnModeSecondKey.Text); // not in use, so no problem

        w.rdoWaitForKey.IsChecked = true;
        Assert.Contains("Generate prompt", (string)w.warnModeSecondKey.ToolTip, StringComparison.Ordinal);
        w.RefreshSaveButton();
        Assert.Contains("Generate prompt", w.txtStatus.Text, StringComparison.Ordinal);
        Assert.Equal(Visibility.Collapsed, w.btnSave.Visibility);
    });

    [Fact]
    public void An_empty_main_shortcut_says_what_still_works() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(config =>
        {
            config.Shortcuts.RewriteSelection = "";
            config.Shortcuts.RewriteClipboard = "";
        });

        Assert.Equal("No shortcut. Rewrite selection is off.", h.Window.warnSelectionHotkey.Text);
        Assert.Equal("No shortcut. Use the tray menu.", h.Window.warnClipboardHotkey.Text);
    });

    [Fact]
    public void Change_notices_highlight_their_fields_and_tabs_while_active() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(config => config.ChangeNotices =
        [
            new("Shortcuts.WarnAboutConflicts", "New: warnings.", SettingsHarness.Now.AddDays(-1)),
            new("Modes[*].Thinking", "New: thinking.", SettingsHarness.Now.AddDays(-2)),
        ]);
        var w = h.Window;

        Assert.Equal(Visibility.Visible, w.infoBar.Visibility);
        Assert.Contains("2 changed settings", w.txtInfoBar.Text, StringComparison.Ordinal);
        Assert.Equal("New: warnings. (" + SettingsHarness.Now.AddDays(-1).LocalDateTime.ToString("d", System.Globalization.CultureInfo.CurrentCulture) + ")", Row(w, "Shortcuts.WarnAboutConflicts").Notice);
        Assert.NotNull(Row(w, "Modes[*].Thinking").Notice);
        Assert.Null(Row(w, "Interface.HoverHelp").Notice);
        Assert.True(SettingRow.GetHasNotice(w.tabShortcuts));
        Assert.True(SettingRow.GetHasNotice(w.tabModes));
        Assert.False(SettingRow.GetHasNotice(w.tabApp));
    });

    [Fact]
    public void Expired_notices_highlight_nothing() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(config => config.ChangeNotices = [new("Interface.HoverHelp", "New.", SettingsHarness.Now)],
            beforeOpen: h => h.Clock.Now = SettingsHarness.Now.AddDays(3));

        Assert.Equal(Visibility.Collapsed, h.Window.infoBar.Visibility);
        Assert.Null(Row(h.Window, "Interface.HoverHelp").Notice);
        Assert.False(SettingRow.GetHasNotice(h.Window.tabApp));
    });

    [Fact]
    public void A_closed_info_bar_stays_closed_and_the_fields_stay_highlighted() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(config => config.ChangeNotices = [new("Interface.HoverHelp", "New: hover help.", SettingsHarness.Now)]);
        var w = h.Window;
        Assert.Equal(Visibility.Visible, w.infoBar.Visibility);

        Click(w.btnCloseInfoBar);

        Assert.Equal(Visibility.Collapsed, w.infoBar.Visibility);
        Assert.All(h.Reload().ChangeNotices, n => Assert.True(n.Dismissed)); // written at once, as app state
        Assert.False(w.HasAnyChange());
        w.Close(); // Cancel: nothing to discard, and the dismissal stays
        Assert.Equal(0, h.DiscardQuestions);

        var again = new SettingsWindow(h.Context);
        Assert.Equal(Visibility.Collapsed, again.infoBar.Visibility);
        Assert.NotNull(Row(again, "Interface.HoverHelp").Notice);
        again.Close();
    });

    [Fact]
    public void New_notices_bring_the_closed_info_bar_back() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(config => config.ChangeNotices = [new("Interface.HoverHelp", "Old.", SettingsHarness.Now.AddHours(-2))]);
        var w = h.Window;
        Click(w.btnCloseInfoBar);
        using var temp = new TempFolder();
        var file = Path.Combine(temp.Path, "other.jsonc");
        var other = AppConfig.CreateDefault();
        other.ChangeNotices = [new("Providers.Default", "New: imported.", SettingsHarness.Now.AddHours(-1))];
        File.WriteAllText(file, ConfigFormat.Serialize(other, programPath: null));

        w.ImportFrom(file);

        Assert.Equal(Visibility.Visible, w.infoBar.Visibility);
        Assert.Contains("2 changed settings", w.txtInfoBar.Text, StringComparison.Ordinal); // both stay highlighted
    });

    [Fact]
    public void Dismissed_is_written_only_when_true_and_left_out_of_exports() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(config => config.ChangeNotices = [new("Interface.HoverHelp", "New.", SettingsHarness.Now)]);
        Assert.DoesNotContain("\"Dismissed\"", File.ReadAllText(h.Store.FilePath), StringComparison.Ordinal);
        Click(h.Window.btnCloseInfoBar);
        Assert.Contains("\"Dismissed\": true", File.ReadAllText(h.Store.FilePath), StringComparison.Ordinal);

        using var temp = new TempFolder();
        var export = Path.Combine(temp.Path, "export.jsonc");
        h.Store.ExportTo(export);
        Assert.DoesNotContain("\"Dismissed\"", File.ReadAllText(export), StringComparison.Ordinal);
    });

    [Fact]
    public void Hover_help_follows_its_switch_at_once() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;
        var row = Row(w, "Modes[*].Prompt");

        Assert.Equal(HelpTexts.Get("Modes[*].Prompt"), row.ToolTip);
        Assert.True(ToolTipService.GetIsEnabled(row));

        w.chkHoverHelp.IsChecked = false;
        Assert.False(ToolTipService.GetIsEnabled(row));
        Assert.False(ToolTipService.GetIsEnabled(w.btnSave));

        w.chkHoverHelp.IsChecked = true;
        Assert.True(ToolTipService.GetIsEnabled(row));
    });

    [Fact]
    public void Windows_clipboard_features_are_written_on_save_only_when_changed() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;
        Assert.False(w.chkWindowsHistory.IsChecked);
        Assert.True(w.chkWindowsHistory.IsEnabled);

        w.chkWindowsHistory.IsChecked = true;
        Click(w.btnSave);

        using var key = h.UserRegistry.Root.OpenSubKey(WindowsClipboardFeatures.ClipboardKey)!;
        Assert.Equal(1, key.GetValue(WindowsClipboardFeatures.HistoryValue));
        Assert.Null(key.GetValue(WindowsClipboardFeatures.CloudValue)); // unchanged, so not written
    });

    [Fact]
    public void Clipboard_features_blocked_by_policy_cannot_be_changed() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(beforeOpen: h =>
        {
            using var policy = h.MachineRegistry.Root.CreateSubKey(WindowsClipboardFeatures.PolicyKey);
            policy.SetValue(WindowsClipboardFeatures.HistoryPolicy, 0, RegistryValueKind.DWord);
        });

        Assert.False(h.Window.chkWindowsHistory.IsEnabled);
        Assert.True(h.Window.chkWindowsSync.IsEnabled);
        Assert.Equal(WindowsClipboardFeatures.BlockedByPolicy, h.Window.warnWindowsClipboard.Text);
    });

    [Fact]
    public void An_api_provider_without_a_key_is_not_saved() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        var w = h.Window;

        Select(w.cmbModeProvider, ProviderIds.Gemini);
        Click(w.btnSave);

        Assert.Contains("Enter an API key for Gemini", w.txtStatus.Text, StringComparison.Ordinal);
        Assert.False(File.Exists(h.Store.FilePath));
    });

    // ---------------- Helpers ----------------

    private static List<ShortcutOverviewRow> Overview(SettingsWindow w) => w.lstOverview.ItemsSource.Cast<ShortcutOverviewRow>().ToList();

    private static SettingRow Row(SettingsWindow w, string key) =>
        Descendants(w).OfType<SettingRow>().Single(row => Help.GetKey(row) == key);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void Select(ComboBox box, string tag) =>
        box.SelectedItem = box.Items.Cast<ComboBoxItem>().Single(item => (string)item.Tag == tag);

    private static string? SelectedTag(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string;

    private static IEnumerable<string> Texts(ComboBox box) => box.Items.Cast<ComboBoxItem>().Select(item => (string)item.Content);

    private static IEnumerable<string> Tags(ComboBox box) => box.Items.Cast<ComboBoxItem>().Select(item => (string)item.Tag);
}

public class StatisticsTabTests
{
    private static RewriteRecord Rewrite(long inputTokens) => new(new RewriteSetup(ProviderIds.Anthropic, "claude-haiku-5-5", ThinkingLevel.Default),
        "Fix it.", "one two three", LlmResult.Ok("One, two, three.", new TokenUsage(inputTokens, 10)), TimeSpan.FromSeconds(3));

    [Fact]
    public void The_chart_is_built_when_the_tab_is_first_shown_and_shows_the_totals() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness();
        h.Statistics.Record(Rewrite(100), fullStatistics: true);
        h.Statistics.Record(Rewrite(200), fullStatistics: true);
        h.Statistics.LoadAsync().GetAwaiter().GetResult();
        var w = h.Window;
        Assert.Empty(w.statisticsHost.Children);

        w.tabs.SelectedItem = w.tabStatistics;

        var chart = Assert.IsType<StatisticsChart>(Assert.Single(w.statisticsHost.Children));
        Assert.Equal("2", w.tileRewrites.Text);
        Assert.Equal("6", w.tileInputWords.Text);
        Assert.Equal("6", w.tileOutputWords.Text);
        Assert.Equal("300 / 20", w.tileTokens.Text);
        Assert.Equal("3.0 s", w.tileAverageTime.Text);
        Assert.Equal("Last 30 days", w.txtStatisticsRange.Text);
        Assert.Equal(30, chart.Bars.Count);
        Assert.Equal(2, chart.Bars[^1].Value);

        w.cmbChartMetric.SelectedIndex = 2; // tokens
        Assert.Equal(320, chart.Bars[^1].Value);

        w.rdoPeriodYear.IsChecked = true;
        Assert.Equal("All years", w.txtStatisticsRange.Text);
        Assert.Single(chart.Bars);

        // A second visit reads the totals again; the chart stays the same one.
        w.tabs.SelectedItem = w.tabApp;
        h.Statistics.Record(Rewrite(1), fullStatistics: true);
        w.tabs.SelectedItem = w.tabStatistics;
        Assert.Same(chart, Assert.Single(w.statisticsHost.Children));
        Assert.Equal("3", w.tileRewrites.Text);
    });

    [Fact]
    public void Without_data_the_chart_says_so() => UiThread.Run(() =>
    {
        using var h = new SettingsHarness(c => c.Statistics.Enabled = false);
        h.Statistics.LoadAsync().GetAwaiter().GetResult();
        var w = h.Window;

        w.tabs.SelectedItem = w.tabStatistics;

        var chart = (StatisticsChart)w.statisticsHost.Children[0];
        Assert.All(chart.Bars, b => Assert.Equal(0, b.Value));
        Assert.Equal("0", w.tileRewrites.Text);
        Assert.Equal("–", w.tileAverageTime.Text);
        Assert.Contains("Statistics are off", System.Windows.Automation.AutomationProperties.GetName(chart));
    });
}

public class StatisticsChartTests
{
    [Theory]
    [InlineData(0, 4, 1)]
    [InlineData(3, 3, 1)]
    [InlineData(7, 8, 2)]
    [InlineData(37, 40, 10)]
    [InlineData(1234, 1500, 500)]
    public void The_value_axis_has_clean_ticks(double max, double top, double step) =>
        Assert.Equal((top, step), StatisticsChart.NiceScale(max));

    [Fact]
    public void Columns_are_hit_across_their_whole_slot_and_read_with_the_keys() => UiThread.Run(() =>
    {
        var chart = new StatisticsChart();
        var bars = Enumerable.Range(0, 10).Select(i => new ChartBar(i, i % 3 == 0 ? $"L{i}" : null, $"Bar {i}\nvalue {i}")).ToList();
        chart.SetData(bars, "Nothing yet.");
        chart.Measure(new Size(400, 200));
        chart.Arrange(new Rect(0, 0, 400, 200));
        Render(chart);

        Assert.Equal(-1, chart.IndexAt(new Point(1, 100))); // in the axis gutter
        Assert.Equal(9, chart.IndexAt(new Point(399, 5))); // the top of the last slot, far above its bar
        // The pointer must also reach the chart there: WPF skips an element where nothing is drawn.
        Assert.NotNull(System.Windows.Media.VisualTreeHelper.HitTest(chart, new Point(399, 5)));
        int middle = chart.IndexAt(new Point(250, 190));
        Assert.InRange(middle, 4, 6);

        chart.SetHover(3);
        Render(chart); // draws the card
        Assert.Equal("Bar 3. value 3", System.Windows.Automation.AutomationProperties.GetName(chart).Replace("\n", ". ", StringComparison.Ordinal));

        chart.SetData([], "Nothing yet.");
        Render(chart);
        Assert.Equal(-1, chart.Hover);
        Assert.Equal("Nothing yet.", System.Windows.Automation.AutomationProperties.GetName(chart));
    });

    private static void Render(FrameworkElement element)
    {
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(400, 200, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(element);
    }
}
