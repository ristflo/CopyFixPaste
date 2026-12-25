using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using CopyFixPaste.Configuration;
using CopyFixPaste.Services;
using CopyFixPaste.Services.Llm;

namespace CopyFixPaste;

/// <summary>A provider in the list of the Providers tab.</summary>
/// <param name="Badge">"default" for the default provider.</param>
/// <param name="HasNotice">A setting of this provider is highlighted by a change notice; the item shows a dot.</param>
internal sealed record ProviderListItem(string Id, string Name, string Badge, bool HasNotice = false)
{
    /// <summary>What a screen reader says for the list item.</summary>
    public override string ToString() =>
        (Badge.Length > 0 ? $"{Name}, {Badge}" : Name) + (HasNotice ? ", has changed settings" : "");
}

// The Providers tab: the default provider, and the settings of the provider selected in the list. API keys go to
// Windows Credential Manager, which is read once per window.
internal partial class SettingsWindow
{
    private readonly ObservableCollection<ProviderListItem> _providerItems = [];

    /// <summary>Saved API keys the user asked to remove. They are deleted when the settings are saved.</summary>
    private readonly HashSet<string> _keysToRemove = [];

    /// <summary>Whether Credential Manager holds a key, by credential id, read once when first needed.</summary>
    private readonly Dictionary<string, bool> _savedKeys = [];

    private CancellationTokenSource? _checkCts;
    private CancellationTokenSource? _modelsCts;

    private void LoadProviders()
    {
        RefreshProviderBadges();
        lstProviders.SelectedItem = _providerItems.FirstOrDefault(p => p.Id == _draft.Providers.Default) ?? _providerItems.FirstOrDefault();
        RefreshKeyLabels();
    }

    private void RefreshProviderBadges()
    {
        var selected = (lstProviders.SelectedItem as ProviderListItem)?.Id;
        var defaultProvider = SelectedTag(cmbProvider) ?? _draft.Providers.Default;
        _providerItems.Clear();
        foreach (var id in ProviderIds.All)
            _providerItems.Add(new(id, ProviderName(id), id == defaultProvider ? "default" : "", ProviderHasNotice(id)));
        if (selected is not null) lstProviders.SelectedItem = _providerItems.First(p => p.Id == selected);
    }

    private StackPanel ProviderPanel(string id) => id switch
    {
        ProviderIds.Anthropic => pnlAnthropic,
        ProviderIds.Gemini => pnlGemini,
        ProviderIds.Local => pnlLocal,
        ProviderIds.ClaudeCli => pnlCli,
        _ => pnlAgy,
    };

    /// <summary>Whether a highlighted row sits in the provider's fields, which stay hidden until it is selected.</summary>
    private bool ProviderHasNotice(string id)
    {
        var panel = ProviderPanel(id);
        return _rows.Any(r => r.Row.Notice is not null && IsInside(r.Row, panel));

        static bool IsInside(DependencyObject element, DependencyObject panel)
        {
            for (var parent = LogicalTreeHelper.GetParent(element); parent is not null; parent = LogicalTreeHelper.GetParent(parent))
                if (parent == panel) return true;
            return false;
        }
    }

    private bool _providersShown;

    /// <summary>
    /// The first time the Providers page opens, a highlighted provider field must not stay hidden: when the selected
    /// provider has none, the first provider that has one is selected.
    /// </summary>
    private void ShowProviderWithNotice()
    {
        if (_providersShown) return;
        _providersShown = true;
        if (lstProviders.SelectedItem is ProviderListItem { HasNotice: true }) return;
        if (_providerItems.FirstOrDefault(p => p.HasNotice) is { } changed) lstProviders.SelectedItem = changed;
    }

    private string? SelectedProvider => (lstProviders.SelectedItem as ProviderListItem)?.Id;

