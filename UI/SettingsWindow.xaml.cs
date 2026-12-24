using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using CopyFixPaste.Configuration;
using CopyFixPaste.Services;
using CopyFixPaste.Services.Llm;
using CopyFixPaste.Services.Installation;
using CopyFixPaste.Services.Statistics;
using CopyFixPaste.Services.Updates;

namespace CopyFixPaste;

/// <summary>What the Settings window works with. App and the tests build it the same way.</summary>
/// <param name="BuildBindings">The global shortcuts a config asks for, ready to register.</param>
/// <param name="Statistics">The local statistics for the Statistics tab; read only when that tab is shown.</param>
/// <param name="Updates">The update check and install, for the App tab; null hides them.</param>
/// <param name="Installation">Install, uninstall and delete, for the App tab; null hides them.</param>
internal sealed record SettingsContext(
    ConfigStore Store,
    ICredentialStore Credentials,
    ProviderRouter Providers,
    HotkeyService Hotkeys,
    Func<AppConfig, IReadOnlyList<HotkeyBinding>> BuildBindings,
    StartupRegistration Startup,
    WindowsClipboardFeatures ClipboardFeatures,
    IHotkeyProbe Probe,
    TimeProvider Time,
    StatisticsStore? Statistics = null,
    UpdateManager? Updates = null,
    IInstallationActions? Installation = null);

/// <summary>
/// The Settings window. It edits a draft copy: the live config and the saved file change only when validation,
/// shortcut registration and the file write all succeed. It is modeless and leaves the global shortcuts registered,
/// so a rewrite started while it is open works and uses the saved config; only while a shortcut recorder has the
/// keyboard focus are the shortcuts suspended. API keys are written to Windows Credential Manager just before the
/// file, so a failed file write can leave them changed; the window then says so. Start with Windows and the Windows
/// clipboard features are Windows settings, read when the window opens and written on Save when they changed.
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "A window is not disposable; the Closed handler disposes the fields.")]
internal partial class SettingsWindow : Window
{
    private readonly SettingsContext _ctx;
    private AppConfig _draft;

    /// <summary>True while the controls are being filled from the draft, so their change handlers don't write back.</summary>
    private bool _loading;

    /// <summary>Every setting row, by the tab that holds it, for the change highlights.</summary>
    private readonly List<(TabItem Tab, SettingRow Row)> _rows = [];

    public SettingsWindow(SettingsContext context)
    {
        _ctx = context;
        _draft = context.Store.Current.Clone();
        ConfirmDiscard = () => AppDialogs.ConfirmDiscard(new WindowInteropHelper(this).Handle);
        ConfirmDelete = AskToDelete;
        _loading = true; // LoadDraft ends it
        InitializeComponent();
        Appearance.Follow(this, changed: () =>
        {
            RefreshShortcutWarnings(); // the overview's rows hold their colour
            _chart?.InvalidateVisual();
        });
        _startsWithWindows = ReadStartup();
        _clipboardState = ReadClipboardFeatures();
        CollectRows();

        FillChoices();
        LoadDraft();
        Title = $"CopyFixPaste {AppInfo.FullVersion} settings";
        txtAboutVersion.Text = $"Version {AppInfo.FullVersion}";
        txtAboutDescription.Text = AppInfo.Description;
        txtAboutCopyright.Text = AppInfo.Copyright;
        lnkRepository.NavigateUri = new Uri(AppInfo.RepositoryUrl);
        txtConfigPath.Text = context.Store.FilePath;
        WatchUpdates();
        RefreshInstallation();

        tabs.SelectionChanged += Tabs_SelectionChanged;
        WatchModelText(true);
        WatchEdits();
        RefreshSaveButton();
        AddHandler(MouseDownEvent, new MouseButtonEventHandler((_, e) => LeaveRecorder(clicked: e.Source)), handledEventsToo: true);
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(LeaveRecorderFromFrame);
        Deactivated += (_, _) => EndRecording();
        Closed += (_, _) =>
        {
            _closed = true;
            WatchModelText(false);
            EndRecording();
            _checkCts?.Cancel();
            _checkCts?.Dispose();
            CancelModelList();
            (_ctx.Probe as IDisposable)?.Dispose();
        };
    }

