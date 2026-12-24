using System.Text;
using CopyFixPaste.Configuration;
using CopyFixPaste.Linux;
using CopyFixPaste.Linux.Desktop;
using CopyFixPaste.Services;
using CopyFixPaste.Services.Installation;
using Tmds.DBus.Protocol;

var command = LinuxCommand.Parse(args);
switch (command.Action)
{
    case LinuxAction.Help:
        if (command.Error is { } error) Console.Error.WriteLine(error + Environment.NewLine);
        Console.WriteLine(LinuxCommand.HelpText);
        return command.Error is null ? 0 : 2;
    case LinuxAction.Version:
        Console.WriteLine($"CopyFixPaste {AppInfo.FullVersion}");
        return 0;
}
if (!OperatingSystem.IsLinux())
{
    Console.Error.WriteLine("This is CopyFixPaste for Linux.");
    return 1;
}

var location = LinuxApp.Locate();
Diagnostics.Initialize(Path.Combine(location.DataFolder, AppFiles.LogsFolder));
if (command.Action == LinuxAction.ForgetPermission)
{
    Console.WriteLine(KeyboardSession.ForgetPermission(LinuxApp.TokenFile(location))
        ? "Forgotten. The next start asks again." : "No permission was saved.");
    return 0;
}

try
{
    using var connection = new DBusConnection(DBusAddress.Session
        ?? throw new InvalidOperationException("There is no session bus. Start CopyFixPaste from a terminal on the desktop."));
    // Waiting here, not awaiting: an await would go on with the thread that reads from the bus, and the app would block it.
    connection.ConnectAsync().AsTask().GetAwaiter().GetResult();
    var bus = new Bus(connection);
    if (command.CredentialId is { } id) return ChangeKey(new SecretStore(bus), command.Action, id);
    return AppThread.Run(thread => new LinuxApp(thread, bus, location).RunAsync());
}
catch (Exception ex)
{
    Diagnostics.Error("startup", ex);
    Console.Error.WriteLine($"CopyFixPaste stopped: {ex.Message}");
    return 1;
}

static int ChangeKey(SecretStore store, LinuxAction action, string id)
{
    if (action == LinuxAction.DeleteKey)
    {
        store.Delete(id);
        Console.WriteLine("No key is saved any more.");
        return 0;
    }

    var key = ReadSecret("API key (it stays hidden while you type or paste it): ");
    if (key.Length == 0)
    {
        Console.Error.WriteLine("No key entered; nothing was saved.");
        return 1;
    }
    store.Set(id, key);
    Console.WriteLine("Saved in the desktop's password store.");
    return 0;
}

// Never an argument: those end up in the shell's history and in the process list.
static string ReadSecret(string prompt)
{
    if (Console.IsInputRedirected) return Console.ReadLine()?.Trim() ?? "";
    Console.Write(prompt);
    var typed = new StringBuilder();
    while (Console.ReadKey(intercept: true) is var key && key.Key != ConsoleKey.Enter)
    {
        if (key.Key == ConsoleKey.Backspace) typed.Length = Math.Max(0, typed.Length - 1);
        else if (!char.IsControl(key.KeyChar)) typed.Append(key.KeyChar);
    }
    Console.WriteLine();
    return typed.ToString().Trim();
}
