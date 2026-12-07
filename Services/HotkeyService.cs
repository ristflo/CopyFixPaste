using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using NHotkey;
using NHotkey.Wpf;

namespace CopyFixPaste.Services;

internal sealed record HotkeyBinding(string Name, HotkeyChord Chord, EventHandler<HotkeyEventArgs> Handler);

/// <summary>A shortcut that could not be registered. <see cref="Reason"/> is a predicate that completes <see cref="Message"/>.</summary>
internal sealed record HotkeyRegistrationFailure(string Name, HotkeyChord Chord, string Reason)
{
    public const string InUse = "is already in use by another app or by Windows";
    public const string NotRegistered = "could not be registered";

    /// <summary>The failure as a sentence, for example "Level A (Ctrl+Shift+1) could not be registered."</summary>
    public string Message => $"{HotkeyNames.Label(Name)} ({Chord}) {Reason}.";
}

/// <summary>Registers global shortcuts and reports the result of each registration.</summary>
internal static class HotkeyService
{
    private static List<HotkeyBinding> _active = [];

    public static IReadOnlyList<HotkeyBinding> Active => _active;

    /// <summary>
    /// Replaces the active set. If any binding fails, everything registered by this call is removed
    /// and the previous working set is restored.
    /// </summary>
    public static IReadOnlyList<HotkeyRegistrationFailure> ApplyOrRollback(IReadOnlyList<HotkeyBinding> bindings)
    {
        var previous = _active.ToList();
        UnregisterAll();

        var (registered, failures) = RegisterEach(bindings);
        if (failures.Count == 0)
        {
            _active = registered;
            return failures;
        }

        foreach (var b in registered) Remove(b.Name);
        var (restored, _) = RegisterEach(previous);
        _active = restored;
        Diagnostics.Log("hotkeys", $"apply failed for {failures.Count} binding(s); restored {restored.Count} previous");
        return failures;
    }

    /// <summary>Registers what can be registered (start-up) and reports the rest.</summary>
    public static IReadOnlyList<HotkeyRegistrationFailure> ApplyBestEffort(IReadOnlyList<HotkeyBinding> bindings)
    {
        UnregisterAll();
        var (registered, failures) = RegisterEach(bindings);
        _active = registered;
        Diagnostics.Log("hotkeys", $"registered {registered.Count}, failed {failures.Count}");
        return failures;
    }

    public static void UnregisterAll()
    {
        foreach (var b in _active) Remove(b.Name);
        _active = [];
    }

    private static (List<HotkeyBinding>, List<HotkeyRegistrationFailure>) RegisterEach(IEnumerable<HotkeyBinding> bindings)
    {
        var registered = new List<HotkeyBinding>();
        var failures = new List<HotkeyRegistrationFailure>();
        foreach (var b in bindings)
        {
            try
            {
                HotkeyManager.Current.AddOrReplace(b.Name, b.Chord.Key, b.Chord.Modifiers, b.Handler);
                registered.Add(b);
            }
            catch (HotkeyAlreadyRegisteredException)
            {
                failures.Add(new(b.Name, b.Chord, HotkeyRegistrationFailure.InUse));
            }
            catch (Exception ex)
            {
                Diagnostics.Error("hotkeys", ex);
                failures.Add(new(b.Name, b.Chord, HotkeyRegistrationFailure.NotRegistered));
            }
        }
        return (registered, failures);
    }

    private static void Remove(string name)
    {
        try { HotkeyManager.Current.Remove(name); }
        catch (Exception ex) { Diagnostics.Error("hotkeys", ex); }
    }
}