    /// <summary>Fills the lists whose entries come from constants, so each is written in one place.</summary>
    private void FillChoices()
    {
        Fill(cmbCopyKeystroke,
            (CopyKeystrokes.CtrlC, "Ctrl+C to copy, Ctrl+V to paste"),
            (CopyKeystrokes.CtrlInsert, "Ctrl+Insert to copy, Shift+Insert to paste"));
        Fill(cmbProvider, [.. ProviderIds.All.Select(id => (id, ProviderName(id)))]);
        Fill(cmbModeLength,
            (nameof(ExpectedLength.Same), "About the same as the text"),
            (nameof(ExpectedLength.Any), "Any length"));
        Fill(cmbIndicator,
            (nameof(WorkingIndicator.Spinner), "Spinner at the pointer"),
            (nameof(WorkingIndicator.ProgressBar), "Progress bar below the pointer"));
        Fill(cmbChartMetric,
            (nameof(StatisticsMetric.Rewrites), "Rewrites"),
            (nameof(StatisticsMetric.Words), "Words"),
            (nameof(StatisticsMetric.Tokens), "Tokens"));
        cmbChartMetric.SelectedIndex = 0;
        lstProviders.ItemsSource = _providerItems;
        lstModes.ItemsSource = _modeItems;
        cmbAnthropicModel.ItemsSource = KnownModels.For(ProviderIds.Anthropic);
        cmbGeminiModel.ItemsSource = KnownModels.For(ProviderIds.Gemini);
        cmbCliModel.ItemsSource = KnownModels.For(ProviderIds.ClaudeCli);
    }

    /// <summary>Puts the draft into every control. Runs on open, after Import and after Reset.</summary>
    private void LoadDraft()
    {
        _loading = true;
        try
        {
            var c = _draft;
            SetRecorder(txtSelectionHotkey, c.Shortcuts.RewriteSelection);
            SetRecorder(txtClipboardHotkey, c.Shortcuts.RewriteClipboard);
            rdoAskWithPopup.IsChecked = c.Shortcuts.MainShortcutBehavior == MainShortcutBehavior.Popup;
            rdoUseDefaultMode.IsChecked = c.Shortcuts.MainShortcutBehavior == MainShortcutBehavior.DefaultMode;
            rdoWaitForKey.IsChecked = c.Shortcuts.MainShortcutBehavior == MainShortcutBehavior.SecondKey;
            txtSecondKeyWait.Text = c.Shortcuts.SecondKeyWaitMs.ToString(CultureInfo.CurrentCulture);
            chkWarnConflicts.IsChecked = c.Shortcuts.WarnAboutConflicts;

            SelectByTag(cmbProvider, c.Providers.Default);
            cmbAnthropicModel.Text = c.Providers.ClaudeApi.Model;
            cmbGeminiModel.Text = c.Providers.Gemini.Model;
            txtLocalUrl.Text = c.Providers.Local.Url;
            cmbLocalModel.Text = c.Providers.Local.Model;
            txtCliPath.Text = c.Providers.ClaudeCli.Path;
            cmbCliModel.Text = c.Providers.ClaudeCli.Model;
            txtAgyPath.Text = c.Providers.AntigravityCli.Path;
            txtAgyModel.Text = c.Providers.AntigravityCli.Model;

            SelectByTag(cmbCopyKeystroke, c.Capture.CopyKeystroke);
            txtNoCopyApps.Text = string.Join(Environment.NewLine, c.Capture.NoKeystrokeApps);
            txtThreshold.Text = c.Capture.CharacterLimit.ToString(CultureInfo.CurrentCulture);
            chkConfirm.IsChecked = c.Capture.ConfirmBeforeSending;
            chkPasteResult.IsChecked = c.Capture.PasteResult;
            chkKeepHistory.IsChecked = c.Clipboard.KeepHistory;

            chkStatistics.IsChecked = c.Statistics.Enabled;
            chkStartWithWindows.IsChecked = _startsWithWindows;
            chkHoverHelp.IsChecked = c.Interface.HoverHelp;
            chkNotifications.IsChecked = c.Interface.ShowNotifications;
            SelectByTag(cmbIndicator, c.Interface.WorkingIndicator.ToString());
            chkCheckUpdates.IsChecked = c.Updates.CheckAutomatically;
            chkInstallUpdates.IsChecked = c.Updates.InstallAutomatically;
        }
        finally
        {
            _loading = false;
        }

        Help.SetIsOn(this, _draft.Interface.HoverHelp);
        LoadClipboardFeatures();
        LoadProviders();
        LoadModes();
        RefreshMainBehavior();
        RefreshShortcutWarnings();
        RefreshConfigInfo();
        RefreshNotices();
        ScheduleSaveRefresh();
    }

