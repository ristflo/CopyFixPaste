using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste;

/// <summary>A mode in the list of the Modes tab. It shows the draft's mode object, which the editor changes directly.</summary>
internal sealed class ModeListItem(Mode mode) : INotifyPropertyChanged
{
    public Mode Mode { get; } = mode;
    public string Name => DisplayName(Mode);

    /// <summary>The mode's name as lists and questions show it: "(no name)" while it is empty.</summary>
    public static string DisplayName(Mode mode) => mode.Name.Trim().Length > 0 ? mode.Name : "(no name)";
    public Visibility DefaultVisibility { get; private set; } = Visibility.Collapsed;

    /// <summary>What a screen reader says for the list item.</summary>
    public override string ToString() => DefaultVisibility == Visibility.Visible ? $"{Name}, default mode" : Name;

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Refresh(bool isDefault)
    {
        DefaultVisibility = isDefault ? Visibility.Visible : Visibility.Collapsed;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }
}

// The Modes tab: the list with add, duplicate, delete and reorder, and the editor of the selected mode. The editor
// writes each change straight into the draft's mode, so the shortcut checks always see the current state.
internal partial class SettingsWindow
{
    private readonly ObservableCollection<ModeListItem> _modeItems = [];
    private string _modelDefaultLabel = "";
    private Point _dragStart;
    private ModeListItem? _dragItem;

    private Mode? CurrentMode => (lstModes.SelectedItem as ModeListItem)?.Mode;

    private void LoadModes()
    {
        var selected = CurrentMode?.Id;
        _modeItems.Clear();
        foreach (var mode in _draft.Modes) _modeItems.Add(new ModeListItem(mode));
        RefreshModeList();
        lstModes.SelectedItem = _modeItems.FirstOrDefault(i => i.Mode.Id == selected) ?? _modeItems.FirstOrDefault();
        ShowMode(CurrentMode);
    }

    /// <summary>The list is the order of the modes: after every structural change the draft follows it.</summary>
    private void SyncModes()
    {
        _draft.Modes = _modeItems.Select(i => i.Mode).ToList();
        if (_draft.FindMode(_draft.Shortcuts.DefaultModeId) is null) _draft.Shortcuts.DefaultModeId = _draft.Modes[0].Id;
        RefreshModeList();
        RefreshShortcutWarnings();
    }

    /// <summary>The names and the default-mode star in the list, and the default-mode choice on the Shortcuts tab.</summary>
    private void RefreshModeList()
    {
        foreach (var item in _modeItems) item.Refresh(item.Mode.Id == _draft.Shortcuts.DefaultModeId);

        bool wasLoading = _loading;
        _loading = true;
        Fill(cmbDefaultMode, [.. _draft.Modes.Select(mode => (mode.Id, ModeName(mode)))]);
        SelectByTag(cmbDefaultMode, _draft.Shortcuts.DefaultModeId);
        _loading = wasLoading;
    }

    private static string ModeName(Mode mode) => ModeListItem.DisplayName(mode);

