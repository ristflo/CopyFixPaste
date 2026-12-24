using CopyFixPaste.Core;
using NHotkey;
using NHotkey.Wpf;

namespace CopyFixPaste.Services;

/// <param name="Label">What the shortcut does, for messages: "Rewrite selection" or "Grammar only: rewrite clipboard".</param>
internal sealed record HotkeyBinding(string Name, string Label, HotkeyChord Chord, EventHandler<HotkeyEventArgs> Handler);

/// <summary>A shortcut that could not be registered. <see cref="Reason"/> is a predicate that completes <see cref="Message"/>.</summary>
internal sealed record HotkeyRegistrationFailure(string Name, string Label, HotkeyChord Chord, string Reason)
{
    public const string InUse = "is already in use by another app or by Windows";
    public const string NotRegistered = "could not be registered";

    /// <summary>The failure as a sentence, for example "Grammar only: rewrite selection (Ctrl+Shift+1) could not be registered."</summary>
    public string Message => $"{Label} ({Chord}) {Reason}.";
}

/// <summary>Registers one global shortcut with Windows. The seam that lets <see cref="HotkeyService"/> be tested.</summary>
internal interface IHotkeyRegistrar
{
    /// <summary>Returns false when another app or Windows holds the keys; throws on other failures.</summary>
    bool TryRegister(HotkeyBinding binding);

    void Unregister(string name);
}

/// <summary>Registers through NHotkey, whose hidden window receives WM_HOTKEY on the UI thread.</summary>
internal sealed class NHotkeyRegistrar : IHotkeyRegistrar
{
    public bool TryRegister(HotkeyBinding binding)
    {
        try
        {
            HotkeyManager.Current.AddOrReplace(binding.Name, WpfKeys.ToWpf(binding.Chord.Key), WpfKeys.ToWpf(binding.Chord.Modifiers), binding.Handler);
            return true;
        }
        catch (HotkeyAlreadyRegisteredException)
        {
            return false;
        }
    }

    public void Unregister(string name) => HotkeyManager.Current.Remove(name);
}

/// <summary>
/// Registers the global shortcuts and reports the result of each registration. They stay registered while the
/// Settings window is open, so a rewrite works then too; only while a shortcut recorder has the keyboard focus are
/// they suspended, so the recorder receives the keys.
/// </summary>
internal sealed class HotkeyService(IHotkeyRegistrar registrar)
{
    private List<HotkeyBinding> _active = [];
    private int _suspensions;

    /// <summary>The working set: registered with Windows, or to be registered again when the suspension ends.</summary>
    public IReadOnlyList<HotkeyBinding> Active => _active;

    /// <summary>While suspended, nothing is registered with Windows.</summary>
    public bool IsSuspended => _suspensions > 0;

    /// <summary>
    /// Replaces the active set. If any binding fails, everything registered by this call is removed and the previous
    /// working set is restored. Callers end shortcut recording first (as Settings' Save does): while suspended nothing
    /// can be registered, so the rollback would be lost, and this throws <see cref="InvalidOperationException"/>.
    /// </summary>
    public IReadOnlyList<HotkeyRegistrationFailure> ApplyOrRollback(IReadOnlyList<HotkeyBinding> bindings)
    {
        if (IsSuspended) throw new InvalidOperationException("End shortcut recording before applying a new set.");

        var previous = _active;
        RemoveAll();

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
    public IReadOnlyList<HotkeyRegistrationFailure> ApplyBestEffort(IReadOnlyList<HotkeyBinding> bindings)
    {
        if (IsSuspended)
        {
            _active = bindings.ToList();
            return [];
        }

        RemoveAll();
        var (registered, failures) = RegisterEach(bindings);
        _active = registered;
        Diagnostics.Log("hotkeys", $"registered {registered.Count}, failed {failures.Count}");
        return failures;
    }

    /// <summary>Takes the shortcuts off Windows until the matching <see cref="Resume"/>. Calls nest.</summary>
    public void Suspend()
    {
        if (!IsSuspended) RemoveAll();
        _suspensions++;
    }

    /// <summary>
    /// Ends one <see cref="Suspend"/>. The last one registers the working set again and returns what failed, which
    /// happens when another app took the keys meanwhile. A call without a suspension does nothing.
    /// </summary>
    public IReadOnlyList<HotkeyRegistrationFailure> Resume()
    {
        if (_suspensions == 0 || --_suspensions > 0) return [];
        var (registered, failures) = RegisterEach(_active);
        _active = registered;
        if (failures.Count > 0) Diagnostics.Log("hotkeys", $"resume failed for {failures.Count} binding(s)");
        return failures;
    }

    /// <summary>Removes every shortcut for good (exit).</summary>
    public void UnregisterAll()
    {
        if (!IsSuspended) RemoveAll();
        _active = [];
    }

    private void RemoveAll()
    {
        foreach (var b in _active) Remove(b.Name);
    }

    private (List<HotkeyBinding>, List<HotkeyRegistrationFailure>) RegisterEach(IEnumerable<HotkeyBinding> bindings)
    {
        var registered = new List<HotkeyBinding>();
        var failures = new List<HotkeyRegistrationFailure>();
        foreach (var b in bindings)
        {
            try
            {
                if (registrar.TryRegister(b)) registered.Add(b);
                else failures.Add(new(b.Name, b.Label, b.Chord, HotkeyRegistrationFailure.InUse));
            }
            catch (Exception ex)
            {
                Diagnostics.Error("hotkeys", ex);
                failures.Add(new(b.Name, b.Label, b.Chord, HotkeyRegistrationFailure.NotRegistered));
            }
        }
        return (registered, failures);
    }

    private void Remove(string name)
    {
        try { registrar.Unregister(name); }
        catch (Exception ex) { Diagnostics.Error("hotkeys", ex); }
    }
}