    /// <summary>Copies the controls that are not written through into the draft. Returns parse problems Validate can't see.</summary>
    private List<string> ReadForm()
    {
        var problems = new List<string>();
        var c = _draft;
        c.Providers.Default = SelectedTag(cmbProvider) ?? "";
        c.Providers.ClaudeApi.Model = cmbAnthropicModel.Text.Trim();
        c.Providers.Gemini.Model = cmbGeminiModel.Text.Trim();
        c.Providers.Local.Url = txtLocalUrl.Text.Trim();
        c.Providers.Local.Model = cmbLocalModel.Text.Trim();
        c.Providers.ClaudeCli.Path = txtCliPath.Text.Trim();
        c.Providers.ClaudeCli.Model = cmbCliModel.Text.Trim();
        c.Providers.AntigravityCli.Path = txtAgyPath.Text.Trim();
        c.Providers.AntigravityCli.Model = txtAgyModel.Text.Trim();

        if (int.TryParse(txtSecondKeyWait.Text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out int wait)) c.Shortcuts.SecondKeyWaitMs = wait;
        else if (WaitsForSecondKey) problems.Add(ShortcutSettings.SecondKeyWaitError); // otherwise the field is hidden

        c.Capture.CopyKeystroke = SelectedTag(cmbCopyKeystroke) ?? "";
        c.Capture.NoKeystrokeApps = txtNoCopyApps.Text
            .Split(['\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (int.TryParse(txtThreshold.Text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out int threshold)) c.Capture.CharacterLimit = threshold;
        else problems.Add(CaptureSettings.CharacterLimitError);
        c.Capture.ConfirmBeforeSending = chkConfirm.IsChecked == true;
        c.Capture.PasteResult = chkPasteResult.IsChecked == true;
        c.Clipboard.KeepHistory = chkKeepHistory.IsChecked == true;

        c.Statistics.Enabled = chkStatistics.IsChecked == true;
        c.Interface.HoverHelp = chkHoverHelp.IsChecked == true;
        c.Interface.ShowNotifications = chkNotifications.IsChecked == true;
        c.Interface.WorkingIndicator = Enum.TryParse<WorkingIndicator>(SelectedTag(cmbIndicator), out var indicator) ? indicator : WorkingIndicator.Spinner;
        c.Updates.CheckAutomatically = chkCheckUpdates.IsChecked == true;
        c.Updates.InstallAutomatically = chkInstallUpdates.IsChecked == true;

        // State the app keeps in the file, not settings: a check or a skip while the window is open must not be undone.
        var saved = _ctx.Store.Current;
        c.Updates.LastCheck = saved.Updates.LastCheck;
        c.Updates.SkippedVersion = saved.Updates.SkippedVersion;
        c.Installation.AskedAt = saved.Installation.AskedAt;
        return problems;
    }

    /// <summary>The mode editor shows the default provider and model, so it reads the other tabs when it is shown again.</summary>
    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != tabs) return;
        EndRecording();
        CancelModelList();
        ReadForm();
        if (tabs.SelectedItem == tabModes) ShowMode(CurrentMode);
        if (tabs.SelectedItem == tabProviders)
        {
            RefreshProviderBadges();
            ShowProviderWithNotice();
        }
        if (tabs.SelectedItem == tabStatistics) _ = ShowStatisticsAsync();
    }

    // ---------------- Save and cancel ----------------

