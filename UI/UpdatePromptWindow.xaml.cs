using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Threading;
using CopyFixPaste.Services;
using CopyFixPaste.Services.Updates;

namespace CopyFixPaste;

/// <summary>
/// Offers a new version: install it, skip it, or be reminded at the next check. After an automatic check it appears in
/// the corner of the screen without taking the keyboard focus, so it can't catch keys typed in another app; a click
/// makes it the active window. After a check started in Settings it opens in front of Settings. The buttons have no
/// access keys: WPF presses one for a bare letter, and a letter typed into the wrong window must not install or skip.
/// </summary>
internal partial class UpdatePromptWindow : Window
{
    private const int MarginPx = 16;
    private readonly ReleaseInfo _release;
    private readonly bool _cannotInstall;
    private readonly TaskCompletionSource<UpdateChoice> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <param name="owner">The window to open in front of (Settings, for a check started there), or null for the corner.</param>
    /// <param name="remindsLater">The daily check is on, so "later" means at the next check; otherwise the button says "Not now".</param>
    public UpdatePromptWindow(ReleaseInfo release, string currentVersion, string? cannotInstall, Window? owner, bool remindsLater = true)
    {
        InitializeComponent();
        Appearance.Follow(this);
        _release = release;
        _cannotInstall = cannotInstall is not null;

        HeadingText.Text = $"CopyFixPaste {release.DisplayVersion} is available";
        DetailText.Text = cannotInstall is null
            ? $"You have version {currentVersion}. The update is downloaded from GitHub, checked against its published checksum, " +
              "and CopyFixPaste restarts with it. Your saved settings are kept."
            : $"You have version {currentVersion}. {cannotInstall} Download the new version from its release page.";
        WhatsNewButton.Content = $"What's new in {release.DisplayVersion}";
        InstallButton.Content = cannotInstall is null ? "Download and install" : "Open download page";
        LaterButton.Content = remindsLater ? "Remind me later" : "Not now";

        if (owner is not null)
        {
            Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowActivated = true;
            Topmost = false; // above Settings as its owned window, but not above the browser that "What's new" opens
        }
        else
        {
            Loaded += (_, _) =>
            {
                PlaceInCorner();
                // The size is final only after the first layout pass with the real fonts.
                Dispatcher.BeginInvoke(DispatcherPriority.Background, PlaceInCorner);
            };
        }
        // Screen readers announce it, as they read the tray balloon it replaces.
        ContentRendered += (_, _) => (UIElementAutomationPeer.FromElement(this) ?? UIElementAutomationPeer.CreatePeerForElement(this))
            ?.RaiseNotificationEvent(AutomationNotificationKind.Other, AutomationNotificationProcessing.ImportantMostRecent,
                HeadingText.Text, "CopyFixPaste.Update");
        Closed += (_, _) => _answer.TrySetResult(UpdateChoice.Later);
    }

    /// <summary>The user's answer; <see cref="UpdateChoice.Later"/> when the window is closed any other way.</summary>
    public Task<UpdateChoice> Answer => _answer.Task;

    private void PlaceInCorner()
    {
        var (work, scale) = WindowPlacement.Describe(WindowPlacement.MonitorForWindowOrCursor(IntPtr.Zero));
        var (w, h) = WindowPlacement.PhysicalSize(this, scale);
        int margin = (int)Math.Round(MarginPx * scale);
        var (x, y) = WindowPlacement.Clamp(work.Right - w - margin, work.Bottom - h - margin, w, h, work);
        WindowPlacement.MoveTo(this, x, y);
    }

    private void Choose(UpdateChoice choice)
    {
        _answer.TrySetResult(choice);
        Close();
    }

    private void Install_Click(object sender, RoutedEventArgs e)
    {
        if (!_cannotInstall)
        {
            Choose(UpdateChoice.Install);
            return;
        }
        // This copy can't replace itself: the page has the download, and the next check asks again until it's installed.
        OpenPage();
        Choose(UpdateChoice.Later);
    }

    private void Skip_Click(object sender, RoutedEventArgs e) => Choose(UpdateChoice.Skip);

    private void Later_Click(object sender, RoutedEventArgs e) => Choose(UpdateChoice.Later);

    private void WhatsNew_Click(object sender, RoutedEventArgs e) => OpenPage();

    private void OpenPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(_release.Page.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Diagnostics.Log("update", $"release page not opened: {ex.GetType().Name}");
        }
    }
}
