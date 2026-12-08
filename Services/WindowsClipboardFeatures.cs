using Microsoft.Win32;

namespace CopyFixPaste.Services;

/// <summary>The state of the Windows clipboard features as Settings shows it.</summary>
/// <param name="HistoryBlocked">Set when Group Policy turns clipboard history off; then it can't be changed here.</param>
/// <param name="SyncBlocked">Set when Group Policy turns cross-device clipboard off.</param>
internal sealed record ClipboardFeatureState(bool History, bool Sync, string? HistoryBlocked, string? SyncBlocked);

/// <summary>
/// Windows' own clipboard history (Win+V) and cross-device clipboard. These are Windows settings, not config values,
/// like Start with Windows: the Settings window reads them when it opens and writes them on Save, only when changed.
/// They are the values the Windows Settings app writes under HKCU\Software\Microsoft\Clipboard; Group Policy can block
/// them under HKLM\SOFTWARE\Policies\Microsoft\Windows\System.
/// </summary>
internal sealed class WindowsClipboardFeatures(RegistryKey userRoot, RegistryKey machineRoot)
{
    public const string ClipboardKey = @"Software\Microsoft\Clipboard";
    public const string HistoryValue = "EnableClipboardHistory";
    public const string CloudValue = "EnableCloudClipboard";
    public const string CloudUploadValue = "CloudClipboardAutomaticUpload";
    public const string PolicyKey = @"SOFTWARE\Policies\Microsoft\Windows\System";
    public const string HistoryPolicy = "AllowClipboardHistory";
    public const string SyncPolicy = "AllowCrossDeviceClipboard";
    public const string BlockedByPolicy = "Your organization turned this off (Group Policy).";

    /// <summary>The settings of the signed-in user, with the machine's policies.</summary>
    public static WindowsClipboardFeatures ForCurrentUser() =>
        new(Registry.CurrentUser, RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64));

    public ClipboardFeatureState Read()
    {
        using var clipboard = userRoot.OpenSubKey(ClipboardKey);
        bool history = IsOne(clipboard?.GetValue(HistoryValue));
        // "Sync across your devices" is on when both are: the sync itself and its automatic upload of copied text.
        bool sync = IsOne(clipboard?.GetValue(CloudValue)) && IsOne(clipboard?.GetValue(CloudUploadValue));

        using var policy = machineRoot.OpenSubKey(PolicyKey);
        return new ClipboardFeatureState(history, sync,
            IsZero(policy?.GetValue(HistoryPolicy)) ? BlockedByPolicy : null,
            IsZero(policy?.GetValue(SyncPolicy)) ? BlockedByPolicy : null);
    }

    public void SetHistory(bool on)
    {
        using var clipboard = userRoot.CreateSubKey(ClipboardKey);
        clipboard.SetValue(HistoryValue, on ? 1 : 0, RegistryValueKind.DWord);
    }

    public void SetSync(bool on)
    {
        using var clipboard = userRoot.CreateSubKey(ClipboardKey);
        clipboard.SetValue(CloudValue, on ? 1 : 0, RegistryValueKind.DWord);
        clipboard.SetValue(CloudUploadValue, on ? 1 : 0, RegistryValueKind.DWord);
    }

    /// <summary>Writes only what changed between <paramref name="before"/> and the wanted values.</summary>
    public void Apply(ClipboardFeatureState before, bool history, bool sync)
    {
        if (before.HistoryBlocked is null && history != before.History) SetHistory(history);
        if (before.SyncBlocked is null && sync != before.Sync) SetSync(sync);
    }

    private static bool IsOne(object? value) => value is int i && i == 1;

    private static bool IsZero(object? value) => value is int i && i == 0;
}