    /// <summary>Ctrl+S: nothing when there is nothing to save; otherwise Save, which tells what to fix first.</summary>
    private void Save_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        EndRecording();
        if (HasAnyChange() || _ctx.Store.WaitsForSave) Save();
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e) => Save();

    /// <summary>Why the settings can't be saved as they are: fields that can't be read, values that aren't valid, missing API keys.</summary>
    private List<string> SaveProblems()
    {
        var problems = ReadForm();
        problems.AddRange(_draft.Validate());

        // Each API provider a mode can reach needs its own key: typed now, or saved and not about to be removed.
        foreach (var provider in _draft.ProvidersInUse())
        {
            if (ProviderIds.CredentialId(provider) is { } credentialId && !WillHaveKey(credentialId))
                problems.Add($"Enter an API key for {ProviderIds.DisplayName(provider)} or choose another provider.");
        }
        return [.. problems.Distinct()];
    }

    private void Save()
    {
        EndRecording();
        var problems = SaveProblems();
        if (problems.Count > 0)
        {
            ShowStatus(string.Join(Environment.NewLine, problems));
            return;
        }

        // The previous set stays registered when the new one can't be.
        var failures = _ctx.Hotkeys.ApplyOrRollback(_ctx.BuildBindings(_draft));
        if (failures.Count > 0)
        {
            ShowStatus($"Nothing was saved. {string.Join(" ", failures.Select(f => f.Message))} Choose different keys or clear the shortcut.");
            RefreshShortcutWarnings();
            return;
        }

        bool keysChanged = false;
        try
        {
            keysChanged |= ApplyKeyChange(CredentialIds.Anthropic, pwdAnthropic);
            keysChanged |= ApplyKeyChange(CredentialIds.Gemini, pwdGemini);
            // A copy: the draft stays the window's own, so later edits never reach the live config unsaved.
            _ctx.Store.Save(_draft.Clone());
        }
        catch (Exception ex)
        {
            Diagnostics.Error("settings-save", ex);
            _ctx.Hotkeys.ApplyBestEffort(_ctx.BuildBindings(_ctx.Store.Current));
            ShowStatus($"Settings could not be saved ({ex.GetType().Name}). " +
                       (keysChanged ? "API key changes were saved." : "Nothing was changed."));
            RefreshKeyLabels();
            return;
        }

        if (!ApplyWindowsSettings()) return;
        CloseWithoutAsking();
    }

    /// <summary>Start with Windows and the clipboard features: changed only when the box was, so a setting made elsewhere stays.</summary>
    private bool ApplyWindowsSettings()
    {
        bool startWithWindows = chkStartWithWindows.IsChecked == true;
        if (startWithWindows != _startsWithWindows)
        {
            try
            {
                _ctx.Startup.SetEnabled(startWithWindows);
            }
            catch (Exception ex)
            {
                Diagnostics.Error("startup", ex);
                ShowStatus($"Settings were saved, but start-up with Windows could not be changed ({ex.GetType().Name}).");
                return false;
            }
        }

        if (_clipboardState is { } before)
        {
            try
            {
                _ctx.ClipboardFeatures.Apply(before, chkWindowsHistory.IsChecked == true, chkWindowsSync.IsChecked == true);
            }
            catch (Exception ex)
            {
                Diagnostics.Error("clipboard-features", ex);
                ShowStatus($"Settings were saved, but the Windows clipboard settings could not be changed ({ex.GetType().Name}).");
                return false;
            }
        }
        return true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => Close();

    private bool _closeWithoutAsking;

    /// <summary>
    /// Asks "Discard your changes?"; true discards. Tests replace it. The question is a task dialog owned by the window.
    /// </summary>
    internal Func<bool> ConfirmDiscard { get; set; }

    /// <summary>Closes without the question: after a save, and when the app exits, installs, uninstalls or updates.</summary>
    internal void CloseWithoutAsking()
    {
        _closeWithoutAsking = true;
        Close();
    }

    /// <summary>Esc, Cancel and the title bar's close button ask first when something changed.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _closeWithoutAsking) return;
        EndRecording();
        if (HasAnyChange() && !ConfirmDiscard()) e.Cancel = true;
    }

    /// <summary>
    /// Whether closing would lose something: the draft differs from the saved settings (or a field can't be read), an
    /// API key was typed or marked for removal, or a Windows setting's box was changed.
    /// </summary>
    internal bool HasAnyChange()
    {
        bool unreadable = ReadForm().Count > 0;
        return unreadable || HasUnsavedChanges()
            || pwdAnthropic.Password.Length > 0 || pwdGemini.Password.Length > 0 || _keysToRemove.Count > 0
            || (chkStartWithWindows.IsChecked == true) != _startsWithWindows
            || (_clipboardState is { } before &&
                ((chkWindowsHistory.IsChecked == true) != before.History || (chkWindowsSync.IsChecked == true) != before.Sync));
    }

    // ---------------- The Save button ----------------

    private bool _saveRefreshPending, _closed;

    /// <summary>
    /// Set while the status line shows a message of the window's own (a failed save, an import): the changes as they
    /// were then. The message stays until they change; then the line says why Save is hidden, or is cleared.
    /// </summary>
    private string? _statusChanges;

    /// <summary>Any edit, choice or button click refreshes the Save button once the window is idle; several in a row make one refresh.</summary>
    private void WatchEdits()
    {
        var edited = new RoutedEventHandler((_, _) => ScheduleSaveRefresh());
        foreach (var routedEvent in new[] { TextBoxBase.TextChangedEvent, ToggleButton.CheckedEvent, ToggleButton.UncheckedEvent,
                     Selector.SelectionChangedEvent, PasswordBox.PasswordChangedEvent, ButtonBase.ClickEvent })
            AddHandler(routedEvent, edited, handledEventsToo: true);
    }

    private void ScheduleSaveRefresh()
    {
        if (_saveRefreshPending || _closed) return;
        _saveRefreshPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, RefreshSaveButton);
    }

    /// <summary>
    /// Shows Save only when something changed (or the settings in use still wait to be written to the file) and it can
    /// be saved as it is. When it can't, the status line says what to fix. Cancel reads Close while nothing would be lost.
    /// </summary>
    internal void RefreshSaveButton()
    {
        _saveRefreshPending = false;
        if (_closed || _loading) return;
        var problems = SaveProblems();
        bool changed = HasAnyChange();
        bool wantsSave = changed || _ctx.Store.WaitsForSave;
        btnSave.Visibility = VisibleIf(wantsSave && problems.Count == 0);
        btnCancel.Content = changed ? "Cancel" : "Close";

        var changes = ChangeFingerprint();
        if (_statusChanges == changes) return;
        _statusChanges = null;
        SetStatus(wantsSave && problems.Count > 0 ? string.Join(Environment.NewLine, problems) : "", StatusKind.Error);
    }

    /// <summary>Everything a save would write, as one string: the settings, the typed or removed keys and the Windows settings.</summary>
    private string ChangeFingerprint()
    {
        ReadForm();
        return string.Join("|", Comparable(_draft), pwdAnthropic.Password.Length, pwdGemini.Password.Length,
            string.Join(",", _keysToRemove.Order(StringComparer.Ordinal)),
            chkStartWithWindows.IsChecked, chkWindowsHistory.IsChecked, chkWindowsSync.IsChecked);
    }

    /// <summary>Esc closes the "Show changes" list first, not the window.</summary>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (ClosePopupOnEscape(e.Key))
        {
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    /// <summary>True when <paramref name="key"/> was Esc and closed the "Show changes" list.</summary>
    internal bool ClosePopupOnEscape(Key key)
    {
        if (key != Key.Escape || !changesPopup.IsOpen) return false;
        changesPopup.IsOpen = false;
        return true;
    }

    // ---------------- Change notices ----------------

    /// <summary>
    /// Highlights the fields of the active change notices and lists them in the info bar. The bar shows while one of
    /// them was not dismissed with its close button.
    /// </summary>
    private void RefreshNotices()
    {
        var now = _ctx.Time.GetLocalNow();
        var active = ChangeNotices.Active(_draft.ChangeNotices, now);
        infoBar.Visibility = VisibleIf(active.Any(n => !n.Dismissed));
        if (active.Count > 0)
        {
            var until = active.Max(n => n.Since) + ChangeNotices.Lifetime;
            txtInfoBar.Text = $"Settings were updated. {active.Count} changed {(active.Count == 1 ? "setting is" : "settings are")} " +
                              $"highlighted until {until.LocalDateTime:d}.";
            lstChanges.ItemsSource = active.Select(n => n.Message).Distinct().ToList();
        }
        RefreshHighlights();
    }

    /// <summary>Sets each row's notice, the mode rows for the mode in the editor, and marks the tabs that hold one.</summary>
    private void RefreshHighlights()
    {
        var now = _ctx.Time.GetLocalNow();
        var modeId = CurrentMode?.Id;
        foreach (var (_, row) in _rows)
        {
            var key = Help.GetKey(row)!;
            if (modeId is not null) key = key.Replace("Modes[*]", $"Modes[{modeId}]", StringComparison.Ordinal);
            var notices = ChangeNotices.For(_draft.ChangeNotices, key, now);
            row.Notice = notices.Count == 0 ? null
                : string.Join(Environment.NewLine, notices.Select(n => $"{n.Message} ({n.Since.LocalDateTime:d})"));
        }
        foreach (var tab in tabs.Items.OfType<TabItem>())
            SettingRow.SetHasNotice(tab, _rows.Any(r => r.Tab == tab && r.Row.Notice is not null));
        if (_providerItems.Any(p => p.HasNotice != ProviderHasNotice(p.Id))) RefreshProviderBadges();
    }

    /// <summary>
    /// Closes the info bar for good: its notices are marked dismissed in the draft and in the saved file at once, as
    /// state the app keeps, so neither Cancel nor a later window brings it back. The fields stay highlighted.
    /// </summary>
    private void CloseInfoBar_Click(object sender, RoutedEventArgs e)
    {
        changesPopup.IsOpen = false;
        _draft.ChangeNotices = Dismiss(_draft.ChangeNotices);
        if (_ctx.Store.Current.ChangeNotices.Any(n => !n.Dismissed))
            _ctx.Store.SaveState(c => c.ChangeNotices = Dismiss(c.ChangeNotices));
        infoBar.Visibility = Visibility.Collapsed;

        static List<ChangeNotice> Dismiss(List<ChangeNotice> notices) => [.. notices.Select(n => n with { Dismissed = true })];
    }

    private void CollectRows()
    {
        foreach (var tab in tabs.Items.OfType<TabItem>())
        {
            foreach (var row in Descendants<SettingRow>(tab))
            {
                if (Help.GetKey(row) is not null) _rows.Add((tab, row));
            }
        }
    }

    /// <summary>The logical descendants, which include the content of tabs that were never shown.</summary>
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    // ---------------- Helpers ----------------

    private void Link_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        e.Handled = true;
        OpenShell(e.Uri.OriginalString);
    }

    private static void OpenShell(string target, string? arguments = null)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true, Arguments = arguments ?? "" })?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Diagnostics.Log("settings", $"not opened: {ex.GetType().Name}");
        }
    }

    private enum StatusKind { Error, Success }

    /// <summary>A message of the window's own; it stays until the user changes something (see <see cref="RefreshSaveButton"/>).</summary>
    private void ShowStatus(string message, StatusKind kind = StatusKind.Error)
    {
        SetStatus(message, kind);
        _statusChanges = _loading ? null : ChangeFingerprint();
    }

    private void SetStatus(string message, StatusKind kind)
    {
        txtStatus.SetResourceReference(TextBlock.ForegroundProperty, kind == StatusKind.Error ? "ErrorText" : "SuccessText");
        txtStatus.Text = message;
        txtStatus.ToolTip = message.Length > 0 ? message : null;
    }

    private static Visibility VisibleIf(bool condition) => condition ? Visibility.Visible : Visibility.Collapsed;

    private static void Fill(ComboBox box, params (string Tag, string Text)[] choices)
    {
        box.Items.Clear();
        foreach (var (tag, text) in choices) box.Items.Add(new ComboBoxItem { Tag = tag, Content = text });
    }

    private static void SelectByTag(ComboBox box, string? tag)
    {
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == tag) ?? box.Items.OfType<object>().FirstOrDefault();
    }

    private static string? SelectedTag(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string;

    /// <summary>The provider's name in the lists of this window.</summary>
    private static string ProviderName(string provider) => provider switch
    {
        ProviderIds.Gemini => "Gemini API",
        _ => ProviderIds.DisplayName(provider),
    };
}
