namespace CopyFixPaste.Core;

internal enum SecondKeyOutcome
{
    /// <summary>The time ran out, or the shortcut was pressed again: use the default mode.</summary>
    DefaultMode,
    /// <summary>A mode's second key was pressed.</summary>
    Mode,
    /// <summary>Esc: send nothing.</summary>
    Cancelled,
}

/// <param name="ModeId">The chosen mode, for <see cref="SecondKeyOutcome.Mode"/>.</param>
/// <param name="UserActed">
/// The user clicked meanwhile, or typed after the keys were given back. Either can move the caret, so the result must not
/// be pasted.
/// </param>
internal sealed record SecondKeyChoice(SecondKeyOutcome Outcome, string? ModeId = null, bool UserActed = false);

internal interface ISecondKeyListener
{
    /// <summary>
    /// Waits at most <paramref name="timeout"/> for a key of <paramref name="keys"/> (second key to mode ID), for
    /// <paramref name="trigger"/> again or for Esc.
    /// </summary>
    /// <param name="keysReleased">
    /// Awaited once the keys reach the app again. Clicks and typing are noted until it completes, so that whoever notes
    /// them next can start without a gap.
    /// </param>
    Task<SecondKeyChoice> WaitAsync(HotkeyChord trigger, IReadOnlyDictionary<HotkeyChord, string> keys, TimeSpan timeout,
        Func<Task> keysReleased, CancellationToken ct);
}

/// <summary>
/// Takes the keyboard for the short wait after a main shortcut. Every key pressed then stays away from the focused
/// app, where it would replace the selection; keys without a meaning here are ignored. The wait ends once the keys it
/// took are released, so that neither their repeats nor a lone key-up reach the app.
/// </summary>
internal sealed class SecondKeyListener(IInputEnvironment env, TimeProvider? time = null) : ISecondKeyListener
{
    /// <summary>The keyboard is given back after this time even if a key seems to be held: its release may have been missed.</summary>
    internal static readonly TimeSpan ReleaseTimeout = TimeSpan.FromSeconds(2);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task<SecondKeyChoice> WaitAsync(HotkeyChord trigger, IReadOnlyDictionary<HotkeyChord, string> keys, TimeSpan timeout,
        Func<Task> keysReleased, CancellationToken ct)
    {
        var timeUp = Task.Delay(timeout, _time, ct); // the time counts from the shortcut on
        var wait = new Wait(env, trigger, keys);
        using var interception = env.InterceptKeys(wait.OnKey, wait.OnClick);
        if (interception is null)
        {
            await keysReleased();
            return new(SecondKeyOutcome.DefaultMode); // no second key can arrive
        }

        await Task.WhenAny(wait.Decided, timeUp);
        ct.ThrowIfCancellationRequested();
        // A key that is already down when the time runs out still counts: Ctrl of Ctrl+P, say.
        await Task.WhenAny(wait.ReleasedAsync(), Task.Delay(ReleaseTimeout, _time, ct));
        ct.ThrowIfCancellationRequested();
        await keysReleased();
        return wait.Choice;
    }

    /// <summary>One wait. The keys and clicks arrive on the hook's thread.</summary>
    private sealed class Wait(IInputEnvironment env, HotkeyChord trigger, IReadOnlyDictionary<HotkeyChord, string> keys)
    {
        private readonly Lock _gate = new();
        private readonly HashSet<int> _taken = [];
        private readonly TaskCompletionSource _decided = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private SecondKeyChoice? _choice;
        private bool _ending, _acted;

        public Task Decided => _decided.Task;

        public SecondKeyChoice Choice
        {
            get
            {
                lock (_gate) return (_choice ?? new(SecondKeyOutcome.DefaultMode)) with { UserActed = _acted };
            }
        }

        /// <summary>Completes once no key taken from the app is down. From then on every key reaches the app again.</summary>
        public Task ReleasedAsync()
        {
            lock (_gate)
            {
                _ending = true;
                if (_taken.Count == 0) _released.TrySetResult();
                return _released.Task;
            }
        }

        public void OnClick()
        {
            lock (_gate) _acted = true;
        }

        /// <summary>Returns true to keep the key from the app.</summary>
        public bool OnKey(int virtualKey, bool down)
        {
            lock (_gate)
            {
                if (_released.Task.IsCompleted)
                {
                    // It reaches the app. A key still held from the shortcut only repeats.
                    if (down && !env.AnyKeyDown([virtualKey])) _acted = true;
                    return false;
                }
                if (!down)
                {
                    // A key that went down before the wait was seen by Windows, so its release must be as well.
                    if (!_taken.Remove(virtualKey)) return false;
                    if (_ending && _taken.Count == 0) _released.TrySetResult();
                    return true;
                }

                // Already down: the keyboard repeats it. Keys taken here don't count as down for Windows.
                if (_taken.Contains(virtualKey) || env.AnyKeyDown([virtualKey])) return true;

                _taken.Add(virtualKey);
                if (_choice is null && ModifierOf(virtualKey) == ShortcutModifiers.None && Decide((ShortcutKey)virtualKey) is { } choice)
                {
                    _choice = choice;
                    _decided.TrySetResult();
                }
                return true;
            }
        }

        /// <summary>
        /// What the key means with the modifiers held. Those still down from the shortcut may belong to the second key
        /// or not, so without a match it is tried without them: Ctrl+Shift+Alt held from the shortcut, then P, is P.
        /// </summary>
        private SecondKeyChoice? Decide(ShortcutKey key)
        {
            var pressed = ShortcutModifiers.None;
            foreach (var taken in _taken) pressed |= ModifierOf(taken);
            var held = pressed;
            foreach (var modifier in VirtualKeys.Modifiers)
            {
                if (env.AnyKeyDown([modifier])) held |= ModifierOf(modifier);
            }

            if (new HotkeyChord(key, held) == trigger) return new(SecondKeyOutcome.DefaultMode);
            if (keys.TryGetValue(new HotkeyChord(key, held), out var mode) || keys.TryGetValue(new HotkeyChord(key, pressed), out mode))
                return new(SecondKeyOutcome.Mode, mode);
            return key == ShortcutKey.Escape && pressed == ShortcutModifiers.None ? new(SecondKeyOutcome.Cancelled) : null;
        }

        private static ShortcutModifiers ModifierOf(int virtualKey) => virtualKey switch
        {
            0x10 or 0xA0 or 0xA1 => ShortcutModifiers.Shift,
            0x11 or 0xA2 or 0xA3 => ShortcutModifiers.Control,
            0x12 or 0xA4 or 0xA5 => ShortcutModifiers.Alt,
            0x5B or 0x5C => ShortcutModifiers.Windows,
            _ => ShortcutModifiers.None,
        };
    }
}
