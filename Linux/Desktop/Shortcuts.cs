using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using Tmds.DBus.Protocol;

namespace CopyFixPaste.Linux.Desktop;

/// <param name="Id">What the desktop stores the shortcut under.</param>
/// <param name="Name">One of <see cref="HotkeyNames"/>.</param>
internal sealed record ShortcutRequest(string Id, string Name, string Label, HotkeyChord Chord, string Trigger);

/// <summary>The app's global shortcuts in the desktop.</summary>
internal sealed class Shortcuts(Portal portal)
{
    private TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The shortcuts to ask for. Those that can't be used on Linux are named in <paramref name="problems"/>.</summary>
    /// <remarks>
    /// The desktop keeps the keys it stored for an ID and ignores other ones asked for later. The ID therefore contains
    /// the keys, so a shortcut changed in the settings counts as a new one.
    /// </remarks>
    public static List<ShortcutRequest> FromConfig(AppConfig config, List<string> problems)
    {
        var requests = new List<ShortcutRequest>();
        foreach (var entry in config.AllShortcuts())
        {
            if (string.IsNullOrWhiteSpace(entry.Value)) continue;
            var label = HotkeyNames.Label(entry.Name, config);
            if (!HotkeyParser.TryParse(entry.Value, out var chord, out var error)) problems.Add($"{label}: {error}");
            else if (PortalTrigger.From(chord) is not { } trigger) problems.Add($"{label}: {chord} can't be used on Linux. Choose another key.");
            else requests.Add(new ShortcutRequest($"{entry.Name}={trigger}", entry.Name, label, chord, trigger));
        }
        return requests;
    }

    /// <summary>
    /// Asks the desktop for the shortcuts; the user confirms new ones in a dialog. Returns the keys of each shortcut
    /// that now works, as the desktop describes them, by ID. <paramref name="pressed"/> is called on the bus thread.
    /// </summary>
    public async Task<Dictionary<string, string>> BindAsync(IReadOnlyList<ShortcutRequest> requests, Action<ShortcutRequest> pressed)
    {
        var session = await portal.CreateSessionAsync(Portal.GlobalShortcuts);
        var byId = requests.ToDictionary(r => r.Id);
        await portal.WatchAsync(Portal.GlobalShortcuts, "Activated", ReadId, id =>
        {
            if (!byId.TryGetValue(id, out var request)) return;
            Volatile.Write(ref _released, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            pressed(request);
        });
        await portal.WatchAsync(Portal.GlobalShortcuts, "Deactivated", ReadId, _ => Volatile.Read(ref _released).TrySetResult());

        var results = await portal.RequestAsync(Portal.GlobalShortcuts, "BindShortcuts", "oa(sa{sv})sa{sv}", [], (ref MessageWriter w) =>
        {
            w.WriteObjectPath(session);
            var list = w.WriteArrayStart(DBusType.Struct);
            foreach (var request in requests)
            {
                w.WriteStructureStart();
                w.WriteString(request.Id);
                w.WriteDictionary(new Dictionary<string, VariantValue>
                {
                    ["description"] = VariantValue.String(request.Label),
                    ["preferred_trigger"] = VariantValue.String(request.Trigger),
                });
            }
            w.WriteArrayEnd(list);
            w.WriteString("");
        });

        var bound = new Dictionary<string, string>();
        if (!results.TryGetValue("shortcuts", out var shortcuts)) return bound;
        for (int i = 0; i < shortcuts.Count; i++)
        {
            var shortcut = shortcuts.GetItem(i);
            var properties = shortcut.GetItem(1).GetDictionary<string, VariantValue>();
            bound[shortcut.GetItem(0).GetString()] =
                properties.TryGetValue("trigger_description", out var description) ? description.GetString() : "";
        }
        return bound;
    }

    /// <summary>Waits until the keys of the last shortcut are up. False when they are still down after <paramref name="timeout"/>.</summary>
    public async Task<bool> WaitForReleaseAsync(TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            await Volatile.Read(ref _released).Task.WaitAsync(timeout, ct);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private static string ReadId(Message message, object? state)
    {
        var reader = message.GetBodyReader();
        reader.ReadObjectPathAsString(); // the session; there is only one
        return reader.ReadString();
    }
}
