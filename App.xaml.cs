using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Windows;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services;
using CopyFixPaste.Services.Installation;
using CopyFixPaste.Services.Llm;
using CopyFixPaste.Services.Statistics;
using CopyFixPaste.Services.Updates;
using Microsoft.Win32;
using NHotkey;
using Forms = System.Windows.Forms;

namespace CopyFixPaste;

/// <summary>The tray app: owns the tray icon, the global shortcuts and every window a rewrite shows.</summary>
[SuppressMessage("Design", "CA1001", Justification = "WPF owns the application object; OnExit disposes the fields.")]
internal partial class App : System.Windows.Application, IOperationUi, IUpdateHost, IInstallationActions
{
    private const string InstanceMutexName = @"Local\CopyFixPaste";
    /// <summary>A second start (from the Start menu, say) sets this, and the running instance opens Settings.</summary>
    private const string ShowSettingsEventName = @"Local\CopyFixPaste.ShowSettings";
    /// <summary>Uninstall sets this when the app is running, so the running instance exits first.</summary>
    private const string ExitEventName = @"Local\CopyFixPaste.Exit";
    private static readonly TimeSpan WaitForPreviousCopy = TimeSpan.FromSeconds(15);

    private readonly WindowsCredentialStore _credentials = new();
    private readonly Win32InputEnvironment _input = new();
    private readonly HotkeyService _hotkeys = new(new NHotkeyRegistrar());
    private Mutex? _instanceMutex;
    private Forms.NotifyIcon? _notifyIcon;
    private System.Drawing.Icon? _trayIcon;
    private bool _trayIconIsForLightTaskbar;
    private ConfigStore? _store;
    private Forms.ToolStripMenuItem? _copyLastResultItem;
    private Forms.ToolStripMenuItem? _cancelItem;
    /// <summary>Shown while the update question is open, so it can be brought back from the keyboard.</summary>
    private Forms.ToolStripMenuItem? _updateItem;
    private UpdatePromptWindow? _updatePrompt;
    private Win32ClipboardGateway? _clipboard;
    private ProviderRouter? _providers;
    private OperationCoordinator? _coordinator;
    private SettingsWindow? _settingsWindow;
    private bool _settingsOpenedBefore;
    private StatisticsStore? _statistics;
    private IBusyIndicator? _busyIndicator;
    private int _busyCount;
    private readonly InstallationService _installation = InstallationService.ForCurrentUser();
    private string _exePath = "";
    private UpdateManager? _updates;
    private readonly List<(EventWaitHandle Event, RegisteredWaitHandle Wait)> _signals = [];

