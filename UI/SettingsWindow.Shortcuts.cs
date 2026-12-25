using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste;

/// <summary>A row of the shortcut overview on the Shortcuts tab.</summary>
/// <param name="Details">Every conflict, one per line, for the tooltip; null when there is none.</param>
internal sealed record ShortcutOverviewRow(string Keys, string Runs, string Glyph, Brush Brush, string Summary, string? Details);

// The shortcut recorders (two on the Shortcuts tab, two in the mode editor and its second key), the conflict warnings and the overview.
// While a recorder has the keyboard focus the global shortcuts are suspended, so it receives the keys; they are
// registered again when it loses the focus, when the window is deactivated and when it closes.
internal partial class SettingsWindow
{
    private const string RecordingText = "Press the keys…";
    private const string GlyphOk = "";
    private const string GlyphWarning = "";
    private const string GlyphError = "";
    private const string NotRegisteredMessage = "Not registered: another app or Windows uses these keys.";

    private bool _recording;

    /// <summary>The modifiers the user holds; a test gives its own, so that the real keyboard doesn't matter.</summary>
    internal Func<ModifierKeys> HeldModifiers { get; set; } = () => Keyboard.Modifiers;

    /// <summary>What a recorder edits: the registration name, the value in the draft, and its warning line.</summary>
    private (string Name, Func<string> Get, Action<string> Set, TextBlock Warning)? Target(TextBox box)
    {
        if (box == txtSelectionHotkey)
            return (HotkeyNames.Selection, () => _draft.Shortcuts.RewriteSelection, v => _draft.Shortcuts.RewriteSelection = v, warnSelectionHotkey);
        if (box == txtClipboardHotkey)
            return (HotkeyNames.Clipboard, () => _draft.Shortcuts.RewriteClipboard, v => _draft.Shortcuts.RewriteClipboard = v, warnClipboardHotkey);
        if (CurrentMode is not { } mode) return null;
        if (box == txtModeSelection)
            return (HotkeyNames.ForMode(mode.Id, CaptureSource.Selection), () => mode.SelectionShortcut, v => mode.SelectionShortcut = v, warnModeSelection);
        if (box == txtModeClipboard)
            return (HotkeyNames.ForMode(mode.Id, CaptureSource.Clipboard), () => mode.ClipboardShortcut, v => mode.ClipboardShortcut = v, warnModeClipboard);
        if (box == txtModeSecondKey)
            return (SecondKeyName(mode), () => mode.SecondKey, v => mode.SecondKey = v, warnModeSecondKey);
        return null;
    }

    /// <summary>A second key is not registered with Windows; the name only tells the recorders apart.</summary>
    private static string SecondKeyName(Mode mode) => $"SecondKey:{mode.Id}";

    private static void SetRecorder(TextBox box, string value) => box.Text = value;

