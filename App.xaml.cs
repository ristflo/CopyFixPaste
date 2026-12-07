using System.Diagnostics.CodeAnalysis;
using System.Windows;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services;
using CopyFixPaste.Services.Llm;
using Microsoft.Win32;
using NHotkey;
using Forms = System.Windows.Forms;

namespace CopyFixPaste;

/// <summary>The tray app: owns the tray icon, the global shortcuts and every window a rewrite shows.</summary>
[SuppressMessage("Design", "CA1001", Justification = "WPF owns the application object; OnExit disposes the fields.")]
internal partial class App : System.Windows.Application, IOperationUi
{
    private const string InstanceMutexName = @"Local\CopyFixPaste";

    private readonly WindowsCredentialStore _credentials = new();
    private readonly Win32InputEnvironment _input = new();
    private Mutex? _instanceMutex;
    private Forms.NotifyIcon? _notifyIcon;
    private System.Drawing.Icon? _trayIcon;
    private bool _trayIconIsForLightTaskbar;
    private Forms.ToolStripMenuItem? _copyLastResultItem;
    private Forms.ToolStripMenuItem? _cancelItem;
    private Win32ClipboardGateway? _clipboard;
    private ProviderRouter? _providers;
    private OperationCoordinator? _coordinator;
    private SettingsWindow? _settingsWindow;
    private BusyCursorIndicator? _busyIndicator;
    private int _busyCount;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // One instance per user session: a second one would add a second tray icon and fail to register
        // every shortcut.
        _instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            _instanceMutex.Dispose();
            _instanceMutex = null;
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Diagnostics.Error("unhandled", args.Exception);
            args.Handled = true;
        };
        Diagnostics.Log("app", "starting");

        SettingsManager.Initialize();

        _clipboard = new Win32ClipboardGateway();
        _providers = new ProviderRouter(_credentials);
        var capture = new SelectionCapturer(_input, _clipboard);
        _coordinator = new OperationCoordinator(_clipboard, capture, _providers, this, () => SettingsManager.Current,
            new ResultPaster(_input));

        CreateTrayIcon();

        if (SettingsManager.LoadProblem is { } problem)
            System.Windows.MessageBox.Show(problem, "CopyFixPaste", MessageBoxButton.OK, MessageBoxImage.Warning);

        MigrateLegacyApiKey();
        RegisterHotkeys(reportFailures: true);
    }

    private void CreateTrayIcon()
    {
        _notifyIcon = new Forms.NotifyIcon { Text = $"CopyFixPaste {AppInfo.Version}" };

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Rewrite copied text", null, (_, _) => RunSafe(new OperationRequest(CaptureSource.Clipboard)));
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
        menu.Items.Add("Settings", null, (_, _) => OpenSettings());
        menu.Items.Add("Exit", null, (_, _) => Shutdown());
        _notifyIcon.ContextMenuStrip = menu;
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) OpenSettings(); // a right click opens the menu
        };

        ShowTrayIcon();
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        _notifyIcon.Visible = true;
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

    private List<HotkeyBinding> BuildBindings(Settings settings)
    {
        var bindings = new List<HotkeyBinding>();
        foreach (var (name, value) in settings.ActiveHotkeys())
        {
            if (string.IsNullOrWhiteSpace(value) || !HotkeyParser.TryParse(value, out var chord, out _)) continue;
            EventHandler<HotkeyEventArgs> handler = name == HotkeyNames.Clipboard ? OnClipboardHotkey : OnSelectionHotkey;
            bindings.Add(new HotkeyBinding(name, chord, handler));
        }
        return bindings;
    }

    /// <summary>Registers the saved shortcuts unless Settings is open (it records keys then).</summary>
    public void RegisterHotkeys(bool reportFailures)
    {
        if (_settingsWindow is not null) return;
        var failures = HotkeyService.ApplyBestEffort(BuildBindings(SettingsManager.Current));
        if (reportFailures && failures.Count > 0 && _notifyIcon is not null)
        {
            var text = string.Join("\n", failures.Select(f => f.Message));
            _notifyIcon.ShowBalloonTip(8000, "CopyFixPaste: shortcut not available", text + "\nChange it in Settings.", Forms.ToolTipIcon.Warning);
        }
    }

    private void OnSelectionHotkey(object? sender, HotkeyEventArgs e)
    {
        e.Handled = true;
        var chord = MaskAltOrWin(e.Name);
        RunSafe(new OperationRequest(CaptureSource.Selection, HotkeyNames.Level(e.Name), chord));
    }

    private void OnClipboardHotkey(object? sender, HotkeyEventArgs e)
    {
        e.Handled = true;
        MaskAltOrWin(e.Name);
        RunSafe(new OperationRequest(CaptureSource.Clipboard));
    }

    /// <summary>
    /// The shortcut's main key never reaches the focused app, so releasing Alt (or Win) afterwards would look
    /// like a lone Alt press and focus the menu bar in VS Code and other apps. A mask key prevents that.
    /// </summary>
    private HotkeyChord? MaskAltOrWin(string name)
    {
        var chord = HotkeyService.Active.FirstOrDefault(b => b.Name == name)?.Chord;
        if (chord is { } c && (c.Modifiers & (System.Windows.Input.ModifierKeys.Alt | System.Windows.Input.ModifierKeys.Windows)) != 0)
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

    public void OpenSettings()
    {
        try
        {
            if (_settingsWindow is not null)
            {
                _settingsWindow.Activate();
                return;
            }

            HotkeyService.UnregisterAll(); // so the recorder receives the keys
            _settingsWindow = new SettingsWindow(_credentials, _providers!,
                draft => HotkeyService.ApplyOrRollback(BuildBindings(draft)), StartupRegistration.ForCurrentUser());
            _settingsWindow.Closed += (_, _) =>
            {
                _settingsWindow = null;
                RegisterHotkeys(reportFailures: true);
            };
            _settingsWindow.Show();
            _settingsWindow.Activate();
        }
        catch (Exception ex)
        {
            Diagnostics.Error("settings", ex);
            _settingsWindow = null;
            RegisterHotkeys(reportFailures: false);
        }
    }

    // ---------------- Credential migration ----------------

    private void MigrateLegacyApiKey()
    {
        var settings = SettingsManager.Current;
        var legacy = settings.LegacyApiKey?.Trim();
        if (legacy is null) return;

        try
        {
            if (legacy.Length == 0)
            {
                RemoveLegacyKeyFromFile();
                return;
            }

            var target = CredentialMigration.Identify(legacy) ?? AskWhichProvider();
            if (target == "")
            {
                RemoveLegacyKeyFromFile(); // user chose to delete it
                return;
            }
            if (target is null) return; // decide later: leave it in place, unused

            if (string.IsNullOrEmpty(_credentials.Get(target))) _credentials.Set(target, legacy);
            if (_credentials.Get(target) is { Length: > 0 })
            {
                RemoveLegacyKeyFromFile();
                Diagnostics.Log("credentials", $"migrated legacy key to {target}");
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Error("credentials", ex);
        }
    }

    private static void RemoveLegacyKeyFromFile()
    {
        var updated = SettingsManager.Current.Clone();
        updated.LegacyApiKey = null;
        SettingsManager.Save(updated);
    }

    /// <summary>Returns a credential id, "" to delete the key, or null to decide later.</summary>
    private static string? AskWhichProvider()
    {
        var anthropic = new Forms.TaskDialogButton("Claude API (Anthropic)");
        var gemini = new Forms.TaskDialogButton("Gemini API (Google)");
        var delete = new Forms.TaskDialogButton("Delete the key");
        var later = new Forms.TaskDialogButton("Decide later");
        var page = new Forms.TaskDialogPage
        {
            Caption = "CopyFixPaste",
            Heading = "Which provider does your saved API key belong to?",
            Text = "Older versions stored one API key in plain text and used it for every provider. " +
                   "CopyFixPaste now stores a separate key per provider in Windows Credential Manager. " +
                   "The key's format doesn't identify the provider.",
            Icon = Forms.TaskDialogIcon.ShieldWarningYellowBar,
            Buttons = { anthropic, gemini, delete, later },
            DefaultButton = later,
        };

        var result = Forms.TaskDialog.ShowDialog(page);
        if (result == anthropic) return CredentialIds.Anthropic;
        if (result == gemini) return CredentialIds.Gemini;
        if (result == delete) return "";
        return null;
    }

    // ---------------- IOperationUi ----------------

    public Task<string?> ChooseLevelAsync(SendPreview preview, CancellationToken cancellationToken)
    {
        var popup = new PromptSelectionWindow(preview);
        using var registration = cancellationToken.Register(() => popup.Dispatcher.BeginInvoke(popup.Cancel));
        bool? result = popup.ShowDialog();
        return Task.FromResult(result == true ? popup.SelectedLevel : null);
    }

    public Task<bool> ConfirmLongTextAsync(int length, int threshold, CancellationToken cancellationToken)
    {
        var answer = System.Windows.MessageBox.Show(
            $"This text has {length:N0} characters; your limit is {threshold:N0}. Send it anyway?",
            "CopyFixPaste", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        return Task.FromResult(answer == MessageBoxResult.Yes && !cancellationToken.IsCancellationRequested);
    }

    public Task<bool> ConfirmSendAsync(SendPreview preview, CancellationToken cancellationToken)
    {
        var window = new ConfirmSendWindow(preview);
        using var registration = cancellationToken.Register(() => window.Dispatcher.BeginInvoke(() =>
        {
            if (window.IsVisible) window.DialogResult = false;
        }));
        return Task.FromResult(window.ShowDialog() == true && !cancellationToken.IsCancellationRequested);
    }

    public void Notify(string message, NotificationKind kind, IntPtr sourceWindow)
    {
        try
        {
            new FlashNotificationWindow(message, kind, sourceWindow).Show();
        }
        catch (Exception ex)
        {
            Diagnostics.Error("notify", ex);
        }
    }

    public void LastResultChanged(bool available)
    {
        if (_copyLastResultItem is not null) _copyLastResultItem.Enabled = available;
    }

    public void SetBusy(bool busy)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => SetBusy(busy));
            return;
        }

        _busyCount = Math.Max(0, _busyCount + (busy ? 1 : -1));
        if (_cancelItem is not null) _cancelItem.Enabled = _busyCount > 0;
        try
        {
            if (_busyCount > 0)
            {
                if (_busyIndicator is null)
                {
                    _busyIndicator = new BusyCursorIndicator();
                    _busyIndicator.Start();
                }
            }
            else
            {
                CloseBusyIndicator();
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Error("busy", ex);
        }
    }

    /// <summary>Disposed rather than hidden between rewrites, so no window, bitmap or timer exists while idle.</summary>
    private void CloseBusyIndicator()
    {
        var indicator = _busyIndicator;
        _busyIndicator = null;
        indicator?.Dispose();
    }

    // ---------------- Exit ----------------

    protected override void OnExit(ExitEventArgs e)
    {
        if (_instanceMutex is null)
        {
            base.OnExit(e); // the second instance: nothing was started
            return;
        }

        _coordinator?.Shutdown();
        CloseBusyIndicator();
        HotkeyService.UnregisterAll();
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