    private void DefaultProvider_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        RefreshProviderBadges();
        lstProviders.SelectedItem = _providerItems.FirstOrDefault(p => p.Id == SelectedTag(cmbProvider));
    }

    private void ProviderList_Changed(object sender, SelectionChangedEventArgs e)
    {
        CancelConnectionCheck();
        var provider = SelectedProvider;
        pnlAnthropic.Visibility = VisibleIf(provider == ProviderIds.Anthropic);
        pnlGemini.Visibility = VisibleIf(provider == ProviderIds.Gemini);
        pnlLocal.Visibility = VisibleIf(provider == ProviderIds.Local);
        pnlCli.Visibility = VisibleIf(provider == ProviderIds.ClaudeCli);
        pnlAgy.Visibility = VisibleIf(provider == ProviderIds.AntigravityCli);
        btnCheck.IsEnabled = provider is not null;
        txtCheckResult.Text = "";
        txtCheckResult.ToolTip = null;
    }

    private async void LocalModel_DropDownOpened(object sender, EventArgs e) => await ShowRunningModelsAsync(cmbLocalModel);

    /// <summary>Stops a model list that is still being read, so a late answer can't fill a list that shows something else now.</summary>
    private void CancelModelList()
    {
        _modelsCts?.Cancel();
        _modelsCts?.Dispose();
        _modelsCts = null;
    }

    /// <summary>
    /// Lists the models the local server has running in a model list; the mode editor's list keeps its "Default (…)"
    /// entry first. Only reads from the server; the typed text stays as it is. A late answer is dropped when the mode
    /// editor shows another mode or provider by then.
    /// </summary>
    internal async Task ShowRunningModelsAsync(ComboBox box)
    {
        CancelModelList();
        _modelsCts = new CancellationTokenSource(ProviderDeadlines.CheckOverall);
        var token = _modelsCts.Token;
        var mode = CurrentMode;
        try
        {
            var models = await _ctx.Providers.ListLocalModelsAsync(txtLocalUrl.Text.Trim(), token);
            if (token.IsCancellationRequested) return;
            bool forModes = box == cmbModeModel;
            if (forModes && (mode is null || CurrentMode != mode || EffectiveProvider(mode) != ProviderIds.Local)) return;

            var text = box.Text;
            bool wasLoading = _loading;
            _loading = true;
            box.ItemsSource = (forModes ? models.Prepend(_modelDefaultLabel) : models).ToList();
            box.Text = text;
            _loading = wasLoading;
        }
        catch (OperationCanceledException)
        {
            // closed, or the server took too long: the list stays as it was
        }
    }

    // ---------------- API keys ----------------

    private string? TypedKey(string credentialId) => credentialId switch
    {
        CredentialIds.Anthropic => pwdAnthropic.Password,
        CredentialIds.Gemini => pwdGemini.Password,
        _ => null,
    };

    private bool HasSavedKey(string id)
    {
        if (_savedKeys.TryGetValue(id, out bool saved)) return saved;
        try { saved = !string.IsNullOrEmpty(_ctx.Credentials.Get(id)); }
        catch (Exception ex) { Diagnostics.Error("credentials", ex); saved = false; }
        return _savedKeys[id] = saved;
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
            _ctx.Credentials.Set(id, typed);
            box.Clear();
            _savedKeys[id] = true;
        }
        else if (_keysToRemove.Contains(id))
        {
            _ctx.Credentials.Delete(id);
            _savedKeys[id] = false;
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

    private void CancelConnectionCheck()
    {
        var pending = _checkCts;
        _checkCts = null;
        pending?.Cancel(); // the owning task disposes its source
    }

    private async void CheckConnection_Click(object sender, RoutedEventArgs e) => await CheckConnectionAsync();

    /// <summary>Checks the provider selected in the list, with the values on screen and a typed key, before saving.</summary>
    internal async Task CheckConnectionAsync()
    {
        CancelConnectionCheck();
        using var check = new CancellationTokenSource(ProviderDeadlines.CheckOverall);
        _checkCts = check;
        try
        {
            if (SelectedProvider is not { } provider) return;
            ReadForm();
            var id = ProviderIds.CredentialId(provider);
            var typed = id is null ? null : TypedKey(id);
            if (id is not null && string.IsNullOrWhiteSpace(typed) && _keysToRemove.Contains(id))
            {
                ShowCheckResult("ErrorText", "The saved key is marked for removal. Enter a key to check.");
                return;
            }

            btnCheck.IsEnabled = false;
            ShowCheckResult("SubtleText", "Checking…");

            var result = await _ctx.Providers.CheckAsync(provider, _draft.Providers, typed, check.Token);
            if (_checkCts != check) return;
            ShowCheckResult(result.Success ? "SuccessText" : "ErrorText", result.Message);
        }
        catch (Exception ex)
        {
            Diagnostics.Error("check", ex);
            if (_checkCts == check) ShowCheckResult("ErrorText", "The check failed unexpectedly.");
        }
        finally
        {
            if (_checkCts == check)
            {
                _checkCts = null;
                btnCheck.IsEnabled = SelectedProvider is not null;
            }
        }
    }

    private void ShowCheckResult(string brushKey, string message)
    {
        txtCheckResult.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        txtCheckResult.Text = message;
        txtCheckResult.ToolTip = message;
    }
}