    private void ClearShortcut_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TextBox box }) Record(box, "");
    }

    /// <summary>Stores the keys in the draft and shows the warnings at once.</summary>
    private void Record(TextBox box, string value)
    {
        if (Target(box) is not { } target) return;
        target.Set(value);
        box.Text = value;
        RefreshShortcutWarnings();
    }

    private void Recorder_GotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox box) return;
        BeginRecording();
        box.Text = RecordingText;
    }

    private void Recorder_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox box) return;
        if (box.Text == RecordingText) box.Text = Target(box)?.Get() ?? "";
        EndRecording();
        RefreshShortcutWarnings();
    }

    private void BeginRecording()
    {
        if (_recording) return;
        _recording = true;
        _ctx.Hotkeys.Suspend();
    }

    /// <summary>Registers the shortcuts again. Safe to call any number of times.</summary>
    private void EndRecording()
    {
        if (!_recording) return;
        _recording = false;
        var failures = _ctx.Hotkeys.Resume();
        if (failures.Count > 0) ShowStatus(string.Join(" ", failures.Select(f => f.Message)));
    }

    private void Recorder_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box) return;
        var input = RecorderInput.Interpret(e.Key, e.SystemKey, HeldModifiers(), secondKey: box == txtModeSecondKey);
        if (input.Action == RecorderAction.Pass) return;
        e.Handled = true;

        switch (input.Action)
        {
            case RecorderAction.Cancel:
                MoveOn(box); // LostFocus shows the old value again
                break;
            case RecorderAction.Clear:
                Record(box, "");
                MoveOn(box);
                break;
            case RecorderAction.Error:
                ShowWarning(Target(box)?.Warning, input.Error!, "ErrorText");
                break;
            case RecorderAction.Record:
                Record(box, input.Chord!.Value.ToString());
                MoveOn(box);
                break;
        }
    }

    /// <summary>
    /// A click outside the recorder that has the keyboard focus cancels it like Esc. Most of the window takes no focus,
    /// so the recorder would otherwise go on waiting for keys. Runs after the clicked control took the focus, if it does.
    /// </summary>
    private void LeaveRecorder(object? clicked)
    {
        if (Keyboard.FocusedElement is not TextBox box || box == clicked || Target(box) is null) return;
        pnlWindow.Focus(); // LostFocus shows the old value again; the window itself would give the focus back to the recorder
    }

    /// <summary>The same for a click on the title bar or the border, which are not part of the window's content.</summary>
    private IntPtr LeaveRecorderFromFrame(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_NCLBUTTONDOWN = 0x00A1, WM_NCRBUTTONDOWN = 0x00A4;
        if (message is WM_NCLBUTTONDOWN or WM_NCRBUTTONDOWN) LeaveRecorder(clicked: null);
        return IntPtr.Zero;
    }

    /// <summary>
    /// To the recorder's own clear button. Not with MoveFocus: while Ctrl is held, as it is for most shortcuts, "next" is the
    /// next recorder, which would then record too.
    /// </summary>
    private void MoveOn(TextBox box)
    {
        if ((box.Parent as Panel)?.Children.OfType<Button>().FirstOrDefault()?.Focus() != true) pnlWindow.Focus();
    }

    // ---------------- Main shortcut behaviour and default mode ----------------

    private void MainBehavior_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _draft.Shortcuts.MainShortcutBehavior = rdoAskWithPopup.IsChecked == true ? MainShortcutBehavior.Popup
            : rdoWaitForKey.IsChecked == true ? MainShortcutBehavior.SecondKey : MainShortcutBehavior.DefaultMode;
        RefreshMainBehavior();
        RefreshShortcutWarnings();
    }

    private bool WaitsForSecondKey => _draft.Shortcuts.MainShortcutBehavior == MainShortcutBehavior.SecondKey;

    /// <summary>
    /// With the popup the main shortcuts ask each time, so the default mode is not used by them. The second keys and
    /// the wait for them are shown only while they are in use.
    /// </summary>
    private void RefreshMainBehavior()
    {
        cmbDefaultMode.IsEnabled = _draft.Shortcuts.MainShortcutBehavior != MainShortcutBehavior.Popup;
        rowSecondKeyWait.Visibility = rowModeSecondKey.Visibility = VisibleIf(WaitsForSecondKey);
    }

    private void DefaultModeCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || SelectedTag(cmbDefaultMode) is not { } id) return;
        SetDefaultMode(id);
    }

    private void WarnConflicts_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _draft.Shortcuts.WarnAboutConflicts = chkWarnConflicts.IsChecked == true;
        RefreshShortcutWarnings();
    }

    // ---------------- Warnings and overview ----------------

    /// <summary>Every recorder's warning line and the overview, from the draft. Cheap enough to run after each change.</summary>
    private void RefreshShortcutWarnings()
    {
        if (_loading) return;
        var conflicts = Conflicts();
        foreach (var box in new[] { txtSelectionHotkey, txtClipboardHotkey, txtModeSelection, txtModeClipboard })
        {
            if (Target(box) is not { } target) continue;
            var value = target.Get();
            if (string.IsNullOrWhiteSpace(value))
            {
                ShowWarning(target.Warning, NoShortcutNote(box), "SubtleText");
            }
            else if (!HotkeyParser.TryParse(value, out _, out var error))
            {
                ShowWarning(target.Warning, error ?? "", "ErrorText");
            }
            else
            {
                var list = conflicts.GetValueOrDefault(target.Name) ?? [];
                ShowWarning(target.Warning, string.Join(" ", list.Select(c => c.Message)), list.Any(c => c.IsError) ? "ErrorText" : "WarningText");
            }
        }
        var secondKeyProblem = WaitsForSecondKey && CurrentMode is { } current ? _draft.SecondKeyProblem(current) : null;
        ShowWarning(warnModeSecondKey, secondKeyProblem ?? "", "ErrorText");
        RefreshOverview(conflicts);
    }

    private void RefreshOverview() => RefreshOverview(Conflicts());

    private void RefreshOverview(Dictionary<string, List<HotkeyConflict>> conflicts)
    {
        var ok = (Brush)FindResource("SuccessText");
        var warning = (Brush)FindResource("WarningText");
        var error = (Brush)FindResource("ErrorText");
        var rows = new List<ShortcutOverviewRow>();
        foreach (var shortcut in _draft.AllShortcuts().Where(s => !string.IsNullOrWhiteSpace(s.Value)))
        {
            var runs = HotkeyNames.Label(shortcut.Name, _draft);
            if (!HotkeyParser.TryParse(shortcut.Value, out var chord, out var parseError))
            {
                rows.Add(new(shortcut.Value, runs, GlyphError, error, parseError ?? "", parseError));
                continue;
            }

            var list = conflicts.GetValueOrDefault(shortcut.Name) ?? [];
            bool isError = list.Any(c => c.IsError);
            rows.Add(list.Count == 0
                ? new(chord.ToString(), runs, GlyphOk, ok, "No known conflict", null)
                : new(chord.ToString(), runs, isError ? GlyphError : GlyphWarning, isError ? error : warning, list[0].Message,
                    string.Join(Environment.NewLine, list.Select(c => c.Message))));
        }
        if (WaitsForSecondKey)
        {
            foreach (var mode in _draft.Modes.Where(m => !string.IsNullOrWhiteSpace(m.SecondKey)))
            {
                var problem = _draft.SecondKeyProblem(mode);
                rows.Add(problem is null
                    ? new($"then {mode.SecondKey}", ModeName(mode), GlyphOk, ok, "After a main shortcut", null)
                    : new($"then {mode.SecondKey}", ModeName(mode), GlyphError, error, problem, problem));
            }
        }
        lstOverview.ItemsSource = rows;
    }

    /// <summary>
    /// The conflicts of the draft's shortcuts. Keys another program holds are found with the probe; the app's own
    /// registered keys are not probed (they would always look taken), but a saved shortcut that failed to register is
    /// reported even with the warnings off, as at start-up.
    /// </summary>
    private Dictionary<string, List<HotkeyConflict>> Conflicts()
    {
        bool warn = _draft.Shortcuts.WarnAboutConflicts;
        var own = _ctx.Hotkeys.Active.Select(b => b.Chord).ToHashSet();
        var conflicts = HotkeyConflicts.CheckAll(_draft, warn, _recording ? null : chord => !own.Contains(chord) && _ctx.Probe.IsInUse(chord));

        if (_ctx.Hotkeys.IsSuspended) return conflicts;
        var saved = _ctx.Store.Current.AllShortcuts().ToDictionary(s => s.Name, s => s.Value);
        foreach (var shortcut in _draft.AllShortcuts())
        {
            if (string.IsNullOrWhiteSpace(shortcut.Value) || saved.GetValueOrDefault(shortcut.Name) != shortcut.Value) continue;
            if (_ctx.Hotkeys.Active.Any(b => b.Name == shortcut.Name)) continue;
            var list = conflicts.TryGetValue(shortcut.Name, out var existing) ? existing : conflicts[shortcut.Name] = [];
            if (!list.Any(c => c.Kind == ConflictKind.InUse)) list.Add(new HotkeyConflict(ConflictKind.InUse, NotRegisteredMessage));
        }
        return conflicts;
    }

    /// <param name="brushKey">ErrorText for what stops the save, WarningText for a probable conflict, SubtleText for a note.</param>
    private void ShowWarning(TextBlock? line, string text, string brushKey)
    {
        if (line is null) return;
        line.Text = line == warnModeSecondKey && text.Length > 0 ? GlyphError : text;
        if (line == warnModeSecondKey) line.ToolTip = text.Length > 0 ? text : null;
        line.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
    }

    /// <summary>What an empty shortcut means for the user. Rewrite clipboard is also in the tray menu.</summary>
    private string NoShortcutNote(TextBox box)
    {
        if (box == txtClipboardHotkey) return "No shortcut. Use the tray menu.";
        if (box != txtSelectionHotkey) return "";
        return _draft.Modes.Any(m => m.SelectionShortcut.Length > 0)
            ? "No shortcut. Use the mode shortcuts."
            : "No shortcut. Rewrite selection is off.";
    }
}