    private void Modes_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        EndRecording();
        CancelModelList();
        ShowMode(CurrentMode);
    }

    private void ShowMode(Mode? mode)
    {
        modeEditor.IsEnabled = mode is not null;
        UpdateModeButtons();
        if (mode is null) return;

        bool wasLoading = _loading;
        _loading = true;
        try
        {
            txtModeName.Text = mode.Name;
            txtModePrompt.Text = mode.Prompt;
            Fill(cmbModeProvider, [("", $"Default ({ProviderName(_draft.Providers.Default)})"),
                .. ProviderIds.All.Select(id => (id, ProviderName(id)))]);
            SelectByTag(cmbModeProvider, mode.Provider);
            FillModeModels(mode);
            FillThinking(mode);
            SelectByTag(cmbModeLength, mode.ExpectedLength.ToString());
            SetRecorder(txtModeSelection, mode.SelectionShortcut);
            SetRecorder(txtModeClipboard, mode.ClipboardShortcut);
            SetRecorder(txtModeSecondKey, mode.SecondKey);
            bool isDefault = mode.Id == _draft.Shortcuts.DefaultModeId;
            chkDefaultMode.IsChecked = isDefault;
            chkDefaultMode.IsEnabled = !isDefault;
            RefreshRestorePrompt(mode);
        }
        finally
        {
            _loading = wasLoading;
        }
        RefreshShortcutWarnings();
        RefreshHighlights();
    }

    private void UpdateModeButtons()
    {
        int index = lstModes.SelectedIndex;
        btnDuplicateMode.IsEnabled = index >= 0;
        btnDeleteMode.IsEnabled = index >= 0 && _modeItems.Count > 1;
        btnModeUp.IsEnabled = index > 0;
        btnModeDown.IsEnabled = index >= 0 && index < _modeItems.Count - 1;
    }

    /// <summary>The provider a rewrite with the mode would use: its own, or the default one.</summary>
    private string EffectiveProvider(Mode mode) => mode.Provider.Length > 0 ? mode.Provider : SelectedTag(cmbProvider) ?? _draft.Providers.Default;

    // ---------------- Editor fields ----------------

    private void ModeName_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || CurrentMode is not { } mode) return;
        mode.Name = txtModeName.Text;
        RefreshModeList();
        RefreshOverview();
    }

    private void ModePrompt_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || CurrentMode is not { } mode) return;
        mode.Prompt = txtModePrompt.Text;
        RefreshRestorePrompt(mode);
    }

    private void RefreshRestorePrompt(Mode mode)
    {
        var builtIn = DefaultModes.DefaultPrompt(mode.Id);
        btnRestorePrompt.Visibility = VisibleIf(builtIn is not null);
        btnRestorePrompt.IsEnabled = builtIn is not null && builtIn != mode.Prompt;
    }

    private void RestorePrompt_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentMode is { } mode && DefaultModes.DefaultPrompt(mode.Id) is { } prompt) txtModePrompt.Text = prompt;
    }

    private void ModeProvider_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || CurrentMode is not { } mode) return;
        var provider = SelectedTag(cmbModeProvider) ?? "";
        if (provider == mode.Provider) return;
        CancelModelList();

        // A model ID belongs to its provider, so it goes back to the provider's default.
        mode.Provider = provider;
        mode.Model = "";
        if (!ProviderCapabilities.SupportsThinking(EffectiveProvider(mode), mode.Thinking)) mode.Thinking = ThinkingLevel.Default;
        ShowMode(mode);
    }

    /// <summary>"Default (model)" and the IDs known for the mode's provider. The text is the mode's model, or the default entry.</summary>
    private void FillModeModels(Mode mode)
    {
        var provider = EffectiveProvider(mode);
        _modelDefaultLabel = DefaultModelLabel(provider);
        cmbModeModel.ItemsSource = new[] { _modelDefaultLabel }.Concat(KnownModels.For(provider)).ToList();
        cmbModeModel.Text = mode.Model.Length == 0 ? _modelDefaultLabel : mode.Model;
    }

    private string DefaultModelLabel(string provider)
    {
        ReadForm();
        var model = _draft.Providers.ModelFor(provider).Trim();
        if (model.Length > 0) return $"Default ({model})";
        return provider == ProviderIds.Local ? "Default (the running model)" : "Default (the CLI's own)";
    }

    /// <summary>The model list's text, bound one way, so that a change of it reaches <see cref="ModeModel_TextChanged"/>.</summary>
    private static readonly DependencyProperty ModelTextProperty = DependencyProperty.Register("ModelText", typeof(string),
        typeof(SettingsWindow), new PropertyMetadata("", (d, _) => ((SettingsWindow)d).ModeModel_TextChanged(d, EventArgs.Empty)));

    /// <summary>
    /// Follows the text of the editable model list, typed or picked. Watched through a binding to the property, since
    /// the text box inside the list exists only once the list is shown. Not through
    /// <c>DependencyPropertyDescriptor.AddValueChanged</c>: that descriptor is shared by the whole process and not
    /// thread-safe, which broke tests that build windows on several threads at once, and it would keep the window alive.
    /// </summary>
    private void WatchModelText(bool watch)
    {
        if (!watch)
        {
            BindingOperations.ClearBinding(this, ModelTextProperty);
            return;
        }

        bool wasLoading = _loading;
        _loading = true; // the binding's first value is the text just loaded, not an edit
        SetBinding(ModelTextProperty, new Binding(nameof(ComboBox.Text)) { Source = cmbModeModel, Mode = BindingMode.OneWay });
        _loading = wasLoading;
    }

    private void ModeModel_TextChanged(object? sender, EventArgs e)
    {
        if (_loading || CurrentMode is not { } mode) return;
        var text = cmbModeModel.Text.Trim();
        mode.Model = text.Length == 0 || text == _modelDefaultLabel ? "" : text;
    }

    private async void ModeModel_DropDownOpened(object sender, EventArgs e)
    {
        if (CurrentMode is { } mode && EffectiveProvider(mode) == ProviderIds.Local)
            await ShowRunningModelsAsync(cmbModeModel);
    }

    private void FillThinking(Mode mode)
    {
        var provider = EffectiveProvider(mode);
        cmbModeThinking.Items.Clear();
        foreach (var level in Enum.GetValues<ThinkingLevel>())
        {
            var reason = ProviderCapabilities.ThinkingUnsupportedReason(provider, level);
            var item = new ComboBoxItem { Tag = level.ToString(), Content = level.ToString(), IsEnabled = reason is null };
            if (reason is not null) Help.SetText(item, reason);
            cmbModeThinking.Items.Add(item);
        }
        SelectByTag(cmbModeThinking, mode.Thinking.ToString());
    }

    private void ModeThinking_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || CurrentMode is not { } mode) return;
        if (Enum.TryParse<ThinkingLevel>(SelectedTag(cmbModeThinking), out var level)) mode.Thinking = level;
    }

    private void ModeLength_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || CurrentMode is not { } mode) return;
        if (Enum.TryParse<ExpectedLength>(SelectedTag(cmbModeLength), out var length)) mode.ExpectedLength = length;
    }

    private void DefaultMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || CurrentMode is not { } mode) return;
        SetDefaultMode(mode.Id);
    }

    private void SetDefaultMode(string id)
    {
        _draft.Shortcuts.DefaultModeId = id;
        RefreshModeList();
        bool isDefault = CurrentMode?.Id == id;
        bool wasLoading = _loading;
        _loading = true;
        chkDefaultMode.IsChecked = isDefault;
        chkDefaultMode.IsEnabled = !isDefault;
        _loading = wasLoading;
    }

    // ---------------- Add, duplicate, delete, reorder ----------------

    private void AddMode_Click(object sender, RoutedEventArgs e) =>
        InsertMode(new Mode { Id = NewModeId(), Name = UniqueModeName("New mode"), ExpectedLength = ExpectedLength.Same });

    private void DuplicateMode_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentMode is not { } mode) return;
        var copy = JsonSerializer.Deserialize<Mode>(JsonSerializer.Serialize(mode, ConfigFormat.Options), ConfigFormat.Options)!;
        copy.Id = NewModeId();
        copy.Name = UniqueModeName($"{mode.Name.Trim()} copy");
        copy.SelectionShortcut = ""; // shortcuts must stay unique
        copy.ClipboardShortcut = "";
        copy.SecondKey = "";
        InsertMode(copy);
    }

    private void InsertMode(Mode mode)
    {
        var item = new ModeListItem(mode);
        _modeItems.Insert(lstModes.SelectedIndex + 1, item);
        SyncModes();
        lstModes.SelectedItem = item;
        tabs.SelectedItem = tabModes;
        txtModeName.Focus();
        txtModeName.SelectAll();
    }

    /// <summary>Asks "Delete the mode …?" with the given question; true deletes. Tests answer it without a dialog.</summary>
    internal Func<string, bool> ConfirmDelete { get; set; }

    private bool AskToDelete(string question) =>
        MessageBox.Show(this, question, "CopyFixPaste", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel)
        == MessageBoxResult.OK;

    private void DeleteMode_Click(object sender, RoutedEventArgs e)
    {
        if (lstModes.SelectedItem is not ModeListItem item || _modeItems.Count <= 1) return;
        var question = $"Delete the mode \"{ModeName(item.Mode)}\"? Nothing changes until you save.";
        if (item.Mode.Id == _draft.Shortcuts.DefaultModeId)
            question += $" \"{ModeName(_modeItems.First(other => other != item).Mode)}\" becomes the default mode.";
        if (!ConfirmDelete(question)) return;

        int index = _modeItems.IndexOf(item);
        _modeItems.RemoveAt(index);
        SyncModes();
        lstModes.SelectedIndex = Math.Min(index, _modeItems.Count - 1);
    }

    private void MoveModeUp_Click(object sender, RoutedEventArgs e) => MoveMode(-1);

    private void MoveModeDown_Click(object sender, RoutedEventArgs e) => MoveMode(+1);

    private void MoveMode(int by)
    {
        int from = lstModes.SelectedIndex;
        int to = from + by;
        if (from < 0 || to < 0 || to >= _modeItems.Count) return;
        MoveModeTo(from, to);
    }

    /// <summary>Moves a mode in the list, as dragging it does.</summary>
    internal void MoveModeTo(int from, int to)
    {
        _modeItems.Move(from, to);
        SyncModes();
        lstModes.SelectedIndex = to;
        UpdateModeButtons();
    }

    /// <summary>Alt+Up and Alt+Down move the selected mode.</summary>
    private void Modes_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.System || Keyboard.Modifiers != ModifierKeys.Alt) return;
        if (e.SystemKey == Key.Up) MoveMode(-1);
        else if (e.SystemKey == Key.Down) MoveMode(+1);
        else return;
        e.Handled = true;
        (lstModes.ItemContainerGenerator.ContainerFromIndex(lstModes.SelectedIndex) as ListBoxItem)?.Focus();
    }

    private void Modes_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(lstModes);
        _dragItem = ItemAt(e.OriginalSource as DependencyObject);
    }

    private void Modes_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragItem is null) return;
        var moved = e.GetPosition(lstModes) - _dragStart;
        if (Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        var item = _dragItem;
        _dragItem = null;
        DragDrop.DoDragDrop(lstModes, item, DragDropEffects.Move);
    }

    private void Modes_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(ModeListItem)) is not ModeListItem dragged) return;
        var target = ItemAt(e.OriginalSource as DependencyObject);
        int from = _modeItems.IndexOf(dragged);
        int to = target is null ? _modeItems.Count - 1 : _modeItems.IndexOf(target);
        if (from >= 0 && to >= 0 && from != to) MoveModeTo(from, to);
    }

    private ModeListItem? ItemAt(DependencyObject? element) =>
        element is null ? null : (ItemsControl.ContainerFromElement(lstModes, element) as ListBoxItem)?.DataContext as ModeListItem;

    private string NewModeId()
    {
        string id;
        do id = Mode.NewId(); while (_draft.FindMode(id) is not null);
        return id;
    }

    private string UniqueModeName(string name)
    {
        var taken = new HashSet<string>(_draft.Modes.Select(m => m.Name.Trim()), StringComparer.OrdinalIgnoreCase);
        if (!taken.Contains(name)) return name;
        for (int n = 2; ; n++)
        {
            var candidate = $"{name} {n}";
            if (!taken.Contains(candidate)) return candidate;
        }
    }
}
