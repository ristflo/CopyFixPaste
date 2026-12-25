using System.Text;
using CopyFixPaste.Services;
using Tmds.DBus.Protocol;

namespace CopyFixPaste.Linux.Desktop;

/// <summary>
/// The API keys in the desktop's password store (GNOME Keyring, KWallet), through the Secret Service. The desktop may
/// ask the user to unlock it.
/// </summary>
internal sealed class SecretStore(Bus bus) : ICredentialStore
{
    private const string Service = "org.freedesktop.secrets";
    private const string Root = "/org/freedesktop/secrets";
    private const string ServiceInterface = "org.freedesktop.Secret.Service";
    private const string ItemInterface = "org.freedesktop.Secret.Item";
    private const string PromptInterface = "org.freedesktop.Secret.Prompt";
    private const string NoObject = "/";

    /// <summary>The saved key, or null. A store that can't be used counts as no key, and the log says why.</summary>
    public string? Get(string id)
    {
        try
        {
            return Wait(() => GetAsync(id));
        }
        catch (Exception ex)
        {
            Diagnostics.Error("credentials", ex);
            return null;
        }
    }

    public void Set(string id, string secret) => Wait(async () =>
    {
        await SetAsync(id, secret);
        return true;
    });

    public void Delete(string id) => Wait(async () =>
    {
        await DeleteAsync(id);
        return true;
    });

    /// <summary>The interface is synchronous, as the Windows store is. The calls run off the app's thread, so waiting can't block them.</summary>
    private static T Wait<T>(Func<Task<T>> call) => Task.Run(call).GetAwaiter().GetResult();

    private async Task<string?> GetAsync(string id)
    {
        var items = await FindAsync(id);
        if (items.Length == 0) return null;
        await using var session = new SecretSession(bus, await OpenSessionAsync());
        var bytes = await bus.CallAsync(Service, items[0], ItemInterface, "GetSecret", "o",
            (ref MessageWriter w) => w.WriteObjectPath(session.Path),
            static (Message m, object? _) =>
            {
                var reader = m.GetBodyReader();
                reader.AlignStruct();
                reader.ReadObjectPathAsString(); // the session
                reader.ReadArrayOfByte(); // parameters of the encryption, empty for a plain session
                return reader.ReadArrayOfByte();
            });
        return Encoding.UTF8.GetString(bytes);
    }

    private async Task SetAsync(string id, string secret)
    {
        var collection = await bus.CallAsync(Service, Root, ServiceInterface, "ReadAlias", "s",
            (ref MessageWriter w) => w.WriteString("default"), ReadPath);
        if (collection == NoObject) throw new InvalidOperationException("The desktop has no password store. Create a default keyring first.");
        await UnlockAsync([collection]);

        await using var session = new SecretSession(bus, await OpenSessionAsync());
        var attributes = new Dict<string, string>();
        foreach (var (key, value) in Attributes(id)) attributes.Add(key, value);
        var properties = new Dictionary<string, VariantValue>
        {
            ["org.freedesktop.Secret.Item.Label"] = VariantValue.String($"CopyFixPaste: {id} API key"),
            ["org.freedesktop.Secret.Item.Attributes"] = attributes.AsVariantValue(),
        };
        var prompt = await bus.CallAsync(Service, collection, "org.freedesktop.Secret.Collection", "CreateItem", "a{sv}(oayays)b",
            (ref MessageWriter w) =>
            {
                w.WriteDictionary(properties);
                w.WriteStructureStart();
                w.WriteObjectPath(session.Path);
                w.WriteArray(Array.Empty<byte>());
                w.WriteArray(Encoding.UTF8.GetBytes(secret));
                w.WriteString("text/plain");
                w.WriteBool(true); // replace the item with the same attributes
            }, static (Message m, object? _) =>
            {
                var reader = m.GetBodyReader();
                reader.ReadObjectPathAsString(); // the item
                return reader.ReadObjectPathAsString();
            });
        await PromptAsync(prompt);
    }

    private async Task DeleteAsync(string id)
    {
        foreach (var item in await FindAsync(id))
            await PromptAsync(await bus.CallAsync(Service, item, ItemInterface, "Delete", null, null, ReadPath));
    }

    private static Dictionary<string, string> Attributes(string id) => new() { ["application"] = DesktopEntry.AppId, ["provider"] = id };

    /// <summary>The items for a provider, unlocked.</summary>
    private async Task<string[]> FindAsync(string id)
    {
        var (unlocked, locked) = await bus.CallAsync(Service, Root, ServiceInterface, "SearchItems", "a{ss}", (ref MessageWriter w) =>
        {
            var dictionary = w.WriteDictionaryStart();
            foreach (var (key, value) in Attributes(id))
            {
                w.WriteDictionaryEntryStart();
                w.WriteString(key);
                w.WriteString(value);
            }
            w.WriteDictionaryEnd(dictionary);
        }, static (Message m, object? _) =>
        {
            var reader = m.GetBodyReader();
            return (Paths(reader.ReadArrayOfObjectPath()), Paths(reader.ReadArrayOfObjectPath()));
        });
        if (locked.Length > 0) await UnlockAsync(locked);
        return [.. unlocked, .. locked];
    }

    private static string[] Paths(ObjectPath[] paths) => Array.ConvertAll(paths, path => path.ToString());

    private async Task UnlockAsync(string[] objects)
    {
        var prompt = await bus.CallAsync(Service, Root, ServiceInterface, "Unlock", "ao", (ref MessageWriter w) =>
        {
            var array = w.WriteArrayStart(DBusType.ObjectPath);
            foreach (var path in objects) w.WriteObjectPath(path);
            w.WriteArrayEnd(array);
        }, static (Message m, object? _) =>
        {
            var reader = m.GetBodyReader();
            reader.ReadArrayOfObjectPath(); // those that needed no prompt
            return reader.ReadObjectPathAsString();
        });
        await PromptAsync(prompt);
    }

    /// <summary>Lets the desktop ask its question, if there is one, and waits for the answer.</summary>
    private async Task PromptAsync(string prompt)
    {
        if (prompt == NoObject) return;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watch = await bus.WatchAsync(Service, prompt, PromptInterface, "Completed",
            static (Message m, object? _) => m.GetBodyReader().ReadBool(), dismissed => done.TrySetResult(dismissed));
        await bus.CallAsync(Service, prompt, PromptInterface, "Prompt", "s", (ref MessageWriter w) => w.WriteString(""));
        if (await done.Task) throw new InvalidOperationException("The password store stayed locked.");
    }

    /// <summary>"plain": the key crosses the session bus unencrypted, which only programs of the same user can read.</summary>
    private Task<string> OpenSessionAsync() =>
        bus.CallAsync(Service, Root, ServiceInterface, "OpenSession", "sv", (ref MessageWriter w) =>
        {
            w.WriteString("plain");
            w.WriteVariant(VariantValue.String(""));
        }, static (Message m, object? _) =>
        {
            var reader = m.GetBodyReader();
            reader.ReadVariantValue();
            return reader.ReadObjectPathAsString();
        });

    private sealed class SecretSession(Bus bus, string path) : IAsyncDisposable
    {
        public string Path { get; } = path;

        public async ValueTask DisposeAsync()
        {
            try
            {
                await bus.CallAsync(Service, Path, "org.freedesktop.Secret.Session", "Close", null);
            }
            catch (Exception ex)
            {
                // The key was already read or saved. Cleanup must not change that result.
                Diagnostics.Error("credentials-close", ex);
            }
        }
    }

    private static string ReadPath(Message message, object? state) => message.GetBodyReader().ReadObjectPathAsString();
}