    /// <summary>The progress bar's estimate when there is none, which happens only without statistics.</summary>
    private static readonly TimeSpan FallbackEstimate = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Start-up in two parts. The core (settings, services, tray icon, shortcuts, the listener for a second start) is
    /// required: when it fails, the app says so and exits, rather than running on invisibly with the mutex held. Every
    /// step after it is optional and isolated by <see cref="StartupSteps"/>, so a dialog that can't be shown never costs
    /// the tray icon or the shortcuts.
    /// </summary>
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // First, so anything that goes wrong from here on is logged rather than lost.
        DispatcherUnhandledException += (_, args) =>
        {
            Diagnostics.Error("unhandled", args.Exception);
            args.Handled = true;
        };
        var args = CommandLine.Parse(e.Args);
        _exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, AppFiles.ExeName);

        // The copy that started this one (an update, an install) exits first and frees the single-instance mutex.
        if (args.WaitPid is { } pid) WaitForExit(pid);
        if (!TakeInstanceMutex(args))
        {
            Shutdown();
            return;
        }

        Diagnostics.Log("app", "starting");
        if (args.Ignored.Count > 0) Diagnostics.Log("app", $"ignored {args.Ignored.Count} unknown argument(s)");

        bool firstStart;
        LoadReport report;
        IReadOnlyList<HotkeyRegistrationFailure> failures;
        try
        {
            var location = new ConfigLocator(ExeFolder(), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)).Locate();
            Diagnostics.Initialize(Path.Combine(location.DataFolder, AppFiles.LogsFolder));
            _store = new ConfigStore(location.FilePath, programPath: _exePath);
            // Only where the file is: a full path would put the Windows user name into the log.
            Diagnostics.Log("settings", location.Origin switch
            {
                ConfigOrigin.Fallback => "Fallback: in %LOCALAPPDATA%\\CopyFixPaste",
                var origin => $"{origin}: next to the exe",
            });

            if (args.Uninstall)
            {
                // Windows' "Uninstall" for the installed app: nothing else starts, and the app exits either way.
                StartupSteps.Run("uninstall", Uninstall);
                Quit();
                return;
            }

            firstStart = location.Origin == ConfigOrigin.FirstStart;
            report = StartupSteps.Run("settings", () => LoadSettings(location), () => LoadAfterFailure(location));

            // ---- The core: required ----
            _clipboard = new Win32ClipboardGateway();
            _providers = new ProviderRouter(_credentials);
            var capture = new SelectionCapturer(_input, _clipboard);
            _statistics = new StatisticsStore(Path.Combine(location.DataFolder, StatisticsStore.FileName));
            var store = _store;
            _coordinator = new OperationCoordinator(_clipboard, capture, _providers, this, () => store.Current, new ResultPaster(_input),
                _statistics, new SecondKeyListener(_input));
            CreateTrayIcon();
            failures = RegisterHotkeys();
            ListenForOtherInstances();
        }
        catch (Exception ex)
        {
            FailStart(ex);
            return;
        }

        // ---- Optional: each step on its own ----
        StartupSteps.Run("messages", () => ShowLoadMessages(report));
        // Before the install question: "Run it from this folder" saves a clone, and a clone drops the key.
        StartupSteps.Run("legacy-key", MigrateLegacyApiKey);
        if (StartupSteps.Run("install-offer", () => OfferInstall(firstStart), () => false)) return; // Quit() was called
        if (args.AfterUpdate is not null) StartupSteps.Run("finish-update", FinishUpdate);
        StartupSteps.Run("balloon", () => ShowStartupBalloon(report.Notices is { Count: > 0 }, failures, ProbableConflicts(_store.Current), args.AfterUpdate));
        StartupSteps.Run("updates", StartUpdates);
        // One background read, so the first rewrite already has its timing samples for the estimate. After the install
        // question: an install copies the statistics file.
        StartupSteps.Run("statistics", () => _ = _statistics.LoadAsync());

        // The first start shows the modes once; --settings comes from the installer after a first start.
        if (firstStart || args.Settings) OpenSettings();
    }

    /// <summary>The settings for this start: the found file, the imported 1.1 settings, or the first-start question's answer.</summary>
    private LoadReport LoadSettings(ConfigLocation location) => location switch
    {
        { Origin: ConfigOrigin.FirstStart, LegacyFile: { } legacy } => _store!.ImportLegacy(legacy),
        { Origin: ConfigOrigin.FirstStart } => StartWithoutSettings(),
        _ => _store!.Load(),
    };

    /// <summary>
    /// When loading threw (a first-start dialog that couldn't be shown, say): on a first start the defaults are written,
    /// as "Start with the default settings" would; otherwise they are used in memory only, so the file stays as it is.
    /// </summary>
    private LoadReport LoadAfterFailure(ConfigLocation location)
    {
        if (location.Origin == ConfigOrigin.FirstStart && !_store!.FileOrBackupExists)
        {
            var created = _store.CreateNew();
            return created with { Problem = created.Problem ?? "The first-start question could not be shown, so the defaults are in use." };
        }
        _store!.UseDefaultsInMemory();
        return new LoadReport(Problem: "The settings could not be loaded, so the defaults are in use until you save in Settings.");
    }

    private static void ShowLoadMessages(LoadReport report)
    {
        foreach (var message in new[] { report.Problem, report.NewerVersionWarning })
        {
            if (message is not null) System.Windows.MessageBox.Show(message, "CopyFixPaste", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>The core of start-up failed: say so and exit, so no invisible copy keeps the mutex.</summary>
    private void FailStart(Exception ex)
    {
        Diagnostics.Error("startup", ex);
        try
        {
            var log = Diagnostics.LogDirectory is { } folder ? $" See the log in {folder}." : "";
            System.Windows.MessageBox.Show($"CopyFixPaste could not start ({ex.GetType().Name}).{log}", "CopyFixPaste",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (Exception messageError)
        {
            Diagnostics.Error("startup", messageError);
        }
        Quit();
    }

    /// <summary>The folder of the running exe, where the config lives in the portable layout.</summary>
    private static string ExeFolder() =>
        Path.GetDirectoryName(Environment.ProcessPath) is { Length: > 0 } folder ? folder : AppContext.BaseDirectory;

    /// <summary>
    /// One balloon for everything start-up has to say, since a second balloon would replace the first: the migration,
    /// the shortcuts that could not be registered (always), and the probable conflicts (when the warnings are on).
    /// </summary>
    private void ShowStartupBalloon(bool changedSettings, IReadOnlyList<HotkeyRegistrationFailure> failures, List<string> conflicts,
        string? updatedFrom)
    {
        if (_notifyIcon is null || (!changedSettings && failures.Count == 0 && conflicts.Count == 0 && updatedFrom is null)) return;

        var lines = new List<string>();
        if (updatedFrom is not null) lines.Add($"Updated from {updatedFrom} to {AppInfo.FullVersion}.");
        if (changedSettings) lines.Add("Settings were updated to the new format; changed fields are highlighted in Settings for 3 days.");
        lines.AddRange(failures.Select(f => f.Message));
        lines.AddRange(conflicts);
        if (failures.Count > 0 || conflicts.Count > 0) lines.Add("Change it in Settings.");
        var title = failures.Count > 0 ? "CopyFixPaste: shortcut not available"
            : conflicts.Count > 0 ? "CopyFixPaste: probable shortcut conflict"
            : updatedFrom is not null ? $"CopyFixPaste {AppInfo.FullVersion}" : "CopyFixPaste";
        var icon = failures.Count > 0 || conflicts.Count > 0 ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info;
        _notifyIcon.ShowBalloonTip(8000, title, BalloonText(lines), icon);
    }

    /// <summary>The shortcuts that popular apps or Windows probably use, one line each, when the warnings are on.</summary>
    private static List<string> ProbableConflicts(AppConfig config)
    {
        if (!config.Shortcuts.WarnAboutConflicts) return [];
        return HotkeyConflicts.CheckAll(config, warn: true, inUseElsewhere: null)
            .Select(pair => $"{HotkeyNames.Label(pair.Key, config)}: {pair.Value[0].Message}")
            .ToList();
    }

    /// <summary>Windows shows at most 255 characters in a balloon; longer text is cut at a line with an ellipsis.</summary>
    internal static string BalloonText(IEnumerable<string> lines)
    {
        const int Max = 255;
        var text = string.Join("\n", lines);
        if (text.Length <= Max) return text;
        var cut = text[..(Max - 1)];
        int lastLine = cut.LastIndexOf('\n');
        return (lastLine > 0 ? cut[..lastLine] : cut) + "…";
    }

    private void CreateTrayIcon()
    {
        _notifyIcon = new Forms.NotifyIcon { Text = TrayText };

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Rewrite clipboard", null, (_, _) => RunSafe(new OperationRequest(CaptureSource.Clipboard)));
        var rewriteWith = new Forms.ToolStripMenuItem("Rewrite clipboard with");
        rewriteWith.DropDownItems.Add(new Forms.ToolStripMenuItem("(modes)") { Enabled = false }); // shows the arrow until opened
        rewriteWith.DropDownOpening += (_, _) => FillModeMenu(rewriteWith);
        menu.Items.Add(rewriteWith);
        _copyLastResultItem = new Forms.ToolStripMenuItem("Copy last result", null, async (_, _) =>
        {
            try { if (_coordinator is not null) await _coordinator.CopyLastResultAsync(); }
            catch (Exception ex) { Diagnostics.Error("copy-last", ex); }
        })
        { Enabled = false };
        menu.Items.Add(_copyLastResultItem);
        _cancelItem = new Forms.ToolStripMenuItem("Cancel rewrite", null, (_, _) => _coordinator?.Cancel()) { Enabled = false };
        menu.Items.Add(_cancelItem);
        menu.Items.Add("-");
        _updateItem = new Forms.ToolStripMenuItem("", null, (_, _) =>
        {
            if (_updatePrompt is { } prompt) BringToFront(prompt);
        })
        { Visible = false };
        menu.Items.Add(_updateItem);
        menu.Items.Add("Settings", null, (_, _) => OpenSettings());
        menu.Items.Add("Exit", null, (_, _) => Quit());
        _notifyIcon.ContextMenuStrip = menu;
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) OpenSettings(); // a right click opens the menu
        };

        ShowTrayIcon();
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        _notifyIcon.Visible = true;
    }

    /// <summary>Lists the modes when the submenu opens, so it always shows the saved ones.</summary>
    private void FillModeMenu(Forms.ToolStripMenuItem parent)
    {
        parent.DropDownItems.Clear();
        if (_store is null) return;
        foreach (var mode in _store.Current.Modes)
        {
            var id = mode.Id;
            // "&" marks a menu access key in WinForms; a mode name shows it as it is.
            parent.DropDownItems.Add(mode.Name.Replace("&", "&&", StringComparison.Ordinal), null,
                (_, _) => RunSafe(new OperationRequest(CaptureSource.Clipboard, id)));
        }
    }

    /// <summary>Shows the icon variant that contrasts with the taskbar. Does nothing when it is already shown.</summary>
    private void ShowTrayIcon()
    {
        if (_notifyIcon is null) return;
        bool lightTaskbar = TrayIcons.TaskbarIsLight();
        if (_trayIcon is not null && lightTaskbar == _trayIconIsForLightTaskbar) return;

        try
        {
            var icon = TrayIcons.Load(lightTaskbar, Forms.SystemInformation.SmallIconSize);
            _notifyIcon.Icon = icon;
            _trayIcon?.Dispose();
            _trayIcon = icon;
            _trayIconIsForLightTaskbar = lightTaskbar;
        }
        catch (Exception ex)
        {
            Diagnostics.Error("icon", ex);
        }
    }

    /// <summary>Windows raises this when the user switches between light and dark mode, among other changes.</summary>
    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General) ShowTrayIcon();
    }

    // ---------------- Shortcuts ----------------

    private List<HotkeyBinding> BuildBindings(AppConfig config)
    {
        var bindings = new List<HotkeyBinding>();
        foreach (var shortcut in config.AllShortcuts())
        {
            if (string.IsNullOrWhiteSpace(shortcut.Value) || !HotkeyParser.TryParse(shortcut.Value, out var chord, out _)) continue;
            bindings.Add(new HotkeyBinding(shortcut.Name, HotkeyNames.Label(shortcut.Name, config), chord, OnHotkey));
        }
        return bindings;
    }

    /// <summary>Registers the saved shortcuts and returns what failed.</summary>
    private IReadOnlyList<HotkeyRegistrationFailure> RegisterHotkeys() =>
        _store is null ? [] : _hotkeys.ApplyBestEffort(BuildBindings(_store.Current));

    /// <summary>Every shortcut comes here; its registered name says the source and, for a mode shortcut, the mode.</summary>
    private void OnHotkey(object? sender, HotkeyEventArgs e)
    {
        e.Handled = true;
        if (HotkeyNames.Parse(e.Name) is not { } target) return;
        var chord = MaskAltOrWin(e.Name);
        RunSafe(new OperationRequest(target.Source, target.ModeId, chord));
    }

    /// <summary>
    /// The shortcut's main key never reaches the focused app, so releasing Alt (or Win) afterwards would look
    /// like a lone Alt press and focus the menu bar in VS Code and other apps. A mask key prevents that.
    /// </summary>
    private HotkeyChord? MaskAltOrWin(string name)
    {
        var chord = _hotkeys.Active.FirstOrDefault(b => b.Name == name)?.Chord;
        if (chord is { } c && (c.Modifiers & (ShortcutModifiers.Alt | ShortcutModifiers.Windows)) != 0)
        {
            try { _input.SendMaskKey(); }
            catch (Exception ex) { Diagnostics.Error("mask-key", ex); }
        }
        return chord;
    }

    private async void RunSafe(OperationRequest request)
    {
        try
        {
            if (_coordinator is not null) await _coordinator.RunAsync(request);
        }
        catch (Exception ex)
        {
            Diagnostics.Error("operation", ex);
        }
    }

    // ---------------- Settings ----------------

    /// <summary>
    /// Opens Settings, or brings it to the front. The window is modeless and the shortcuts stay registered, so a rewrite
    /// still works while it is open; the window suspends them only while one of its shortcut recorders has the focus.
    /// </summary>
    public void OpenSettings()
    {
        try
        {
            if (_settingsWindow is null)
            {
                var opening = Stopwatch.StartNew();
                _settingsWindow = new SettingsWindow(new SettingsContext(_store!, _credentials, _providers!, _hotkeys, BuildBindings,
                    StartupRegistration.ForCurrentUser(), WindowsClipboardFeatures.ForCurrentUser(), new HotkeyProbe(), TimeProvider.System,
                    _statistics, _updates, this));
                _settingsWindow.Closed += (_, _) =>
                {
                    _settingsWindow = null;
                    // A changed update setting takes effect now, and an automatic install may have waited for this.
                    _updates?.Schedule();
                    _updates?.OnSettingsClosed();
                };
                // How long the window takes to appear, so lazy tabs or ReadyToRun are judged by numbers (target < 150 ms).
                bool first = !_settingsOpenedBefore;
                _settingsOpenedBefore = true;
                EventHandler? rendered = null;
                rendered = (sender, _) =>
                {
                    ((Window)sender!).ContentRendered -= rendered;
                    Diagnostics.Log("settings", $"opened in {opening.ElapsedMilliseconds} ms{(first ? " (first time)" : "")}");
                };
                _settingsWindow.ContentRendered += rendered;
                _settingsWindow.Show();
            }
            BringToFront(_settingsWindow);
        }
        catch (Exception ex)
        {
            Diagnostics.Error("settings", ex);
            _settingsWindow = null;
        }
    }

    /// <summary>Shows a window in front, also when it was minimized (Activate alone leaves it minimized).</summary>
    internal static void BringToFront(Window window)
    {
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    // ---------------- Other instances ----------------

    /// <summary>Waits for the copy that started this one, at most 15 seconds.</summary>
    private static void WaitForExit(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            process.WaitForExit(WaitForPreviousCopy);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }
    }

    /// <summary>
    /// One instance per user session (see <see cref="InstanceGate"/>). A second start asks the running one to open
    /// Settings; an uninstall asks it to exit and then takes over; a start after an update waits for the old copy.
    /// </summary>
    private bool TakeInstanceMutex(CommandLine args)
    {
        _instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out bool isFirstInstance);
        if (InstanceGate.Take(args, isFirstInstance, new InstanceMutex(_instanceMutex),
                signal => Signal(signal == InstanceSignal.Exit ? ExitEventName : ShowSettingsEventName)))
            return true;

        if (args.Uninstall) AppDialogs.Show("CopyFixPaste is running", "Exit CopyFixPaste from its tray menu, then uninstall it again.");
        _instanceMutex.Dispose();
        _instanceMutex = null;
        return false;
    }

    private static void Signal(string name)
    {
        if (!EventWaitHandle.TryOpenExisting(name, out var signal)) return; // not running, or a version that doesn't listen
        using (signal)
        {
            // The running instance may bring Settings to the front: this start came from the user.
            NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
            signal.Set();
        }
    }

    /// <summary>Waits for the signals of another start. A wait registered with the thread pool costs nothing while idle.</summary>
    private void ListenForOtherInstances()
    {
        Listen(ShowSettingsEventName, () => OpenSettings());
        Listen(ExitEventName, Quit);

        void Listen(string name, Action action)
        {
            try
            {
                var signal = new EventWaitHandle(false, EventResetMode.AutoReset, name);
                var wait = ThreadPool.RegisterWaitForSingleObject(signal, (_, _) => Dispatcher.InvokeAsync(action), null,
                    Timeout.Infinite, executeOnlyOnce: false);
                _signals.Add((signal, wait));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
            {
                Diagnostics.Error("signals", ex);
            }
        }
    }

    // ---------------- First start ----------------

    /// <summary>No settings anywhere: start with the defaults or load a file, such as an export from another computer.</summary>
    private LoadReport StartWithoutSettings()
    {
        if (AppDialogs.AskSettingsSource() != SettingsSource.LoadFile) return _store!.CreateNew();

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Load CopyFixPaste settings",
            Filter = "CopyFixPaste settings (*.jsonc;*.json)|*.jsonc;*.json|All files (*.*)|*.*",
        };
        if (dialog.ShowDialog() != true) return _store!.CreateNew();

        try
        {
            var imported = _store!.ImportFrom(dialog.FileName);
            var config = imported.Config;
            // This is a new file: its own creation is recorded, the history of the one it came from is kept.
            config.CreatedAt = null;
            config.CreatedWithApp = "";
            config.ClearMachineState(); // also for exports of builds that still wrote it
            _store.Save(config);
            // Offered by the legacy-key step, as for the automatic 1.1 import. Set after the save, which replaces Current.
            _store.Current.LegacyApiKey = imported.LegacyApiKey;
            Diagnostics.Log("settings", $"first start with a loaded file: {imported.Notices.Count} notice(s), {imported.Problems.Count} problem(s)");
            return new LoadReport(imported.Notices.Count > 0, imported.Notices, imported.Problems.Count == 0 ? null
                : "The settings were loaded, but some need your attention in Settings: " + string.Join(" ", imported.Problems));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException
                                       or InvalidOperationException or FormatException)
        {
            Diagnostics.Error("settings", ex);
            var created = _store!.CreateNew();
            return created with
            {
                Problem = created.Problem ?? $"{Path.GetFileName(dialog.FileName)} could not be read as CopyFixPaste settings, so the defaults are in use.",
            };
        }
    }

    /// <summary>
    /// Asks once whether to install a copy that runs from another folder. Returns true when it was installed and
    /// the installed copy takes over: this one exits then.
    /// </summary>
    private bool OfferInstall(bool firstStart)
    {
        if (_store is null || _store.Current.Installation.AskedAt is not null) return false;
        if (_store.RestoredFromBackup) return false; // not until they are saved; see InstallAndRestart
        var info = Info;
        if (info.IsInstalled || info.IsDevBuild) return false;

        switch (AppDialogs.AskInstall(info.ExeFolder, SettingsWindow.ShortPath(info.InstallFolder)))
        {
            case InstallChoice.Install:
                return InstallAndRestart(openSettings: firstStart);
            case InstallChoice.RunHere:
                var askedAt = ConfigMigrator.TruncateToSeconds(DateTimeOffset.Now);
                _store.SaveState(c => c.Installation.AskedAt = askedAt);
                return false;
            default:
                return false;
        }
    }

    private bool _quitting;

    /// <summary>Exits once, however many paths ask for it (an uninstall started at launch, a signal, the update).</summary>
    private void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        _updates?.Stop(); // first: closing Settings starts an update that waited for it
        // Exit, install, uninstall and updates never stop at "Discard your changes?".
        _settingsWindow?.CloseWithoutAsking();
        Shutdown();
    }

    /// <summary>Signing out or shutting down closes the windows too, without <see cref="Quit"/>.</summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (!e.Cancel) _updates?.Stop();
    }

    // ---------------- Credential migration ----------------

    /// <summary>
    /// Moves the plaintext API key of a CopyFixPaste 1.1 settings file into Windows Credential Manager. The key is
    /// only in memory: the new config never holds it, and the 1.1 file stays unchanged so 1.1 still runs.
    /// </summary>
    private void MigrateLegacyApiKey()
    {
        var legacy = _store?.Current.LegacyApiKey?.Trim();
        if (_store is null || string.IsNullOrEmpty(legacy)) return;
        _store.Current.LegacyApiKey = null;

        try
        {
            var target = CredentialMigration.Identify(legacy) ?? AskWhichProvider();
            if (target is null) return; // not imported
            if (string.IsNullOrEmpty(_credentials.Get(target))) _credentials.Set(target, legacy);
            Diagnostics.Log("credentials", $"imported the 1.1 key for {target}");
        }
        catch (Exception ex)
        {
            Diagnostics.Error("credentials", ex);
        }
    }

    /// <summary>Returns the credential id the key belongs to, or null to leave it out.</summary>
    private static string? AskWhichProvider()
    {
        var anthropic = new Forms.TaskDialogButton("Claude API (Anthropic)");
        var gemini = new Forms.TaskDialogButton("Gemini API (Google)");
        var skip = new Forms.TaskDialogButton("Don't import it");
        var page = new Forms.TaskDialogPage
        {
            Caption = "CopyFixPaste",
            Heading = "Which provider does your saved API key belong to?",
            Text = "CopyFixPaste 1.1 stored one API key in plain text and used it for every provider. " +
                   "CopyFixPaste now stores a separate key per provider in Windows Credential Manager. " +
                   "The key's format doesn't identify the provider. The 1.1 settings file is left unchanged; " +
                   "delete it when you no longer need version 1.1.",
            Icon = Forms.TaskDialogIcon.ShieldWarningYellowBar,
            Buttons = { anthropic, gemini, skip },
            DefaultButton = skip,
        };

        var result = Forms.TaskDialog.ShowDialog(page);
        if (result == anthropic) return CredentialIds.Anthropic;
        if (result == gemini) return CredentialIds.Gemini;
        return null;
    }

    // ---------------- Exit ----------------

    protected override void OnExit(ExitEventArgs e)
    {
        if (_instanceMutex is null)
        {
            base.OnExit(e); // the second instance: nothing was started
            return;
        }

        foreach (var (signal, wait) in _signals)
        {
            wait.Unregister(null);
            signal.Dispose();
        }
        _updates?.Dispose();
        _coordinator?.Shutdown();
        CloseBusyIndicator();
        _statistics?.Flush();
        _hotkeys.UnregisterAll();
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        if (_notifyIcon is not null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
        }
        _trayIcon?.Dispose();
        _clipboard?.Dispose();
        _instanceMutex.ReleaseMutex();
        _instanceMutex.Dispose();
        Diagnostics.Log("app", "exit");
        base.OnExit(e);
    }
}
