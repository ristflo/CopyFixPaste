using System.Globalization;
using System.Runtime.InteropServices;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Linux.Desktop;
using CopyFixPaste.Services;
using CopyFixPaste.Services.Llm;
using CopyFixPaste.Services.Statistics;
using Tmds.DBus.Protocol;

namespace CopyFixPaste.Linux;

/// <summary>Starts everything, then runs rewrites from the global shortcuts until the user ends it.</summary>
internal sealed class LinuxApp(AppThread thread, Bus bus, ConfigLocation location)
{
    /// <summary>~/.local/share, or what XDG_DATA_HOME says.</summary>
    private static string DataHome =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);

    /// <summary>
    /// The settings next to the program if there are some, as on Windows, otherwise ~/.local/share/CopyFixPaste. A new
    /// file always goes there: on Linux, programs often start from a build folder or from one they can't write to.
    /// </summary>
    public static ConfigLocation Locate()
    {
        var locator = new ConfigLocator(AppContext.BaseDirectory, DataHome);
        var found = locator.Locate();
        return found.Origin == ConfigOrigin.FirstStart ? new ConfigLocation(locator.FallbackFile, ConfigOrigin.FirstStart) : found;
    }

    public static string TokenFile(ConfigLocation location) => Path.Combine(location.DataFolder, "CopyFixPaste.linux-permission");

    public async Task<int> RunAsync()
    {
        Diagnostics.Log("app", "starting on Linux");
        if (!await bus.Connection.TryRequestNameAsync(DesktopEntry.AppId, RequestNameOptions.None))
        {
            Console.Error.WriteLine("CopyFixPaste is already running.");
            return 1;
        }

        Directory.CreateDirectory(location.DataFolder);
        var store = new ConfigStore(location.FilePath);
        bool isNew = location.Origin == ConfigOrigin.FirstStart;
        var report = isNew ? store.CreateNew() : store.Load();
        var config = store.Current;
        Print($"CopyFixPaste {AppInfo.FullVersion}");
        Print($"Settings: {location.FilePath}{(isNew ? " (new, with the defaults)" : "")}");
        Print($"Default mode: {config.DefaultMode.Name}, {config.Resolve(config.DefaultMode).Label}");
        foreach (var message in new[] { report.Problem, report.NewerVersionWarning }.OfType<string>()) Print(message);

        // ---- The desktop
        DesktopEntry.Ensure(DataHome, Environment.ProcessPath ?? "copyfixpaste");
        var portal = new Portal(bus);
        await portal.RegisterAsync(DesktopEntry.AppId);
        var notifier = new Notifier(bus);
        await notifier.StartAsync(thread.Post);
        var keyboard = new KeyboardSession(portal, TokenFile(location));
        var clipboard = new PortalClipboard(portal, keyboard);
        await clipboard.StartAsync();
        var shortcuts = new Shortcuts(portal);
        var keys = new DesktopKeys(shortcuts, keyboard, clipboard);

        // ---- The rewrite
        var statistics = new StatisticsStore(Path.Combine(location.DataFolder, StatisticsStore.FileName));
        _ = statistics.LoadAsync();
        var ui = new NotificationUi(notifier, () => store.Current, Print);
        var coordinator = new OperationCoordinator(clipboard, new PortalSelectionCapture(keys, clipboard),
            new ProviderRouter(new SecretStore(bus)), ui, () => store.Current, new PortalResultPaster(keys), statistics);
        ui.CancelRequested += coordinator.Cancel;
        ui.CopyLastRequested += () => _ = coordinator.CopyLastResultAsync();

        // ---- Permissions. The dialogs come now and not at the first shortcut.
        Print("Asking the desktop for the keyboard and the clipboard…");
        await keyboard.OpenAsync();
        Print("Asking the desktop for the shortcuts…");
        if (!await BindShortcutsAsync(config, shortcuts, request => thread.Post(() => _ = RunShortcutAsync(request, keyboard, coordinator, ui))))
        {
            Console.Error.WriteLine("No shortcut works, so there is nothing to do. Change them in the settings file.");
            return 1;
        }

        Print("Ready. Select text in an app and press the shortcut. Ctrl+C here ends CopyFixPaste.");
        Diagnostics.Log("app", "ready");
        bool lostDesktop = await WaitForEndAsync(keys);
        coordinator.Shutdown();
        if (!lostDesktop) await ui.CloseAsync();
        statistics.Flush();
        Diagnostics.Log("app", lostDesktop ? "ended: the session bus is gone" : "ended");
        return lostDesktop ? 1 : 0;
    }

    /// <summary>Registers the shortcuts of the settings and lists them. False when none works.</summary>
    private static async Task<bool> BindShortcutsAsync(AppConfig config, Shortcuts shortcuts, Action<ShortcutRequest> pressed)
    {
        var problems = new List<string>();
        var requests = Shortcuts.FromConfig(config, problems);
        var bound = requests.Count > 0 ? await shortcuts.BindAsync(requests, pressed) : [];
        foreach (var request in requests)
        {
            if (bound.TryGetValue(request.Id, out var keys)) Print($"  {request.Label}: {(keys.Length > 0 ? keys : request.Chord)}");
            else problems.Add($"{request.Label}: the desktop did not assign {request.Chord}.");
        }
        foreach (var problem in problems) Print($"  {problem}");
        Diagnostics.Log("shortcuts", $"{bound.Count} of {requests.Count} assigned, {problems.Count} problem(s)");
        return bound.Count > 0;
    }

    private static async Task RunShortcutAsync(ShortcutRequest shortcut, KeyboardSession keyboard, OperationCoordinator coordinator, NotificationUi ui)
    {
        if (HotkeyNames.Parse(shortcut.Name) is not var (source, modeId)) return;
        try
        {
            await keyboard.OpenAsync(); // the desktop may have ended it since the last rewrite
        }
        catch (Exception ex)
        {
            Diagnostics.Error("keyboard", ex);
            ui.Notify(NotificationTexts.RewriteFailed, NotificationKind.Error, IntPtr.Zero,
                ex is PermissionException ? ex.Message : "The desktop refused the keyboard and the clipboard.");
            return;
        }
        await coordinator.RunAsync(new OperationRequest(source, modeId, shortcut.Chord));
    }

    /// <summary>Waits for Ctrl+C, a request to end, or the end of the desktop session. True for the last.</summary>
    private async Task<bool> WaitForEndAsync(DesktopKeys keys)
    {
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void End(PosixSignalContext context)
        {
            context.Cancel = true;
            end.TrySetResult();
        }
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, context =>
        {
            if (!keys.JustCopied)
            {
                End(context);
                return;
            }
            context.Cancel = true;
            Print("This terminal is in front, so it got the copy keystroke. Click into the app with your text first.");
        });
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, End);
        using var hangUp = PosixSignalRegistration.Create(PosixSignal.SIGHUP, End);
        var disconnected = bus.Connection.DisconnectedAsync();
        return await Task.WhenAny(end.Task, disconnected) == disconnected;
    }

    private static void Print(string text) =>
        Console.WriteLine($"{DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}  {text}");
}
