using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services;
using CopyFixPaste.Services.Llm;

namespace CopyFixPaste;

/// <summary>
/// The Settings window. It edits a draft copy: the live settings and the saved file change only when
/// validation, shortcut registration and the file write all succeed. API keys are written to Windows
/// Credential Manager just before the file, so a failed file write can leave them changed; the window
/// then says so.
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "A window is not disposable; the Closed handler disposes the field.")]
internal partial class SettingsWindow : Window
{
    private const string RecordingText = "Recording… press keys now";

    private static readonly Brush ErrorBrush = new SolidColorBrush(Color.FromRgb(0xB0, 0x00, 0x20));

    // What other apps used these shortcuts for, as of December 2026.
    private static readonly Dictionary<string, string> KnownConflicts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Ctrl+Shift+Space"] = "VS Code and Insiders use this for Trigger Parameter Hints.",
        ["Ctrl+Space"] = "VS Code uses this for Trigger Suggest; Windows may use it to switch input methods.",
        ["Ctrl+Shift+Tab"] = "Editors and browsers use this to go to the previous tab.",
        ["Ctrl+Shift+P"] = "VS Code uses this for the Command Palette.",
        ["Ctrl+Shift+C"] = "Terminals use this to copy; browsers to inspect elements.",
        ["Ctrl+Shift+V"] = "Terminals use this to paste; VS Code to open the Markdown preview.",
        ["Ctrl+Alt+V"] = "Office uses this for Paste Special.",
        ["Ctrl+Shift+L"] = "VS Code uses this to select all occurrences.",
        ["Ctrl+Shift+K"] = "VS Code uses this to delete a line.",
        ["Ctrl+Shift+Alt+L"] = "VS Code uses this for Open Quick Chat.",
        ["Ctrl+Shift+I"] = "VS Code uses this to open chat in agent mode; browsers for developer tools.",
        ["Ctrl+Shift+O"] = "ChatGPT uses this for a new chat; VS Code to go to a symbol.",
        ["Ctrl+Shift+Escape"] = "Windows uses this for Task Manager; Claude Code to open in an editor tab.",
        ["Ctrl+Alt+F"] = "Claude Code uses this to toggle its focus view.",
        ["Ctrl+Alt+K"] = "Claude Code uses this to insert an @-mention.",
        ["Alt+K"] = "Claude Code uses this to insert an @-mention.",
        ["Ctrl+Alt+L"] = "Antigravity uses this to insert terminal output.",
        ["Ctrl+Alt+M"] = "Antigravity uses this to comment on a selection.",
        ["Ctrl+L"] = "Antigravity and browsers use this.",
        ["Ctrl+I"] = "Antigravity and VS Code chat use this.",
        ["Ctrl+N"] = "Claude Code and Codex use this for a new conversation.",
        ["Win+Shift+V"] = "PowerToys Advanced Paste uses this.",
        ["Win+Shift+C"] = "PowerToys Color Picker uses this.",
        ["Win+Shift+T"] = "PowerToys Text Extractor uses this.",
    };

    private readonly Settings _draft;
    private readonly ICredentialStore _credentials;
    private readonly ProviderRouter _providers;
    private readonly Func<Settings, IReadOnlyList<HotkeyRegistrationFailure>> _applyHotkeys;
    private readonly Dictionary<TextBox, TextBlock> _recorderWarnings;

    /// <summary>Saved API keys the user asked to remove. They are deleted when the settings are saved.</summary>
    private readonly HashSet<string> _keysToRemove = [];
    private readonly StartupRegistration _startup;
    private readonly bool _startsWithWindows;
    private CancellationTokenSource? _checkCts;

    public SettingsWindow(ICredentialStore credentials, ProviderRouter providers,
        Func<Settings, IReadOnlyList<HotkeyRegistrationFailure>> applyHotkeys, StartupRegistration startup)
    {
        InitializeComponent();
        _credentials = credentials;
        _startup = startup;
        _startsWithWindows = startup.IsEnabled;
        _providers = providers;
        _applyHotkeys = applyHotkeys;
        _draft = SettingsManager.Current.Clone();
        _recorderWarnings = new()
        {
            [txtSelectionHotkey] = warnSelectionHotkey,
            [txtClipboardHotkey] = warnClipboardHotkey,
            [txtHotkeyA] = warnHotkeyA,
            [txtHotkeyB] = warnHotkeyB,
            [txtHotkeyC] = warnHotkeyC,
            [txtHotkeyD] = warnHotkeyD,
        };

        FillChoices();
        LoadDraft();
        txtAbout.Text = $"CopyFixPaste {AppInfo.Version}. {AppInfo.Copyright}. Free software under the MIT License.";
        lnkRepository.NavigateUri = new Uri(AppInfo.RepositoryUrl);
        Closed += (_, _) =>
        {
            _checkCts?.Cancel();
            _checkCts?.Dispose();
        };
    }

    private void Link_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        e.Handled = true;
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Diagnostics.Log("settings", $"link not opened: {ex.GetType().Name}");
        }
    }

    /// <summary>Fills the lists and the texts that come from constants, so each is written in one place.</summary>
    private void FillChoices()
    {
        Fill(cmbSelectionMode,
            (SelectionModes.Popup, "Popup: choose a level each time"),
            (SelectionModes.Hotkeys, "Per-level shortcuts: one shortcut per level"),
            (SelectionModes.Default, "Default level: no popup"));
        Fill(cmbDefaultLevel, [.. PromptLevels.All.Select(level => (level.Id, level.Label))]);
        Fill(cmbCopyKeystroke,
            (CopyKeystrokes.CtrlC, "Ctrl+C to copy, Ctrl+V to paste"),
            (CopyKeystrokes.CtrlInsert, "Ctrl+Insert to copy, Shift+Insert to paste"));
        Fill(cmbProvider,
            (Providers.Local, "Local model (Ollama, llama.cpp, vLLM)"),
            (Providers.ClaudeCli, "Claude CLI"),
            (Providers.AntigravityCli, "Antigravity CLI (Gemini)"),
            (Providers.Gemini, "Gemini API"),
            (Providers.Anthropic, "Claude API (Anthropic)"));

        foreach (var (label, level) in new[] { lblPromptA, lblPromptB, lblPromptC, lblPromptD }.Zip(PromptLevels.All))
            label.Content = level.Label;

        hintAnthropicModel.Text = $"Any model ID your account can use. The default is {Settings.DefaultAnthropicModel}.";
        hintGeminiModel.Text = $"Any model ID your account can use. The default is {Settings.DefaultGeminiModel}.";
        lblCliModel.Content = $"Model (default {Settings.DefaultClaudeCliModel}; empty = the CLI's own default):";
    }

    private void LoadDraft()
    {
        var s = _draft;
        SetHotkey(txtSelectionHotkey, s.SelectionHotkey);
        SetHotkey(txtClipboardHotkey, s.ClipboardHotkey);
        SetHotkey(txtHotkeyA, s.HotkeyLevelA);
        SetHotkey(txtHotkeyB, s.HotkeyLevelB);
        SetHotkey(txtHotkeyC, s.HotkeyLevelC);
        SetHotkey(txtHotkeyD, s.HotkeyLevelD);
        SelectByTag(cmbSelectionMode, s.PromptSelectionMode);
        SelectByTag(cmbDefaultLevel, s.DefaultPromptLevel);
        SelectByTag(cmbCopyKeystroke, s.CopyKeystroke);
        txtNoCopyApps.Text = string.Join(Environment.NewLine, s.NoCopyKeystrokeApps);
        txtThreshold.Text = s.CharCountThreshold.ToString(CultureInfo.CurrentCulture);
        chkConfirm.IsChecked = s.ConfirmBeforeSending;
        chkPasteResult.IsChecked = s.PasteResult;
        chkStartWithWindows.IsChecked = _startsWithWindows;
        SelectByTag(cmbProvider, s.LlmProvider);
        txtAnthropicModel.Text = s.AnthropicModel;
        txtGeminiModel.Text = s.GeminiModel;
        txtLocalUrl.Text = s.LocalUrl;
        txtLocalModel.Text = s.LocalModel;
        txtCliPath.Text = s.ClaudeCliPath;
        txtCliModel.Text = s.ClaudeCliModel;
        txtAgyPath.Text = s.AntigravityCliPath;
        txtAgyModel.Text = s.AntigravityCliModel;
        txtPromptA.Text = s.PromptLevelA;
        txtPromptB.Text = s.PromptLevelB;
        txtPromptC.Text = s.PromptLevelC;
        txtPromptD.Text = s.PromptLevelD;
        chkKeepHistory.IsChecked = s.KeepHistory;
        RefreshKeyLabels();
        RefreshProviderGroups();
        RefreshModeControls();
    }

    /// <summary>Copies the form into the draft. Returns parse problems that Validate can't see.</summary>
    private List<string> ReadForm()
    {
        var problems = new List<string>();
        var s = _draft;
        s.SelectionHotkey = HotkeyValue(txtSelectionHotkey);
        s.ClipboardHotkey = HotkeyValue(txtClipboardHotkey);
        s.HotkeyLevelA = HotkeyValue(txtHotkeyA);
        s.HotkeyLevelB = HotkeyValue(txtHotkeyB);
        s.HotkeyLevelC = HotkeyValue(txtHotkeyC);
        s.HotkeyLevelD = HotkeyValue(txtHotkeyD);
        s.PromptSelectionMode = SelectedTag(cmbSelectionMode) ?? "";
        s.DefaultPromptLevel = SelectedTag(cmbDefaultLevel) ?? "";
        s.CopyKeystroke = SelectedTag(cmbCopyKeystroke) ?? "";
        s.NoCopyKeystrokeApps = txtNoCopyApps.Text
            .Split(['\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (int.TryParse(txtThreshold.Text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out int threshold)) s.CharCountThreshold = threshold;
        else problems.Add(Settings.CharacterLimitError);

        s.ConfirmBeforeSending = chkConfirm.IsChecked == true;
        s.PasteResult = chkPasteResult.IsChecked == true;
        s.LlmProvider = SelectedTag(cmbProvider) ?? "";
        s.AnthropicModel = txtAnthropicModel.Text.Trim();
        s.GeminiModel = txtGeminiModel.Text.Trim();
        s.LocalUrl = txtLocalUrl.Text.Trim();
        s.LocalModel = txtLocalModel.Text.Trim();
        s.ClaudeCliPath = txtCliPath.Text.Trim();
        s.ClaudeCliModel = txtCliModel.Text.Trim();
        s.AntigravityCliPath = txtAgyPath.Text.Trim();
        s.AntigravityCliModel = txtAgyModel.Text.Trim();
        s.PromptLevelA = txtPromptA.Text;
        s.PromptLevelB = txtPromptB.Text;
        s.PromptLevelC = txtPromptC.Text;
        s.PromptLevelD = txtPromptD.Text;
        s.KeepHistory = chkKeepHistory.IsChecked == true;
        return problems;
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var problems = ReadForm();
        problems.AddRange(_draft.Validate());

        // An API provider needs its own key: typed now, or saved and not about to be removed.
        var credentialId = Providers.CredentialId(_draft.LlmProvider);
        if (credentialId is not null && !WillHaveKey(credentialId))
            problems.Add($"Enter an API key for {Providers.DisplayName(_draft.LlmProvider)} or choose another provider.");

        if (problems.Count > 0)
        {
            ShowStatus(string.Join(Environment.NewLine, problems));
            return;
        }

        var failures = _applyHotkeys(_draft);
        if (failures.Count > 0)
        {
            HotkeyService.UnregisterAll(); // still editing; App restores the working set when the window closes
            ShowStatus($"Nothing was saved. {string.Join(" ", failures.Select(f => f.Message))} Choose a different shortcut or clear it.");
            return;
        }

        bool keysChanged = false;
        try
        {
            keysChanged |= ApplyKeyChange(CredentialIds.Anthropic, pwdAnthropic);
            keysChanged |= ApplyKeyChange(CredentialIds.Gemini, pwdGemini);
            SettingsManager.Save(_draft);
        }
        catch (Exception ex)
        {
            HotkeyService.UnregisterAll();
            Diagnostics.Error("settings-save", ex);
            ShowStatus($"Settings could not be saved ({ex.GetType().Name}). " +
                       (keysChanged ? "API key changes were saved." : "Nothing was changed."));
            RefreshKeyLabels();
            return;
        }

        // Not stored in settings.json: the Run entry is the setting. Changed only when the box was, so an
        // entry for another copy of the app is left alone.
        bool startWithWindows = chkStartWithWindows.IsChecked == true;
        if (startWithWindows != _startsWithWindows)
        {
            try
            {
                _startup.SetEnabled(startWithWindows);
            }
            catch (Exception ex)
            {
                Diagnostics.Error("startup", ex);
                ShowStatus($"Settings were saved, but start-up with Windows could not be changed ({ex.GetType().Name}).");
                return;
            }
        }

        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => Close();

    // ---------------- API keys ----------------

    private string? TypedKey(string credentialId) => credentialId switch
    {
        CredentialIds.Anthropic => pwdAnthropic.Password,
        CredentialIds.Gemini => pwdGemini.Password,
        _ => null,
    };

    private bool HasSavedKey(string id)
    {
        try { return !string.IsNullOrEmpty(_credentials.Get(id)); }
        catch (Exception ex) { Diagnostics.Error("credentials", ex); return false; }
    }

    /// <summary>True when the provider will have a key once the settings are saved.</summary>
    private bool WillHaveKey(string id) =>
        !string.IsNullOrWhiteSpace(TypedKey(id)) || (HasSavedKey(id) && !_keysToRemove.Contains(id));

    /// <summary>Stores a typed key, or deletes the saved one if its removal is pending. Returns true when the store changed.</summary>
    private bool ApplyKeyChange(string id, PasswordBox box)
    {
        var typed = box.Password.Trim();
        if (typed.Length > 0)
        {
            _credentials.Set(id, typed);
            box.Clear();
        }
        else if (_keysToRemove.Contains(id))
        {
            _credentials.Delete(id);
        }
        else
        {
            return false;
        }

        _keysToRemove.Remove(id);
        return true;
    }

    private void RemoveAnthropicKey_Click(object sender, RoutedEventArgs e) => MarkKeyForRemoval(CredentialIds.Anthropic, pwdAnthropic);

    private void RemoveGeminiKey_Click(object sender, RoutedEventArgs e) => MarkKeyForRemoval(CredentialIds.Gemini, pwdGemini);

    private void MarkKeyForRemoval(string id, PasswordBox box)
    {
        _keysToRemove.Add(id);
        box.Clear();
        RefreshKeyLabels();
    }

    private void RefreshKeyLabels()
    {
        ShowKeyState(CredentialIds.Anthropic, lblAnthropicKey, btnRemoveAnthropicKey);
        ShowKeyState(CredentialIds.Gemini, lblGeminiKey, btnRemoveGeminiKey);
    }

    private void ShowKeyState(string id, TextBlock label, Button removeButton)
    {
        bool saved = HasSavedKey(id);
        bool removing = saved && _keysToRemove.Contains(id);
        label.Text = removing ? "The saved key will be removed when you save."
            : saved ? "A key is saved. Type a new one to replace it."
            : "No key saved.";
        removeButton.IsEnabled = saved && !removing;
    }

    // ---------------- Connection check ----------------

    private async void CheckConnection_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ReadForm();
            var id = Providers.CredentialId(_draft.LlmProvider);
            var typed = id is null ? null : TypedKey(id);
            if (id is not null && string.IsNullOrWhiteSpace(typed) && _keysToRemove.Contains(id))
            {
                ShowCheckResult(ErrorBrush, "The saved key is marked for removal. Enter a key to check.");
                return;
            }

            _checkCts?.Cancel();
            _checkCts?.Dispose();
            _checkCts = new CancellationTokenSource(ProviderDeadlines.CheckOverall);
            btnCheck.IsEnabled = false;
            ShowCheckResult(Brushes.Black, "Checking…");

            var result = await _providers.CheckAsync(_draft, typed, _checkCts.Token);
            ShowCheckResult(result.Success ? Brushes.DarkGreen : ErrorBrush, result.Message);
        }
        catch (Exception ex)
        {
            Diagnostics.Error("check", ex);
            ShowCheckResult(ErrorBrush, "The check failed unexpectedly.");
        }
        finally
        {
            btnCheck.IsEnabled = true;
        }
    }

    private void ShowCheckResult(Brush colour, string message)
    {
        txtCheckResult.Foreground = colour;
        txtCheckResult.Text = message;
    }

    // ---------------- Provider and mode ----------------

    private void Provider_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        RefreshProviderGroups();
        txtCheckResult.Text = "";
    }

    private void SelectionMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) RefreshModeControls();
    }

    private void RefreshProviderGroups()
    {
        var provider = SelectedTag(cmbProvider);
        grpAnthropic.Visibility = VisibleIf(provider == Providers.Anthropic);
        grpGemini.Visibility = VisibleIf(provider == Providers.Gemini);
        grpLocal.Visibility = VisibleIf(provider == Providers.Local);
        grpCli.Visibility = VisibleIf(provider == Providers.ClaudeCli);
        grpAgy.Visibility = VisibleIf(provider == Providers.AntigravityCli);
    }

    private void RefreshModeControls()
    {
        var mode = SelectedTag(cmbSelectionMode);
        grpLevelHotkeys.IsEnabled = mode == SelectionModes.Hotkeys;
        cmbDefaultLevel.IsEnabled = mode != SelectionModes.Popup;
        UpdateWarning(txtSelectionHotkey); // what an empty shortcut means depends on the mode
    }

    // ---------------- Shortcut recorder ----------------
    // While a recorder has the focus it shows RecordingText, and its Tag holds the value to go back to.

    private void SetHotkey(TextBox box, string value)
    {
        box.Text = value;
        UpdateWarning(box);
    }

    private static string HotkeyValue(TextBox box) => box.Text == RecordingText ? (box.Tag as string ?? "") : box.Text.Trim();

    private void ClearShortcut_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TextBox box })
        {
            box.Tag = "";
            SetHotkey(box, "");
        }
    }

    private void Recorder_GotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box && box.Text != RecordingText)
        {
            box.Tag = box.Text;
            box.Text = RecordingText;
        }
    }

    private void Recorder_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox box) return;
        if (box.Text == RecordingText) box.Text = box.Tag as string ?? "";
        UpdateWarning(box);
    }

    private void Recorder_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;

        if (key == Key.Tab && modifiers is (ModifierKeys.None or ModifierKeys.Shift)) return; // normal navigation
        e.Handled = true;

        if (key == Key.Escape && modifiers == ModifierKeys.None)
        {
            MoveOn(box); // LostFocus restores the old value
            return;
        }

        if (key is (Key.Back or Key.Delete) && modifiers == ModifierKeys.None)
        {
            box.Tag = "";
            box.Text = "";
            MoveOn(box);
            return;
        }

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin or Key.None or Key.ImeProcessed or Key.DeadCharProcessed)
        {
            return; // wait for the main key
        }

        var chord = new HotkeyChord(key, modifiers);
        var error = HotkeyParser.Validate(chord);
        if (error is not null)
        {
            _recorderWarnings[box].Text = $"{chord}: {error}";
            return;
        }

        box.Tag = chord.ToString();
        box.Text = chord.ToString();
        MoveOn(box);
    }

    private static void MoveOn(TextBox box) => box.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));

    private void UpdateWarning(TextBox box)
    {
        var warning = _recorderWarnings[box];
        var text = HotkeyValue(box);
        if (string.IsNullOrWhiteSpace(text))
        {
            warning.Text = NoShortcutNote(box);
            return;
        }

        if (!HotkeyParser.TryParse(text, out var chord, out var error))
        {
            warning.Text = error ?? "";
            return;
        }

        if (KnownConflicts.TryGetValue(chord.ToString(), out var conflict))
            warning.Text = conflict;
        else if (chord.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt))
            warning.Text = "Ctrl+Alt is AltGr on German and many other keyboards; this can block typing characters such as @ € { } [ ] \\ | ~.";
        else
            warning.Text = "";
    }

    /// <summary>What an empty shortcut means for the user. Only Rewrite copied text is also in the tray menu.</summary>
    private string NoShortcutNote(TextBox box)
    {
        if (box == txtClipboardHotkey) return "No shortcut. Use the tray menu.";
        if (box != txtSelectionHotkey) return "";
        return SelectedTag(cmbSelectionMode) == SelectionModes.Hotkeys
            ? "No shortcut. Use the level shortcuts."
            : "No shortcut. Rewrite selection is off.";
    }

    // ---------------- Helpers ----------------

    private void ShowStatus(string message) => txtStatus.Text = message;

    private static Visibility VisibleIf(bool condition) => condition ? Visibility.Visible : Visibility.Collapsed;

    private static void Fill(ComboBox box, params (string Tag, string Text)[] choices)
    {
        foreach (var (tag, text) in choices) box.Items.Add(new ComboBoxItem { Tag = tag, Content = text });
    }

    private static void SelectByTag(ComboBox box, string? tag)
    {
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == tag) ?? box.Items[0];
    }

    private static string? SelectedTag(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string;
}
